using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer <c>InputCommand(command, extraDelay)</c> leaves the extra delay out: the command goes to the tick
    /// it would go to with none, so no tick of the caller's is left without a command. Every peer keeps verifying after
    /// a guest's or the host's call in a session, a guest's call while a late joiner is held, a late joiner's call during
    /// its catch-up, and an extra delay whose lead would pass the host's future-command window. In a session the command
    /// runs at the normal target tick on every peer; the calling frame's own input lands on that tick and is dropped
    /// there, as with no extra delay, and the caller's later inputs all run.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class P2PInputCommandExtraDelayTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // The frame of a session's call, the frames after it, and the frames after a late joiner's hold.
        const int CallFrame = 40;
        const int FramesAfter = 300;
        const int LateJoinFrames = 600;
        // Each peer's verified tick behind its current tick at the end, and the ticks compared at the end.
        const int MostLag = 10;
        const int EndTicksCompared = 10;
        const int Marker = 777777;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);

        // Information and above: the watchdog's activations.
        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
            public int Count(string substring) => Messages.Count(m => m.Contains(substring));
        }

        sealed class Run
        {
            public readonly List<TestPeer> Peers = new List<TestPeer>();
            // The commands each peer last ran at each tick.
            public readonly Dictionary<TestPeer, Dictionary<int, string>> Ran = new Dictionary<TestPeer, Dictionary<int, string>>();
            // The caller's own inputs: sequence number to the frame that issued it.
            public readonly Dictionary<int, int> CallerInputFrames = new Dictionary<int, int>();
            public TestPeer Caller;
            public int NormalTarget = int.MinValue;
            public int Desyncs;
            public int RollbacksBelowVerified;
        }

        InfoLog _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        int _seqBase;
        int _frame;

        [SetUp]
        public void RequireReflectedMembers()
            => Assert.IsNotNull(SnapshotsField, "a reflected field is missing");

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // The extra delay a link measured at the accept gives every peer: its round trip, clamped to half the rollback window.
        static int RoundTripExtraDelay(int link) => Math.Min(2 * link + 2, 25);

        // Host and `guests` guests, the catch-up running 5 ticks a frame, 20 ticks in.
        void Build(int guests)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = 20 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 10 });
            _h.CreateHost(4);
            for (int i = 0; i < guests; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Messages.Clear();
            _seqBase = 0;
        }

        // One input a tick, alternating two command types so that a prediction of it does not match by chance.
        void SendInputs(TestPeer peer, Run run)
        {
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                CommandBase command;
                int seq = baseSeq + n;
                if (n % 2 == 0)
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = seq;
                    command = a;
                }
                else
                {
                    var b = CommandPool.Get<ColdReconnectBCommand>();
                    b.Seq = seq;
                    command = b;
                }
                n++;
                if (peer == run.Caller)
                    run.CallerInputFrames[seq] = _frame;
                peer.Engine.InputCommand(command);
            };
        }

        // One frame in which `held` neither pumps its network service nor runs its engine, as a peer whose loop stops.
        void TickWithout(TestPeer held)
        {
            TestTransport.AdvanceFrame();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                    p.NetworkService.Update();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                    p.Engine.Update(0.025f);
        }

        static string Describe(ICommand c)
        {
            switch (c)
            {
                case ColdReconnectACommand a: return $"{c.PlayerId}A{a.Seq}";
                case ColdReconnectBCommand b: return $"{c.PlayerId}B{b.Seq}";
                case EmptyCommand _: return $"{c.PlayerId}E";
                default: return $"{c.PlayerId}{c.GetType().Name}";
            }
        }

        void Watch(Run run, Dictionary<TestPeer, int> verifiedAtTheFrameEnd)
        {
            foreach (var p in run.Peers)
            {
                var peer = p;
                var ran = new Dictionary<int, string>();
                run.Ran[peer] = ran;
                peer.Simulation.OnTickCommands = (t, cmds) => ran[t] = string.Join(",", cmds.Select(Describe).OrderBy(x => x, StringComparer.Ordinal));
                peer.Engine.OnDesyncDetected += (local, remote) => run.Desyncs++;
                peer.Engine.OnMatchReset += x => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
                peer.Engine.OnResyncCompleted += t => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
                peer.Engine.OnRollbackExecuted += (from, to) =>
                {
                    if (verifiedAtTheFrameEnd.TryGetValue(peer, out int verified) && to <= verified)
                        run.RollbacksBelowVerified++;
                };
            }
        }

        static void NoteTheFrameEnd(Run run, Dictionary<TestPeer, int> verifiedAtTheFrameEnd)
        {
            foreach (var p in run.Peers)
                verifiedAtTheFrameEnd[p] = p.Engine.LastVerifiedTick;
        }

        void Call(Run run, int extraDelay)
        {
            var engine = run.Caller.Engine;
            run.NormalTarget = run.Caller.CurrentTick + engine.InputDelay + engine.RecommendedExtraDelay;
            var command = CommandPool.Get<ColdReconnectACommand>();
            command.Seq = Marker;
            engine.InputCommand(command, extraDelay);
        }

        // Host and two guests; the caller (g1, or the host) calls InputCommand(command, extraDelay) once at frame 40,
        // and `framesAfter` frames follow. g1's link is `link` frames; past 1, every peer takes its round-trip extra delay.
        Run RunSession(int link, bool hostCalls, int extraDelay, bool continuous, int framesAfter = FramesAfter)
        {
            Build(2);
            var run = new Run { Caller = hostCalls ? Host : G1 };
            run.Peers.AddRange(_h.AllPeers);
            var verifiedAtTheFrameEnd = new Dictionary<TestPeer, int>();
            Watch(run, verifiedAtTheFrameEnd);
            G1.Transport.LinkLatencyFrames = link;
            if (link > 1)
                foreach (var p in run.Peers)
                    p.Engine.ApplyExtraDelay(RoundTripExtraDelay(link), ExtraDelaySource.DynamicPush);
            if (continuous)
                foreach (var p in run.Peers)
                    SendInputs(p, run);

            for (_frame = 1; _frame <= CallFrame + framesAfter; _frame++)
            {
                if (_frame == CallFrame)
                    Call(run, extraDelay);
                _h.Tick();
                NoteTheFrameEnd(run, verifiedAtTheFrameEnd);
            }
            return run;
        }

        // Host and two guests sending inputs, and a late joiner on a 3-frame link held `hold` frames before it runs; 600
        // frames follow. g1 calls InputCommand(command, extraDelay) in the hold's first frame, or the late joiner calls it
        // in its first frame after the hold, while it catches up.
        Run RunLateJoin(int hold, int extraDelay, bool lateJoinerCalls)
        {
            Build(2);
            var run = new Run { Caller = lateJoinerCalls ? null : G1 };
            foreach (var p in _h.AllPeers)
                SendInputs(p, run);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            if (lateJoinerCalls)
                run.Caller = late;
            SendInputs(late, run);
            run.Peers.AddRange(new[] { Host, G1, G2, late });
            var verifiedAtTheFrameEnd = new Dictionary<TestPeer, int>();
            Watch(run, verifiedAtTheFrameEnd);
            late.Transport.LinkLatencyFrames = 3;

            _frame = 0;
            for (int i = 1; i <= hold; i++)
            {
                _frame++;
                if (i == 1 && !lateJoinerCalls)
                    Call(run, extraDelay);
                TickWithout(late);
                NoteTheFrameEnd(run, verifiedAtTheFrameEnd);
            }
            for (int f = 1; f <= LateJoinFrames; f++)
            {
                _frame++;
                if (f == 1 && lateJoinerCalls)
                {
                    Assert.IsTrue(_h.IsCatchingUp(late), "precondition: the late joiner calls while it catches up");
                    Call(run, extraDelay);
                }
                _h.Tick();
                NoteTheFrameEnd(run, verifiedAtTheFrameEnd);
            }
            return run;
        }

        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

        static void AssertEveryPeerKeepsVerifying(Run run)
        {
            foreach (var p in run.Peers)
                Assert.LessOrEqual(p.CurrentTick - p.Engine.LastVerifiedTick, MostLag,
                    $"player {p.LocalPlayerId}'s verified tick {p.Engine.LastVerifiedTick} behind its tick {p.CurrentTick}");
            Assert.AreEqual(0, run.Desyncs, "desyncs");
        }

        static void AssertTheEndStatesMatch(Run run)
        {
            int upTo = run.Peers.Min(p => p.Engine.LastVerifiedTick);
            for (int t = upTo - EndTicksCompared + 1; t <= upTo; t++)
            {
                long? first = null;
                foreach (var p in run.Peers)
                {
                    Assert.IsTrue(States(p).TryGetValue(t, out long state), $"player {p.LocalPlayerId} has no state at tick {t}");
                    if (first == null)
                        first = state;
                    else
                        Assert.AreEqual(first.Value, state, $"player {p.LocalPlayerId}'s state at tick {t}");
                }
            }
        }

        // The ticks at or below a peer's verified tick at which it ran the caller's command.
        static List<int> TicksTheCommandRanAt(Run run, TestPeer peer)
        {
            string token = $"{run.Caller.LocalPlayerId}A{Marker}";
            int verified = peer.Engine.LastVerifiedTick;
            return run.Ran[peer].Where(kv => kv.Key <= verified && kv.Value.Split(',').Contains(token)).Select(kv => kv.Key).OrderBy(t => t).ToList();
        }

        static void AssertEveryPeerRanTheCommandOnceAt(Run run, int tick)
        {
            foreach (var p in run.Peers)
                CollectionAssert.AreEqual(new[] { tick }, TicksTheCommandRanAt(run, p), $"the ticks player {p.LocalPlayerId} ran the command at");
        }

        static IEnumerable<TestCaseData> Sessions()
        {
            foreach (int link in new[] { 1, 8 })
                foreach (bool hostCalls in new[] { false, true })
                    foreach (int extraDelay in new[] { 1, 20, 100 })
                        foreach (bool continuous in new[] { false, true })
                            yield return new TestCaseData(link, hostCalls, extraDelay, continuous);
        }

        [TestCaseSource(nameof(Sessions))]
        public void Session_OneCallWithAnExtraDelay_EveryPeerKeepsVerifying(int link, bool hostCalls, int extraDelay, bool continuous)
        {
            var run = RunSession(link, hostCalls, extraDelay, continuous);
            AssertEveryPeerKeepsVerifying(run);
            Assert.AreEqual(0, _log.Count("[PresumedDrop] Activated"), "watchdog activations");
            AssertTheEndStatesMatch(run);
        }

        [TestCase(1, false)]
        [TestCase(8, false)]
        [TestCase(1, true)]
        [TestCase(8, true)]
        public void Session_TheCommandRunsAtTheNormalTarget_AndOnlyTheCallingFramesInputIsDropped(int link, bool hostCalls)
        {
            const int extraDelay = 20;
            var run = RunSession(link, hostCalls, extraDelay, continuous: true);
            AssertEveryPeerKeepsVerifying(run);
            AssertEveryPeerRanTheCommandOnceAt(run, run.NormalTarget);

            int id = run.Caller.LocalPlayerId;
            int verified = Host.Engine.LastVerifiedTick;
            var ranOnTheHost = new HashSet<string>(run.Ran[Host].Where(kv => kv.Key <= verified).SelectMany(kv => kv.Value.Split(',')));
            var issued = run.CallerInputFrames.Where(kv => kv.Value >= CallFrame && kv.Value <= CallFrame + extraDelay + 5).ToList();
            Assert.Greater(issued.Count, extraDelay, "precondition: the caller issued an input each frame after the call");
            var dropped = issued.Where(kv => !ranOnTheHost.Contains($"{id}A{kv.Key}") && !ranOnTheHost.Contains($"{id}B{kv.Key}"))
                .Select(kv => kv.Value).ToList();
            CollectionAssert.AreEqual(new[] { CallFrame }, dropped, "the frames whose input did not run");
        }

        static IEnumerable<TestCaseData> HeldLateJoins()
        {
            foreach (int hold in new[] { 9, 40 })
                foreach (int extraDelay in new[] { 20, 100, 300 })
                    yield return new TestCaseData(hold, extraDelay);
        }

        [TestCaseSource(nameof(HeldLateJoins))]
        public void LateJoin_GuestCallsWhileTheLateJoinerIsHeld_EveryPeerKeepsVerifying(int hold, int extraDelay)
        {
            var run = RunLateJoin(hold, extraDelay, lateJoinerCalls: false);
            AssertEveryPeerKeepsVerifying(run);
            Assert.AreEqual(0, run.RollbacksBelowVerified, "rollbacks to a verified tick");
            AssertTheEndStatesMatch(run);
            AssertEveryPeerRanTheCommandOnceAt(run, run.NormalTarget);
        }

        [TestCase(9, 20)]
        [TestCase(9, 60)]
        [TestCase(40, 60)]
        public void LateJoin_LateJoinerCallsDuringItsCatchup_EveryPeerKeepsVerifying(int hold, int extraDelay)
        {
            var run = RunLateJoin(hold, extraDelay, lateJoinerCalls: true);
            AssertEveryPeerKeepsVerifying(run);
            AssertTheEndStatesMatch(run);
            foreach (var p in run.Peers)
                CollectionAssert.IsEmpty(TicksTheCommandRanAt(run, p), $"the ticks player {p.LocalPlayerId} ran the command at");
        }

        // Extra delays whose lead would put the command past the host's future-command window: in this harness,
        // MaxRollbackTicks + MaxRollbackTicks / 2 + InputDelayTicks + FutureInputSlackTicks + LateJoinDelayTicks = 345
        // ticks past the host's current tick.
        [TestCase(342, false)]
        [TestCase(342, true)]
        [TestCase(400, false)]
        [TestCase(400, true)]
        public void Session_AnExtraDelayPastTheHostsFutureWindow_EveryPeerKeepsVerifying(int extraDelay, bool continuous)
        {
            var run = RunSession(1, false, extraDelay, continuous, extraDelay + 150);
            AssertEveryPeerKeepsVerifying(run);
            Assert.AreEqual(0, Host.NetworkService.DroppedFutureCommandCount, "commands the host dropped past its window");
        }
    }
}
