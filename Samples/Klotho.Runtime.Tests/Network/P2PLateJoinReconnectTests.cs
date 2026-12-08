using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    [KlothoSerializable(9409)]
    public partial class LateJoinReconnectACommand : CommandBase { }

    [KlothoSerializable(9410)]
    public partial class LateJoinReconnectBCommand : CommandBase { }

    /// <summary>
    /// Peer-to-peer late joiner whose link fails before it has sent a command of its own and that comes back in the
    /// same session. The full state it gets clears its input buffer; its own inputs from that tick on are filled again,
    /// so it keeps verifying with the host — whether the reconnect ends during its catch-up, the catch-up ends while
    /// it is disconnected, or it comes back after its join tick. A peer that has already sent its own commands, and a
    /// late joiner that asks for a resync itself, keep verifying as before.
    /// </summary>
    [TestFixture]
    public class P2PLateJoinReconnectTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 5;
        const int Frames = 400;
        const int CatchupDistanceFrames = 60;
        const int LongJoinDelayTicks = 120;
        const int DefaultJoinDelayTicks = 10;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo StateSnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer _late;
        Dictionary<TestPeer, int> _desyncs;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, LastSentCmdTickField, LastTransportReconnectField, StateSnapshotsField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(RequestResyncMethod, "RequestFullStateResync is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
            _late = null;
        }

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static int LastSentCmdTick(TestPeer peer) => (int)LastSentCmdTickField.GetValue(peer.Engine);

        static ICommand OwnCommandAt(TestPeer holder, int playerId, int tick)
            => Buffer(holder.Engine).GetCommandList(tick).FirstOrDefault(c => c.PlayerId == playerId && !(c is PlayerJoinCommand));

        static int FindJoinTick(KlothoEngine engine)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(engine));
            foreach (var kv in byTick)
            {
                if (kv.Value.Any(c => c is PlayerJoinCommand))
                    return kv.Key;
            }
            return -1;
        }

        // `contentCommands`: every peer sends one of two command types each tick, and the command hash is on.
        void Start(int lateJoinDelayTicks, int catchupMaxTicksPerFrame, bool hashCommands, bool contentCommands)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig();
            config.CatchupMaxTicksPerFrame = catchupMaxTicksPerFrame;
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = lateJoinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = hashCommands;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();

            if (contentCommands)
            {
                foreach (var peer in _h.AllPeers)
                    SendACommandEveryTick(peer);
            }
            _late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: hashCommands);
            if (contentCommands)
                SendACommandEveryTick(_late);

            _desyncs = new Dictionary<TestPeer, int>();
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                _desyncs[p] = 0;
                p.Engine.OnDesyncDetected += (local, remote) => _desyncs[p]++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
        }

        static void SendACommandEveryTick(TestPeer peer)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                ICommand command = (n++ % 2 == 0)
                    ? (ICommand)CommandPool.Get<LateJoinReconnectACommand>()
                    : CommandPool.Get<LateJoinReconnectBCommand>();
                peer.Engine.InputCommand(command);
            };
        }

        // Frames in which the late joiner neither receives nor runs, so it has a catch-up ahead of it.
        void HoldBackTheLateJoiner()
        {
            for (int i = 0; i < CatchupDistanceFrames; i++)
            {
                TestTransport.AdvanceFrame();
                foreach (var p in _h.AllPeers)
                    if (p != _late && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                        p.NetworkService.Update();
                foreach (var p in _h.AllPeers)
                    if (p != _late && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                        p.Engine.Update(0.025f);
            }
        }

        // A peer whose link failed while its app runs on: its engine keeps going and its service drives the
        // reconnect in the session.
        static void RunWhileDisconnected(TestPeer peer, KlothoTestHarness h)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        sealed class Drop
        {
            public int SentTickAtDrop = int.MinValue;
            public bool CatchingUpAtDrop;
            public int ReconnectTick = -1;
            public bool CatchingUpAtReconnect;
            public int ExtraDelayAtReconnect;
            public int HostExtraDelayAtReconnect;
            public int CatchupCompleteFrame = -1;
            public bool CatchupCompletedWhileDisconnected;
            public bool HostHeldTheOwnCommandsThePeerHeldAtDrop;
        }

        // Fails `peer`'s link at frame `dropAt` and holds its reconnect for `holdFrames` frames, then runs on to
        // `frames`.
        Drop RunWithADrop(TestPeer peer, int dropAt, int holdFrames, int joinTick, int frames = Frames)
        {
            var drop = new Drop();
            int frame = 0;
            peer.NetworkService.OnReconnected += () =>
            {
                drop.ReconnectTick = peer.Engine.CurrentTick;
                drop.CatchingUpAtReconnect = _h.IsCatchingUp(peer);
                drop.ExtraDelayAtReconnect = peer.Engine.RecommendedExtraDelay;
                drop.HostExtraDelayAtReconnect = Host.Engine.RecommendedExtraDelay;
            };
            peer.Engine.OnCatchupComplete += () =>
            {
                if (drop.CatchupCompleteFrame < 0)
                {
                    drop.CatchupCompleteFrame = frame;
                    drop.CatchupCompletedWhileDisconnected = !peer.Transport.IsConnected;
                }
            };
            for (frame = 1; frame <= frames; frame++)
            {
                if (frame == dropAt)
                {
                    drop.SentTickAtDrop = LastSentCmdTick(peer);
                    drop.CatchingUpAtDrop = _h.IsCatchingUp(peer);
                    drop.HostHeldTheOwnCommandsThePeerHeldAtDrop = Enumerable.Range(0, joinTick + 64)
                        .All(t => OwnCommandAt(peer, peer.LocalPlayerId, t) == null || OwnCommandAt(Host, peer.LocalPlayerId, t) != null);
                    peer.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(peer.NetworkService, long.MaxValue / 4);
                }
                if (frame == dropAt + holdFrames)
                    LastTransportReconnectField.SetValue(peer.NetworkService, 0L);
                _h.Tick();
                RunWhileDisconnected(peer, _h);
            }
            Assert.GreaterOrEqual(drop.ReconnectTick, 0, "precondition: the peer reconnected in the session");
            return drop;
        }

        static string DescribeOwnFrom(TestPeer holder, int playerId, int tick)
            => string.Join(" ", Enumerable.Range(tick, 4).Select(t =>
            {
                var c = OwnCommandAt(holder, playerId, t);
                return $"t{t}={(c == null ? "none" : c.GetType().Name)}";
            }));

        void AssertEveryPeerFollowsTheHost(string context)
        {
            int hostTick = Host.Engine.CurrentTick;
            foreach (var peer in _h.AllPeers)
            {
                var engine = peer.Engine;
                Assert.GreaterOrEqual(engine.LastVerifiedTick, hostTick - FollowSlackTicks,
                    $"{context}: player {engine.LocalPlayerId} stopped verifying at {engine.LastVerifiedTick} (the host is at {hostTick}); " +
                    $"its own inputs from there: {DescribeOwnFrom(peer, engine.LocalPlayerId, engine.LastVerifiedTick + 1)}");
            }
            Assert.AreEqual(KlothoState.Running, _late.Engine.State, $"{context}: the late joiner is still running");
            var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), $"{context}: errors: " + string.Join(" | ", errors));
        }

        // No desync, and every peer holds the same state at the last tick they all verified.
        void AssertThePeersAgree(string context)
        {
            foreach (var kv in _desyncs)
                Assert.AreEqual(0, kv.Value, $"{context}: player {kv.Key.Engine.LocalPlayerId} detected a desync");
            int tick = _h.AllPeers.Min(p => p.Engine.LastVerifiedTick);
            var states = _h.AllPeers.Select(p =>
            {
                var snapshots = (Dictionary<int, long>)StateSnapshotsField.GetValue(p.Simulation);
                Assert.IsTrue(snapshots.TryGetValue(tick, out long state), $"{context}: player {p.Engine.LocalPlayerId} has no state at tick {tick}");
                return state;
            }).ToList();
            Assert.AreEqual(1, states.Distinct().Count(), $"{context}: the peers' states at tick {tick} differ");
        }

        // ── The late joiner's link fails before its first command ──

        // The reconnect ends while the late joiner is still catching up, before its join tick.
        [TestCase(false)]
        [TestCase(true)]
        public void ALateJoinerReconnectedDuringItsCatchup_KeepsVerifying(bool contentCommands)
        {
            Start(LongJoinDelayTicks, 5, hashCommands: contentCommands, contentCommands);
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);

            var drop = RunWithADrop(_late, dropAt: 2, holdFrames: 0, joinTick);

            Assert.Less(drop.SentTickAtDrop, 0, "precondition: the late joiner had not sent a command of its own");
            Assert.IsTrue(drop.CatchingUpAtDrop, "precondition: the late joiner was catching up when its link failed");
            Assert.IsTrue(drop.CatchingUpAtReconnect, "precondition: the late joiner was still catching up when it reconnected");
            Assert.Less(drop.ReconnectTick, joinTick, "precondition: it reconnected before its join tick");
            AssertEveryPeerFollowsTheHost("reconnected during the catch-up");
            if (contentCommands)
                AssertThePeersAgree("reconnected during the catch-up");
        }

        // The catch-up ends while the link is down (its fill is lost with the link), and the reconnect comes back
        // before the join tick.
        [TestCase(5, false)]
        [TestCase(5, true)]
        [TestCase(200, false)]
        public void ALateJoinerWhoseCatchupEndedWhileDisconnected_KeepsVerifying(int catchupMaxTicksPerFrame, bool contentCommands)
        {
            Start(LongJoinDelayTicks, catchupMaxTicksPerFrame, hashCommands: contentCommands, contentCommands);
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);

            var drop = RunWithADrop(_late, dropAt: catchupMaxTicksPerFrame == 5 ? 2 : 1, holdFrames: 15, joinTick);

            Assert.Less(drop.SentTickAtDrop, 0, "precondition: the late joiner had not sent a command of its own");
            Assert.IsTrue(drop.CatchingUpAtDrop, "precondition: the late joiner was catching up when its link failed");
            Assert.IsTrue(drop.CatchupCompletedWhileDisconnected, "precondition: the catch-up ended while the link was down");
            Assert.Less(drop.ReconnectTick, joinTick, "precondition: it reconnected before its join tick");
            AssertEveryPeerFollowsTheHost("the catch-up ended while disconnected");
            if (contentCommands)
                AssertThePeersAgree("the catch-up ended while disconnected");
        }

        // The late joiner comes back after its join tick, and its first command goes out further ahead than the
        // host's fill for it reaches.
        [TestCase(false)]
        [TestCase(true)]
        public void ALateJoinerReconnectedAfterItsJoinTick_KeepsVerifying(bool contentCommands)
        {
            Start(LongJoinDelayTicks, 5, hashCommands: contentCommands, contentCommands);
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);

            var drop = RunWithADrop(_late, dropAt: 2, holdFrames: 70, joinTick);

            Assert.Less(drop.SentTickAtDrop, 0, "precondition: the late joiner had not sent a command of its own");
            Assert.IsTrue(drop.CatchingUpAtDrop, "precondition: the late joiner was catching up when its link failed");
            Assert.Greater(drop.ReconnectTick, joinTick, "precondition: it reconnected after its join tick");
            Assert.Greater(drop.ExtraDelayAtReconnect, drop.HostExtraDelayAtReconnect,
                "precondition: the late joiner's extra delay at the reconnect is longer than the host's own");
            AssertEveryPeerFollowsTheHost("reconnected after the join tick");
            if (contentCommands)
                AssertThePeersAgree("reconnected after the join tick");
        }

        // The catch-up ended on a live link and its fill reached the host, then the link failed before the first
        // command (a game that leaves idle ticks to the automatic empty input) and came back after the join tick. The
        // fill holds no tick before the join tick, where no peer takes a command of the late joiner: every command of
        // its own that the late joiner held had reached the host.
        [Test]
        public void ALateJoinerReconnectedAfterItsJoinTick_WhenItsLinkFailedAfterTheCatchup_KeepsVerifying()
        {
            Start(LongJoinDelayTicks, 5, hashCommands: false, contentCommands: false);
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);

            var drop = RunWithADrop(_late, dropAt: 40, holdFrames: 30, joinTick);

            Assert.Less(drop.SentTickAtDrop, 0, "precondition: the late joiner had not sent a command of its own");
            Assert.IsFalse(drop.CatchingUpAtDrop, "precondition: the catch-up had ended when the link failed");
            Assert.IsTrue(drop.CatchupCompleteFrame > 0 && !drop.CatchupCompletedWhileDisconnected,
                "precondition: the catch-up ended on a live link");
            Assert.IsTrue(drop.HostHeldTheOwnCommandsThePeerHeldAtDrop, "precondition: the catch-up's fill had reached the host");
            Assert.Greater(drop.ReconnectTick, joinTick, "precondition: it reconnected after its join tick");
            AssertEveryPeerFollowsTheHost("the link failed after the catch-up");
        }

        // ── Controls ──

        // The link fails after the catch-up and before the first command, and comes back before the join tick: the
        // host's fill comes back with the catch-up.
        [Test]
        public void ALateJoinerReconnectedBeforeItsJoinTick_AfterTheCatchup_KeepsVerifying()
        {
            Start(LongJoinDelayTicks, 5, hashCommands: false, contentCommands: false);
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);

            var drop = RunWithADrop(_late, dropAt: 40, holdFrames: 0, joinTick);

            Assert.Less(drop.SentTickAtDrop, 0, "precondition: the late joiner had not sent a command of its own");
            Assert.IsFalse(drop.CatchingUpAtDrop, "precondition: the catch-up had ended when the link failed");
            Assert.Less(drop.ReconnectTick, joinTick, "precondition: it reconnected before its join tick");
            AssertEveryPeerFollowsTheHost("after the catch-up, before the join tick");
        }

        [Test]
        public void AGuestReconnectedWhileALateJoinerCatchesUp_KeepsVerifying()
        {
            Start(LongJoinDelayTicks, 5, hashCommands: false, contentCommands: false);
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);

            var drop = RunWithADrop(G1, dropAt: 40, holdFrames: 0, joinTick);

            Assert.GreaterOrEqual(drop.SentTickAtDrop, 0, "precondition: the guest had sent commands of its own");
            AssertEveryPeerFollowsTheHost("a guest");
        }

        // The default join delay: the catch-up runs past the join tick.
        [TestCase(5, 0)]
        [TestCase(200, 0)]
        [TestCase(200, 4)]
        public void ALateJoinerWithTheDefaultJoinDelay_KeepsVerifying(int catchupMaxTicksPerFrame, int holdFrames)
        {
            Start(DefaultJoinDelayTicks, catchupMaxTicksPerFrame, hashCommands: false, contentCommands: false);
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);

            var drop = RunWithADrop(_late, dropAt: 1, holdFrames, joinTick);

            Assert.Less(drop.SentTickAtDrop, 0, "precondition: the late joiner had not sent a command of its own");
            AssertEveryPeerFollowsTheHost("the default join delay");
        }

        // A peer that had sent its own commands keeps the fill from the last tick it sent.
        [TestCase(true)]
        [TestCase(false)]
        public void APeerThatHadSentItsCommands_ReconnectedInSession_KeepsVerifying(bool theLateJoiner)
        {
            Start(DefaultJoinDelayTicks, 200, hashCommands: true, contentCommands: true);
            int joinTick = FindJoinTick(Host.Engine);
            var peer = theLateJoiner ? _late : G1;

            var drop = RunWithADrop(peer, dropAt: 40, holdFrames: 0, joinTick);

            Assert.GreaterOrEqual(drop.SentTickAtDrop, 0, "precondition: the peer had sent commands of its own");
            AssertEveryPeerFollowsTheHost("a peer that had sent");
            AssertThePeersAgree("a peer that had sent");
        }

        // ── A resync the late joiner asks for itself before its first command ──

        [TestCase(5, true)]
        [TestCase(20, false)]
        public void ALateJoinerThatAsksForAResync_BeforeItsFirstCommand_KeepsVerifying(int requestAt, bool catchingUpAtRequest)
        {
            Start(LongJoinDelayTicks, 5, hashCommands: true, contentCommands: false);
            HoldBackTheLateJoiner();
            int resyncs = 0;
            _late.Engine.OnResyncCompleted += t => resyncs++;
            int sentTickAtRequest = int.MinValue;
            bool catchingUp = false;

            for (int frame = 1; frame <= Frames; frame++)
            {
                if (frame == requestAt)
                {
                    sentTickAtRequest = LastSentCmdTick(_late);
                    catchingUp = _h.IsCatchingUp(_late);
                    RequestResyncMethod.Invoke(_late.Engine, null);
                }
                _h.Tick();
            }

            Assert.Less(sentTickAtRequest, 0, "precondition: the late joiner had not sent a command of its own");
            Assert.AreEqual(catchingUpAtRequest, catchingUp, "precondition: the late joiner's catch-up at the request");
            Assert.AreEqual(1, resyncs, "precondition: the late joiner applied the resync full state once");
            AssertEveryPeerFollowsTheHost("a resync");
            AssertThePeersAgree("a resync");
        }
    }
}
