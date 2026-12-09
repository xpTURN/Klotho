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
    [KlothoSerializable(9419)]
    public partial class PresumedDropOneShotCommand : CommandBase
    {
        [KlothoOrder] public int Seq;
        [KlothoOrder] public int Shot;
        public override bool IsContinuousInput => true;
        public override void ClearOneShotForPrediction() { Shot = 0; }
    }

    /// <summary>
    /// A peer-to-peer guest falls behind and then leaves for good. The host's quorum-miss watchdog presumes it dropped once
    /// none of its commands has arrived for the silence gate, and fills the ticks from the one it stalls at to the host's
    /// current tick. The watchdog tells no other peer, so each ran those ticks on its prediction of the player: its newest
    /// continuous command, one-shot parts cleared, up to MaxRollbackTicks + 1 ticks past it, and the empty command beyond.
    /// The host fills them with that prediction, so no peer rolls back past its rollback window for the fill, reports a
    /// desync or asks for a full state — a peer that resynced between the leave and the watchdog included — and every peer
    /// confirms the same commands there.
    /// </summary>
    [TestFixture]
    public class P2PPresumedDropPredictedFillTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // g1's loop stops for `stall` frames from frame 60, and g1 leaves for good at frame 160; 400 frames follow.
        const int StallFrame = 60;
        const int LeaveFrame = 160;
        const int FramesAfter = 400;
        // SimulationConfig defaults the harness runs with, and the ticks past a player's newest continuous command every
        // peer predicts it for.
        const int QuorumMissDropTicks = 20;
        const int MaxRollbackTicks = 50;
        const int PredictedTicks = MaxRollbackTicks + 1;
        // The verified ticks compared at the end, and the frame after the leave at which g2 asks for a full state.
        const int EndTicksCompared = 20;
        const int ResyncFramesAfterTheLeave = 20;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo SimConfigField = typeof(KlothoNetworkService).GetField("_simConfig", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo FillPresumedDropMethod = typeof(KlothoNetworkService).GetMethod("FillAndBroadcastPresumedDropRange", Priv);

        // Runs kept for the tests that read the same form.
        static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>();

        // Information and above: the watchdog's activations, clamped rollbacks and full state requests.
        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
            public int Count(string substring) => Messages.Count(m => m.Contains(substring));
        }

        KlothoTestHarness _h;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SnapshotsField, LastResyncResponseTimeField, LastCorrectiveResetMsField,
                         SimConfigField, TransportField, ServiceLoggerField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(RequestResyncMethod, "a reflected method is missing");
        }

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

        KlothoTestHarness Start(InfoLog log, int peers)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            var h = new KlothoTestHarness(log);
            h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            h.CreateHost(4);
            for (int i = 1; i < peers; i++)
                h.AddGuest();
            foreach (var peer in h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            h.StartPlaying();
            for (int i = 0; i < 20; i++)
                h.Tick();
            return h;
        }

        // A command each pre-tick, numbered from `firstSeq`: a continuous one ("continuous"), a continuous one with a one-shot
        // part ("oneShot"), or one that is not continuous ("oneOff").
        static void SendInputs(TestPeer peer, string inputs, int firstSeq)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                CommandBase command;
                if (inputs == "oneShot")
                {
                    var s = CommandPool.Get<PresumedDropOneShotCommand>();
                    s.Seq = firstSeq + n;
                    s.Shot = 7;
                    command = s;
                }
                else if (inputs == "oneOff")
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = firstSeq + n;
                    command = a;
                }
                else
                {
                    var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                    c.Seq = firstSeq + n;
                    command = c;
                }
                n++;
                peer.Engine.InputCommand(command);
            };
        }

        static void AgeTheHostsWallClockCooldowns(TestPeer host)
        {
            const long frameMs = 25;
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= frameMs;
            long stamp = (long)LastCorrectiveResetMsField.GetValue(host.Engine);
            if (stamp > 0)
                LastCorrectiveResetMsField.SetValue(host.Engine, stamp - frameMs);
        }

        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

        static string Describe(ICommand command)
        {
            if (command == null) return "-";
            if (command is EmptyCommand) return "E";
            if (command is ColdReconnectContinuousCommand c) return "C" + c.Seq;
            if (command is PresumedDropOneShotCommand s) return "S" + s.Seq + "/" + s.Shot;
            if (command is ColdReconnectACommand a) return "A" + a.Seq;
            return "?" + command.CommandTypeId;
        }

        static int SeqOf(string described)
        {
            if (described.Length < 2 || !(described[0] == 'C' || described[0] == 'S' || described[0] == 'A'))
                return int.MinValue;
            var body = described.Substring(1);
            int slash = body.IndexOf('/');
            return int.Parse(slash < 0 ? body : body.Substring(0, slash));
        }

        static int IntAfter(string message, string label)
        {
            int i = message.IndexOf(label, StringComparison.Ordinal);
            return i < 0 ? int.MinValue : int.Parse(new string(message.Substring(i + label.Length).TakeWhile(char.IsDigit).ToArray()));
        }

        // What every peer predicted for g1 at `ticksPastR` ticks past its last command, numbered `seq`.
        static string Predicted(string inputs, int seq, int ticksPastR)
        {
            if (inputs == "oneOff" || ticksPastR > PredictedTicks)
                return "E";
            return inputs == "oneShot" ? "S" + seq + "/0" : "C" + seq;
        }

        // ── A run ──

        sealed class Run
        {
            public string Form;
            public int Activations, DesyncsAfterTheLeave, ClampedRollbacks, FullStateRequests, ForcedRequests;
            public int EndTicksDiffering, EndTicksCompared, VerifiedAtTheEnd;
            // g1's last command the host verified (R) and the host's tick when the watchdog presumed g1 dropped (A).
            public int R = int.MinValue, A = int.MinValue;
            public string CommandAtR;
            public int ResyncTick = int.MinValue;
            public int FillTicksChecked, FillTicksMissing, FillTicksOff;
            public string FirstOff;

            public override string ToString()
                => $"[{Form}] watchdog activations {Activations} R {R} A {A} (A - R {A - R}) command at R {CommandAtR} " +
                   $"desyncs after the leave {DesyncsAfterTheLeave} clamped rollbacks {ClampedRollbacks} " +
                   $"full state requests {FullStateRequests} (forced {ForcedRequests}) resync tick {ResyncTick} " +
                   $"end ticks differing {EndTicksDiffering} of {EndTicksCompared} verified at the end {VerifiedAtTheEnd} " +
                   $"fill ticks checked {FillTicksChecked} missing {FillTicksMissing} off {FillTicksOff} first off {FirstOff}";
        }

        static string FormKey(int peers, int link, bool floor, int stall, int otherLink, string inputs, int resyncAfter)
            => $"peers {peers} link {link} {(floor ? "floor" : "round trip")} stall {stall} other {otherLink} {inputs}" +
               $"{(resyncAfter >= 0 ? $" resync {resyncAfter} frames after the leave" : "")}";

        // `peers` (host included). g1 on a link of `link` frames, the other guests on `otherLink`. With a round trip every
        // peer runs at the extra delay of g1's round trip; on the floor no extra delay is pushed. g1's loop stops for `stall`
        // frames from frame 60, and g1 leaves for good at frame 160; with `resyncAfter`, g2 asks for a full state that many
        // frames after. The commands every live peer verifies for g1 are read as each tick is verified.
        Run RunAForm(int peers, int link, bool floor, int stall, int otherLink, string inputs = "continuous", int resyncAfter = -1)
        {
            string key = FormKey(peers, link, floor, stall, otherLink, inputs, resyncAfter);
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            var log = new InfoLog();
            _h = Start(log, peers);
            var run = new Run { Form = key };
            var host = _h.Host;
            var g1 = _h.Guests[0];
            var g2 = _h.Guests.Count > 1 ? _h.Guests[1] : null;
            var all = _h.AllPeers.ToList();
            var live = all.Where(p => p != g1).ToList();
            for (int i = 0; i < all.Count; i++)
                SendInputs(all[i], inputs, (i + 1) * 100000);

            bool left = false, forced = false;
            foreach (var peer in live)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => { if (left) run.DesyncsAfterTheLeave++; };
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            if (g2 != null)
                g2.Engine.OnResyncCompleted += t => { if (forced && run.ResyncTick == int.MinValue) run.ResyncTick = t; };

            g1.Transport.LinkLatencyFrames = link;
            for (int i = 1; i < _h.Guests.Count; i++)
                _h.Guests[i].Transport.LinkLatencyFrames = otherLink;
            if (!floor)
                foreach (var peer in all)
                    peer.Engine.ApplyExtraDelay(RoundTripExtraDelay(link), ExtraDelaySource.DynamicPush);

            int g1Player = g1.LocalPlayerId;
            var verified = live.Select(_ => new Dictionary<int, string>()).ToList();
            for (int i = 0; i < live.Count; i++)
            {
                var buffer = (InputBuffer)InputBufferField.GetValue(live[i].Engine);
                var commands = verified[i];
                live[i].Engine.OnFrameVerified += t => commands[t] = Describe(buffer.GetCommand(t, g1Player));
            }

            for (int frame = 1; frame <= LeaveFrame + FramesAfter; frame++)
            {
                if (resyncAfter >= 0 && frame == LeaveFrame + resyncAfter)
                {
                    RequestResyncMethod.Invoke(g2.Engine, null);
                    forced = true;
                    run.ForcedRequests = 1;
                }
                if (frame == LeaveFrame)
                {
                    left = true;
                    log.Messages.Clear();
                }
                if (frame >= LeaveFrame || (frame >= StallFrame && frame < StallFrame + stall))
                    _h.TickExcept(g1);
                else
                    _h.Tick();
                AgeTheHostsWallClockCooldowns(host);
            }

            var activations = log.Messages.Where(m => m.Contains("Activated quorum-miss watchdog")).ToList();
            run.Activations = activations.Count;
            run.ClampedRollbacks = log.Count("[Rollback] clamped");
            run.FullStateRequests = log.Count("Full state request: currentTick");
            var g1Activation = activations.FirstOrDefault(m => m.Contains($"playerId={g1Player},"));
            if (g1Activation != null)
                run.A = IntAfter(g1Activation, "stallTick=") - 1 + IntAfter(g1Activation, "lag=");

            // R: the first tick of g1's newest command the host verified — the fill repeats its number past it.
            var hostVerified = verified[live.IndexOf(host)];
            int newestSeq = int.MinValue;
            foreach (var tick in hostVerified.Keys.OrderBy(t => t))
            {
                int seq = SeqOf(hostVerified[tick]);
                if (seq > newestSeq)
                {
                    newestSeq = seq;
                    run.R = tick;
                }
            }
            if (run.R != int.MinValue)
                run.CommandAtR = hostVerified[run.R];
            if (run.A != int.MinValue && run.R != int.MinValue)
            {
                for (int t = run.R + 1; t <= run.A; t++)
                {
                    string predicted = Predicted(inputs, newestSeq, t - run.R);
                    for (int i = 0; i < live.Count; i++)
                    {
                        if (!verified[i].TryGetValue(t, out var held))
                        {
                            run.FillTicksMissing++;
                            continue;
                        }
                        run.FillTicksChecked++;
                        if (held != predicted)
                        {
                            run.FillTicksOff++;
                            run.FirstOff ??= $"p{live[i].LocalPlayerId} verified {held} at tick {t}, not {predicted}";
                        }
                    }
                }
            }

            int upTo = live.Min(p => p.Engine.LastVerifiedTick);
            run.VerifiedAtTheEnd = upTo;
            for (int t = upTo - EndTicksCompared; t <= upTo; t++)
            {
                if (!States(host).TryGetValue(t, out long hostState))
                    continue;
                foreach (var p in live)
                {
                    if (p == host || !States(p).TryGetValue(t, out long state))
                        continue;
                    run.EndTicksCompared++;
                    if (state != hostState)
                        run.EndTicksDiffering++;
                }
            }

            Runs[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        // The watchdog presumed g1 dropped, the host verified g1's last command, and every live peer verified past the
        // watchdog's tick with states to compare.
        static void AssertTheWatchdogFilled(Run run)
        {
            Assert.AreNotEqual(int.MinValue, run.A, $"precondition: the watchdog presumed g1 dropped {run}");
            Assert.AreNotEqual(int.MinValue, run.R, $"precondition: the host verified a command of g1 {run}");
            Assert.Greater(run.VerifiedAtTheEnd, run.A, $"precondition: every live peer verified past the watchdog's tick {run}");
            Assert.Greater(run.EndTicksCompared, 0, $"precondition: verified ticks to compare at the end {run}");
        }

        // No live peer reports a desync or clamps a rollback after the leave, none asks for a full state but the one forced,
        // and the states at the end are the same.
        static void AssertNoPeerIsLeftBehindItsWindow(Run run)
        {
            Assert.AreEqual(0, run.DesyncsAfterTheLeave, $"desyncs after the leave {run}");
            Assert.AreEqual(0, run.ClampedRollbacks, $"rollbacks clamped to the window after the leave {run}");
            Assert.AreEqual(0, run.FullStateRequests - run.ForcedRequests, $"full state requests after the leave, the forced one aside {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"verified ticks the live peers hold different states for at the end {run}");
        }

        // Every live peer verified for g1, at each tick from its last command to the watchdog's tick, what it predicted.
        static void AssertTheFillIsThePrediction(Run run)
        {
            Assert.Greater(run.FillTicksChecked, 0, $"precondition: fill ticks to check {run}");
            Assert.AreEqual(0, run.FillTicksMissing, $"fill ticks a live peer did not verify {run}");
            Assert.AreEqual(0, run.FillTicksOff, $"fill ticks a live peer verified a command other than the prediction at {run}");
        }

        // ── Fixed ──

        static IEnumerable<TestCaseData> Forms()
        {
            foreach (bool floor in new[] { true, false })
                foreach (int link in new[] { 1, 8, 15 })
                    foreach (int peers in new[] { 3, 4 })
                        foreach (int stall in new[] { 0, 10, 20, 30 })
                            foreach (int otherLink in new[] { 2, 4 })
                                yield return new TestCaseData(peers, link, floor, stall, otherLink);
        }

        // g1 at the stall tick, and whether the watchdog's tick is past the end of every peer's prediction of g1: the
        // watchdog's lag grows with the stall.
        static IEnumerable<TestCaseData> EightForms()
        {
            foreach (bool floor in new[] { true, false })
                foreach (int link in new[] { 1, 15 })
                    foreach (var (stall, pastThePredictionEnd) in new[] { (0, false), (30, true) })
                        yield return new TestCaseData(3, link, floor, stall, pastThePredictionEnd);
        }

        // T1 — a guest that leaves for good behind the host: the watchdog's fill takes no live peer back past its window.
        [TestCaseSource(nameof(Forms))]
        public void AGuestThatLeavesForGoodBehind_LeavesNoPeerBehindItsWindow(int peers, int link, bool floor, int stall, int otherLink)
        {
            var run = RunAForm(peers, link, floor, stall, otherLink);
            AssertTheWatchdogFilled(run);
            AssertNoPeerIsLeftBehindItsWindow(run);
        }

        // T2 — every live peer verifies for g1 the prediction: g1's last command up to MaxRollbackTicks + 1 ticks past it,
        // and the empty command beyond.
        [TestCaseSource(nameof(EightForms))]
        public void EveryPeerVerifiesThePrediction_ThenTheEmptyCommand(int peers, int link, bool floor, int stall, bool pastThePredictionEnd)
        {
            var run = RunAForm(peers, link, floor, stall, 2);
            AssertTheWatchdogFilled(run);
            Assert.AreEqual(pastThePredictionEnd, run.A - run.R > PredictedTicks, $"precondition: the watchdog's tick against the end of the prediction {run}");
            AssertTheFillIsThePrediction(run);
        }

        // T3 — a continuous command with a one-shot part: the fill repeats it with the part cleared, as the prediction does.
        [TestCaseSource(nameof(EightForms))]
        public void AOneShotPart_IsClearedFromTheFill(int peers, int link, bool floor, int stall, bool pastThePredictionEnd)
        {
            var run = RunAForm(peers, link, floor, stall, 2, "oneShot");
            AssertTheWatchdogFilled(run);
            Assert.AreEqual(pastThePredictionEnd, run.A - run.R > PredictedTicks, $"precondition: the watchdog's tick against the end of the prediction {run}");
            StringAssert.EndsWith("/7", run.CommandAtR, $"precondition: g1's last command carries a one-shot part {run}");
            AssertTheFillIsThePrediction(run);
        }

        // T4 — g2 resyncs between the leave and the watchdog: it holds none of g1's commands from before its full state and
        // predicts g1 empty, as the fill is past the end of the prediction there.
        [TestCaseSource(nameof(Forms))]
        public void APeerThatResyncsAfterTheLeave_IsNotLeftBehindItsWindow(int peers, int link, bool floor, int stall, int otherLink)
        {
            var run = RunAForm(peers, link, floor, stall, otherLink, resyncAfter: ResyncFramesAfterTheLeave);
            AssertTheWatchdogFilled(run);
            Assert.AreNotEqual(int.MinValue, run.ResyncTick, $"precondition: g2 applied the full state it asked for {run}");
            Assert.Less(run.ResyncTick, run.A, $"precondition: g2 applied the full state before the watchdog's tick {run}");
            AssertNoPeerIsLeftBehindItsWindow(run);
        }

        // ── Regressions ──

        // T5 — commands that are not continuous: every peer predicted g1 empty, and the fill is empty.
        [TestCaseSource(nameof(EightForms))]
        public void CommandsThatAreNotContinuous_AreFilledEmpty(int peers, int link, bool floor, int stall, bool pastThePredictionEnd)
        {
            var run = RunAForm(peers, link, floor, stall, 2, "oneOff");
            AssertTheWatchdogFilled(run);
            AssertTheFillIsThePrediction(run);
            Assert.AreEqual(0, run.DesyncsAfterTheLeave, $"desyncs after the leave {run}");
            Assert.AreEqual(0, run.ClampedRollbacks, $"rollbacks clamped to the window after the leave {run}");
        }

        static IEnumerable<TestCaseData> Resumes()
        {
            foreach (bool floor in new[] { true, false })
                foreach (int link in new[] { 1, 8, 15 })
                    foreach (int peers in new[] { 3, 4 })
                        yield return new TestCaseData(peers, link, floor, !floor || link == 1);
        }

        // T6 — g1's loop stops for 40 frames and resumes: the watchdog's gate holds, and the peers end in the same state. On
        // the floor with the longer links the pause itself leaves desyncs, the fill or not.
        [TestCaseSource(nameof(Resumes))]
        public void AGuestThatStallsAndResumes_EndsInTheSameState(int peers, int link, bool floor, bool noDesync)
        {
            const int Stall = 40;
            const int End = 560;
            var log = new InfoLog();
            _h = Start(log, peers);
            var host = _h.Host;
            var g1 = _h.Guests[0];
            var all = _h.AllPeers.ToList();
            for (int i = 0; i < all.Count; i++)
                SendInputs(all[i], "continuous", (i + 1) * 100000);
            int desyncs = 0;
            foreach (var peer in all)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => desyncs++;
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            g1.Transport.LinkLatencyFrames = link;
            for (int i = 1; i < _h.Guests.Count; i++)
                _h.Guests[i].Transport.LinkLatencyFrames = 2;
            if (!floor)
                foreach (var peer in all)
                    peer.Engine.ApplyExtraDelay(RoundTripExtraDelay(link), ExtraDelaySource.DynamicPush);

            log.Messages.Clear();
            for (int frame = 1; frame <= End; frame++)
            {
                if (frame >= StallFrame && frame < StallFrame + Stall)
                    _h.TickExcept(g1);
                else
                    _h.Tick();
                AgeTheHostsWallClockCooldowns(host);
            }

            int upTo = all.Min(p => p.Engine.LastVerifiedTick);
            int compared = 0, differing = 0;
            for (int t = upTo - EndTicksCompared; t <= upTo; t++)
            {
                if (!States(host).TryGetValue(t, out long hostState))
                    continue;
                foreach (var p in all)
                {
                    if (p == host || !States(p).TryGetValue(t, out long state))
                        continue;
                    compared++;
                    if (state != hostState)
                        differing++;
                }
            }
            string form = $"peers {peers} link {link} {(floor ? "floor" : "round trip")}: desyncs {desyncs} end ticks differing {differing} of {compared} " +
                          $"watchdog activations {log.Count("Activated quorum-miss watchdog")}";
            Assert.Greater(compared, 0, $"precondition: verified ticks to compare at the end {form}");
            Assert.AreEqual(0, differing, $"verified ticks the peers hold different states for at the end {form}");
            if (noDesync)
                Assert.AreEqual(0, desyncs, $"desyncs {form}");
        }

        // T9 — once warm, the watchdog's fill of a player's predicted commands allocates nothing: the predictions, the inserts
        // and the sends. The tick g1 stalls at is left open, so the host's chain stays put: its advance past a fill allocates
        // as much after an empty fill. A chain that stood still gave nothing back to the pool, so the pool is topped up
        // before each pass: the predicted commands are rented from it.
        [Test]
        public void ThePredictedFill_AllocatesNothing()
        {
            Assert.IsNotNull(FillPresumedDropMethod, "a reflected method is missing");
            var log = new InfoLog();
            _h = Start(log, 2);
            var host = _h.Host;
            var g1 = _h.Guests[0];
            SendInputs(host, "continuous", 100000);
            SendInputs(g1, "continuous", 200000);
            for (int i = 0; i < 40; i++)
                _h.Tick();

            var hostService = host.NetworkService;
            var config = (SimulationConfig)SimConfigField.GetValue(hostService);
            var fill = (Action<int, int, int>)FillPresumedDropMethod.CreateDelegate(typeof(Action<int, int, int>), hostService);
            var hostTransport = TransportField.GetValue(hostService);
            var hostLogger = ServiceLoggerField.GetValue(hostService);
            var hostBuffer = (InputBuffer)InputBufferField.GetValue(host.Engine);
            int g1Player = g1.LocalPlayerId;
            int stallTick = int.MinValue;
            var rented = new List<ICommand>();

            void Attach()
            {
                TransportField.SetValue(hostService, hostTransport);
                ServiceLoggerField.SetValue(hostService, hostLogger);
            }

            // g1 stays silent with the watchdog off. The open tick of the pass before is filled empty, so the host's chain
            // runs past that pass's fill, and the host runs 20 ticks on. Its sends go nowhere through the window: g1 does
            // not run, and no other guest takes them.
            void StallG1()
            {
                Attach();
                if (stallTick != int.MinValue)
                    host.Engine.ForceInsertEmptyCommandsRange(g1Player, stallTick, stallTick);
                for (int i = 0; i < 20; i++)
                    _h.TickExcept(g1);
                stallTick = host.Engine.LastVerifiedTick + 1;
                rented.Clear();
                for (int i = 0; i < 64; i++)
                    rented.Add(CommandPool.Get<ColdReconnectContinuousCommand>());
                foreach (var command in rented)
                    CommandPool.Return(command);
                TransportField.SetValue(hostService, new FakeTransport());
                ServiceLoggerField.SetValue(hostService, null);
            }

            void Fill() => fill(g1Player, stallTick + 1, host.Engine.CurrentTick);

            bool FilledThePredictionAndStayedPut()
                => hostBuffer.GetCommand(stallTick + 1, g1Player) is ColdReconnectContinuousCommand
                   && hostBuffer.GetCommand(host.Engine.CurrentTick, g1Player) is ColdReconnectContinuousCommand
                   && host.Engine.LastVerifiedTick == stallTick - 1;

            config.QuorumMissDropTicks = 0;
            try
            {
                StallG1();
                Fill();
                Assert.IsTrue(FilledThePredictionAndStayedPut(), "precondition: the fill inserted g1's predicted commands, and the host's chain stayed put");
                long bytes = AllocProbe.SmallestWindow(Fill, StallG1);
                Assert.IsTrue(FilledThePredictionAndStayedPut(), "precondition: the fill inserted g1's predicted commands, and the host's chain stayed put");
                Assert.AreEqual(0, bytes, "bytes allocated by the predicted fill");
            }
            finally
            {
                Attach();
                config.QuorumMissDropTicks = QuorumMissDropTicks;
            }
        }
    }
}
