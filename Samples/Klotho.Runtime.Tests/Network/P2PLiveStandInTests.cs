using System;
using System.Collections;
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
    /// A peer-to-peer host stands in for a live player with unsealed empty commands: while a guest that resynced or
    /// reconnected within the session is held up before it applies the full state, and once the quorum-miss watchdog
    /// presumes a player dropped. A command of that player on such a tick replaces the stand-in on every peer, even
    /// below the verified tick, and the peers compare the sync hash of a tick they run again at different frames. A tick
    /// has one writer: the host stands in for a resyncing guest below its join tick only, a guest that reconnected
    /// sends its own commands past the host's stand-ins, and the watchdog presumes no drop of a player whose commands
    /// still arrive and releases one whose command lands on a stand-in. No peer reports a desync, and no peer rolls back
    /// to a tick it has verified.
    /// </summary>
    [TestFixture]
    public class P2PLiveStandInTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const int FramesAfter = 400;
        // SimulationConfig defaults the harness runs with.
        const int InputDelay = 4;
        const int QuorumMissDropTicks = 20;
        const int MaxRollbackTicks = 50;
        const int QuorumMissMarginTicks = 12;
        // The plan's bounds: the host's verified tick behind its current tick at the end, the ticks compared at the end,
        // g1 behind the host at the end, and the lead of a reconnect's first own tick over its current tick past which
        // the commands start at the current tick.
        const int MostHostLag = 40;
        const int EndTicksCompared = 10;
        const int MostEndLag = 20;
        const int FirstOwnTickLeadCap = MaxRollbackTicks + 10;

        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly FieldInfo IsInSessionResyncField = typeof(LateJoinCatchupInfo).GetField("IsInSessionResync");
        static readonly FieldInfo PrefillEndField = typeof(KlothoEngine).GetField("_lateJoinPrefillEndTick", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly MethodInfo NoteCommandHeardMethod = typeof(KlothoNetworkService).GetMethod("NoteCommandHeard", Priv);
        static readonly MethodInfo CheckQuorumMissMethod = typeof(KlothoNetworkService).GetMethod("CheckQuorumMissPresumedDrop", Priv);
        static readonly MethodInfo InjectCatchupMethod = typeof(KlothoNetworkService).GetMethod("InjectCatchupPlayerInputs", Priv);
        static readonly MethodInfo CompleteInSessionReconnectMethod = typeof(KlothoNetworkService).GetMethod("CompleteInSessionReconnect", Priv);

        // Runs kept for the tests that read the same form.
        static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>();

        // Information and above: the watchdog's activations and releases.
        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
            public int Count(string substring) => Messages.Count(m => m.Contains(substring));
        }

        InfoLog _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        int _seqBase;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { LastTransportReconnectField, LastResyncResponseTimeField, LastCorrectiveResetMsField,
                         LastResyncFailureReportMsField, SnapshotsField, LateJoinCatchupsField, TransportField, ServiceLoggerField })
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
        }

        // The extra delay a link measured at the accept gives every peer: its round trip, clamped to half the rollback window.
        static int RoundTripExtraDelay(int link) => Math.Min(2 * link + 2, 25);

        void Start(int peers)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 120 });
            _h.CreateHost(4);
            for (int i = 1; i < peers; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Messages.Clear();
            _seqBase = 0;
        }

        // Each pre-tick while `on` holds: A and B in turn ("alt") or nothing ("none").
        void SendInputs(TestPeer peer, string mode, Func<bool> on)
        {
            if (mode == "none")
                return;
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                if (!on())
                    return;
                CommandBase command;
                if (n % 2 == 0)
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = baseSeq + n;
                    command = a;
                }
                else
                {
                    var b = CommandPool.Get<ColdReconnectBCommand>();
                    b.Seq = baseSeq + n;
                    command = b;
                }
                n++;
                peer.Engine.InputCommand(command);
            };
        }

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

        void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!_h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

        static bool IsRealCommandOf(ICommand command, int playerId)
            => command.PlayerId == playerId && (command is ColdReconnectACommand || command is ColdReconnectBCommand);

        // ── A run ──

        sealed class Run
        {
            public string Form;
            public int Link;
            public int Desyncs, RollbacksBelowVerified, EndTicksDiffering;
            public int HostLag, EndLag;
            public int Activations, Releases;
            public int ServedHostTick = int.MinValue, ApplyFrame = -1, HostTickAtTheApply = int.MinValue, G1TickAtTheApply = int.MinValue;
            public int JoinTick = int.MinValue;
            public int G1CommandsRunAfterTheEvent;
            public int LagOverTheThresholdMost = int.MinValue;

            public bool Latched => Activations > Releases;

            public override string ToString()
                => $"[{Form}] desync {Desyncs} rollbacks below verified {RollbacksBelowVerified} end ticks differing {EndTicksDiffering} " +
                   $"host lag {HostLag} end lag {EndLag} watchdog activations {Activations} releases {Releases} " +
                   $"served at host tick {ServedHostTick} join tick {JoinTick} applied at frame {ApplyFrame} host tick at the apply {HostTickAtTheApply} " +
                   $"g1 tick at the apply {G1TickAtTheApply} g1 commands run after the event {G1CommandsRunAfterTheEvent} " +
                   $"host lag over the watchdog's threshold after the resume {LagOverTheThresholdMost}";
        }

        static string FormKey(int peers, int link, string ev, int stall, int hold, string inputs, bool floor, int inputsFrom)
            => $"peers {peers} link {link} {ev}{(ev == "reconnect" ? $" hold {hold}" : "")} stall {stall} {inputs} " +
               $"{(floor ? "floor" : "round trip")}{(inputsFrom > 0 ? $" inputs from frame {inputsFrom}" : "")}";

        // `peers` (host included), g1 on a link of `link` frames. With a round trip every peer runs at the extra delay of
        // g1's round trip; on the floor no extra delay is pushed. Inputs `inputs` from frame `inputsFrom`. At frame 120 g1
        // asks for a resync ("resync"), drops for `hold` frames and comes back within the session ("reconnect"), the host
        // resets the match ("reset"), g1's loop stops with no full state ("stall"), or nothing happens ("none"). With a
        // resync or a reconnect g1's loop stops for `stall` frames from the frame the host serves its request; with a
        // reset or a stall, from frame 120. 400 frames follow.
        Run RunAForm(int peers, int link, string ev, int stall, int hold = 0, string inputs = "alt", bool floor = false, int inputsFrom = 0)
        {
            string key = FormKey(peers, link, ev, stall, hold, inputs, floor, inputsFrom);
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            Start(peers);
            var run = new Run { Form = key, Link = link };
            int frame = 0;
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, inputs, () => frame >= inputsFrom);

            var all = _h.AllPeers.ToList();
            int g1Player = G1.LocalPlayerId;
            bool afterEvent = false;
            var verifiedAtTheFrameEnd = new Dictionary<TestPeer, int>();
            foreach (var peer in all)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                if (p != G1)
                {
                    p.Engine.OnRollbackExecuted += (from, to) =>
                    {
                        if (verifiedAtTheFrameEnd.TryGetValue(p, out int verified) && to <= verified)
                            run.RollbacksBelowVerified++;
                    };
                }
            }
            Host.Simulation.OnTickCommands = (tick, commands) =>
            {
                if (frame <= EventFrame || frame < inputsFrom)
                    return;
                foreach (var command in commands)
                {
                    if (IsRealCommandOf(command, g1Player))
                    {
                        run.G1CommandsRunAfterTheEvent++;
                        return;
                    }
                }
            };

            G1.Transport.LinkLatencyFrames = link;
            int extraDelay = floor ? 0 : RoundTripExtraDelay(link);
            if (!floor)
            {
                foreach (var peer in all)
                    peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
                // The harness's reconnect accept measures no round trip; a real one gives back the same value.
                G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            }

            int stallLeft = 0;
            bool served = false;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || !afterEvent || peerId != G1.Transport.LocalPeerId || (ev != "resync" && ev != "reconnect"))
                    return;
                served = true;
                run.ServedHostTick = Host.Engine.CurrentTick;
                run.JoinTick = run.ServedHostTick + InputDelay + extraDelay;
                stallLeft = stall;
            };
            G1.Engine.OnResyncCompleted += t => { if (afterEvent && run.ApplyFrame < 0 && ev != "reset") run.ApplyFrame = frame; };
            G1.Engine.OnMatchReset += r => { if (afterEvent && run.ApplyFrame < 0 && ev == "reset") run.ApplyFrame = frame; };

            int resumed = -1;
            bool sawTheStall = false;
            int total = EventFrame + FramesAfter;
            for (frame = 1; frame <= total; frame++)
            {
                if (frame == EventFrame)
                {
                    afterEvent = true;
                    if (ev == "resync")
                        RequestResyncMethod.Invoke(G1.Engine, null);
                    else if (ev == "reconnect")
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                    else if (ev == "reset")
                    {
                        CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.Engine.CurrentTick });
                        stallLeft = stall;
                    }
                    else if (ev == "stall")
                        stallLeft = stall;
                }
                if (ev == "reconnect" && frame == EventFrame + hold)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);

                bool stalled = stallLeft > 0;
                if (stalled)
                {
                    stallLeft--;
                    _h.TickExcept(G1);
                }
                else
                    _h.Tick();
                RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();

                foreach (var p in all)
                    verifiedAtTheFrameEnd[p] = p.Engine.LastVerifiedTick;
                if (run.ApplyFrame == frame)
                {
                    run.HostTickAtTheApply = Host.Engine.CurrentTick;
                    run.G1TickAtTheApply = G1.Engine.CurrentTick;
                }
                if (stalled)
                    sawTheStall = true;
                else if (sawTheStall && resumed < 0)
                    resumed = frame;
                if (resumed >= 0 && frame > resumed)
                {
                    int threshold = Math.Max(QuorumMissDropTicks, Math.Min(InputDelay + Host.Engine.RecommendedExtraDelay + QuorumMissMarginTicks, MaxRollbackTicks));
                    run.LagOverTheThresholdMost = Math.Max(run.LagOverTheThresholdMost, Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick - threshold);
                }
            }

            int upTo = all.Min(p => p.Engine.LastVerifiedTick);
            for (int t = upTo - EndTicksCompared; t <= upTo; t++)
            {
                long? first = null;
                bool differ = false;
                foreach (var p in all)
                {
                    if (!States(p).TryGetValue(t, out long state))
                    {
                        differ = true;
                        break;
                    }
                    if (first == null)
                        first = state;
                    else if (first.Value != state)
                        differ = true;
                }
                if (differ)
                    run.EndTicksDiffering++;
            }
            run.HostLag = Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick;
            run.EndLag = Host.Engine.CurrentTick - G1.Engine.CurrentTick;
            run.Activations = _log.Count("[PresumedDrop] Activated");
            run.Releases = _log.Count("[PresumedDrop] False positive");

            Runs[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        // No desync, no peer back to a tick it has verified, the same state on every peer at the end, and the host's verified
        // chain keeps up.
        static void AssertOneWriterPerTick(Run run)
        {
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the host and the other guests to a tick they had verified {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.LessOrEqual(run.HostLag, MostHostLag, $"the host's verified tick behind its current tick at the end {run}");
        }

        // A hold-up the host stands in over: the host's tick reached the join tick before g1's marker could reach it, a
        // link after g1 applied the state, and g1's commands ran after it. A hold-up shorter than g1's delay is a
        // regression form with no precondition.
        static void AssertTheHostStoodInPastTheJoinTick(Run run, int stall)
        {
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.Greater(run.G1CommandsRunAfterTheEvent, 0, $"precondition: g1's commands ran after the event {run}");
            if (stall + run.Link > InputDelay + RoundTripExtraDelay(run.Link))
                Assert.GreaterOrEqual(run.HostTickAtTheApply + run.Link, run.JoinTick, $"precondition: the host's tick reached the join tick before g1's marker could reach it {run}");
        }

        // ── ① A guest held up before it applies the full state of an in-session resync or reconnect ──

        static IEnumerable<TestCaseData> HeldUpResyncs()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12, 15 })
                    foreach (int stall in new[] { 10, 20, 40 })
                        yield return new TestCaseData(peers, link, stall);
        }

        static IEnumerable<TestCaseData> HeldUpReconnects()
        {
            foreach (int peers in new[] { 3, 4 })
            {
                foreach (int link in new[] { 1, 4 })
                    foreach (int stall in new[] { 10, 20, 40 })
                        yield return new TestCaseData(peers, link, stall);
                foreach (int link in new[] { 8, 12, 15 })
                    yield return new TestCaseData(peers, link, 10);
            }
        }

        // T1 — the host stands in for a resyncing guest below its join tick: no peer runs a tick on the host's stand-in and
        // then on the guest's command.
        [TestCaseSource(nameof(HeldUpResyncs))]
        public void AGuestHeldUpBeforeItAppliesItsResync_LeavesNoDesync(int peers, int link, int stall)
        {
            var run = RunAForm(peers, link, "resync", stall);
            AssertTheHostStoodInPastTheJoinTick(run, stall);
            AssertOneWriterPerTick(run);
        }

        // T2 — a guest that reconnected within the session sends its own commands past the host's stand-ins.
        [TestCaseSource(nameof(HeldUpReconnects))]
        public void AGuestHeldUpBeforeItAppliesItsReconnect_LeavesNoDesync(int peers, int link, int stall)
        {
            var run = RunAForm(peers, link, "reconnect", stall, hold: 2);
            AssertTheHostStoodInPastTheJoinTick(run, stall);
            AssertOneWriterPerTick(run);
        }

        // ── ② The quorum-miss watchdog and a player that still sends ──

        static IEnumerable<TestCaseData> FloorFormsFrom300()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12, 15 })
                    foreach (var (ev, stall) in new[] { ("stall", 10), ("stall", 20), ("resync", 10) })
                        yield return new TestCaseData(peers, link, ev, stall);
        }

        // T3 — a pause with no full state on the floor, inputs from frame 300: the watchdog neither races the player's
        // commands nor stays latched.
        [TestCaseSource(nameof(FloorFormsFrom300))]
        public void APauseOnTheFloor_LeavesNoDesync_AndNoLatchedWatchdog(int peers, int link, string ev, int stall)
        {
            var run = RunAForm(peers, link, ev, stall, floor: true, inputsFrom: 300);
            Assert.Greater(run.G1CommandsRunAfterTheEvent, 0, $"precondition: g1's commands ran after the inputs started {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the host and the other guests to a tick they had verified {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.IsFalse(run.Latched, $"the watchdog latched at the end {run}");
        }

        // T4 — a player that falls behind past the watchdog's threshold while its commands keep arriving is not presumed
        // dropped.
        [Test]
        public void APlayerBehindOnALongLink_IsNotPresumedDropped([Values(3, 4)] int peers, [Values(12, 15)] int link)
        {
            var run = RunAForm(peers, link, "stall", 10, floor: true, inputsFrom: 300);
            Assert.GreaterOrEqual(run.LagOverTheThresholdMost, 0, $"precondition: the host's lag reached the watchdog's threshold after g1 resumed {run}");
            Assert.AreEqual(0, run.Activations, $"watchdog activations {run}");
        }

        // T5 — a player silent past the watchdog's gate is presumed dropped and released once its commands land on the
        // host's stand-ins.
        [Test]
        public void APlayerSilentPastTheGate_IsReleasedOnceItsCommandsArrive([Values(3, 4)] int peers, [Values(8, 12, 15)] int link)
        {
            var run = RunAForm(peers, link, "stall", 80, floor: true);
            Assert.Greater(run.Activations, 0, $"precondition: the watchdog presumed g1 dropped {run}");
            Assert.IsFalse(run.Latched, $"the watchdog latched at the end {run}");
        }

        static IEnumerable<TestCaseData> ShortPauses()
        {
            foreach (int peers in new[] { 2, 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12 })
                    foreach (int stall in new[] { 20, 30, 40 })
                        yield return new TestCaseData(peers, link, stall, false);
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12 })
                    foreach (int stall in new[] { 20, 40 })
                        yield return new TestCaseData(peers, link, stall, true);
        }

        // T6 — a pause with no full state shorter than the silence gate: the watchdog does not fire.
        [TestCaseSource(nameof(ShortPauses))]
        public void APauseShorterThanTheGate_LeavesNoDesync_AndNoPresumedDrop(int peers, int link, int stall, bool floor)
        {
            var run = RunAForm(peers, link, "stall", stall, floor: floor);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.Activations, $"watchdog activations {run}");
        }

        // ── Regressions ──

        static IEnumerable<TestCaseData> FullStatesWithNoHoldUp()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12, 15 })
                    foreach (var (ev, hold) in new[] { ("resync", 0), ("reconnect", 2) })
                        yield return new TestCaseData(peers, link, ev, 0, hold);
            foreach (int peers in new[] { 3, 4 })
                yield return new TestCaseData(peers, 1, "reset", 20, 0);
        }

        // T7 — a resync or a reconnect with no hold-up, and a corrective reset applied late.
        [TestCaseSource(nameof(FullStatesWithNoHoldUp))]
        public void AFullStateWithNoHoldUp_AndALateCorrectiveReset_LeaveNoDesync(int peers, int link, string ev, int stall, int hold)
        {
            var run = RunAForm(peers, link, ev, stall, hold);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            AssertOneWriterPerTick(run);
        }

        static IEnumerable<TestCaseData> NoInputs()
        {
            foreach (int peers in new[] { 2, 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12 })
                    foreach (var ev in new[] { "resync", "reset" })
                        yield return new TestCaseData(peers, link, ev);
        }

        // T8 — with no inputs.
        [TestCaseSource(nameof(NoInputs))]
        public void NoInputs_AResyncAndAResetLeaveNoDesync(int peers, int link, string ev)
        {
            var run = RunAForm(peers, link, ev, 0, inputs: "none");
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.LessOrEqual(run.HostLag, MostHostLag, $"the host's verified tick behind its current tick at the end {run}");
        }

        // T9 — a reconnect held up past the rollback window: its commands start at the current tick, and the match ends
        // with the same state on every peer and g1 caught up.
        [Test]
        public void AReconnectHeldUpPastTheRollbackWindow_EndsWithTheSameState([Values(3, 4)] int peers, [Values(1, 4, 8, 12)] int link, [Values(120, 200)] int stall)
        {
            var run = RunAForm(peers, link, "reconnect", stall, hold: 2);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.Greater(run.HostTickAtTheApply - run.G1TickAtTheApply, FirstOwnTickLeadCap, $"precondition: g1 applied the state further behind the host than the cap {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.LessOrEqual(run.EndLag, MostEndLag, $"g1 behind the host at the end {run}");
        }

        // T10 — a reconnect on a long link: the host's stand-ins still in flight when g1's marker leaves can reach g1's
        // first own ticks; the match still ends with the same state on every peer.
        [Test]
        public void AReconnectOnALongLink_EndsWithTheSameState([Values(3, 4)] int peers, [Values(8, 12, 15)] int link, [Values(20, 40)] int stall)
        {
            var run = RunAForm(peers, link, "reconnect", stall, hold: 2);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.LessOrEqual(run.EndLag, MostEndLag, $"g1 behind the host at the end {run}");
        }

        static IEnumerable<TestCaseData> SilentPlayers()
        {
            foreach (int peers in new[] { 2, 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12 })
                    yield return new TestCaseData(peers, link, false);
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12, 15 })
                    yield return new TestCaseData(peers, link, true);
        }

        // T11 — a player that falls silent for good is presumed dropped, and the host's verified chain keeps up.
        [TestCaseSource(nameof(SilentPlayers))]
        public void ASilentPlayer_IsPresumedDropped_AndTheHostKeepsVerifying(int peers, int link, bool floor)
        {
            var run = RunAForm(peers, link, "stall", 400, floor: floor);
            Assert.Greater(run.Activations, 0, $"watchdog activations {run}");
            Assert.LessOrEqual(run.HostLag, MostHostLag, $"the host's verified tick behind its current tick at the end {run}");
        }

        // T13 — a player whose connection drops is stood in for as before, and the other peers keep verifying.
        [Test]
        public void ADisconnectedPlayer_IsStoodInFor_AndThePeersKeepVerifying([Values(2, 3)] int peers, [Values(1, 8)] int link)
        {
            Start(peers);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt", () => true);
            G1.Transport.LinkLatencyFrames = link;
            int desyncs = 0;
            foreach (var peer in _h.AllPeers)
                peer.Engine.OnDesyncDetected += (l, r) => desyncs++;
            for (int frame = 1; frame <= EventFrame; frame++)
            {
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
            }
            int g1Player = G1.LocalPlayerId;
            int checkedUpTo = Host.Engine.LastVerifiedTick;
            G1.Transport.Disconnect();
            LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
            for (int frame = 1; frame <= 200; frame++)
            {
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
                // The ticks the host verified this frame, while it still holds their inputs.
                for (int t = checkedUpTo + 1; t <= Host.Engine.LastVerifiedTick; t++)
                    Assert.IsTrue(Host.Engine.HasCommand(t, g1Player), $"the host holds no command of g1 at tick {t}");
                checkedUpTo = Math.Max(checkedUpTo, Host.Engine.LastVerifiedTick);
            }

            Assert.Greater(_h.GetDisconnectedPlayerCount(), 0, "precondition: the host took g1 as disconnected");
            Assert.LessOrEqual(Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick, MostHostLag, "the host's verified tick behind its current tick at the end");
            foreach (var guest in _h.Guests.Where(g => g != G1))
                Assert.LessOrEqual(Host.Engine.CurrentTick - guest.Engine.LastVerifiedTick, MostHostLag, $"p{guest.LocalPlayerId}'s verified tick behind the host at the end");
            Assert.AreEqual(0, desyncs, "desyncs");
        }

        // T14 — noting a command's arrival, the watchdog's silence gate, the stop of a resync's stand-in at its join tick,
        // and the first own tick of an in-session reconnect allocate nothing.
        [Test]
        public void TheSilenceGate_TheResyncStandInStop_AndTheFirstOwnTick_AllocateNothing()
        {
            foreach (var method in new[] { NoteCommandHeardMethod, CheckQuorumMissMethod, InjectCatchupMethod, CompleteInSessionReconnectMethod })
                Assert.IsNotNull(method, "a reflected method is missing");
            Assert.IsNotNull(IsInSessionResyncField, "a reflected field is missing");
            Assert.IsNotNull(PrefillEndField, "a reflected field is missing");
            Start(3);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt", () => true);
            for (int i = 0; i < 40; i++)
                _h.Tick();
            var g2 = _h.Guests[1];
            var hostService = Host.NetworkService;
            var noteHeard = (Action<int>)NoteCommandHeardMethod.CreateDelegate(typeof(Action<int>), hostService);
            var checkQuorumMiss = (Action)CheckQuorumMissMethod.CreateDelegate(typeof(Action), hostService);
            var injectCatchup = (Action)InjectCatchupMethod.CreateDelegate(typeof(Action), hostService);
            var completeReconnect = (Action)CompleteInSessionReconnectMethod.CreateDelegate(typeof(Action), g2.NetworkService);

            var hostTransport = TransportField.GetValue(hostService);
            var hostLogger = ServiceLoggerField.GetValue(hostService);
            var g2Transport = TransportField.GetValue(g2.NetworkService);
            var g2Logger = ServiceLoggerField.GetValue(g2.NetworkService);
            void Detach()
            {
                TransportField.SetValue(hostService, new FakeTransport());
                ServiceLoggerField.SetValue(hostService, null);
                TransportField.SetValue(g2.NetworkService, new FakeTransport());
                ServiceLoggerField.SetValue(g2.NetworkService, null);
            }
            void Attach()
            {
                TransportField.SetValue(hostService, hostTransport);
                ServiceLoggerField.SetValue(hostService, hostLogger);
                TransportField.SetValue(g2.NetworkService, g2Transport);
                ServiceLoggerField.SetValue(g2.NetworkService, g2Logger);
            }

            try
            {
                // Every peer runs, so every verified chain moves on and gives back the inputs of past ticks: the command and
                // dictionary pools are shared by the engines of this process, and a peer that runs ahead of the verified
                // chain does not clean its input buffer.
                bool TookAFirstOwnTickPastTheJoinTick()
                    => (int)PrefillEndField.GetValue(g2.Engine) > g2.Engine.CurrentTick + InputDelay + g2.Engine.RecommendedExtraDelay;
                // The other peers take the prefill of the pass before, which went out through the stand-in transport: it
                // goes again on g2's transport alone, as g2 already holds it (a duplicate arrival is not given back to the
                // pool). g2 runs on past it and holds a command of its own at its join tick (its current tick + delay), as
                // a guest that reconnected holds the host's stand-in there: its first own tick goes past it.
                var serializer = new MessageSerializer();
                void HoldTheJoinTick()
                {
                    Attach();
                    int delay = InputDelay + g2.Engine.RecommendedExtraDelay;
                    int prefillEnd = (int)PrefillEndField.GetValue(g2.Engine);
                    if (prefillEnd != int.MinValue)
                        for (int tick = prefillEnd - delay + 1; tick <= prefillEnd; tick++)
                        {
                            var command = new EmptyCommand(g2.LocalPlayerId, tick);
                            var data = new byte[command.GetSerializedSize()];
                            var writer = new SpanWriter(data);
                            command.Serialize(ref writer);
                            var message = new CommandMessage { Tick = tick, PlayerId = g2.LocalPlayerId, SenderTick = g2.Engine.CurrentTick, CommandData = data, CommandDataLength = writer.Position };
                            g2.Transport.Send(0, serializer.Serialize(message), DeliveryMethod.ReliableOrdered);
                        }
                    for (int i = 0; i < 2 * delay; i++)
                        _h.Tick();
                    g2.NetworkService.SendCommand(new EmptyCommand(g2.LocalPlayerId, g2.Engine.CurrentTick + InputDelay + g2.Engine.RecommendedExtraDelay));
                    Detach();
                }
                HoldTheJoinTick();
                completeReconnect();
                Assert.IsTrue(TookAFirstOwnTickPastTheJoinTick(), "precondition: g2 took a first own tick past its join tick");
                long firstOwnTickBytes = AllocProbe.SmallestWindow(completeReconnect, HoldTheJoinTick);
                Assert.IsTrue(TookAFirstOwnTickPastTheJoinTick(), "precondition: g2 took a first own tick past its join tick");
                Assert.AreEqual(Host.Engine.CurrentTick - 1, Host.Engine.LastVerifiedTick, 2 * (InputDelay + g2.Engine.RecommendedExtraDelay), "precondition: the host's verified chain kept up through the passes");
                Assert.AreEqual(0, firstOwnTickBytes, "bytes allocated taking the first own tick of an in-session reconnect");

                // g1's loop stops: the host runs past the watchdog's threshold. Each pass notes a command of g1's, as one
                // arriving, so the silence gate holds the watchdog. A resync of g2 whose join tick the host has run past.
                Attach();
                for (int i = 0; i < 30; i++)
                    _h.TickExcept(G1);
                int g1Player = G1.LocalPlayerId;
                Assert.GreaterOrEqual(Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick, QuorumMissDropTicks, "precondition: the host's lag reached the watchdog's threshold");
                Assert.IsFalse(Host.Engine.HasCommand(Host.Engine.LastVerifiedTick + 1, g1Player), "precondition: the host holds no command of g1 at the stall tick");
                var catchups = (IDictionary)LateJoinCatchupsField.GetValue(hostService);
                var resync = new LateJoinCatchupInfo
                {
                    PeerId = g2.Transport.LocalPeerId,
                    PlayerId = g2.LocalPlayerId,
                    LastSentTick = Host.Engine.CurrentTick - 20,
                    JoinTick = Host.Engine.CurrentTick - 10,
                    CatchupEndTick = int.MaxValue,
                    IsReconnect = true,
                };
                IsInSessionResyncField.SetValue(resync, true);
                catchups[g2.Transport.LocalPeerId] = resync;
                void Gate()
                {
                    for (int i = 0; i < 100; i++)
                    {
                        noteHeard(g1Player);
                        checkQuorumMiss();
                        injectCatchup();
                    }
                }
                Detach();
                Gate();
                long gateBytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 20; i++)
                        Gate();
                });
                Assert.AreEqual(0, _h.GetDisconnectedPlayerCount(), "precondition: the silence gate held the watchdog");
                Assert.AreEqual(0, gateBytes, "bytes allocated noting a command, gating the watchdog and stopping a resync's stand-in");
            }
            finally
            {
                Attach();
            }
        }
    }
}
