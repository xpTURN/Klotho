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
    [KlothoSerializable(9412)]
    public partial class OwnSentTickACommand : CommandBase { }

    [KlothoSerializable(9413)]
    public partial class OwnSentTickBCommand : CommandBase { }

    /// <summary>
    /// Peer-to-peer peer whose input buffer a reconnect or a resync full state clears. It goes on from the newest tick
    /// at which the host holds its command: a late joiner that had sent at its join tick and comes back before it
    /// leaves the host's command there, a guest whose last commands were lost with its link sends those ticks again,
    /// and a peer whose commands reach the host late and that asks for a resync itself sends the ticks the host has
    /// not had yet.
    /// </summary>
    [TestFixture]
    public class P2PFullStateOwnSentTickTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 5;
        const int Frames = 400;
        const int CatchupDistanceFrames = 60;
        const int LongJoinDelayTicks = 120;
        const int CatchupMaxTicksPerFrame = 5;
        const int GuestDropFrame = 40;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer _late;
        Dictionary<TestPeer, int> _desyncs;
        Dictionary<TestPeer, InputSource> _inputs;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, LastSentCmdTickField, LastTransportReconnectField, LateJoinCatchupsField,
                         LastResyncResponseTimeField, LastCorrectiveResetMsField, LastResyncFailureReportMsField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(RequestResyncMethod, "RequestFullStateResync is missing");
            Assert.IsNotNull(CorrectiveResetMethod, "TryCorrectiveReset is missing");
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

        static Type OwnCommandTypeAt(TestPeer holder, int playerId, int tick)
            => Buffer(holder.Engine).GetCommandList(tick).FirstOrDefault(c => c.PlayerId == playerId && !(c is PlayerJoinCommand))?.GetType();

        bool HostHolds(int playerId, int tick) => Buffer(Host.Engine).HasCommandForTick(tick, playerId);

        int CatchupEndTickFor(int playerId)
        {
            var catchups = (Dictionary<int, LateJoinCatchupInfo>)LateJoinCatchupsField.GetValue(Host.NetworkService);
            foreach (var info in catchups.Values)
            {
                if (info.PlayerId == playerId)
                    return info.CatchupEndTick;
            }
            return int.MinValue;
        }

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

        // The host's resync, corrective-reset and failure-report cooldowns run on the wall clock and a peer's retries on
        // frames. Each call moves the host's stamps back by one frame's time, so a retry meets the cooldown as it would
        // in a real match.
        void AgeTheHostsWallClockCooldowns()
        {
            const long frameMs = 25;
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= frameMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(Host.Engine);
                if (stamp > 0)
                    field.SetValue(Host.Engine, stamp - frameMs);
            }
        }

        int ResyncRequests() => _h.AllPeers.Sum(p => p.Engine.ResyncRequestTotalCount);

        int WatchdogFills() => _log.Entries.Count(e => e.Message.Contains("Activated quorum-miss"));

        // Host and two guests with the command hash on, 20 ticks in.
        void Start()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig();
            config.CatchupMaxTicksPerFrame = CatchupMaxTicksPerFrame;
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = LongJoinDelayTicks, MaxSpectators = 4 });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
            _inputs = new Dictionary<TestPeer, InputSource>();
        }

        void StartWithTheGuests(string inputs)
        {
            Start();
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, inputs);
            Watch();
        }

        // The late joiner holds back for a catch-up and runs it, so it sends at its join tick from then on.
        void StartWithALateJoiner(string othersInputs, string lateJoinerInputs)
        {
            Start();
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, othersInputs);
            _late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            SendInputs(_late, lateJoinerInputs);
            Watch();
            HoldBackTheLateJoiner();
        }

        void Watch()
        {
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

        // Each pre-tick: A and B in turn ("alt"), A each time ("same"), a continuous input each time ("cont"), one A on the
        // first ("once"), or nothing ("none").
        sealed class InputSource
        {
            public bool Marked;
            public Type FirstAfterMark;

            public void Mark()
            {
                Marked = true;
                FirstAfterMark = null;
            }
        }

        void SendInputs(TestPeer peer, string mode)
        {
            var source = new InputSource();
            _inputs[peer] = source;
            if (mode == "none")
                return;
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                if (mode == "once" && n > 0)
                    return;
                ICommand command;
                if (mode == "cont")
                {
                    var continuous = CommandPool.Get<ColdReconnectContinuousCommand>();
                    continuous.Seq = n;
                    command = continuous;
                }
                else
                    command = (mode == "alt" && n % 2 == 1)
                        ? (ICommand)CommandPool.Get<OwnSentTickBCommand>()
                        : CommandPool.Get<OwnSentTickACommand>();
                n++;
                if (source.Marked)
                {
                    source.FirstAfterMark = command.GetType();
                    source.Marked = false;
                }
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

        sealed class Reset
        {
            public int SentTick = int.MinValue;
            public Type HostsAtJoinTick;
            public int FullStateTick = -1;
            public int ExtraDelayAtFullState;
            public bool HostHeldTheSentTickAtFullState;
            public int CatchupEndTickAtFullState = int.MinValue;
            public Type ResetPeersAtJoinTick;
            public List<Type> OthersAtJoinTick;
        }

        void RecordTheFullState(Reset reset, TestPeer peer, int tick)
        {
            if (reset.FullStateTick >= 0)
                return;
            int playerId = peer.LocalPlayerId;
            reset.FullStateTick = tick;
            reset.ExtraDelayAtFullState = peer.Engine.RecommendedExtraDelay;
            reset.HostHeldTheSentTickAtFullState = HostHolds(playerId, reset.SentTick);
            reset.CatchupEndTickAtFullState = CatchupEndTickFor(playerId);
            _inputs[peer].Mark();
        }

        // The command the reset peer holds at the join tick when it first verifies that tick after its full state, and
        // what the others hold there at that frame. An empty command of its own there is replaced by the catchup's.
        void WatchTheJoinTick(Reset reset, TestPeer peer, int joinTick)
        {
            if (joinTick < 0 || reset.FullStateTick < 0 || reset.OthersAtJoinTick != null || peer.Engine.LastVerifiedTick < joinTick)
                return;
            int playerId = peer.LocalPlayerId;
            reset.ResetPeersAtJoinTick = OwnCommandTypeAt(peer, playerId, joinTick);
            reset.OthersAtJoinTick = _h.AllPeers.Where(p => p != peer).Select(p => OwnCommandTypeAt(p, playerId, joinTick)).ToList();
        }

        // Fails `peer`'s link at frame `dropAt` and holds its reconnect for `holdFrames` frames, then runs on to
        // `frames`.
        Reset RunWithADrop(TestPeer peer, int dropAt, int holdFrames, int frames, int joinTick = -1)
        {
            var reset = new Reset();
            int playerId = peer.LocalPlayerId;
            peer.NetworkService.OnReconnected += () => RecordTheFullState(reset, peer, peer.Engine.CurrentTick);
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == dropAt)
                {
                    reset.SentTick = LastSentCmdTick(peer);
                    if (joinTick >= 0)
                        reset.HostsAtJoinTick = OwnCommandTypeAt(Host, playerId, joinTick);
                    peer.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(peer.NetworkService, long.MaxValue / 4);
                }
                if (frame == dropAt + holdFrames)
                    LastTransportReconnectField.SetValue(peer.NetworkService, 0L);
                _h.Tick();
                RunWhileDisconnected(peer, _h);
                WatchTheJoinTick(reset, peer, joinTick);
            }
            Assert.GreaterOrEqual(reset.FullStateTick, 0, "precondition: the peer reconnected in the session");
            return reset;
        }

        // `peer` asks for a resync at frame `requestAt`.
        Reset RunWithAResync(TestPeer peer, int requestAt, int frames, int joinTick = -1)
        {
            var reset = new Reset();
            int playerId = peer.LocalPlayerId;
            peer.Engine.OnResyncCompleted += t => RecordTheFullState(reset, peer, t);
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == requestAt)
                {
                    reset.SentTick = LastSentCmdTick(peer);
                    if (joinTick >= 0)
                        reset.HostsAtJoinTick = OwnCommandTypeAt(Host, playerId, joinTick);
                    RequestResyncMethod.Invoke(peer.Engine, null);
                }
                _h.Tick();
                WatchTheJoinTick(reset, peer, joinTick);
            }
            Assert.GreaterOrEqual(reset.FullStateTick, 0, "precondition: the peer applied a resync full state");
            return reset;
        }

        int FirstTargetAfter(TestPeer peer, Reset reset) => reset.FullStateTick + peer.Engine.InputDelay + reset.ExtraDelayAtFullState;

        bool Follows(TestPeer peer, int slackTicks = FollowSlackTicks)
            => peer.Engine.LastVerifiedTick >= Host.Engine.CurrentTick - slackTicks && peer.Engine.State == KlothoState.Running;

        string Describe(TestPeer peer)
            => $"player {peer.Engine.LocalPlayerId} verified {peer.Engine.LastVerifiedTick} ({peer.Engine.State}), the host at {Host.Engine.CurrentTick}";

        void AssertEveryPeerFollowsTheHost(string context, bool noErrors)
        {
            foreach (var peer in _h.AllPeers)
                Assert.IsTrue(Follows(peer), $"{context}: {Describe(peer)}");
            if (noErrors)
            {
                var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
                Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), $"{context}: errors: " + string.Join(" | ", errors));
            }
        }

        void AssertNoDesync(string context)
        {
            foreach (var kv in _desyncs)
                Assert.AreEqual(0, kv.Value, $"{context}: player {kv.Key.Engine.LocalPlayerId} detected a desync");
        }

        void AssertEveryPeerHoldsTheHostsCommandAtTheJoinTick(Reset reset, string context)
        {
            Assert.IsNotNull(reset.OthersAtJoinTick, $"{context}: the late joiner verified its join tick after the full state");
            Assert.AreEqual(reset.HostsAtJoinTick, reset.ResetPeersAtJoinTick, $"{context}: the late joiner's command at its join tick");
            foreach (var type in reset.OthersAtJoinTick)
                Assert.AreEqual(reset.HostsAtJoinTick, type, $"{context}: another peer's command for the late joiner at its join tick");
        }

        // ── T1 · T2: the late joiner sent at its join tick and comes back before it ──

        [TestCase(40, 0, Frames)]
        [TestCase(30, 0, Frames)]
        [TestCase(50, 0, Frames)]
        [TestCase(54, 0, Frames)]
        [TestCase(40, 10, Frames)]
        [TestCase(40, 0, 1500)]
        public void ALateJoinerThatSentAtItsJoinTick_ReconnectedBeforeIt_HoldsTheHostsCommandThere(int dropAt, int holdFrames, int frames)
        {
            StartWithALateJoiner("alt", "alt");
            int joinTick = FindJoinTick(Host.Engine);

            var reset = RunWithADrop(_late, dropAt, holdFrames, frames, joinTick);

            Assert.AreEqual(joinTick, reset.SentTick, "precondition: the late joiner had sent at its join tick and no further");
            Assert.IsNotNull(reset.HostsAtJoinTick, "precondition: the host held its command at the join tick");
            Assert.LessOrEqual(FirstTargetAfter(_late, reset), joinTick, "precondition: its first command after the reconnect aims at the join tick or before");
            Assert.AreNotEqual(reset.HostsAtJoinTick, _inputs[_late].FirstAfterMark, "precondition: its first input after the reconnect differs from the one at the join tick");
            AssertEveryPeerHoldsTheHostsCommandAtTheJoinTick(reset, "reconnected before the join tick");
            Assert.AreEqual(0, ResyncRequests(), "no peer asked for a resync");
            AssertEveryPeerFollowsTheHost("reconnected before the join tick", noErrors: false);
        }

        [Test]
        public void ALateJoinerThatSentAtItsJoinTick_AskingForAResyncBeforeIt_HoldsTheHostsCommandThere()
        {
            StartWithALateJoiner("alt", "alt");
            int joinTick = FindJoinTick(Host.Engine);

            var reset = RunWithAResync(_late, requestAt: 40, Frames, joinTick);

            Assert.AreEqual(joinTick, reset.SentTick, "precondition: the late joiner had sent at its join tick and no further");
            Assert.IsNotNull(reset.HostsAtJoinTick, "precondition: the host held its command at the join tick");
            Assert.LessOrEqual(FirstTargetAfter(_late, reset), joinTick, "precondition: its first command after the resync aims at the join tick or before");
            Assert.AreNotEqual(reset.HostsAtJoinTick, _inputs[_late].FirstAfterMark, "precondition: its first input after the resync differs from the one at the join tick");
            AssertEveryPeerHoldsTheHostsCommandAtTheJoinTick(reset, "a resync before the join tick");
            Assert.AreEqual(1, ResyncRequests(), "no resync beyond the late joiner's own");
            AssertEveryPeerFollowsTheHost("a resync before the join tick", noErrors: false);
        }

        // ── T3 · T4: a guest's last commands are lost with its link ──

        [TestCase(Frames)]
        [TestCase(2700)]
        public void AGuestWhoseLastCommandWasLostWithItsLink_ReconnectedAtOnce_KeepsVerifying(int frames)
        {
            StartWithTheGuests("alt");
            G1.Engine.ApplyExtraDelay(3, ExtraDelaySource.DynamicPush);

            var reset = RunWithADrop(G1, GuestDropFrame, holdFrames: 0, frames);

            Assert.IsFalse(reset.HostHeldTheSentTickAtFullState, "precondition: the host did not hold the guest's last sent tick");
            Assert.Greater(reset.SentTick, reset.CatchupEndTickAtFullState, "precondition: that tick is past the host's catch-up for the guest");
            Assert.Greater(FirstTargetAfter(G1, reset), reset.SentTick, "precondition: the guest's first command after the reconnect aims past it");
            AssertEveryPeerFollowsTheHost("the last command lost", noErrors: true);
            AssertNoDesync("the last command lost");
            Assert.AreEqual(0, WatchdogFills(), "the host filled no slot for the guest");
        }

        // One run per (link latency, reconnect hold, extra delay): the guest's commands in flight are lost with its
        // link at frame 40.
        [TestCase("alt")]
        [TestCase("none")]
        public void AGuestReconnected_AfterLosingTheCommandsInFlight_KeepsVerifying(string inputs)
        {
            var faults = new List<string>();
            int lostPastTheCatchup = 0;
            foreach (int latency in new[] { 0, 2 })
            foreach (int hold in new[] { 0, 1, 2, 5 })
            foreach (int extra in new[] { 0, 1, 2, 3, 4, 5, 6, 8 })
            {
                StartWithTheGuests(inputs);
                if (extra > 0)
                    G1.Engine.ApplyExtraDelay(extra, ExtraDelaySource.DynamicPush);
                G1.Transport.LinkLatencyFrames = latency;

                var reset = RunWithADrop(G1, GuestDropFrame, hold, Frames);

                if (!reset.HostHeldTheSentTickAtFullState && reset.SentTick > reset.CatchupEndTickAtFullState && FirstTargetAfter(G1, reset) > reset.SentTick)
                    lostPastTheCatchup++;
                var stopped = _h.AllPeers.Where(p => !Follows(p)).Select(Describe).ToList();
                int desyncs = _desyncs.Values.Sum();
                if (stopped.Count > 0 || desyncs > 0)
                    faults.Add($"(latency {latency}, hold {hold}, extra {extra}) sent {reset.SentTick}, reconnected at {reset.FullStateTick}: {string.Join(", ", stopped)} desyncs {desyncs}");
                _h.Reset();
                TestTransport.Reset();
            }
            Assert.Greater(lostPastTheCatchup, 0, "precondition: some run lost a last sent tick past the host's catch-up");
            Assert.IsEmpty(faults, string.Join(" | ", faults));
        }

        // ── T5: controls ──

        // Its first input after the reconnect is the one at the join tick, it sends one input or none, or it comes
        // back after its first command aims past the join tick.
        [TestCase(41, "alt")]
        [TestCase(53, "alt")]
        [TestCase(55, "alt")]
        [TestCase(56, "alt")]
        [TestCase(60, "alt")]
        [TestCase(40, "same")]
        [TestCase(40, "once")]
        [TestCase(40, "none")]
        public void ALateJoinerReconnected_WhereItsJoinTickHoldsNoOtherInput_KeepsVerifying(int dropAt, string inputs)
        {
            StartWithALateJoiner(inputs == "none" ? "none" : "alt", inputs);
            int joinTick = FindJoinTick(Host.Engine);

            var reset = RunWithADrop(_late, dropAt, holdFrames: 0, Frames, joinTick);

            bool reaches = reset.SentTick == joinTick && FirstTargetAfter(_late, reset) <= joinTick
                && _inputs[_late].FirstAfterMark != null && _inputs[_late].FirstAfterMark != reset.HostsAtJoinTick;
            Assert.IsFalse(reaches, "precondition: a first input that differs from the one at the join tick does not go there");
            if (reset.HostsAtJoinTick != null)
                AssertEveryPeerHoldsTheHostsCommandAtTheJoinTick(reset, "a control");
            Assert.AreEqual(0, ResyncRequests(), "no peer asked for a resync");
            AssertEveryPeerFollowsTheHost("a control", noErrors: false);
        }

        [TestCase("alt")]
        [TestCase("once")]
        public void ALateJoinerWithoutADrop_KeepsVerifying(string inputs)
        {
            StartWithALateJoiner("alt", inputs);

            for (int frame = 1; frame <= Frames; frame++)
                _h.Tick();

            Assert.AreEqual(0, ResyncRequests(), "no peer asked for a resync");
            AssertEveryPeerFollowsTheHost("no drop", noErrors: false);
        }

        [TestCase(0)]
        [TestCase(6)]
        public void AGuestThatAsksForAResync_KeepsVerifying(int extraDelay)
        {
            StartWithTheGuests("alt");
            if (extraDelay > 0)
                G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);

            RunWithAResync(G1, requestAt: GuestDropFrame, Frames);

            Assert.AreEqual(1, ResyncRequests(), "no resync beyond the guest's own");
            AssertEveryPeerFollowsTheHost("a guest's resync", noErrors: true);
            AssertNoDesync("a guest's resync");
        }

        // A guest whose last sent tick the host holds, or whose first command after the reconnect does not aim past it.
        [TestCase(0, 0, "alt")]
        [TestCase(2, 0, "alt")]
        [TestCase(4, 0, "alt")]
        [TestCase(6, 0, "alt")]
        [TestCase(6, 2, "alt")]
        [TestCase(6, 5, "alt")]
        [TestCase(6, 0, "same")]
        [TestCase(6, 0, "once")]
        [TestCase(6, 0, "none")]
        public void AGuestReconnected_WhereNoLostCommandIsPastTheCatchup_KeepsVerifying(int extraDelay, int holdFrames, string inputs)
        {
            Start();
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, peer == G1 ? inputs : (inputs == "none" ? "none" : "alt"));
            Watch();
            if (extraDelay > 0)
                G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);

            var reset = RunWithADrop(G1, GuestDropFrame, holdFrames, Frames);

            bool reaches = !reset.HostHeldTheSentTickAtFullState && reset.SentTick > reset.CatchupEndTickAtFullState && FirstTargetAfter(G1, reset) > reset.SentTick;
            Assert.IsFalse(reaches, "precondition: no lost command is past the host's catch-up");
            AssertEveryPeerFollowsTheHost("a guest's drop", noErrors: true);
            AssertNoDesync("a guest's drop");
            Assert.AreEqual(0, WatchdogFills(), "the host filled no slot for the guest");
        }

        [Test]
        public void AGuestWithARaisedExtraDelayWithoutADrop_KeepsVerifying()
        {
            StartWithTheGuests("alt");
            G1.Engine.ApplyExtraDelay(6, ExtraDelaySource.DynamicPush);

            for (int frame = 1; frame <= Frames; frame++)
                _h.Tick();

            AssertEveryPeerFollowsTheHost("no drop", noErrors: true);
            AssertNoDesync("no drop");
        }

        // One run per (link latency, reconnect hold, extra delay): the late joiner, past its join tick and sending,
        // takes the latency and the extra delay at frame 100 and loses its link at frame 120.
        [TestCase("alt")]
        [TestCase("none")]
        public void ALateJoinerPastItsJoinTick_Reconnected_KeepsVerifying(string inputs)
        {
            const int applyAt = 100, dropAt = 120, frames = 420;
            var faults = new List<string>();
            foreach (int latency in new[] { 0, 2 })
            foreach (int hold in new[] { 0, 1, 2, 5 })
            foreach (int extra in new[] { 0, 1, 2, 3, 4, 5, 6, 8 })
            {
                StartWithALateJoiner(inputs, inputs);
                int joinTick = FindJoinTick(Host.Engine);
                var reset = new Reset();
                var late = _late;
                late.NetworkService.OnReconnected += () => RecordTheFullState(reset, late, late.Engine.CurrentTick);
                for (int frame = 1; frame <= frames; frame++)
                {
                    if (frame == applyAt)
                    {
                        if (extra > 0)
                            late.Engine.ApplyExtraDelay(extra, ExtraDelaySource.DynamicPush);
                        late.Transport.LinkLatencyFrames = latency;
                    }
                    if (frame == dropAt)
                    {
                        reset.SentTick = LastSentCmdTick(late);
                        late.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(late.NetworkService, long.MaxValue / 4);
                    }
                    if (frame == dropAt + hold)
                        LastTransportReconnectField.SetValue(late.NetworkService, 0L);
                    _h.Tick();
                    RunWhileDisconnected(late, _h);
                }
                var stopped = _h.AllPeers.Where(p => !Follows(p)).Select(Describe).ToList();
                int resyncs = ResyncRequests();
                if (reset.FullStateTick < 0 || reset.SentTick <= joinTick || stopped.Count > 0 || resyncs > 0)
                    faults.Add($"(latency {latency}, hold {hold}, extra {extra}) join {joinTick}, sent {reset.SentTick}, reconnected at {reset.FullStateTick}: {string.Join(", ", stopped)} resyncs {resyncs}");
                _h.Reset();
                TestTransport.Reset();
                _late = null;
            }
            Assert.IsEmpty(faults, string.Join(" | ", faults));
        }

        // ── T6: the newest held tick the host sends ──

        sealed class Served
        {
            public int Tick = -1;
            public int Expected;
            public int ExpectedForTheHostsPlayer;
            public int NewestWithUnsealedEmpties;
        }

        sealed class Received
        {
            public int Tick;
            public int NewestHeldTick;
            public FullStateKind Kind;
        }

        bool HostHoldsAnUnsealedEmpty(int playerId, int tick)
            => Buffer(Host.Engine).GetCommand(tick, playerId) is EmptyCommand && !Buffer(Host.Engine).IsSealed(tick, playerId);

        // The newest tick past the host's verified tick at which the host holds `playerId`'s command, an unsealed empty
        // one aside unless `withUnsealedEmpties`, or that verified tick when it holds none.
        int ExpectedNewestHeldTick(int playerId, bool withUnsealedEmpties = false)
        {
            int verifiedTick = Host.Engine.LastVerifiedTick;
            int newest = verifiedTick;
            for (int t = verifiedTick + 1; t <= verifiedTick + 1000; t++)
            {
                if (HostHolds(playerId, t) && (withUnsealedEmpties || !HostHoldsAnUnsealedEmpty(playerId, t)))
                    newest = t;
            }
            return newest;
        }

        // What the host holds when it serves `peer` its first full state from now on. The engine serves from the same
        // event and subscribed first.
        Served WatchTheHostServe(TestPeer peer)
        {
            var served = new Served();
            Host.NetworkService.OnFullStateRequested += (peerId, requestTick) =>
            {
                if (served.Tick >= 0 || peerId != peer.Transport.LocalPeerId)
                    return;
                served.Tick = Host.Engine.CurrentTick;
                served.Expected = ExpectedNewestHeldTick(peer.LocalPlayerId);
                served.ExpectedForTheHostsPlayer = ExpectedNewestHeldTick(Host.LocalPlayerId);
                served.NewestWithUnsealedEmpties = ExpectedNewestHeldTick(peer.LocalPlayerId, withUnsealedEmpties: true);
            };
            return served;
        }

        static List<Received> WatchTheFullStates(TestTransport transport)
        {
            var received = new List<Received>();
            transport.OnDataReceived += (peerId, data, length) =>
            {
                // A serializer per message: a serializer hands back one cached instance per message type.
                if (new MessageSerializer().Deserialize(data, length) is FullStateResponseMessage message)
                    received.Add(new Received { Tick = message.Tick, NewestHeldTick = message.NewestHeldTick, Kind = message.KindEnum });
            };
            return received;
        }

        static Received TheFullStateAt(List<Received> received, int tick)
        {
            var atTick = received.Where(r => r.Tick == tick).ToList();
            Assert.AreEqual(1, atTick.Count, $"precondition: one full state at tick {tick} reached the peer");
            return atTick[0];
        }

        void AssertTheValueDiscriminates(Served served)
        {
            Assert.GreaterOrEqual(served.Tick, 0, "precondition: the host served the peer a full state");
            Assert.AreNotEqual(served.Tick - 1, served.Expected, "precondition: the peer's newest held tick is not the full-state tick - 1");
            Assert.AreNotEqual(served.ExpectedForTheHostsPlayer, served.Expected, "precondition: the host's own player's newest held tick differs");
        }

        [Test]
        public void AReconnectFullState_CarriesTheNewestTickTheHostHoldsOfThePeer()
        {
            StartWithTheGuests("alt");
            G1.Engine.ApplyExtraDelay(6, ExtraDelaySource.DynamicPush);
            var served = WatchTheHostServe(G1);
            var received = WatchTheFullStates(G1.Transport);

            RunWithADrop(G1, GuestDropFrame, holdFrames: 0, frames: GuestDropFrame + 20);

            AssertTheValueDiscriminates(served);
            Assert.GreaterOrEqual(served.Expected, served.Tick, "precondition: the host holds the guest's command at the full-state tick or later");
            var fullState = TheFullStateAt(received, served.Tick);
            Assert.AreEqual(served.Expected, fullState.NewestHeldTick);
        }

        // The host's extra delay is above the reconnecting guest's, so the empty commands the host fills in for the
        // guest while it is away reach past the newest tick at which the host holds a command the guest sent.
        [Test]
        public void AReconnectFullState_LeavesOutTheHostsFillForThePeer()
        {
            StartWithTheGuests("alt");
            Host.Engine.ApplyExtraDelay(5, ExtraDelaySource.DynamicPush);
            var served = WatchTheHostServe(G1);
            var received = WatchTheFullStates(G1.Transport);

            RunWithADrop(G1, GuestDropFrame, holdFrames: 2, frames: GuestDropFrame + 20);

            Assert.GreaterOrEqual(served.Tick, 0, "precondition: the host served the guest a full state");
            Assert.Greater(served.NewestWithUnsealedEmpties, served.Expected, "precondition: the host's fill for the guest reaches past the newest tick it holds of the guest's own");
            var fullState = TheFullStateAt(received, served.Tick);
            Assert.AreEqual(served.Expected, fullState.NewestHeldTick);
        }

        [Test]
        public void AResyncFullState_CarriesTheNewestTickTheHostHoldsOfThePeer()
        {
            StartWithTheGuests("alt");
            G1.Engine.ApplyExtraDelay(6, ExtraDelaySource.DynamicPush);
            var served = WatchTheHostServe(G1);
            var received = WatchTheFullStates(G1.Transport);

            RunWithAResync(G1, requestAt: GuestDropFrame, frames: GuestDropFrame + 20);

            AssertTheValueDiscriminates(served);
            Assert.GreaterOrEqual(served.Expected, served.Tick, "precondition: the host holds the guest's command at the full-state tick or later");
            var fullState = TheFullStateAt(received, served.Tick);
            Assert.AreEqual(served.Expected, fullState.NewestHeldTick);
        }

        // The late joiner's commands reach the host late, and the host serves its current tick past the last one the late
        // joiner sent: it confirms the ticks between with what it ran, sealed, and the full state carries its tick - 1. With
        // a continuous input the host ran the late joiner's last command there, with A and B in turn an empty one.
        [TestCase("alt")]
        [TestCase("cont")]
        public void AResyncFullStatePastThePeersSentCommands_SealsTheTicksBelowIt_AndCarriesTheFullStateTickMinusOne(string lateJoinerInputs)
        {
            const int latencyAt = 100, requestAt = 120;
            StartWithALateJoiner("alt", lateJoinerInputs);
            // The host serves its current tick, as with a simulation that keeps no full-state history: a state served
            // at the end of its verified ticks holds the late joiner's commands up to that tick.
            Host.Simulation.ServesHistory = false;
            int playerId = _late.LocalPlayerId;
            var served = WatchTheHostServe(_late);
            var received = WatchTheFullStates(_late.Transport);
            int sentAtRequest = int.MinValue;

            for (int frame = 1; frame <= requestAt + 20; frame++)
            {
                if (frame == latencyAt)
                    _late.Transport.LinkLatencyFrames = 5;
                if (frame == requestAt)
                {
                    sentAtRequest = LastSentCmdTick(_late);
                    RequestResyncMethod.Invoke(_late.Engine, null);
                }
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
            }

            Assert.GreaterOrEqual(served.Tick, 0, "precondition: the host served the late joiner a full state");
            Assert.Less(sentAtRequest, served.Tick - 1, "precondition: the late joiner had sent no command up to the full-state tick - 1");
            var fullState = TheFullStateAt(received, served.Tick);
            Assert.AreEqual(served.Tick - 1, fullState.NewestHeldTick);
            int commandsRun = 0;
            for (int t = sentAtRequest + 1; t < served.Tick; t++)
            {
                Assert.IsTrue(HostHolds(playerId, t) && Buffer(Host.Engine).IsSealed(t, playerId), $"the host holds the late joiner's tick {t}, sealed");
                if (Buffer(Host.Engine).GetCommand(t, playerId) is ColdReconnectContinuousCommand)
                    commandsRun++;
            }
            if (lateJoinerInputs == "cont")
                Assert.Greater(commandsRun, 0, "precondition: the host ran the late joiner's command at a tick it had not sent");
        }

        // The ticks a late joiner has not sent below a full state served at the host's current tick are confirmed from its
        // join tick on: no peer takes its commands before that tick, and the host holds none there either.
        [Test]
        public void ConfirmingALateJoinersUnsentTicks_LeavesTheTicksBeforeItsJoinTickEmpty()
        {
            StartWithALateJoiner("alt", "alt");
            // A guest stands still, so the host runs past its verified tick.
            for (int i = 0; i < 10; i++)
            {
                TestTransport.AdvanceFrame();
                foreach (var p in _h.AllPeers)
                    if (p != _late && p != G1 && !_h.IsCatchingUp(p))
                        p.NetworkService.Update();
                foreach (var p in _h.AllPeers)
                    if (p != _late && p != G1 && p.Phase == SessionPhase.Playing)
                        p.Engine.Update(0.025f);
            }
            int playerId = _late.LocalPlayerId;
            int joinTick = Host.Engine.JoinTickOf(playerId);
            int verified = Host.Engine.LastVerifiedTick, current = Host.Engine.CurrentTick;
            Assert.Greater(joinTick, current, "precondition: the late joiner's join tick is past the host's current tick");
            Assert.Less(verified + 1, current, "precondition: the host has ticks past its verified tick");
            for (int t = verified + 1; t < current; t++)
                Assert.IsFalse(HostHolds(playerId, t), $"precondition: the host holds no command of the late joiner at {t}");

            Host.NetworkService.ConfirmUnsentTicksBelow(_late.Transport.LocalPeerId, current);

            for (int t = verified + 1; t < current; t++)
                Assert.IsFalse(HostHolds(playerId, t), $"the host holds a command of the late joiner at {t}, before its join tick");
        }

        [Test]
        public void ASpectatorsFullState_CarriesTheFullStateTickMinusOne()
        {
            StartWithTheGuests("alt");
            var spectator = new TestTransport();
            var received = WatchTheFullStates(spectator);
            int acceptedAt = -1;
            spectator.OnDataReceived += (peerId, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is SpectatorAcceptMessage accept)
                    acceptedAt = accept.LastVerifiedTick;
            };
            var serializer = new MessageSerializer();
            spectator.Connect("localhost", 7777);
            spectator.Send(0, serializer.Serialize(new SpectatorJoinMessage { SpectatorName = "Spectator" }), DeliveryMethod.ReliableOrdered);
            for (int frame = 0; frame < 5 && acceptedAt < 0; frame++)
            {
                _h.Tick();
                spectator.PollEvents();
            }
            Assert.GreaterOrEqual(acceptedAt, 0, "precondition: the host accepted the spectator");
            spectator.Send(0, serializer.Serialize(new FullStateRequestMessage { RequestTick = acceptedAt }), DeliveryMethod.ReliableOrdered);
            for (int frame = 0; frame < 5 && received.Count == 0; frame++)
            {
                _h.Tick();
                spectator.PollEvents();
            }

            Assert.AreEqual(1, received.Count, "precondition: one full state reached the spectator");
            Assert.AreEqual(received[0].Tick - 1, received[0].NewestHeldTick);
        }

        [Test]
        public void ACorrectiveResetBroadcast_CarriesTheResetTickMinusOne()
        {
            StartWithTheGuests("alt");
            G1.Engine.ApplyExtraDelay(6, ExtraDelaySource.DynamicPush);
            for (int frame = 0; frame < 20; frame++)
                _h.Tick();
            var receivedByGuest = _h.Guests.Select(g => WatchTheFullStates(g.Transport)).ToList();
            int resetTick = Host.Engine.CurrentTick;
            Assert.AreNotEqual(resetTick - 1, ExpectedNewestHeldTick(G1.LocalPlayerId), "precondition: the guest's newest held tick is not the reset tick - 1");

            Assert.IsTrue((bool)CorrectiveResetMethod.Invoke(Host.Engine, new object[] { resetTick }), "precondition: the host broadcast a corrective reset");
            for (int frame = 0; frame < 5; frame++)
                _h.Tick();

            foreach (var received in receivedByGuest)
            {
                var fullState = TheFullStateAt(received, resetTick);
                Assert.AreEqual(FullStateKind.CorrectiveReset, fullState.Kind);
                Assert.AreEqual(resetTick - 1, fullState.NewestHeldTick);
            }
        }

        // ── T9: a late joiner whose commands reach the host late asks for a resync itself ──

        [TestCase(4)]
        [TestCase(5)]
        public void ALateJoinerWhoseCommandsReachTheHostLate_AskingForAResync_KeepsTheHostVerifying(int linkLatencyFrames)
        {
            const int latencyAt = 100, requestAt = 120;
            StartWithALateJoiner("alt", "alt");
            // The host serves its current tick, as with a simulation that keeps no full-state history: a state served
            // at the end of its verified ticks holds the late joiner's commands up to that tick.
            Host.Simulation.ServesHistory = false;
            int playerId = _late.LocalPlayerId;
            int sentAtRequest = int.MinValue;
            bool hostLackedTheTicksBelowTheFullState = false, lackedBeforeThisFrame = false;
            bool served = false;
            // The engine serves from the same event and subscribed first, so what the host held before it served is the
            // value taken at the start of the frame.
            Host.NetworkService.OnFullStateRequested += (peerId, requestTick) =>
            {
                if (served || peerId != _late.Transport.LocalPeerId || sentAtRequest == int.MinValue)
                    return;
                served = true;
                hostLackedTheTicksBelowTheFullState = lackedBeforeThisFrame;
            };
            int resyncTick = -1;
            _late.Engine.OnResyncCompleted += t => { if (resyncTick < 0) resyncTick = t; };

            for (int frame = 1; frame <= Frames; frame++)
            {
                if (frame == latencyAt)
                    _late.Transport.LinkLatencyFrames = linkLatencyFrames;
                if (frame == requestAt)
                {
                    sentAtRequest = LastSentCmdTick(_late);
                    RequestResyncMethod.Invoke(_late.Engine, null);
                }
                if (sentAtRequest != int.MinValue && !served)
                {
                    lackedBeforeThisFrame = false;
                    for (int t = sentAtRequest + 1; t < Host.Engine.CurrentTick; t++)
                        lackedBeforeThisFrame |= !HostHolds(playerId, t);
                }
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
            }

            Assert.GreaterOrEqual(resyncTick, 0, "precondition: the late joiner applied a resync full state");
            Assert.Less(sentAtRequest, resyncTick - 1, "precondition: the late joiner's last sent tick was below the full-state tick - 1");
            Assert.IsTrue(hostLackedTheTicksBelowTheFullState, "precondition: the host did not hold the late joiner's commands up to the full-state tick");
            Assert.IsTrue(Follows(Host, FollowSlackTicks + linkLatencyFrames), $"the host keeps verifying: {Describe(Host)}");
            Assert.IsTrue(Follows(_late, FollowSlackTicks + linkLatencyFrames), $"the late joiner keeps verifying: {Describe(_late)}");
        }

        // ── T10: the host's extra delay is above the reconnecting guest's ──

        // The host fills empty commands for the guest while it is away up to its own extra delay ahead, and the guest
        // comes back with the extra delay the host gives it. One run per reconnect hold; the guest sends a command
        // every tick. Host extra delays 0 and 2 leave the fill short of the guest's first target. The guest's commands
        // start after the fill: each one aimed at that first tick or later runs at the tick it aims at, and those aimed
        // below it go to that tick.
        [TestCase(0)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(5)]
        public void AGuestReconnected_WhileTheHostsExtraDelayIsAboveItsOwn_KeepsEveryInputPastTheHostsFill(int hostExtraDelay)
        {
            var faults = new List<string>();
            int fillReachedTheFirstTarget = 0;
            foreach (int hold in new[] { 2, 5, 20 })
            {
                Start();
                Host.Engine.ApplyExtraDelay(hostExtraDelay, ExtraDelaySource.DynamicPush);
                foreach (var peer in _h.AllPeers)
                    if (peer != G1)
                        SendInputs(peer, "alt");
                _inputs[G1] = new InputSource();
                Watch();
                var after = new List<(int Target, int Tick)>();
                bool reconnected = false;
                int n = 0;
                G1.Engine.OnPreTick += tick =>
                {
                    var command = (n % 2 == 1) ? (CommandBase)CommandPool.Get<OwnSentTickBCommand>() : CommandPool.Get<OwnSentTickACommand>();
                    n++;
                    int target = G1.Engine.CurrentTick + G1.Engine.InputDelay + G1.Engine.RecommendedExtraDelay;
                    G1.Engine.InputCommand(command);
                    if (reconnected && command.Tick != 0)
                        after.Add((target, command.Tick));
                };
                int firstTarget = int.MinValue;
                G1.NetworkService.OnReconnected += () =>
                {
                    if (reconnected)
                        return;
                    reconnected = true;
                    firstTarget = G1.Engine.CurrentTick + G1.Engine.InputDelay + G1.Engine.RecommendedExtraDelay;
                    if (OwnCommandTypeAt(Host, G1.LocalPlayerId, firstTarget) == typeof(EmptyCommand))
                        fillReachedTheFirstTarget++;
                };

                RunWithADrop(G1, GuestDropFrame, hold, Frames);

                int first = after.Count > 0 ? after[0].Tick : int.MinValue;
                int moved = after.Count(input => input.Tick != Math.Max(input.Target, first));
                var stopped = _h.AllPeers.Where(p => !Follows(p)).Select(Describe).ToList();
                int desyncs = _desyncs.Values.Sum();
                if (moved > 0 || first < firstTarget || stopped.Count > 0 || desyncs > 0)
                    faults.Add($"(hold {hold}) first target {firstTarget}, first input at {first}, inputs moved past the first {moved}: {string.Join(", ", stopped)} desyncs {desyncs}");
                _h.Reset();
                TestTransport.Reset();
            }
            if (hostExtraDelay >= 3)
                Assert.AreEqual(3, fillReachedTheFirstTarget, "precondition: the host's fill reached the guest's first target in every run");
            Assert.IsEmpty(faults, string.Join(" | ", faults));
        }

        // ── T11: a guest that presses nothing after its reconnect ──

        // One run per (link latency, reconnect hold, extra delay), as in T4: the guest sends a command every tick until
        // its link fails at frame 40 and none after its reconnect. Each tick it verifies from its full state on, it
        // holds there the command the host holds.
        [Test]
        public void AGuestPressingNothingAfterItsReconnect_HoldsTheHostsCommandAtEachTickItVerifies()
        {
            var faults = new List<string>();
            int hostHeldAPressedCommandPastTheFullState = 0;
            foreach (int latency in new[] { 0, 2 })
            foreach (int hold in new[] { 0, 1, 2, 5 })
            foreach (int extra in new[] { 0, 1, 2, 3, 4, 5, 6, 8 })
            {
                Start();
                foreach (var peer in _h.AllPeers)
                    if (peer != G1)
                        SendInputs(peer, "alt");
                _inputs[G1] = new InputSource();
                Watch();
                bool reconnected = false;
                int n = 0;
                G1.Engine.OnPreTick += tick =>
                {
                    if (reconnected)
                        return;
                    var command = (n % 2 == 1) ? (CommandBase)CommandPool.Get<OwnSentTickBCommand>() : CommandPool.Get<OwnSentTickACommand>();
                    n++;
                    G1.Engine.InputCommand(command);
                };
                if (extra > 0)
                    G1.Engine.ApplyExtraDelay(extra, ExtraDelaySource.DynamicPush);
                G1.Transport.LinkLatencyFrames = latency;
                int playerId = G1.LocalPlayerId;
                int checkedTo = int.MaxValue;
                string mismatch = null;
                G1.NetworkService.OnReconnected += () =>
                {
                    if (reconnected)
                        return;
                    reconnected = true;
                    int fullStateTick = G1.Engine.CurrentTick;
                    checkedTo = fullStateTick - 1;
                    for (int t = fullStateTick; t <= fullStateTick + 50; t++)
                    {
                        var hosts = OwnCommandTypeAt(Host, playerId, t);
                        if (hosts == typeof(OwnSentTickACommand) || hosts == typeof(OwnSentTickBCommand))
                        {
                            hostHeldAPressedCommandPastTheFullState++;
                            break;
                        }
                    }
                };

                for (int frame = 1; frame <= Frames; frame++)
                {
                    if (frame == GuestDropFrame)
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                    if (frame == GuestDropFrame + hold)
                        LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                    _h.Tick();
                    RunWhileDisconnected(G1, _h);
                    if (!reconnected)
                        continue;
                    int verified = G1.Engine.LastVerifiedTick;
                    for (int t = checkedTo + 1; t <= verified && mismatch == null; t++)
                    {
                        var mine = OwnCommandTypeAt(G1, playerId, t);
                        var hosts = OwnCommandTypeAt(Host, playerId, t);
                        if (mine != hosts)
                            mismatch = $"tick {t}: {mine?.Name ?? "none"}, the host {hosts?.Name ?? "none"}";
                    }
                    if (verified > checkedTo)
                        checkedTo = verified;
                }

                Assert.IsTrue(reconnected, $"precondition: the guest reconnected in the session (latency {latency}, hold {hold}, extra {extra})");
                var stopped = _h.AllPeers.Where(p => !Follows(p)).Select(Describe).ToList();
                if (mismatch != null || stopped.Count > 0)
                    faults.Add($"(latency {latency}, hold {hold}, extra {extra}) {mismatch ?? "held the host's commands"}: {string.Join(", ", stopped)}");
                _h.Reset();
                TestTransport.Reset();
            }
            Assert.Greater(hostHeldAPressedCommandPastTheFullState, 0, "precondition: in some run the host held a command the guest pressed at the full-state tick or later");
            Assert.IsEmpty(faults, string.Join(" | ", faults));
        }
    }
}
