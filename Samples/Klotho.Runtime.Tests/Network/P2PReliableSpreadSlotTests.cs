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
    [KlothoSerializable(9417)]
    public partial class ReliableSpreadSlotCommand : CommandBase { }

    /// <summary>
    /// A peer-to-peer peer that issues more reliable commands for a tick in one frame than the per-tick cap. Those past
    /// the cap go to the next ticks with room, but the peer's slot stays at the first tick — its empty command or a slot
    /// command issued after them, or one issued before them, which they begin a tick after — and every tick the reliable
    /// commands passed gets the peer's slot: every peer verifies those ticks and runs each reliable command once, the
    /// host included, after a corrective reset too.
    /// </summary>
    [TestFixture]
    public class P2PReliableSpreadSlotTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 8;
        const int LateJoinerLinkFrames = 8;
        const int CatchupWaitFrames = 80;
        const int SlotWatchFrames = 10;
        const int AfterOverflowFrames = 300;
        const int ResetWaitFrames = 40;
        const string WatchdogActivated = "Activated quorum-miss watchdog";

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo SentTickAtCorrectiveResetField = typeof(KlothoEngine).GetField("_sentTickAtCorrectiveReset", Priv);
        static readonly FieldInfo AwaitsStandInEndField = typeof(KlothoEngine).GetField("_awaitsStandInEnd", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo TryCorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);

        public enum Sender { G1, Host, LateJoinerAtCatchupEnd, LateJoinerFourFramesOn, LateJoinerPastItsJoinTick }

        public enum Order { ReliablesOnly, SlotFirst, SlotAfter }

        public enum Reset { GuestIssuesOnReset, HostIssuesAfterReset, GuestIssuesOnResetAfterADelayDrop }

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        readonly List<TestPeer> _peers = new List<TestPeer>();
        readonly Dictionary<TestPeer, Dictionary<int, List<int>>> _reliableRuns = new Dictionary<TestPeer, Dictionary<int, List<int>>>();
        readonly Dictionary<TestPeer, int> _desyncs = new Dictionary<TestPeer, int>();
        int _lateJoinTick = -1;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, LastSentCmdTickField, SentTickAtCorrectiveResetField, AwaitsStandInEndField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(TryCorrectiveResetMethod, "a reflected method is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
            _peers.Clear();
            _reliableRuns.Clear();
            _desyncs.Clear();
            _lateJoinTick = -1;
        }

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static int LastSentCmdTick(TestPeer peer) => (int)LastSentCmdTickField.GetValue(peer.Engine);

        static bool HoldsSlot(TestPeer peer, int tick) => Buffer(peer.Engine).HasCommandForTick(tick, peer.LocalPlayerId);

        // The tick of a late joiner's join in the host's buffer, or -1 while the host holds none.
        int HostJoinTickOf(int playerId)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(Host.Engine));
            foreach (var kv in byTick)
            {
                if (kv.Value.Any(c => c is PlayerJoinCommand join && join.JoinedPlayerId == playerId))
                    return kv.Key;
            }
            return -1;
        }

        void Start()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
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
            var runs = new Dictionary<int, List<int>>();
            _reliableRuns[peer] = runs;
            peer.Engine.OnDesyncDetected += (local, remote) => _desyncs[peer]++;
            peer.Simulation.OnTickCommands = (tick, commands) =>
                runs[tick] = commands.OfType<InboundProbeReliableCommand>().Select(c => c.SequenceNumber).ToList();
        }

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
                _h.Tick();
        }

        // A late joiner whose link has a delay, `framesOn` frames after its catch-up ended, or with a slot command after its
        // wait for the end of the host's stand-ins.
        TestPeer JoinLate(int framesOn, Order order)
        {
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            late.Transport.LinkLatencyFrames = LateJoinerLinkFrames;
            Watch(late);
            bool caughtUp = false;
            late.Engine.OnCatchupComplete += () => caughtUp = true;
            _lateJoinTick = HostJoinTickOf(late.LocalPlayerId);
            for (int i = 0; i < CatchupWaitFrames && !caughtUp; i++)
            {
                Run(1);
                if (_lateJoinTick < 0)
                    _lateJoinTick = HostJoinTickOf(late.LocalPlayerId);
            }
            Assert.IsTrue(caughtUp, "precondition: the late joiner's catch-up ended");
            Assert.GreaterOrEqual(_lateJoinTick, 0, "precondition: the host placed the late joiner's join");
            if (order != Order.ReliablesOnly)
            {
                Assert.IsTrue((bool)AwaitsStandInEndField.GetValue(late.Engine), "precondition: the late joiner awaited the end of the host's stand-ins");
                for (int i = 0; i < CatchupWaitFrames && (bool)AwaitsStandInEndField.GetValue(late.Engine); i++)
                    Run(1);
                Assert.IsFalse((bool)AwaitsStandInEndField.GetValue(late.Engine), "precondition: the late joiner's wait ended");
            }
            Run(framesOn);
            return late;
        }

        // With a slot command of its own a late joiner issues once the host has told it the last tick it stood in for: its
        // engine takes system commands only before that.
        TestPeer SenderPeer(Sender sender, Order order)
        {
            switch (sender)
            {
                case Sender.G1: return G1;
                case Sender.Host: return Host;
                case Sender.LateJoinerAtCatchupEnd: return JoinLate(0, order);
                case Sender.LateJoinerFourFramesOn: return JoinLate(4, order);
                default: return JoinLate(20, order);
            }
        }

        void SetCap(int cap)
        {
            foreach (var peer in _peers)
                peer.NetworkService.MaxReliableCommandsPerTick = cap;
        }

        static void IssueReliables(TestPeer sender, int count, List<(int Tick, int SequenceNumber)> made)
        {
            for (int i = 0; i < count; i++)
            {
                InboundProbeReliableCommand issued = null;
                sender.Engine.IssueOnce(() => issued = CommandPool.Get<InboundProbeReliableCommand>());
                made.Add((issued.Tick, issued.SequenceNumber));
            }
        }

        sealed class Outcome
        {
            public TestPeer Sender;
            public List<(int tick, int seq)> Reliables;
            public int FirstTick;
            public int FirstReliableTick;
            public int LastTick;
            public int SlotCommandTick = int.MinValue;
            public bool SlotCommandBeforeReliables;
            public bool HeldFirstTickRightAfterTheReliables;
            public HashSet<int> SlotTicksSeen = new HashSet<int>();
            public string FirstTickSlotType;
            public int DisconnectsBefore;
            public int PastDropsBefore;
        }

        // Issues `count` reliable commands from the sender in one frame, with the frame's slot as `order` says, and runs
        // on. The sender's slot at the ticks the reliable commands took is sampled for a few frames: the buffer drops old
        // ticks later.
        Outcome Overflow(Sender sender, int cap, int count, Order order)
        {
            Start();
            var peer = SenderPeer(sender, order);
            SetCap(cap);
            var made = new List<(int Tick, int SequenceNumber)>();
            var outcome = new Outcome
            {
                Sender = peer,
                DisconnectsBefore = Host.Transport.DisconnectPeerCallCount,
                PastDropsBefore = Host.NetworkService.DroppedPastReliableCount,
            };

            if (order == Order.SlotFirst)
            {
                bool issued = false;
                peer.Engine.OnPreTick += tick =>
                {
                    if (issued)
                        return;
                    issued = true;
                    var slot = CommandPool.Get<ReliableSpreadSlotCommand>();
                    peer.Engine.InputCommand(slot);
                    outcome.SlotCommandTick = slot.Tick;
                    outcome.SlotCommandBeforeReliables = made.Count == 0;
                    IssueReliables(peer, count, made);
                };
            }
            else
            {
                IssueReliables(peer, count, made);
                outcome.HeldFirstTickRightAfterTheReliables = HoldsSlot(peer, made.Min(m => m.Tick));
                if (order == Order.SlotAfter)
                {
                    var slot = CommandPool.Get<ReliableSpreadSlotCommand>();
                    peer.Engine.InputCommand(slot);
                    outcome.SlotCommandTick = slot.Tick;
                }
            }

            Run(1);
            Assert.AreEqual(count, made.Count, "precondition: the reliable commands were issued");
            outcome.Reliables = made.Select(m => (m.Tick, m.SequenceNumber)).ToList();
            outcome.FirstReliableTick = made.Min(m => m.Tick);
            outcome.FirstTick = order == Order.SlotFirst ? outcome.SlotCommandTick : outcome.FirstReliableTick;
            outcome.LastTick = made.Max(m => m.Tick);
            outcome.FirstTickSlotType = HoldsSlot(peer, outcome.FirstTick)
                ? Buffer(peer.Engine).GetCommand(outcome.FirstTick, peer.LocalPlayerId).GetType().Name
                : null;
            SampleSlots(outcome);
            for (int i = 0; i < SlotWatchFrames; i++)
            {
                Run(1);
                SampleSlots(outcome);
            }
            Run(AfterOverflowFrames);
            return outcome;
        }

        static void SampleSlots(Outcome outcome)
        {
            for (int t = outcome.FirstTick; t <= outcome.LastTick; t++)
            {
                if (HoldsSlot(outcome.Sender, t))
                    outcome.SlotTicksSeen.Add(t);
            }
        }

        // The ticks the sender's slot must cover: the slot command's when it went out before the reliable commands, else
        // the first tick of the reliable commands, and every tick they passed.
        static IEnumerable<int> SlotTicks(Outcome outcome)
            => Enumerable.Range(outcome.FirstTick, Math.Max(1, outcome.LastTick - outcome.FirstTick));

        void AssertEveryPeerFollowsAndRunsEachReliableOnce(Outcome outcome)
        {
            Assert.AreEqual(0, _log.Entries.Count(e => e.Message.Contains(WatchdogActivated)), "the host's quorum-miss watchdog stayed off");
            Assert.AreEqual(outcome.DisconnectsBefore, Host.Transport.DisconnectPeerCallCount, "the host disconnected no peer");
            Assert.AreEqual(outcome.PastDropsBefore, Host.NetworkService.DroppedPastReliableCount, "the host dropped no past reliable command");
            // A late joiner's link delay holds every peer's verified tick back by that many ticks.
            int slack = FollowSlackTicks + _peers.Max(p => p.Transport.LinkLatencyFrames);
            foreach (var peer in _peers)
            {
                Assert.AreEqual(KlothoState.Running, peer.Engine.State, $"player {peer.LocalPlayerId} is running");
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, Host.Engine.CurrentTick - slack,
                    $"player {peer.LocalPlayerId} follows the host");
                Assert.AreEqual(0, _desyncs[peer], $"player {peer.LocalPlayerId} saw no desync");
                foreach (var (tick, seq) in outcome.Reliables)
                {
                    Assert.IsTrue(_reliableRuns[peer].TryGetValue(tick, out var ran), $"player {peer.LocalPlayerId} ran tick {tick}");
                    Assert.AreEqual(1, ran.Count(s => s == seq), $"player {peer.LocalPlayerId} ran reliable {seq} once at tick {tick}");
                }
            }
        }

        void AssertSlotsAtTheReliablesTicks(Outcome outcome)
        {
            foreach (int t in SlotTicks(outcome))
                Assert.IsTrue(outcome.SlotTicksSeen.Contains(t), $"the sender held its slot at tick {t}");
        }

        // The sender's spread, and for a late joiner where its first tick lies against its join tick.
        void AssertSpreadPreconditions(Sender sender, Outcome outcome, int minTicks, Order order)
        {
            Assert.GreaterOrEqual(outcome.LastTick - outcome.FirstReliableTick + 1, minTicks, "precondition: the reliable commands spread over that many ticks");
            if (order == Order.ReliablesOnly && (sender == Sender.LateJoinerAtCatchupEnd || sender == Sender.LateJoinerFourFramesOn))
                Assert.AreEqual(_lateJoinTick, outcome.FirstTick, "precondition: the reliable commands began at the late joiner's join tick");
            else if (sender != Sender.G1 && sender != Sender.Host)
                Assert.Greater(outcome.FirstTick, _lateJoinTick, "precondition: the reliable commands began past the late joiner's join tick");
        }

        static readonly Sender[] OverflowSenders = { Sender.G1, Sender.Host, Sender.LateJoinerAtCatchupEnd, Sender.LateJoinerFourFramesOn };
        static readonly (int cap, int count)[] OneTickSpreads = { (2, 3), (1, 2), (64, 65) };
        static readonly (int cap, int count)[] TwoTickSpreads = { (1, 3), (2, 5) };
        static readonly (int cap, int count)[] WithinTheCap = { (2, 2), (1, 1), (64, 64) };

        static IEnumerable<TestCaseData> OneTickSpreadCases()
        {
            foreach (var sender in OverflowSenders)
                foreach (var (cap, count) in OneTickSpreads)
                    yield return new TestCaseData(sender, cap, count);
            yield return new TestCaseData(Sender.LateJoinerPastItsJoinTick, 1, 2);
        }

        static IEnumerable<TestCaseData> TwoTickSpreadCases()
        {
            foreach (var sender in OverflowSenders)
                foreach (var (cap, count) in TwoTickSpreads)
                    foreach (Order order in Enum.GetValues(typeof(Order)))
                        yield return new TestCaseData(sender, cap, count, order);
            yield return new TestCaseData(Sender.LateJoinerPastItsJoinTick, 1, 3, Order.ReliablesOnly);
        }

        static IEnumerable<TestCaseData> SlotAfterCases()
        {
            foreach (var sender in OverflowSenders)
                foreach (var (cap, count) in OneTickSpreads)
                    yield return new TestCaseData(sender, cap, count);
        }

        static IEnumerable<TestCaseData> UnchangedCases()
        {
            foreach (var sender in OverflowSenders)
                foreach (var (cap, count) in OneTickSpreads)
                    yield return new TestCaseData(sender, cap, count, Order.SlotFirst);
            foreach (var sender in OverflowSenders)
                foreach (var (cap, count) in WithinTheCap)
                    foreach (Order order in Enum.GetValues(typeof(Order)))
                        yield return new TestCaseData(sender, cap, count, order);
        }

        [TestCaseSource(nameof(OneTickSpreadCases))]
        public void ReliablesPastTheTickCapIssuedBeforeTheSlot_LeaveTheSendersSlotAtTheirFirstTick(Sender sender, int cap, int count)
        {
            var outcome = Overflow(sender, cap, count, Order.ReliablesOnly);
            AssertSpreadPreconditions(sender, outcome, 2, Order.ReliablesOnly);
            Assert.IsFalse(outcome.HeldFirstTickRightAfterTheReliables, "precondition: the reliable commands went out before the sender's slot");

            AssertSlotsAtTheReliablesTicks(outcome);
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }

        [TestCaseSource(nameof(TwoTickSpreadCases))]
        public void ReliablesSpreadOverThreeTicks_LeaveTheSendersSlotOnEveryTickTheyPassed(Sender sender, int cap, int count, Order order)
        {
            var outcome = Overflow(sender, cap, count, order);
            AssertSpreadPreconditions(sender, outcome, 3, order);
            if (order == Order.SlotFirst)
            {
                Assert.IsTrue(outcome.SlotCommandBeforeReliables, "precondition: the slot command went out before the reliable commands");
                Assert.AreEqual(outcome.SlotCommandTick + 1, outcome.FirstReliableTick, "the reliable commands began at the tick after the slot command's");
            }
            else
                Assert.IsFalse(outcome.HeldFirstTickRightAfterTheReliables, "precondition: the reliable commands went out before the sender's slot");

            AssertSlotsAtTheReliablesTicks(outcome);
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }

        [TestCaseSource(nameof(SlotAfterCases))]
        public void ASlotCommandIssuedAfterReliablesPastTheTickCap_StaysAtTheirFirstTick(Sender sender, int cap, int count)
        {
            var outcome = Overflow(sender, cap, count, Order.SlotAfter);
            AssertSpreadPreconditions(sender, outcome, 2, Order.SlotAfter);
            Assert.IsFalse(outcome.HeldFirstTickRightAfterTheReliables, "precondition: the reliable commands went out before the slot command");

            Assert.AreEqual(outcome.FirstTick, outcome.SlotCommandTick, "the slot command took the reliable commands' first tick");
            Assert.AreEqual(nameof(ReliableSpreadSlotCommand), outcome.FirstTickSlotType, "the sender's slot at that tick is the slot command");
            AssertSlotsAtTheReliablesTicks(outcome);
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }

        [TestCaseSource(nameof(UnchangedCases))]
        public void ASlotIssuedBeforeReliablesPastTheTickCap_OrReliablesWithinIt_RunAsBefore(Sender sender, int cap, int count, Order order)
        {
            var outcome = Overflow(sender, cap, count, order);
            if (count > cap)
            {
                AssertSpreadPreconditions(sender, outcome, 2, order);
                Assert.IsTrue(outcome.SlotCommandBeforeReliables, "precondition: the slot command went out before the reliable commands");
            }
            else
                Assert.AreEqual(outcome.FirstReliableTick, outcome.LastTick, "precondition: the reliable commands fit one tick");

            if (order != Order.ReliablesOnly)
            {
                int first = order == Order.SlotFirst ? outcome.SlotCommandTick + 1 : outcome.SlotCommandTick;
                Assert.AreEqual(first, outcome.FirstReliableTick, "the reliable commands began at the slot command's tick, or the next one when it went out first");
                Assert.AreEqual(nameof(ReliableSpreadSlotCommand), outcome.FirstTickSlotType, "the sender's slot at that tick is the slot command");
            }
            AssertSlotsAtTheReliablesTicks(outcome);
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }

        // The overflow comes while G1's delay is at its largest; the delay then drops and G1 issues one reliable command a
        // frame, which the monotonic clamp holds at the last sent tick.
        [TestCase(2)]
        [TestCase(64)]
        public void ReliablesIssuedAsTheDelayDropsAfterAnOverflow_AreNotDroppedByTheHost_AndRunOnEveryPeer(int cap)
        {
            Start();
            SetCap(cap);
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int pastDrops = Host.NetworkService.DroppedPastReliableCount;
            G1.Engine.ApplyExtraDelay(1000, ExtraDelaySource.DynamicPush);
            Run(10);

            var made = new List<(int Tick, int SequenceNumber)>();
            IssueReliables(G1, cap + 1, made);
            var outcome = new Outcome { Sender = G1, DisconnectsBefore = disconnects, PastDropsBefore = pastDrops };
            outcome.FirstTick = made.Min(m => m.Tick);
            outcome.LastTick = made.Max(m => m.Tick);
            outcome.HeldFirstTickRightAfterTheReliables = HoldsSlot(G1, outcome.FirstTick);
            Run(1);
            SampleSlots(outcome);
            G1.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
            int clamped = 0;
            for (int f = 0; f < 30; f++)
            {
                int natural = G1.Engine.CurrentTick + G1.Engine.InputDelay + G1.Engine.RecommendedExtraDelay;
                if (natural < LastSentCmdTick(G1))
                    clamped++;
                IssueReliables(G1, 1, made);
                Run(1);
                SampleSlots(outcome);
            }
            outcome.Reliables = made.Select(m => (m.Tick, m.SequenceNumber)).ToList();
            Run(AfterOverflowFrames);

            Assert.Greater(outcome.LastTick, outcome.FirstTick, "precondition: the overflow spread");
            Assert.IsFalse(outcome.HeldFirstTickRightAfterTheReliables, "precondition: the reliable commands went out before the slot");
            Assert.Greater(clamped, 0, "precondition: the monotonic clamp held a later reliable command");
            int highest = int.MinValue;
            foreach (var (tick, _) in outcome.Reliables)
            {
                Assert.GreaterOrEqual(tick, highest, "a reliable command's tick never fell below an earlier one's");
                highest = Math.Max(highest, tick);
            }
            AssertSlotsAtTheReliablesTicks(outcome);
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }

        // A reliable command that goes out as a tick ends, as the tracker's retry does, holds no slot at its tick; the
        // extra delay rises before the next tick, whose command goes past that tick.
        [Test]
        public void ARiseInTheDelayRightAfterAReliable_LeavesTheSendersSlotAtItsTick([Values(Sender.G1, Sender.Host)] Sender sender, [Values(1, 4)] int rise)
        {
            Start();
            var peer = SenderPeer(sender, Order.ReliablesOnly);
            var outcome = new Outcome
            {
                Sender = peer,
                DisconnectsBefore = Host.Transport.DisconnectPeerCallCount,
                PastDropsBefore = Host.NetworkService.DroppedPastReliableCount,
            };
            var made = new List<(int Tick, int SequenceNumber)>();
            peer.Engine.OnTickExecuted += tick =>
            {
                if (made.Count == 0)
                    IssueReliables(peer, 1, made);
            };
            Run(1);
            Assert.AreEqual(1, made.Count, "precondition: the reliable command was issued");
            outcome.Reliables = made.Select(m => (m.Tick, m.SequenceNumber)).ToList();
            outcome.FirstTick = outcome.LastTick = made[0].Tick;
            Assert.IsFalse(HoldsSlot(peer, outcome.FirstTick), "precondition: the sender's slot at the reliable command's tick was open");

            peer.Engine.ApplyExtraDelay(rise, ExtraDelaySource.DynamicPush);
            for (int i = 0; i < SlotWatchFrames; i++)
            {
                Run(1);
                SampleSlots(outcome);
            }
            Run(AfterOverflowFrames);

            AssertSlotsAtTheReliablesTicks(outcome);
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }

        // Two reliable commands with the extra delay dropping between them, the first as a tick ends and the second before
        // the next tick's command: the second goes no lower than the first, whose slot is still open, and the host drops
        // neither.
        [Test]
        public void ADropInTheDelayBetweenTwoReliables_LeavesTheSecondNoLowerThanTheFirst([Values(1, 4, 8)] int link, [Values(2, 8)] int delay)
        {
            Start();
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _peers)
                peer.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
            Run(30);
            var outcome = new Outcome
            {
                Sender = G1,
                DisconnectsBefore = Host.Transport.DisconnectPeerCallCount,
                PastDropsBefore = Host.NetworkService.DroppedPastReliableCount,
            };
            var made = new List<(int Tick, int SequenceNumber)>();
            G1.Engine.OnTickExecuted += tick =>
            {
                if (made.Count == 0)
                    IssueReliables(G1, 1, made);
            };
            G1.Engine.OnPreTick += tick =>
            {
                if (made.Count == 1)
                    IssueReliables(G1, 1, made);
            };
            Run(1);
            Assert.AreEqual(1, made.Count, "precondition: the first reliable command was issued");
            Assert.IsFalse(HoldsSlot(G1, made[0].Tick), "precondition: g1's slot at its tick was open");
            foreach (var peer in _peers)
                peer.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
            Run(1);
            Assert.AreEqual(2, made.Count, "precondition: the second reliable command was issued");
            outcome.Reliables = made.Select(m => (m.Tick, m.SequenceNumber)).ToList();
            Run(AfterOverflowFrames);

            Assert.GreaterOrEqual(made[1].Tick, made[0].Tick, "the second reliable command's tick");
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }

        // The extra delay rises after the game starts and before the peer's first command: the ticks that command skips
        // past the input-delay window the engine filled at the start get the peer's slot too.
        [Test]
        public void ARiseInTheDelayBeforeTheFirstCommand_LeavesNoTickOpen([Values(Sender.G1, Sender.Host)] Sender sender, [Values(1, 4)] int rise)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            var raising = sender == Sender.Host ? Host : G1;
            bool raised = false;
            bool hadSent = true;
            raising.Engine.OnGameStart += () =>
            {
                raised = true;
                hadSent = LastSentCmdTick(raising) >= 0;
                raising.Engine.ApplyExtraDelay(rise, ExtraDelaySource.DynamicPush);
            };
            _h.StartPlaying();
            foreach (var peer in _h.AllPeers)
                Watch(peer);
            Run(AfterOverflowFrames);

            Assert.IsTrue(raised, "precondition: the game started");
            Assert.IsFalse(hadSent, "precondition: the delay rose before the peer's first command");
            foreach (var peer in _peers)
            {
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, Host.Engine.CurrentTick - FollowSlackTicks - rise, $"player {peer.LocalPlayerId} follows the host");
                Assert.AreEqual(0, _desyncs[peer], $"player {peer.LocalPlayerId} saw no desync");
            }
        }

        // A corrective reset, then an overflow: G1 issues in its reset callback, the host right after the reset, and in the
        // last case G1 drops a raised delay as it issues, which takes the first-input path after the reset.
        [TestCase(Reset.GuestIssuesOnReset)]
        [TestCase(Reset.HostIssuesAfterReset)]
        [TestCase(Reset.GuestIssuesOnResetAfterADelayDrop)]
        public void AnOverflowRightAfterACorrectiveReset_LeavesTheSendersSlotInPlace(Reset reset)
        {
            Start();
            SetCap(2);
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int pastDrops = Host.NetworkService.DroppedPastReliableCount;
            var sender = reset == Reset.HostIssuesAfterReset ? Host : G1;
            bool lead = reset == Reset.GuestIssuesOnResetAfterADelayDrop;
            if (lead)
            {
                sender.Engine.ApplyExtraDelay(1000, ExtraDelaySource.DynamicPush);
                Run(10);
            }
            var made = new List<(int Tick, int SequenceNumber)>();
            bool issued = false;
            bool firstInputPath = false;
            bool heldFirstTick = true;
            void IssueNow()
            {
                if (issued)
                    return;
                issued = true;
                if (lead)
                    sender.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
                int lastSent = LastSentCmdTick(sender);
                int natural = sender.Engine.CurrentTick + sender.Engine.InputDelay + sender.Engine.RecommendedExtraDelay;
                int sentAtReset = (int)SentTickAtCorrectiveResetField.GetValue(sender.Engine);
                firstInputPath = sentAtReset >= 0 && sentAtReset == lastSent && natural <= lastSent;
                IssueReliables(sender, 3, made);
                heldFirstTick = HoldsSlot(sender, made.Min(m => m.Tick));
            }
            if (sender == G1)
                G1.Engine.OnMatchReset += r => IssueNow();
            Assert.IsTrue((bool)TryCorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.Engine.CurrentTick }), "precondition: the host's corrective reset went out");
            if (sender == Host)
                IssueNow();
            for (int i = 0; i < ResetWaitFrames && !issued; i++)
                Run(1);
            Assert.IsTrue(issued, "precondition: the reliable commands were issued after the reset");

            var outcome = new Outcome
            {
                Sender = sender,
                Reliables = made.Select(m => (m.Tick, m.SequenceNumber)).ToList(),
                FirstTick = made.Min(m => m.Tick),
                LastTick = made.Max(m => m.Tick),
                DisconnectsBefore = disconnects,
                PastDropsBefore = pastDrops,
            };
            SampleSlots(outcome);
            for (int i = 0; i < SlotWatchFrames; i++)
            {
                Run(1);
                SampleSlots(outcome);
            }
            Run(AfterOverflowFrames);

            Assert.Greater(outcome.LastTick, outcome.FirstTick, "precondition: the overflow spread");
            Assert.IsFalse(heldFirstTick, "precondition: the reliable commands went out before the sender's slot");
            Assert.AreEqual(lead, firstInputPath, "precondition: the first input after the reset took the path past the last sent tick only when the delay dropped");
            AssertSlotsAtTheReliablesTicks(outcome);
            AssertEveryPeerFollowsAndRunsEachReliableOnce(outcome);
        }
    }
}
