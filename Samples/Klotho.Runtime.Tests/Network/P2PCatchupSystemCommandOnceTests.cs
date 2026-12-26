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
    // A system command of a game's own — neither reliable nor a join — with a value that tells copies apart.
    [KlothoSerializable(9418)]
    public partial class CatchupGameSystemCommand : CommandBase, ISystemCommand
    {
        [KlothoOrder(0)] public int Value { get; set; }
        public int OrderKey => 0;
    }

    /// <summary>
    /// A peer-to-peer host's system command that is neither reliable nor a join, sent to a peer being caught up both as
    /// the host issues it and in the host's catch-up batches: a late joiner, a guest that resyncs, a guest that
    /// reconnects in its session or as a restarted app, and one whose catch-up a corrective reset crosses. Every peer
    /// runs the command as often as the host does, the host's own repeats included, and none desyncs over it.
    /// </summary>
    [TestFixture]
    public class P2PCatchupSystemCommandOnceTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 8;
        const int TriggerFrame = 10;
        const int LateJoinFrames = 60;
        const int ExistingGuestFrames = 70;
        const int ReconnectFrames = 90;
        const int AfterFrames = 240;
        const int LongRunFrames = 300;
        const int CatchupWaitFrames = 10;
        const int Issued = 7;
        const int IssuedOther = 8;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo IsSpectatorModeField = typeof(KlothoEngine).GetField("_isSpectatorMode", Priv);
        static readonly FieldInfo SpectatorLastConfirmedTickField = typeof(KlothoEngine).GetField("_spectatorLastConfirmedTick", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);

        public enum Target { LateJoiner, ResyncingGuest }

        public enum ResetOrder { CommandThenReset, ResetThenCommand }

        public enum Copies { OneHeldOneCopy, NoneHeldOneCopy, OneHeldTwoCopiesInOneBatch, OneHeldOneCopyInEachOfTwoBatches }

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        readonly List<TestPeer> _peers = new List<TestPeer>();
        readonly HashSet<int> _ticks = new HashSet<int>();
        readonly Dictionary<TestPeer, Dictionary<int, string>> _runs = new Dictionary<TestPeer, Dictionary<int, string>>();
        readonly Dictionary<TestPeer, Dictionary<int, int>> _held = new Dictionary<TestPeer, Dictionary<int, int>>();
        readonly Dictionary<TestPeer, int> _desyncs = new Dictionary<TestPeer, int>();
        readonly Dictionary<TestPeer, int> _resyncs = new Dictionary<TestPeer, int>();

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, IsSpectatorModeField, SpectatorLastConfirmedTickField, LastTransportReconnectField })
                Assert.IsNotNull(field, "a reflected field is missing");
            foreach (var method in new[] { RequestResyncMethod, CorrectiveResetMethod })
                Assert.IsNotNull(method, "a reflected method is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
            _peers.Clear();
            _ticks.Clear();
            _runs.Clear();
            _held.Clear();
            _desyncs.Clear();
            _resyncs.Clear();
        }

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static List<ICommand> SystemCommands(TestPeer peer, int tick)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(peer.Engine));
            return byTick.TryGetValue(tick, out var list) ? list : null;
        }

        static int HeldGameCommands(TestPeer peer, int tick) => SystemCommands(peer, tick)?.Count(c => c is CatchupGameSystemCommand) ?? 0;

        static string Values(IEnumerable<ICommand> commands)
            => string.Join(",", commands.OfType<CatchupGameSystemCommand>().Select(c => c.Value).OrderBy(v => v));

        void Start(bool commandHash, int g1Link = 0)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = commandHash;
            _h.StartPlaying();
            G1.Transport.LinkLatencyFrames = g1Link;
            Watch(Host);
            Watch(G1);
            Watch(G2);
            Run(20);
            _log.Clear();
        }

        void Watch(TestPeer peer)
        {
            _peers.Add(peer);
            _desyncs[peer] = 0;
            _resyncs[peer] = 0;
            var runs = new Dictionary<int, string>();
            _runs[peer] = runs;
            _held[peer] = new Dictionary<int, int>();
            peer.Engine.OnDesyncDetected += (local, remote) => _desyncs[peer]++;
            peer.Engine.OnResyncCompleted += tick =>
            {
                _resyncs[peer]++;
                peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            };
            peer.Engine.OnMatchReset += reason => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Simulation.OnTickCommands = (tick, commands) => runs[tick] = Values(commands);
        }

        // The most commands of the test's kind each peer held at each watched tick, frame by frame: the buffer drops old
        // ticks later.
        void SampleHeld()
        {
            foreach (var peer in _peers)
            {
                foreach (int tick in _ticks)
                {
                    int held = HeldGameCommands(peer, tick);
                    if (!_held[peer].TryGetValue(tick, out int most) || held > most)
                        _held[peer][tick] = held;
                }
            }
        }

        void Frame()
        {
            _h.Tick();
            SampleHeld();
        }

        void FrameExcept(TestPeer paused)
        {
            _h.TickExcept(paused);
            SampleHeld();
        }

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
                Frame();
        }

        // A guest whose transport dropped keeps running alone until it reconnects.
        static void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        int HostIssue(int value)
        {
            var command = CommandPool.Get<CatchupGameSystemCommand>();
            command.Value = value;
            Host.Engine.InputCommand(command);
            int tick = command.Tick;
            _ticks.Add(tick);
            SampleHeld();
            return tick;
        }

        // What a peer's transport receives of the test's command: the host's broadcasts, and the copies in catch-up
        // batches.
        sealed class Received
        {
            readonly MessageSerializer _serializer = new MessageSerializer();
            readonly CommandFactory _factory = new CommandFactory();
            readonly List<(int tick, int value)> _broadcasts = new List<(int, int)>();
            readonly List<(int tick, int value)> _batchCopies = new List<(int, int)>();

            public Received(TestTransport transport)
            {
                transport.OnDataReceived += (peerId, data, length) =>
                {
                    var message = _serializer.Deserialize(data, length);
                    if (message is CommandMessage broadcast)
                    {
                        var reader = new SpanReader(broadcast.CommandDataSpan);
                        Note(_factory.DeserializeCommandRaw(ref reader), _broadcasts);
                    }
                    else if (message is SpectatorInputMessage batch)
                    {
                        var reader = new SpanReader(batch.InputData, 0, batch.InputDataLength);
                        for (int t = 0; t < batch.TickCount; t++)
                        {
                            int count = reader.ReadInt32();
                            for (int i = 0; i < count; i++)
                                Note(_factory.DeserializeCommandRaw(ref reader), _batchCopies);
                        }
                    }
                };
            }

            static void Note(ICommand command, List<(int tick, int value)> into)
            {
                if (command is CatchupGameSystemCommand game)
                    into.Add((game.Tick, game.Value));
                if (command != null)
                    CommandPool.Return(command);
            }

            public int BroadcastsOf(int tick, int value) => _broadcasts.Count(b => b.tick == tick && b.value == value);

            public int BatchCopiesOf(int tick, int value) => _batchCopies.Count(b => b.tick == tick && b.value == value);
        }

        // The peer got the host's command twice — by broadcast and in a batch, or in two batches — at or past the tick of
        // its full state.
        static void AssertTheCommandReachedTwice(Received received, int tick, int fullStateTick, string receiver, int minBatchCopies = 1)
        {
            int broadcasts = received.BroadcastsOf(tick, Issued);
            int batchCopies = received.BatchCopiesOf(tick, Issued);
            Assert.GreaterOrEqual(batchCopies, minBatchCopies, $"precondition: catch-up batches carried the host's command to the {receiver}");
            Assert.GreaterOrEqual(broadcasts + batchCopies, 2, $"precondition: the {receiver} got the host's command twice");
            Assert.GreaterOrEqual(tick, fullStateTick, $"precondition: the command's tick is not below the {receiver}'s full state tick");
        }

        // Every peer ran the host's commands at `tick`, in its last run of the tick, as the host did, held as many there as
        // the host held, follows the host and saw no desync; none resynced past `resyncsOf`.
        void AssertEveryPeerRanThemAsTheHostDid(int tick, string expected, TestPeer resynced = null, int resyncsOf = 0)
        {
            Assert.IsTrue(_runs[Host].TryGetValue(tick, out var hostRan), $"precondition: the host ran tick {tick}");
            Assert.AreEqual(expected, hostRan, "precondition: the host ran its commands at that tick");
            int hostHeld = _held[Host][tick];
            int slack = FollowSlackTicks + _peers.Max(p => p.Transport.LinkLatencyFrames);
            foreach (var peer in _peers)
            {
                Assert.IsTrue(_runs[peer].TryGetValue(tick, out var ran), $"player {peer.LocalPlayerId} ran tick {tick}");
                Assert.AreEqual(hostRan, ran, $"player {peer.LocalPlayerId} ran the host's commands at tick {tick} as the host did");
                Assert.AreEqual(hostHeld, _held[peer][tick], $"player {peer.LocalPlayerId} held as many of them at tick {tick} as the host");
                Assert.AreEqual(KlothoState.Running, peer.Engine.State, $"player {peer.LocalPlayerId} is running");
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, Host.Engine.CurrentTick - slack, $"player {peer.LocalPlayerId} follows the host");
                Assert.AreEqual(0, _desyncs[peer], $"player {peer.LocalPlayerId} saw no desync");
                Assert.AreEqual(peer == resynced ? resyncsOf : 0, _resyncs[peer], $"player {peer.LocalPlayerId} resynced only as its path does");
            }
        }

        // ── A late joiner ──

        void LateJoinerRunsTheCommandOnce(int link, int pause, int hostIssueFrame, bool commandHash)
        {
            Start(commandHash);
            var transport = new TestTransport();
            var received = new Received(transport);
            var late = _h.ConnectLateJoinGuest(transport, insideConnectionCallback: false, deterministicHash: commandHash);
            late.Transport.LinkLatencyFrames = link;
            Watch(late);
            int fullStateTick = late.Engine.CurrentTick;
            int tick = -1;
            for (int f = 0; f < LateJoinFrames; f++)
            {
                if (f == hostIssueFrame)
                    tick = HostIssue(Issued);
                if (f < pause)
                    FrameExcept(late);
                else
                    Frame();
            }
            Run(AfterFrames);

            AssertTheCommandReachedTwice(received, tick, fullStateTick, "late joiner");
            AssertEveryPeerRanThemAsTheHostDid(tick, $"{Issued}");
        }

        // The late joiner's link delay and a pause of its loop, and the frame the host issues at after it connected.
        [Test]
        public void ALateJoiner_RunsAHostSystemCommandOnce_ThatItGotByBroadcastAndInACatchupBatch(
            [Values(0, 4, 8)] int link, [Values(0, 9)] int pause, [Values(0, 3, 6)] int hostIssueFrame)
            => LateJoinerRunsTheCommandOnce(link, pause, hostIssueFrame, commandHash: false);

        // ── A guest that resyncs ──

        void ResyncingGuestRunsTheCommandOnce(int link, int hostIssueFrame, bool commandHash)
        {
            Start(commandHash, g1Link: link);
            var received = new Received(G1.Transport);
            int fullStateTick = -1;
            G1.Engine.OnResyncCompleted += t =>
            {
                if (fullStateTick < 0)
                    fullStateTick = G1.Engine.CurrentTick;
            };
            int tick = -1;
            for (int frame = 0; frame < ExistingGuestFrames; frame++)
            {
                if (frame == TriggerFrame + hostIssueFrame)
                    tick = HostIssue(Issued);
                if (frame == TriggerFrame)
                    RequestResyncMethod.Invoke(G1.Engine, null);
                Frame();
            }
            Run(AfterFrames);

            Assert.GreaterOrEqual(fullStateTick, 0, "precondition: the guest's resync completed");
            AssertTheCommandReachedTwice(received, tick, fullStateTick, "guest", minBatchCopies: 2);
            AssertEveryPeerRanThemAsTheHostDid(tick, $"{Issued}", G1, resyncsOf: 1);
        }

        // The guest's link delay, and the frame the host issues at against the frame of the guest's resync request.
        [TestCase(0, -2)]
        [TestCase(0, 0)]
        [TestCase(3, -2)]
        [TestCase(3, 0)]
        [TestCase(3, 1)]
        [TestCase(3, 2)]
        public void AGuestThatResyncs_RunsAHostSystemCommandOnce_ThatBothItsCatchupBatchesCarried(int link, int hostIssueFrame)
            => ResyncingGuestRunsTheCommandOnce(link, hostIssueFrame, commandHash: false);

        // ── An app restarted to reconnect ──

        void ColdReconnectedAppRunsTheCommandOnce(int link, bool commandHash)
        {
            Start(commandHash);
            for (int frame = 0; frame < TriggerFrame; frame++)
                Frame();
            var disconnected = G1;
            _h.DisconnectPeer(disconnected);
            _peers.Remove(disconnected);
            Frame();

            var transport = new TestTransport();
            var received = new Received(transport);
            var reconnected = _h.ColdReconnectGuest(disconnected, transport, insideConnectionCallback: false, deterministicHash: commandHash);
            reconnected.Transport.LinkLatencyFrames = link;
            Watch(reconnected);
            int fullStateTick = reconnected.Engine.CurrentTick;
            int tick = -1;
            for (int frame = TriggerFrame + 1; frame < ExistingGuestFrames; frame++)
            {
                if (frame == TriggerFrame + 2)
                    tick = HostIssue(Issued);
                Frame();
            }
            Run(AfterFrames);

            AssertTheCommandReachedTwice(received, tick, fullStateTick, "restarted app");
            AssertEveryPeerRanThemAsTheHostDid(tick, $"{Issued}");
        }

        // The host issues the frame after the app reconnected.
        [TestCase(0)]
        [TestCase(3)]
        public void AnAppRestartedToReconnect_RunsAHostSystemCommandOnce(int link)
            => ColdReconnectedAppRunsTheCommandOnce(link, commandHash: false);

        // ── A guest that reconnects in its session ──

        // The guest's transport drops at frame 10 and may reconnect from frame 13; with a link delay of 6 the host's
        // catch-up for it opens before its full state arrives, and the host issues inside that window.
        [Test]
        public void AGuestThatReconnectsInItsSession_RunsAHostSystemCommandIssuedBeforeItsFullState_Once()
        {
            Start(commandHash: false, g1Link: 6);
            var received = new Received(G1.Transport);
            int frame = 0;
            int fullStateTick = -1, fullStateFrame = -1;
            G1.NetworkService.OnReconnected += () =>
            {
                if (fullStateTick < 0)
                {
                    fullStateTick = G1.Engine.CurrentTick;
                    fullStateFrame = frame;
                }
            };
            int tick = -1, issueFrame = -1, catchupFrom = -1, catchupTo = -1;
            void Step()
            {
                if (frame == TriggerFrame * 2)
                {
                    tick = HostIssue(Issued);
                    issueFrame = frame;
                }
                Frame();
                int catchups = _h.GetLateJoinCatchupsCount();
                if (catchups > 0 && catchupFrom < 0)
                    catchupFrom = frame;
                if (catchupFrom >= 0 && catchups == 0 && catchupTo < 0)
                    catchupTo = frame;
                RunWhileDisconnected(G1);
            }
            for (; frame < TriggerFrame; frame++)
                Step();
            G1.Transport.Disconnect();
            LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
            for (int i = 0; i < 3; i++, frame++)
                Step();
            LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
            for (; frame < ReconnectFrames; frame++)
                Step();
            Run(AfterFrames);

            Assert.GreaterOrEqual(catchupFrom, 0, "precondition: the host caught the guest up");
            Assert.IsTrue(catchupFrom <= issueFrame && (catchupTo < 0 || issueFrame <= catchupTo),
                "precondition: the host issued while it caught the guest up");
            Assert.Less(issueFrame, fullStateFrame, "precondition: the host issued before the guest took its full state");
            AssertTheCommandReachedTwice(received, tick, fullStateTick, "guest");
            AssertEveryPeerRanThemAsTheHostDid(tick, $"{Issued}", G1, resyncsOf: 1);
        }

        // ── With the command hash ──

        // The cases whose peers see no desync without the command: the late joiner's link delay 0 with or without a pause,
        // and 4 without one.
        static IEnumerable<TestCaseData> HashedLateJoinCases()
        {
            foreach (var (link, pause) in new[] { (0, 0), (0, 9), (4, 0) })
                foreach (int hostIssueFrame in new[] { 0, 3, 6 })
                    yield return new TestCaseData(link, pause, hostIssueFrame);
        }

        [TestCaseSource(nameof(HashedLateJoinCases))]
        public void WithTheCommandHash_ALateJoinerRunsAHostSystemCommandOnce_WithoutADesyncOrAResync(int link, int pause, int hostIssueFrame)
            => LateJoinerRunsTheCommandOnce(link, pause, hostIssueFrame, commandHash: true);

        [TestCase(0, -2)]
        [TestCase(0, 0)]
        [TestCase(3, -2)]
        [TestCase(3, 0)]
        [TestCase(3, 1)]
        [TestCase(3, 2)]
        public void WithTheCommandHash_AGuestThatResyncsRunsAHostSystemCommandOnce_WithoutADesyncOrAnotherResync(int link, int hostIssueFrame)
            => ResyncingGuestRunsTheCommandOnce(link, hostIssueFrame, commandHash: true);

        [TestCase(0)]
        [TestCase(3)]
        public void WithTheCommandHash_AnAppRestartedToReconnectRunsAHostSystemCommandOnce_WithoutADesyncOrAResync(int link)
            => ColdReconnectedAppRunsTheCommandOnce(link, commandHash: true);

        // ── The host's repeats ──

        // The host issues one command before the late joiner connects and, once it connected, the same command again and
        // another in the same frame: all three at one tick, the first of which the host sends the late joiner again behind its full state.
        [TestCase(0)]
        [TestCase(4)]
        public void RepeatsOfAHostSystemCommandInOneTick_RunOnEveryPeerAsOftenAsTheHostIssuedThem(int link)
        {
            Start(commandHash: false);
            int first = HostIssue(Issued);
            var transport = new TestTransport();
            var received = new Received(transport);
            var late = _h.ConnectLateJoinGuest(transport, insideConnectionCallback: false, deterministicHash: false);
            late.Transport.LinkLatencyFrames = link;
            Watch(late);
            int fullStateTick = late.Engine.CurrentTick;
            int second = HostIssue(Issued);
            int third = HostIssue(IssuedOther);
            Run(LongRunFrames);

            Assert.AreEqual(first, second, "precondition: the host's repeat took the first command's tick");
            Assert.AreEqual(first, third, "precondition: the other command took that tick too");
            Assert.GreaterOrEqual(first, fullStateTick, "precondition: the tick is not below the late joiner's full state tick");
            Assert.AreEqual(2, received.BroadcastsOf(first, Issued), "precondition: the late joiner got the first behind its full state and the repeat by broadcast");
            Assert.AreEqual(1, received.BroadcastsOf(first, IssuedOther), "precondition: the late joiner got the other command by broadcast");
            Assert.AreEqual(2, received.BatchCopiesOf(first, Issued), "precondition: a catch-up batch carried both of the repeated command");
            Assert.AreEqual(1, received.BatchCopiesOf(first, IssuedOther), "precondition: a catch-up batch carried the other command");
            AssertEveryPeerRanThemAsTheHostDid(first, $"{Issued},{Issued},{IssuedOther}");
        }

        // ── A corrective reset ──

        // While the host catches a late joiner or a resyncing guest up, it issues and makes a corrective reset, in either
        // order.
        [Test]
        public void ACorrectiveResetDuringACatchup_LeavesAHostSystemCommandRunningOnce(
            [Values(Target.LateJoiner, Target.ResyncingGuest)] Target target,
            [Values(ResetOrder.CommandThenReset, ResetOrder.ResetThenCommand)] ResetOrder order,
            [Values(0, 3)] int link)
        {
            Start(commandHash: false, g1Link: target == Target.ResyncingGuest ? link : 0);
            TestPeer peer;
            Received received;
            int fullStateTick = -1;
            if (target == Target.LateJoiner)
            {
                var transport = new TestTransport();
                received = new Received(transport);
                peer = _h.ConnectLateJoinGuest(transport, insideConnectionCallback: false, deterministicHash: false);
                peer.Transport.LinkLatencyFrames = link;
                Watch(peer);
                fullStateTick = peer.Engine.CurrentTick;
            }
            else
            {
                peer = G1;
                received = new Received(G1.Transport);
                Frame();
                RequestResyncMethod.Invoke(G1.Engine, null);
            }
            peer.Engine.OnResyncCompleted += t => fullStateTick = Math.Max(fullStateTick, peer.Engine.CurrentTick);
            peer.Engine.OnMatchReset += r => fullStateTick = Math.Max(fullStateTick, peer.Engine.CurrentTick);
            for (int i = 0; i < CatchupWaitFrames && _h.GetLateJoinCatchupsCount() < 1; i++)
                Frame();
            Assert.GreaterOrEqual(_h.GetLateJoinCatchupsCount(), 1, "precondition: the host was catching the peer up");

            int tick = -1, resetTick = -1;
            bool reset = false;
            void ResetNow()
            {
                resetTick = Host.Engine.CurrentTick;
                reset = (bool)CorrectiveResetMethod.Invoke(Host.Engine, new object[] { resetTick });
            }
            if (order == ResetOrder.CommandThenReset)
            {
                tick = HostIssue(Issued);
                ResetNow();
            }
            else
            {
                ResetNow();
                tick = HostIssue(Issued);
            }
            Run(LongRunFrames);

            Assert.IsTrue(reset, "precondition: the host's corrective reset went out");
            Assert.GreaterOrEqual(tick, resetTick, "precondition: the command's tick is not below the reset tick");
            AssertTheCommandReachedTwice(received, tick, fullStateTick, target == Target.LateJoiner ? "late joiner" : "guest");
            AssertEveryPeerRanThemAsTheHostDid(tick, $"{Issued}", target == Target.ResyncingGuest ? G1 : null, resyncsOf: 1);
        }

        // ── The engine alone ──

        CatchupGameSystemCommand Make(int tick, int value)
        {
            var command = CommandPool.Get<CatchupGameSystemCommand>();
            command.PlayerId = Host.LocalPlayerId;
            command.Tick = tick;
            command.Value = value;
            return command;
        }

        // Catch-up copies of the host's command reach a guest's engine as the service hands them over: each batch's
        // commands for a tick, then the end of that tick.
        [TestCase(Copies.OneHeldOneCopy, 1)]
        [TestCase(Copies.NoneHeldOneCopy, 1)]
        [TestCase(Copies.OneHeldTwoCopiesInOneBatch, 2)]
        [TestCase(Copies.OneHeldOneCopyInEachOfTwoBatches, 1)]
        public void CatchupCopiesOfAHostSystemCommand_AreStoredOnlyPastThoseTheGuestHeld(Copies copies, int expectedHeld)
        {
            Start(commandHash: false);
            var engine = G1.Engine;
            int tick = engine.CurrentTick + 30;
            if (copies != Copies.NoneHeldOneCopy)
                Buffer(engine).AddCommand(Make(tick, Issued));
            engine.ReceiveConfirmedCommand(Make(tick, Issued));
            if (copies == Copies.OneHeldTwoCopiesInOneBatch)
                engine.ReceiveConfirmedCommand(Make(tick, Issued));
            engine.ConfirmCatchupTick(tick);
            if (copies == Copies.OneHeldOneCopyInEachOfTwoBatches)
            {
                engine.ReceiveConfirmedCommand(Make(tick, Issued));
                engine.ConfirmCatchupTick(tick);
            }

            Assert.AreEqual(expectedHeld, HeldGameCommands(G1, tick), "the guest holds that many of the command");
        }

        [Test]
        public void ACatchupCopyOfADifferentHostSystemCommand_OrOfASlotCommand_IsStored()
        {
            Start(commandHash: false);
            var engine = G1.Engine;
            int tick = engine.CurrentTick + 30;
            Buffer(engine).AddCommand(Make(tick, Issued));
            engine.ReceiveConfirmedCommand(Make(tick, IssuedOther));
            var slot = CommandPool.Get<EmptyCommand>();
            slot.PlayerId = Host.LocalPlayerId;
            slot.Tick = tick;
            engine.ReceiveConfirmedCommand(slot);
            engine.ConfirmCatchupTick(tick);

            Assert.AreEqual($"{Issued},{IssuedOther}", Values(SystemCommands(G1, tick)), "the guest holds both commands");
            Assert.IsTrue(Buffer(engine).HasCommandForTick(tick, Host.LocalPlayerId), "the guest holds the host's slot command");
        }

        // A reliable command or a join that comes again is dropped by the buffer, one that does not is stored.
        [Test]
        public void CatchupCopiesOfReliableCommandsAndJoins_AreKeptAsBefore()
        {
            Start(commandHash: false);
            var engine = G1.Engine;
            var buffer = Buffer(engine);
            int tick = engine.CurrentTick + 30;
            InboundProbeReliableCommand Reliable(int sequence)
            {
                var command = CommandPool.Get<InboundProbeReliableCommand>();
                command.PlayerId = Host.LocalPlayerId;
                command.Tick = tick;
                command.SequenceNumber = sequence;
                return command;
            }
            PlayerJoinCommand Join(int at)
            {
                var command = CommandPool.Get<PlayerJoinCommand>();
                command.PlayerId = Host.LocalPlayerId;
                command.Tick = at;
                command.JoinedPlayerId = 3;
                return command;
            }

            buffer.AddCommand(Reliable(1000));
            engine.ReceiveConfirmedCommand(Reliable(1000));
            engine.ReceiveConfirmedCommand(Reliable(1001));
            engine.ConfirmCatchupTick(tick);
            buffer.AddCommand(Join(tick + 1));
            engine.ReceiveConfirmedCommand(Join(tick + 1));
            engine.ConfirmCatchupTick(tick + 1);
            engine.ReceiveConfirmedCommand(Join(tick + 2));
            engine.ConfirmCatchupTick(tick + 2);

            var reliables = SystemCommands(G1, tick).OfType<InboundProbeReliableCommand>().Select(c => c.SequenceNumber).ToList();
            CollectionAssert.AreEqual(new[] { 1000, 1001 }, reliables, "the guest holds each reliable command once");
            Assert.AreEqual(1, SystemCommands(G1, tick + 1).Count(c => c is PlayerJoinCommand), "the guest holds the join it got again once");
            Assert.AreEqual(1, SystemCommands(G1, tick + 2).Count(c => c is PlayerJoinCommand), "the guest holds the join it got once");
        }

        // A spectator gets no broadcasts: a copy for a tick it has not confirmed is stored next to the one it holds, and one
        // for a tick it confirmed is dropped.
        [Test]
        public void TheSpectatorBranch_StoresAndDropsCopiesAsBefore()
        {
            Start(commandHash: false);
            var engine = G1.Engine;
            int unconfirmed = engine.CurrentTick + 30;
            int confirmed = unconfirmed + 1;
            Buffer(engine).AddCommand(Make(unconfirmed, Issued));
            Buffer(engine).AddCommand(Make(confirmed, Issued));
            IsSpectatorModeField.SetValue(engine, true);
            try
            {
                SpectatorLastConfirmedTickField.SetValue(engine, unconfirmed - 1);
                engine.ReceiveConfirmedCommand(Make(unconfirmed, Issued));
                SpectatorLastConfirmedTickField.SetValue(engine, confirmed);
                engine.ReceiveConfirmedCommand(Make(confirmed, Issued));
            }
            finally
            {
                IsSpectatorModeField.SetValue(engine, false);
                SpectatorLastConfirmedTickField.SetValue(engine, -1);
            }

            Assert.AreEqual(2, HeldGameCommands(G1, unconfirmed), "the spectator branch stored the copy for a tick it had not confirmed");
            Assert.AreEqual(1, HeldGameCommands(G1, confirmed), "the spectator branch dropped the copy for a tick it confirmed");
        }
    }
}
