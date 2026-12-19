using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest leaves for good with the quorum-miss watchdog off, and the transport reports its drop some
    /// frames later. Until the host learns of the drop no peer knows of it, so each ran the player's slots on its
    /// prediction of the player: its newest continuous command up to MaxRollbackTicks + 1 ticks past it, and the empty
    /// command beyond. The host fills the slots up to the tick it learned of the drop with that prediction, so no peer
    /// rolls back past its rollback window for the fill, reports a desync or asks for a full state, and the commands every
    /// peer verifies are the ones it ran — the verified commands run again give the state every peer holds.
    /// </summary>
    [TestFixture]
    public class P2PDisconnectPredictedFillTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // g1's loop stops for `stall` frames from frame 60, and g1 leaves for good at frame 160; 400 frames follow.
        const int StallFrame = 60;
        const int LeaveFrame = 160;
        const int FramesAfter = 400;
        // SimulationConfig defaults the harness runs with, and the ticks past a player's newest continuous command every
        // peer predicts it for.
        const int MaxRollbackTicks = 50;
        const int PredictedTicks = MaxRollbackTicks + 1;
        // The verified ticks compared at the end, and the ticks before g1's last command the verified commands are run
        // again from.
        const int EndTicksCompared = 20;
        const int RunAgainFrom = 60;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);

        // Runs kept for the tests that read the same form.
        static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>();

        static readonly Regex PredictionMismatch = new Regex(@"PredictionMismatch: tick=(\d+), player=(\d+)");

        // Information and above: clamped rollbacks, full state requests, the watchdog's activations and prediction
        // mismatches.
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
            foreach (var field in new[] { InputBufferField, SnapshotsField, LastResyncResponseTimeField, LastCorrectiveResetMsField })
                Assert.IsNotNull(field, "a reflected field is missing");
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

        KlothoTestHarness Start(InfoLog log, int peers, int quorumMissDropTicks)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            var h = new KlothoTestHarness(log);
            h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = quorumMissDropTicks });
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

        // A continuous command each pre-tick, numbered from `firstSeq`.
        static void SendInputs(TestPeer peer, int firstSeq)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                c.Seq = firstSeq + n++;
                peer.Engine.InputCommand(c);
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
            return "?" + command.CommandTypeId;
        }

        // TestSimulation's deterministic state step for one command.
        static long Fold(long state, int commandTypeId, int playerId)
        {
            long commandHash = (long)commandTypeId * 31 + playerId * 97;
            return state * 6364136223846793005L + commandHash + 1442695040888963407L;
        }

        // Per live peer: the commands each tick last ran with, and the command each of them was verified with.
        sealed class Track
        {
            public readonly Dictionary<int, List<(int type, int player)>> Ran = new Dictionary<int, List<(int, int)>>();
            public readonly Dictionary<int, Dictionary<int, int>> Verified = new Dictionary<int, Dictionary<int, int>>();
            public readonly Dictionary<int, string> VerifiedForG1 = new Dictionary<int, string>();
        }

        // ── A run ──

        sealed class Run
        {
            public string Form;
            public int DisconnectsHeard, Activations, Desyncs, ClampedRollbacks, FullStateRequests, EndTicksDiffering, EndTicksCompared;
            public int VerifiedAtTheEnd;
            // g1's last command the host verified (R) and the host's tick when it learned of the drop (A).
            public int R = int.MinValue, A = int.MinValue;
            public int NewestSeq = int.MinValue;
            public int TicksRunOtherThanVerified, PeersRunAgainDiffering, PeersNotRunAgain;
            // Guests told of the drop, the slots of g1 in [verified + 1, A] a guest did not hold yet when told, and the
            // mismatches of a prediction of g1 below A, past R, logged after the first guest was told.
            public int GuestsTold, SlotsMissingWhenTold, MismatchesBelowTheDrop;
            public string FirstRunOtherThanVerified;
            public Dictionary<int, string> HostVerifiedForG1;

            public override string ToString()
                => $"[{Form}] disconnects heard {DisconnectsHeard} watchdog activations {Activations} R {R} A {A} (A - R {A - R}) " +
                   $"desyncs {Desyncs} clamped rollbacks {ClampedRollbacks} full state requests {FullStateRequests} " +
                   $"end ticks differing {EndTicksDiffering} of {EndTicksCompared} verified at the end {VerifiedAtTheEnd} " +
                   $"ticks run other than verified {TicksRunOtherThanVerified} (first {FirstRunOtherThanVerified}) " +
                   $"peers whose verified commands run again differ {PeersRunAgainDiffering} peers not run again {PeersNotRunAgain} " +
                   $"guests told {GuestsTold} slots missing when told {SlotsMissingWhenTold} " +
                   $"mismatches below the drop {MismatchesBelowTheDrop}";
        }

        static string FormKey(int after, int quorumMissDropTicks, int peers, int link, bool floor, int stall, bool inPoll, int rollbackWhenTold)
            => $"drop {after} frames after the leave watchdog {quorumMissDropTicks} peers {peers} link {link} " +
               $"{(floor ? "floor" : "round trip")} stall {stall} drop {(inPoll ? "in the host's poll" : "between frames")} " +
               $"rollback when told {rollbackWhenTold}";

        // `peers` (host included). g1 on a link of `link` frames, the other guests on 2. With a round trip every peer runs
        // at the extra delay of g1's round trip; on the floor no extra delay is pushed. g1's loop stops for `stall` frames
        // from frame 60, it leaves for good at frame 160, and the host's transport drops it `after` frames later — between
        // frames, or in the host's next poll as a transport reports it (`inPoll`). With `rollbackWhenTold`, each guest
        // asks for a rollback that many ticks back as it is told of the drop.
        Run RunAForm(int after, int quorumMissDropTicks, int peers, int link, bool floor, int stall,
            bool inPoll = false, int rollbackWhenTold = 0)
        {
            string key = FormKey(after, quorumMissDropTicks, peers, link, floor, stall, inPoll, rollbackWhenTold);
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            var log = new InfoLog();
            _h = Start(log, peers, quorumMissDropTicks);
            var run = new Run { Form = key };
            var host = _h.Host;
            var g1 = _h.Guests[0];
            var all = _h.AllPeers.ToList();
            var live = all.Where(p => p != g1).ToList();
            for (int i = 0; i < all.Count; i++)
                SendInputs(all[i], (i + 1) * 100000);
            host.Transport.DeferPeerDisconnected = inPoll;
            int logWhenFirstTold = -1;

            bool left = false;
            foreach (var peer in live)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => { if (left) run.Desyncs++; };
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            g1.Transport.LinkLatencyFrames = link;
            for (int i = 1; i < _h.Guests.Count; i++)
                _h.Guests[i].Transport.LinkLatencyFrames = 2;
            if (!floor)
                foreach (var peer in all)
                    peer.Engine.ApplyExtraDelay(RoundTripExtraDelay(link), ExtraDelaySource.DynamicPush);

            int g1Player = g1.LocalPlayerId;
            var tracks = new Dictionary<TestPeer, Track>();
            foreach (var peer in live)
            {
                var p = peer;
                var track = new Track();
                tracks[p] = track;
                var buffer = (InputBuffer)InputBufferField.GetValue(p.Engine);
                p.Simulation.OnTickCommands = (tick, commands) => track.Ran[tick] = commands.Select(c => (c.CommandTypeId, c.PlayerId)).ToList();
                p.Engine.OnFrameVerified += tick =>
                {
                    track.VerifiedForG1[tick] = Describe(buffer.GetCommand(tick, g1Player));
                    if (!track.Ran.TryGetValue(tick, out var ran))
                        return;
                    var verified = new Dictionary<int, int>();
                    foreach (var (_, player) in ran)
                    {
                        var command = buffer.GetCommand(tick, player);
                        if (command != null)
                            verified[player] = command.CommandTypeId;
                    }
                    track.Verified[tick] = verified;
                };
                p.NetworkService.OnPlayerDisconnected += player =>
                {
                    if (player.PlayerId != g1Player)
                        return;
                    run.DisconnectsHeard++;
                    if (p == host)
                    {
                        run.A = host.Engine.CurrentTick;
                        return;
                    }
                    run.GuestsTold++;
                    if (logWhenFirstTold < 0)
                        logWhenFirstTold = log.Messages.Count;
                    for (int t = p.Engine.LastVerifiedTick + 1; t <= run.A; t++)
                        if (buffer.GetCommand(t, g1Player) == null)
                            run.SlotsMissingWhenTold++;
                    if (rollbackWhenTold > 0)
                        p.Engine.RequestRollback(p.Engine.CurrentTick - rollbackWhenTold);
                };
            }

            for (int frame = 1; frame <= LeaveFrame + FramesAfter; frame++)
            {
                if (frame == LeaveFrame)
                {
                    left = true;
                    log.Messages.Clear();
                }
                if (frame == LeaveFrame + after)
                    _h.DisconnectPeer(g1);
                if (frame >= LeaveFrame || (frame >= StallFrame && frame < StallFrame + stall))
                    _h.TickExcept(g1);
                else
                    _h.Tick();
                AgeTheHostsWallClockCooldowns(host);
            }

            run.Activations = log.Count("Activated quorum-miss watchdog");
            run.ClampedRollbacks = log.Count("[Rollback] clamped");
            run.FullStateRequests = log.Count("Full state request: currentTick");

            // R: the first tick of g1's newest command the host verified.
            run.HostVerifiedForG1 = tracks[host].VerifiedForG1;
            foreach (var tick in run.HostVerifiedForG1.Keys.OrderBy(t => t))
            {
                string held = run.HostVerifiedForG1[tick];
                if (held.Length > 1 && held[0] == 'C')
                {
                    int seq = int.Parse(held.Substring(1));
                    if (seq > run.NewestSeq)
                    {
                        run.NewestSeq = seq;
                        run.R = tick;
                    }
                }
            }

            if (logWhenFirstTold >= 0)
                foreach (var message in log.Messages.Skip(logWhenFirstTold))
                {
                    var match = PredictionMismatch.Match(message);
                    if (!match.Success || int.Parse(match.Groups[2].Value) != g1Player)
                        continue;
                    int tick = int.Parse(match.Groups[1].Value);
                    if (tick > run.R && tick < run.A)
                        run.MismatchesBelowTheDrop++;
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

            // Each live peer: the ticks from RunAgainFrom ticks before g1's last command up to the end it ran with a command
            // for g1 other than the one it verified, and the verified commands run again from the state it held there.
            if (run.R != int.MinValue)
            {
                int from = run.R - RunAgainFrom;
                foreach (var p in live)
                {
                    var track = tracks[p];
                    var states = States(p);
                    bool runAgain = states.TryGetValue(from, out long state) && states.ContainsKey(upTo);
                    for (int tick = from; tick < upTo; tick++)
                    {
                        if (!track.Ran.TryGetValue(tick, out var ran) || !track.Verified.TryGetValue(tick, out var verified))
                        {
                            runAgain = false;
                            continue;
                        }
                        foreach (var (type, player) in ran)
                        {
                            int verifiedType = verified.TryGetValue(player, out int v) ? v : type;
                            if (player == g1Player && verifiedType != type)
                            {
                                run.TicksRunOtherThanVerified++;
                                run.FirstRunOtherThanVerified ??= $"p{p.LocalPlayerId} at tick {tick} (R + {tick - run.R})";
                            }
                            state = Fold(state, verifiedType, player);
                        }
                    }
                    if (!runAgain)
                        run.PeersNotRunAgain++;
                    else if (state != states[upTo])
                        run.PeersRunAgainDiffering++;
                }
            }

            Runs[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        // Every live peer heard of the drop, the host verified a command of g1 and learned of the drop past it, and every
        // live peer verified past that with states to compare.
        static void AssertTheDropWasHeard(Run run)
        {
            Assert.AreNotEqual(int.MinValue, run.A, $"precondition: the host learned of g1's drop {run}");
            Assert.AreNotEqual(int.MinValue, run.R, $"precondition: the host verified a command of g1 {run}");
            Assert.Greater(run.VerifiedAtTheEnd, run.A, $"precondition: every live peer verified past the drop {run}");
            Assert.Greater(run.EndTicksCompared, 0, $"precondition: verified ticks to compare at the end {run}");
        }

        // No live peer reports a desync, clamps a rollback or asks for a full state after the leave, and the states at the
        // end are the same.
        static void AssertNoPeerIsLeftBehindItsWindow(Run run)
        {
            Assert.AreEqual(0, run.Desyncs, $"desyncs after the leave {run}");
            Assert.AreEqual(0, run.ClampedRollbacks, $"rollbacks clamped to the window after the leave {run}");
            Assert.AreEqual(0, run.FullStateRequests, $"full state requests after the leave {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"verified ticks the live peers hold different states for at the end {run}");
        }

        static IEnumerable<TestCaseData> Forms()
        {
            foreach (bool floor in new[] { true, false })
                foreach (int link in new[] { 1, 8, 15 })
                    foreach (int peers in new[] { 3, 4 })
                        foreach (int stall in new[] { 0, 30 })
                            yield return new TestCaseData(peers, link, floor, stall);
        }

        static IEnumerable<TestCaseData> RollbackWhenToldForms()
        {
            foreach (int depth in new[] { 20, 45 })
                foreach (bool floor in new[] { true, false })
                    foreach (int link in new[] { 1, 15 })
                        foreach (int peers in new[] { 3, 4 })
                            yield return new TestCaseData(depth, peers, link, floor);
        }

        static IEnumerable<TestCaseData> ToldForms()
        {
            foreach (int after in new[] { 60, 200 })
                foreach (bool inPoll in new[] { false, true })
                    foreach (bool floor in new[] { true, false })
                        foreach (int link in new[] { 1, 15 })
                            yield return new TestCaseData(after, inPoll, link, floor);
        }

        static IEnumerable<TestCaseData> LateDropForms()
        {
            foreach (bool floor in new[] { true, false })
                foreach (int link in new[] { 1, 15 })
                    yield return new TestCaseData(3, link, floor);
        }

        // T1 — the transport drops g1 a second and a half after it left: the fill takes no live peer back past its window.
        [TestCaseSource(nameof(Forms))]
        public void ADropHeardAfterTheLeave_LeavesNoPeerBehindItsWindow(int peers, int link, bool floor, int stall)
        {
            var run = RunAForm(60, 0, peers, link, floor, stall);
            AssertTheDropWasHeard(run);
            Assert.AreEqual(0, run.Activations, $"precondition: the watchdog is off {run}");
            AssertNoPeerIsLeftBehindItsWindow(run);
        }

        // T2 — the transport drops g1 five seconds after it left, past every peer's rollback window: every live peer
        // verifies the commands it ran, and those run again give the state it holds.
        [TestCaseSource(nameof(LateDropForms))]
        public void ADropHeardPastEveryWindow_VerifiesTheCommandsEveryPeerRan(int peers, int link, bool floor)
        {
            var run = RunAForm(200, 0, peers, link, floor, 0);
            AssertTheDropWasHeard(run);
            Assert.AreEqual(0, run.Activations, $"precondition: the watchdog is off {run}");
            Assert.AreEqual(0, run.PeersNotRunAgain, $"precondition: every live peer's verified commands can be run again {run}");
            AssertNoPeerIsLeftBehindItsWindow(run);
            Assert.AreEqual(0, run.TicksRunOtherThanVerified, $"ticks a live peer ran with a command of g1 other than the verified one {run}");
            Assert.AreEqual(0, run.PeersRunAgainDiffering, $"live peers whose verified commands run again give another state {run}");
        }

        // T3 — the host verifies for g1 the prediction up to the tick it learned of the drop: g1's last command up to
        // MaxRollbackTicks + 1 ticks past it, and the empty command beyond.
        [TestCaseSource(nameof(LateDropForms))]
        public void TheFillUpToTheDrop_IsThePrediction(int peers, int link, bool floor)
        {
            var run = RunAForm(200, 0, peers, link, floor, 0);
            AssertTheDropWasHeard(run);
            Assert.Greater(run.A - run.R, PredictedTicks, $"precondition: the drop is past the end of the prediction {run}");
            int checkedTicks = 0;
            for (int t = run.R + 1; t <= run.A; t++)
            {
                Assert.IsTrue(run.HostVerifiedForG1.TryGetValue(t, out var held), $"the host verified tick {t} {run}");
                string predicted = t - run.R <= PredictedTicks ? "C" + run.NewestSeq : "E";
                Assert.AreEqual(predicted, held, $"g1's verified command at tick {t} (R + {t - run.R}) {run}");
                checkedTicks++;
            }
            Assert.Greater(checkedTicks, PredictedTicks, $"precondition: ticks checked {run}");
        }

        // T4 — the watchdog on (the default): it presumes g1 dropped before the transport does, and nothing changes.
        [TestCaseSource(nameof(Forms))]
        public void ADropHeardAfterTheWatchdog_LeavesNoPeerBehindItsWindow(int peers, int link, bool floor, int stall)
        {
            var run = RunAForm(200, 20, peers, link, floor, stall);
            AssertTheDropWasHeard(run);
            Assert.Greater(run.Activations, 0, $"precondition: the watchdog presumed g1 dropped {run}");
            AssertNoPeerIsLeftBehindItsWindow(run);
        }

        // A guest told of the drop holds the fill below it: a rollback a guest takes as it is told does not run g1's
        // slots below the drop on the empty command, so no prediction of them meets the host's fill as a mismatch.
        [TestCaseSource(nameof(RollbackWhenToldForms))]
        public void ARollbackAsAGuestIsTold_RunsNoSlotBelowTheDropEmpty(int depth, int peers, int link, bool floor)
        {
            var run = RunAForm(60, 0, peers, link, floor, 0, rollbackWhenTold: depth);
            AssertTheDropWasHeard(run);
            Assert.AreEqual(peers - 2, run.GuestsTold, $"precondition: every live guest was told of the drop {run}");
            Assert.AreEqual(0, run.MismatchesBelowTheDrop, $"predictions of g1 below the drop that met the fill as a mismatch {run}");
            AssertNoPeerIsLeftBehindItsWindow(run);
        }

        // The host tells the guests of the drop after the first fill of g1's slots: a guest told holds g1's commands
        // for every slot it has not verified up to the tick the host learned of the drop.
        [TestCaseSource(nameof(ToldForms))]
        public void AGuestToldOfTheDrop_HoldsTheFillBelowIt(int after, bool inPoll, int link, bool floor)
        {
            var run = RunAForm(after, 0, 3, link, floor, 0, inPoll);
            AssertTheDropWasHeard(run);
            Assert.AreEqual(1, run.GuestsTold, $"precondition: the live guest was told of the drop {run}");
            Assert.AreEqual(0, run.SlotsMissingWhenTold, $"slots of g1 up to the drop a guest did not hold when told {run}");
        }
    }
}
