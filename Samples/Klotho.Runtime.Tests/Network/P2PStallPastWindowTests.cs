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
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest stands still past the rollback window — before it applies the full state of a resync or of
    /// an in-session reconnect, or with no full state at all — and comes back. The other peers ran on their prediction of
    /// it, so its commands reach them past the window: desyncs are reported and resyncs follow. What is kept is the
    /// recovery. The host answers a resync asked for inside its cooldown when the cooldown ends, so the guest does not
    /// stand at its own retry timeout, and a guest far behind the others follows them as after a full state, so it makes
    /// up the time it lost. Served the host's current tick past the commands it sent, the guest takes the ticks between as
    /// the host ran them. The desyncs end soon after the guest is back, every peer ends on one state, the watchdog lets
    /// the guest go, and the guest's own commands are the ones verified. A request the host holds is dropped when a
    /// corrective reset goes out, and with extra delays that differ between the peers no guest's window opens over and
    /// over. A peer that takes a full state while behind the others rolls back no further than the state's tick, so its
    /// verified ticks run on.
    /// </summary>
    [TestFixture]
    public class P2PStallPastWindowTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // The event comes at frame 120, and 1200 frames follow.
        const int EventFrame = 120;
        const int FramesAfter = 1200;
        // A frame of the harness, in ms, which the host's wall-clock cooldowns are aged by every frame.
        const long FrameMs = 25;
        // Recovery: the last desync this many frames after the guest is back at most, the guest standing at a resync
        // request this many frames at most, its lag below this many ticks, and this many resyncs of it at most.
        const int LastDesyncFrames = 300;
        const int MostFramesRequested = 100;
        const int MostEndLag = 30;
        const int MostResyncs = 2;
        // The verified ticks compared at the end, and those of which the guest's own command must be verified.
        const int EndTicksCompared = 11;
        const int OwnTicksCompared = 50;
        const int LeastOwnTicks = 40;
        // The most times a guest's follow window may open in a run with no stall.
        const int MostWindowOpens = 2;
        // The most ticks a peer's verified tick may stand behind its current tick at the end.
        const int MostVerifiedLag = 50;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo ResyncStateField = typeof(KlothoEngine).GetField("_resyncState", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo DeferredFullStateRequestsField = typeof(KlothoNetworkService).GetField("_deferredFullStateRequests", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo FindDisconnectedInfoMethod = typeof(KlothoNetworkService).GetMethod("FindDisconnectedInfo", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo FollowWindowOpenField = typeof(KlothoEngine).GetField("_followWindowOpen", Priv);
        static readonly FieldInfo FollowWindowElapsedField = typeof(KlothoEngine).GetField("_followWindowElapsedMs", Priv);

        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
            public int Count(string s) => Messages.Count(m => m.Contains(s));
        }

        KlothoTestHarness _h;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        sealed class Run
        {
            public string Form;
            public int Desyncs, LastDesyncAfter = -1, FramesRequested, Resyncs, EndDiff, EndLag, OwnTicks, MostWindowOpens;
            public int MostVerifiedLag, RollbacksBelowTheState;
            public int Late, RoundTripMs = -1;
            public bool Latched;
            public override string ToString() =>
                $"[{Form}] desyncs {Desyncs} last desync {LastDesyncAfter} frames after the return, frames at a request {FramesRequested}, " +
                $"resyncs {Resyncs}, end ticks apart {EndDiff}, end lag {EndLag}, watchdog latched {Latched}, own verified {OwnTicks}/{OwnTicksCompared}, " +
                $"most window opens of a guest {MostWindowOpens}, most verified lag {MostVerifiedLag}, " +
                $"rollbacks below the state a peer took {RollbacksBelowTheState}, other peers' rollbacks in the last 200 frames {Late}, " +
                $"g1's round trip {RoundTripMs} ms";
        }

        static int RoundTripExtraDelay(int link) => Math.Min(2 * link + 2, 25);

        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

        static bool Requested(TestPeer peer) => ResyncStateField.GetValue(peer.Engine).ToString() == "Requested";

        static void AgeTheHostsWallClock(TestPeer host)
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= FrameMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(host.Engine);
                if (stamp > 0)
                    field.SetValue(host.Engine, stamp - FrameMs);
            }
        }

        KlothoTestHarness Start(InfoLog log, int peers)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            var h = new KlothoTestHarness(log);
            h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 120 });
            h.CreateHost(4);
            for (int i = 1; i < peers; i++)
                h.AddGuest();
            foreach (var peer in h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            h.StartPlaying();
            for (int i = 0; i < 20; i++)
                h.Tick();
            log.Messages.Clear();
            return h;
        }

        // Every peer presses every tick: alternating commands ("alt") or one continuous command ("cont"); or none ("none").
        static void PressEveryTick(List<TestPeer> peers, string inputs)
        {
            if (inputs == "none")
                return;
            int seqBase = 0;
            foreach (var peer in peers)
            {
                int n = 0, first = ++seqBase * 100000;
                var p = peer;
                p.Engine.OnPreTick += tick =>
                {
                    CommandBase command;
                    if (inputs == "cont") { var c = CommandPool.Get<ColdReconnectContinuousCommand>(); c.Seq = first + n; command = c; }
                    else if (n % 2 == 0) { var a = CommandPool.Get<ColdReconnectACommand>(); a.Seq = first + n; command = a; }
                    else { var b = CommandPool.Get<ColdReconnectBCommand>(); b.Seq = first + n; command = b; }
                    n++;
                    p.Engine.InputCommand(command);
                };
            }
        }

        // g1 stands still for `stall` frames: from the host's answer to a resync it asked for at the event ("resync"),
        // from the host's answer after its transport dropped at the event ("reconnect"), or from the event with no full
        // state ("stall"). Or g2 stands still for `stall` frames from the event, and g1's transport drops 5 frames later
        // and comes back `hold` frames after that ("drop2"). On the floor no peer takes the round trip's extra delay; with
        // `guestDelay` g1 takes that extra delay and every other peer `othersDelay`. With `othersLink` every other peer's
        // link takes that many frames.
        Run RunAStall(string ev, int stall, int peers, int link, bool floor, string inputs, int guestDelay = -1, int othersDelay = -1,
            int othersLink = -1, int hold = 0, bool ageGuestPings = false)
        {
            var log = new InfoLog();
            _h = Start(log, peers);
            _h.AgeGuestPingClocks = ageGuestPings;
            var host = _h.Host;
            var g1 = _h.Guests[0];
            var all = _h.AllPeers.ToList();
            PressEveryTick(all, inputs);

            var run = new Run { Form = $"{ev} stall {stall} peers {peers} link {link} {(guestDelay >= 0 ? $"delays {guestDelay}/{othersDelay}" : floor ? "floor" : "rt")} {inputs}" +
                (othersLink >= 0 ? $" others' link {othersLink}" : "") + (ev == "drop2" ? $" hold {hold}" : "") };
            int frame = 0, lastDesyncFrame = -1;
            bool afterEvent = false, served = false;
            // The tick of the last full state each peer took.
            var takenTick = all.ToDictionary(p => p, p => -1);
            foreach (var peer in all)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => { run.Desyncs++; lastDesyncFrame = frame; };
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnMatchReset += r => takenTick[p] = p.Engine.CurrentTick;
                p.Engine.OnResyncCompleted += t => takenTick[p] = p.Engine.CurrentTick;
                p.Engine.OnRollbackExecuted += (from, to) => { if (to < takenTick[p]) run.RollbacksBelowTheState++; };
                if (p != g1)
                    p.Engine.OnRollbackExecuted += (from, to) => { if (frame > EventFrame + FramesAfter - 200) run.Late++; };
            }
            g1.Engine.OnResyncCompleted += t => { if (afterEvent) run.Resyncs++; };
            // Whether the host holds a command of g1's own at a tick when it verifies it: the slot is cleaned up some ticks
            // later.
            var hostBuffer = (InputBuffer)InputBufferField.GetValue(host.Engine);
            var ownAtVerify = new Dictionary<int, bool>();
            host.Engine.OnFrameVerified += t =>
            {
                var c = hostBuffer.GetCommand(t, g1.LocalPlayerId);
                ownAtVerify[t] = c is ColdReconnectACommand || c is ColdReconnectBCommand || c is ColdReconnectContinuousCommand;
            };
            g1.Transport.LinkLatencyFrames = link;
            if (othersLink >= 0)
            {
                foreach (var peer in all)
                {
                    if (peer != g1)
                        peer.Transport.LinkLatencyFrames = othersLink;
                }
            }
            var g2 = ev == "drop2" ? _h.Guests[1] : null;
            int g2StallLeft = 0;
            if (guestDelay >= 0)
            {
                foreach (var peer in all)
                    peer.Engine.ApplyExtraDelay(peer == g1 ? guestDelay : othersDelay, ExtraDelaySource.DynamicPush);
            }
            else if (!floor)
            {
                int extraDelay = RoundTripExtraDelay(link);
                foreach (var peer in all)
                    peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
                g1.NetworkService.OnReconnected += () => g1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            }
            var guests = all.Where(p => p != host).ToList();
            var windowElapsed = Enumerable.Repeat(float.MaxValue, guests.Count).ToArray();
            var windowOpens = new int[guests.Count];
            int stallLeft = 0;
            host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || !afterEvent || peerId != g1.Transport.LocalPeerId || ev == "stall" || ev == "drop2")
                    return;
                served = true;
                stallLeft = stall;
            };

            for (frame = 1; frame <= EventFrame + FramesAfter; frame++)
            {
                if (frame == EventFrame)
                {
                    afterEvent = true;
                    if (ev == "resync")
                        RequestResyncMethod.Invoke(g1.Engine, null);
                    else if (ev == "reconnect")
                    {
                        g1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(g1.NetworkService, long.MaxValue / 4);
                    }
                    else if (ev == "drop2")
                        g2StallLeft = stall;
                    else
                        stallLeft = stall;
                }
                if (ev == "drop2" && frame == EventFrame + 5)
                {
                    g1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(g1.NetworkService, long.MaxValue / 4);
                }
                if (ev == "drop2" && frame == EventFrame + 5 + hold)
                    LastTransportReconnectField.SetValue(g1.NetworkService, 0L);
                if (ev == "reconnect" && frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(g1.NetworkService, 0L);
                if (g2StallLeft > 0)
                {
                    g2StallLeft--;
                    _h.TickExcept(g2);
                }
                else if (stallLeft > 0)
                {
                    stallLeft--;
                    _h.TickExcept(g1);
                }
                else
                    _h.Tick();
                if (!g1.Transport.IsConnected && g1.Phase == SessionPhase.Playing)
                {
                    if (!_h.IsCatchingUp(g1))
                        g1.NetworkService.Update();
                    g1.Engine.Update(0.025f);
                }
                if (frame > EventFrame + stall && Requested(g1))
                    run.FramesRequested++;
                // A window that opens starts its time over, also one the estimate closed and the guest opened again
                // in one frame.
                for (int i = 0; i < guests.Count; i++)
                {
                    bool open = (bool)FollowWindowOpenField.GetValue(guests[i].Engine);
                    float elapsed = open ? (float)FollowWindowElapsedField.GetValue(guests[i].Engine) : float.MaxValue;
                    if (open && elapsed < windowElapsed[i])
                        windowOpens[i]++;
                    windowElapsed[i] = elapsed;
                }
                AgeTheHostsWallClock(host);
            }

            if (g1.NetworkService.TryGetHostRoundTripMs(out int roundTrip))
                run.RoundTripMs = roundTrip;
            run.LastDesyncAfter = lastDesyncFrame < 0 ? -1 : lastDesyncFrame - EventFrame - stall;
            run.MostWindowOpens = windowOpens.Max();
            run.MostVerifiedLag = all.Max(p => p.Engine.CurrentTick - p.Engine.LastVerifiedTick);
            int upTo = all.Min(p => p.Engine.LastVerifiedTick);
            for (int t = upTo - EndTicksCompared + 1; t <= upTo; t++)
            {
                long? first = null;
                bool apart = false;
                foreach (var p in all)
                {
                    if (!States(p).TryGetValue(t, out long state)) { apart = true; break; }
                    if (first == null) first = state;
                    else if (first.Value != state) apart = true;
                }
                if (apart) run.EndDiff++;
            }
            run.EndLag = host.Engine.CurrentTick - g1.Engine.CurrentTick;
            var info = (DisconnectedPlayerInfo)FindDisconnectedInfoMethod.Invoke(host.NetworkService, new object[] { g1.LocalPlayerId });
            run.Latched = info != null && info.IsPresumedDrop;
            for (int t = upTo - OwnTicksCompared + 1; t <= upTo; t++)
            {
                if (ownAtVerify.TryGetValue(t, out bool own) && own)
                    run.OwnTicks++;
            }
            return run;
        }

        // T28 — four peers, g1's round trip to the host measured from its own pings: held up with no full state, on a link
        // that carries its messages late, g1 catches up with the others — no other peer rolls back in the last 200 frames,
        // g1 ends at most its link and one tick behind the host, and every peer ends on one state.
        static IEnumerable<TestCaseData> FourPeersStalls()
        {
            foreach (string inputs in new[] { "alt", "cont" })
                foreach (var (stall, link) in new[] { (30, 8), (30, 12), (40, 8), (40, 12), (50, 8), (60, 12) })
                    yield return new TestCaseData(stall, link, inputs);
        }

        [TestCaseSource(nameof(FourPeersStalls))]
        public void FourPeers_AGuestHeldUpWithNoFullState_CatchesUp(int stall, int link, string inputs)
        {
            var run = RunAStall("stall", stall, 4, link, false, inputs, ageGuestPings: true);

            Assert.That(run.RoundTripMs, Is.InRange((int)(2 * link * FrameMs), (int)(2 * link * FrameMs + 2 * FrameMs)), $"precondition: g1's round trip to the host follows its link {run}");
            Assert.AreEqual(0, run.Late, $"rollbacks of the other peers in the last 200 frames {run}");
            Assert.LessOrEqual(run.EndLag, link + 1, $"the guest's lag at the end {run}");
            Assert.AreEqual(0, run.EndDiff, $"the peers' states at the end {run}");
        }

        static IEnumerable<TestCaseData> PastTheWindow()
        {
            foreach (string inputs in new[] { "alt", "cont" })
                foreach (var (ev, floor) in new[] { ("resync", false), ("reconnect", false), ("stall", false), ("stall", true) })
                    foreach (int stall in new[] { 45, 50, 60, 80, 120 })
                        foreach (int link in new[] { 1, 4, 8, 12 })
                            yield return new TestCaseData(ev, stall, link, floor, inputs);
        }

        static IEnumerable<TestCaseData> WithinTheWindow()
        {
            foreach (string inputs in new[] { "alt", "cont" })
                foreach (var (ev, floor) in new[] { ("resync", false), ("reconnect", false), ("stall", false), ("stall", true) })
                    foreach (int stall in new[] { 20, 40 })
                        foreach (int link in new[] { 1, 4, 8, 12 })
                            yield return new TestCaseData(ev, stall, link, floor, inputs);
        }

        // T1 — past the window the peers recover. g1 measures its round trip to the host, which the follow window needs to
        // read a guest behind on a late link.
        [TestCaseSource(nameof(PastTheWindow))]
        public void AGuestHeldUpPastTheRollbackWindow_Recovers(string ev, int stall, int link, bool floor, string inputs)
        {
            var run = RunAStall(ev, stall, 3, link, floor, inputs, ageGuestPings: true);

            Assert.LessOrEqual(run.LastDesyncAfter, LastDesyncFrames, $"the last desync {run}");
            Assert.LessOrEqual(run.FramesRequested, MostFramesRequested, $"frames the guest stood at a resync request {run}");
            Assert.Less(run.EndLag, MostEndLag, $"the guest's lag at the end {run}");
            Assert.AreEqual(0, run.EndDiff, $"the peers' states at the end {run}");
            Assert.IsFalse(run.Latched, $"the watchdog at the end {run}");
            Assert.LessOrEqual(run.Resyncs, MostResyncs, $"the guest's resyncs {run}");
            Assert.GreaterOrEqual(run.OwnTicks, LeastOwnTicks, $"the guest's own commands verified at the end {run}");
        }

        // T2 — within the window nothing desyncs, and a guest that stood with no full state asks for none.
        [TestCaseSource(nameof(WithinTheWindow))]
        public void AGuestHeldUpWithinTheRollbackWindow_RunsOnWithNoDesync(string ev, int stall, int link, bool floor, string inputs)
        {
            var run = RunAStall(ev, stall, 3, link, floor, inputs);

            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(ev == "stall" ? 0 : 1, run.Resyncs, $"the guest's resyncs {run}");
            Assert.AreEqual(0, run.EndDiff, $"the peers' states at the end {run}");
            Assert.GreaterOrEqual(run.OwnTicks, LeastOwnTicks, $"the guest's own commands verified at the end {run}");
        }

        static void AssertTheGuestRecovered(Run run)
        {
            Assert.LessOrEqual(run.LastDesyncAfter, LastDesyncFrames, $"the last desync {run}");
            Assert.LessOrEqual(run.FramesRequested, MostFramesRequested, $"frames the guest stood at a resync request {run}");
            Assert.Less(run.EndLag, MostEndLag, $"the guest's lag at the end {run}");
            Assert.AreEqual(0, run.EndDiff, $"the peers' states at the end {run}");
            Assert.IsFalse(run.Latched, $"the watchdog at the end {run}");
            Assert.LessOrEqual(run.Resyncs, MostResyncs, $"the guest's resyncs {run}");
            Assert.GreaterOrEqual(run.OwnTicks, LeastOwnTicks, $"the guest's own commands verified at the end {run}");
        }

        // Past the window, with extra delays that differ between the peers, the peers recover.
        [TestCase(3, 0, 25)] [TestCase(3, 0, 15)] [TestCase(3, 4, 25)]
        [TestCase(4, 0, 25)] [TestCase(4, 0, 15)] [TestCase(4, 4, 25)]
        public void WithExtraDelaysThatDiffer_AGuestHeldUpPastTheRollbackWindow_Recovers(int peers, int guestDelay, int othersDelay)
        {
            var run = RunAStall("stall", 60, peers, 1, false, "cont", guestDelay, othersDelay);

            AssertTheGuestRecovered(run);
        }

        // A guest held up before the answer to its resync takes the host's state past the commands it sent, and the host
        // confirms those ticks with what it ran. Held up 80 frames, the guest is told the last tick the host filled for it
        // and needs no further resync. Held up 120, that tick lies further ahead than the guest takes, so its own commands
        // start after its wait and it resyncs once more at most.
        [TestCase(3, 80, 1, 1)] [TestCase(3, 80, 8, 1)] [TestCase(3, 120, 1, 2)] [TestCase(3, 120, 8, 2)]
        [TestCase(4, 80, 1, 1)] [TestCase(4, 80, 8, 1)] [TestCase(4, 120, 1, 2)] [TestCase(4, 120, 8, 2)]
        public void AGuestHeldUpBeforeTheAnswerToItsResync_Recovers(int peers, int stall, int link, int mostResyncs)
        {
            var run = RunAStall("resync", stall, peers, link, false, "cont");

            Assert.LessOrEqual(run.Resyncs, mostResyncs, $"the guest's resyncs {run}");
            AssertTheGuestRecovered(run);
        }

        // A peer behind the others takes a full state, a corrective reset or a resync, and a command below the state's tick
        // reaches it late: it rolls back no further than that tick, its verified ticks run on, and every peer ends on one
        // state.
        [TestCase("stall", 4, 1, false, 8, 0)]
        [TestCase("stall", 4, 1, true, 8, 0)]
        [TestCase("drop2", 3, 4, true, -1, 10)]
        [TestCase("drop2", 3, 8, true, -1, 10)]
        public void APeerThatTookAFullStateWhileBehind_RollsBackNoFurtherThanItsTick(string ev, int peers, int link, bool floor, int othersLink, int hold)
        {
            var run = RunAStall(ev, 60, peers, link, floor, "cont", othersLink: othersLink, hold: hold);

            Assert.AreEqual(0, run.RollbacksBelowTheState, $"rollbacks below the state a peer took {run}");
            Assert.LessOrEqual(run.MostVerifiedLag, MostVerifiedLag, $"a peer's verified tick behind its current tick at the end {run}");
            Assert.AreEqual(0, run.EndDiff, $"the peers' states at the end {run}");
        }

        // The frames the guest's link stays down, from 5 frames after another guest stands still.
        const int LinkDownFrames = 30;

        // A guest whose link fails while another guest stands still is stood in for by the host with empty commands it
        // does not seal. Served the end of the host's verified ticks when it is back, more than half the window behind the
        // host, the guest takes those ticks sealed with the rest past its last command below the host's current tick, and the
        // full state carries that tick - 1 at least.
        [TestCase(3, 45, 1)] [TestCase(3, 45, 4)] [TestCase(3, 60, 1)] [TestCase(3, 60, 4)]
        [TestCase(4, 45, 1)] [TestCase(4, 45, 4)] [TestCase(4, 60, 1)] [TestCase(4, 60, 4)]
        public void AGuestBackFromALinkFailure_ServedAStateFarBehindTheHost_TakesTheTicksStoodInForSealed(int peers, int stall, int link)
        {
            var log = new InfoLog();
            _h = Start(log, peers);
            var host = _h.Host;
            var g1 = _h.Guests[0];
            var g2 = _h.Guests[1];
            var all = _h.AllPeers.ToList();
            PressEveryTick(all, "cont");
            foreach (var peer in all)
            {
                var p = peer;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            g1.Transport.LinkLatencyFrames = link;
            int g1Id = g1.LocalPlayerId;
            var received = new List<(int Tick, int NewestHeldTick)>();
            g1.Transport.OnDataReceived += (peerId, data, length) =>
            {
                // A serializer per message: a serializer hands back one cached instance per message type.
                if (new MessageSerializer().Deserialize(data, length) is FullStateResponseMessage message)
                    received.Add((message.Tick, message.NewestHeldTick));
            };
            // Taken at the start of each frame: the newest tick past the host's verified tick at which it holds a command
            // the guest pressed (or the verified tick), and whether it holds an empty command of the guest it has not
            // sealed past that tick, below its current tick.
            var hostBuffer = (InputBuffer)InputBufferField.GetValue(host.Engine);
            int pressedAtFrameStart = -1;
            bool standInsAtFrameStart = false;
            var servedFarBehind = new List<(int Tick, int HostTick)>();
            int servedOverStandIns = 0, ticksLeftOpen = 0;
            host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                int hostTick = host.Engine.CurrentTick;
                if (peerId != g1.Transport.LocalPeerId || hostTick - host.Engine.LastServedFullStateTick <= 25)
                    return;
                servedFarBehind.Add((host.Engine.LastServedFullStateTick, hostTick));
                if (standInsAtFrameStart)
                    servedOverStandIns++;
                for (int t = pressedAtFrameStart + 1; t < hostTick; t++)
                {
                    if (!host.Engine.HasCommand(t, g1Id) || host.Engine.HoldsUnsealedEmpty(t, g1Id))
                        ticksLeftOpen++;
                }
            };

            for (int frame = 1; frame <= EventFrame + 400; frame++)
            {
                if (frame == EventFrame + 5)
                {
                    g1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(g1.NetworkService, long.MaxValue / 4);
                }
                if (frame == EventFrame + 5 + LinkDownFrames)
                    LastTransportReconnectField.SetValue(g1.NetworkService, 0L);
                pressedAtFrameStart = host.Engine.LastVerifiedTick;
                for (int t = host.Engine.CurrentTick - 1; t > host.Engine.LastVerifiedTick; t--)
                {
                    if (hostBuffer.GetCommand(t, g1Id) is ColdReconnectContinuousCommand)
                    {
                        pressedAtFrameStart = t;
                        break;
                    }
                }
                standInsAtFrameStart = false;
                for (int t = pressedAtFrameStart + 1; t < host.Engine.CurrentTick && !standInsAtFrameStart; t++)
                    standInsAtFrameStart = host.Engine.HoldsUnsealedEmpty(t, g1Id);
                if (frame >= EventFrame && frame < EventFrame + stall)
                    _h.TickExcept(g2);
                else
                    _h.Tick();
                if (!g1.Transport.IsConnected && g1.Phase == SessionPhase.Playing)
                {
                    if (!_h.IsCatchingUp(g1))
                        g1.NetworkService.Update();
                    g1.Engine.Update(0.025f);
                }
                AgeTheHostsWallClock(host);
            }

            Assert.Greater(servedOverStandIns, 0, "precondition: the host served the guest a state far behind its current tick while it held empty commands it stood in with");
            Assert.AreEqual(0, ticksLeftOpen, "the guest's ticks past its last command below the host's current tick, when it served that state, the host held unsealed or not at all");
            foreach (var (served, hostTick) in servedFarBehind)
            {
                var atTick = received.Where(r => r.Tick == served).ToList();
                Assert.AreEqual(1, atTick.Count, $"precondition: one full state at tick {served} reached the guest");
                Assert.GreaterOrEqual(atTick[0].NewestHeldTick, hostTick - 1, $"the newest held tick of the full state at {served}");
            }
        }

        // T3 — a resync asked for inside the host's cooldown is answered when the cooldown ends, before the guest's own
        // retry timeout.
        [TestCase(1)] [TestCase(4)] [TestCase(12)]
        public void AResyncAskedForInsideTheCooldown_IsAnsweredWhenItEnds(int link)
        {
            var log = new InfoLog();
            _h = Start(log, 2);
            var host = _h.Host;
            var g1 = _h.Guests[0];
            PressEveryTick(_h.AllPeers.ToList(), "alt");
            g1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            int resyncs = 0, askAgainAt = -1, answeredAt = -1, frame = 0;
            g1.Engine.OnResyncCompleted += t =>
            {
                resyncs++;
                if (resyncs == 2 && answeredAt < 0)
                    answeredAt = frame;
            };
            for (frame = 1; frame <= 400; frame++)
            {
                if (frame == 40)
                    RequestResyncMethod.Invoke(g1.Engine, null);
                if (resyncs == 1 && askAgainAt < 0)
                {
                    askAgainAt = frame;
                    RequestResyncMethod.Invoke(g1.Engine, null);
                }
                _h.Tick();
                AgeTheHostsWallClock(host);
            }

            Assert.Greater(log.Count("throttled (cooldown)"), 0, "precondition: the second request came inside the cooldown");
            Assert.AreEqual(2, resyncs, "the guest's resyncs");
            long cooldownFrames = ResyncPolicy.RESYNC_RESPONSE_COOLDOWN_MS / FrameMs;
            Assert.LessOrEqual(answeredAt - askAgainAt, cooldownFrames + 2 * link + 4, "frames from the second request to its answer");
            Assert.AreEqual(0, log.Count("timed out, retrying"), "the guest's retry timeout");
        }

        // A guest that leaves while the host holds its request through the cooldown is not answered.
        [Test]
        public void AResyncHeldThroughTheCooldown_IsDroppedWithTheGuest()
        {
            var log = new InfoLog();
            _h = Start(log, 3);
            var host = _h.Host;
            var g1 = _h.Guests[0];
            PressEveryTick(_h.AllPeers.ToList(), "alt");
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            var held = (Dictionary<int, int>)DeferredFullStateRequestsField.GetValue(host.NetworkService);
            int resyncs = 0;
            bool askedAgain = false, left = false;
            g1.Engine.OnResyncCompleted += t => resyncs++;
            for (int frame = 1; frame <= 300; frame++)
            {
                if (frame == 40)
                    RequestResyncMethod.Invoke(g1.Engine, null);
                if (resyncs == 1 && !askedAgain)
                {
                    askedAgain = true;
                    RequestResyncMethod.Invoke(g1.Engine, null);
                }
                if (!left && held.ContainsKey(g1.Transport.LocalPeerId))
                {
                    left = true;
                    g1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(g1.NetworkService, long.MaxValue / 4);
                }
                _h.Tick();
                AgeTheHostsWallClock(host);
            }

            Assert.IsTrue(left, "precondition: the host held the second request through the cooldown");
            Assert.AreEqual(0, held.Count, "requests the host still holds");
            Assert.AreEqual(0, log.Count("Answering the held request"), "answers to the guest that left");
        }

        static IEnumerable<TestCaseData> HeldThroughACorrectiveReset()
        {
            foreach (int link in new[] { 1, 4, 12 })
                foreach (int wait in new[] { 2, 20 })
                    foreach (string inputs in new[] { "alt", "cont" })
                        yield return new TestCaseData(link, wait, inputs);
        }

        // The ticks from a corrective reset on that a guest on a slow link is run empty for by the reset itself.
        const int ResetsOwnEmptyTicks = 10;

        // A request the host holds through its cooldown is dropped when a corrective reset goes out: the guest the reset
        // takes out of its request gets no answer it no longer waits for, the host registers no catch-up for it, and the
        // host runs the guest's own commands.
        [TestCaseSource(nameof(HeldThroughACorrectiveReset))]
        public void ARequestHeldThroughTheCooldown_IsDroppedWhenACorrectiveResetGoesOut(int link, int wait, string inputs)
        {
            var log = new InfoLog();
            _h = Start(log, 3);
            var host = _h.Host;
            var g1 = _h.Guests[0];
            var all = _h.AllPeers.ToList();
            PressEveryTick(all, inputs);
            g1.Transport.LinkLatencyFrames = link;
            int desyncs = 0, resyncs = 0;
            foreach (var peer in all)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            g1.Engine.OnResyncCompleted += t => resyncs++;
            int g1Id = g1.LocalPlayerId, g2Id = _h.Guests[1].LocalPlayerId;
            int g1Peer = g1.Transport.LocalPeerId;
            var guestEmptyOnTheHost = new Dictionary<int, bool>();
            host.Simulation.OnTickCommands = (tick, commands) =>
                guestEmptyOnTheHost[tick] = commands.Any(c => c.PlayerId == g1Id && c is EmptyCommand)
                    && !commands.Any(c => c.PlayerId == g2Id && c is EmptyCommand);
            var guestEmptyOnTheGuest = new Dictionary<int, bool>();
            g1.Simulation.OnTickCommands = (tick, commands) =>
                guestEmptyOnTheGuest[tick] = commands.Any(c => c.PlayerId == g1Id && c is EmptyCommand);
            var held = (Dictionary<int, int>)DeferredFullStateRequestsField.GetValue(host.NetworkService);
            var catchups = (System.Collections.IDictionary)LateJoinCatchupsField.GetValue(host.NetworkService);
            bool askedAgain = false, reset = false, heldAtTheReset = false, inCatchup = false;
            int heldFrame = -1, resetTick = -1, catchupsAfterTheReset = 0;
            for (int frame = 1; frame <= 600; frame++)
            {
                if (frame == 40)
                    RequestResyncMethod.Invoke(g1.Engine, null);
                if (resyncs == 1 && !askedAgain)
                {
                    askedAgain = true;
                    RequestResyncMethod.Invoke(g1.Engine, null);
                }
                if (heldFrame < 0 && held.ContainsKey(g1Peer))
                    heldFrame = frame;
                if (!reset && heldFrame >= 0 && frame == heldFrame + wait)
                {
                    heldAtTheReset = held.ContainsKey(g1Peer);
                    reset = (bool)CorrectiveResetMethod.Invoke(host.Engine, new object[] { host.Engine.CurrentTick });
                    resetTick = host.Engine.CurrentTick;
                    inCatchup = catchups.Contains(g1Peer);
                }
                _h.Tick();
                if (reset)
                {
                    bool now = catchups.Contains(g1Peer);
                    if (now && !inCatchup)
                        catchupsAfterTheReset++;
                    inCatchup = now;
                }
                AgeTheHostsWallClock(host);
            }

            Assert.IsTrue(reset && heldAtTheReset, "precondition: the host sent a corrective reset while it held the guest's request");
            Assert.AreEqual(0, log.Count("Answering the held request"), "answers to the request held before the reset");
            Assert.AreEqual(0, g1.Engine.UnexpectedFullStateDropCount, "full states the guest dropped");
            Assert.AreEqual(0, catchupsAfterTheReset, "catch-ups the host registered for the guest after the reset");
            int bothVerified = Math.Min(host.Engine.LastVerifiedTick, g1.Engine.LastVerifiedTick);
            Assert.AreEqual(0, guestEmptyOnTheHost.Count(kv => kv.Key >= resetTick + ResetsOwnEmptyTicks && kv.Key <= bothVerified && kv.Value
                && !(guestEmptyOnTheGuest.TryGetValue(kv.Key, out bool own) && own)), "ticks after the reset the host ran on the guest's empty command and the guest did not");
            Assert.AreEqual(0, desyncs, "desyncs");
            int upTo = all.Min(p => p.Engine.LastVerifiedTick);
            for (int t = upTo - EndTicksCompared + 1; t <= upTo; t++)
            {
                Assert.IsTrue(States(host).TryGetValue(t, out long state), $"the host's state at {t}");
                foreach (var p in all)
                    Assert.IsTrue(States(p).TryGetValue(t, out long other) && other == state, $"p{p.LocalPlayerId}'s state at {t}");
            }
        }

        static IEnumerable<TestCaseData> ExtraDelaysThatDiffer()
        {
            foreach (string inputs in new[] { "alt", "cont", "none" })
                foreach (int peers in new[] { 3, 4 })
                    foreach (var (guestDelay, othersDelay) in new[] { (0, 0), (0, 15), (0, 25), (4, 25), (10, 25), (25, 0) })
                        foreach (int link in new[] { 1, 4, 12 })
                            yield return new TestCaseData(peers, guestDelay, othersDelay, link, inputs);
        }

        // With extra delays that differ between the peers — set apart, or grown apart by each peer's own reactive delay —
        // and no stall, no guest's follow window opens over and over.
        [TestCaseSource(nameof(ExtraDelaysThatDiffer))]
        public void WithExtraDelaysThatDiffer_NoGuestsFollowWindowOpensOverAndOver(int peers, int guestDelay, int othersDelay, int link, string inputs)
        {
            var run = RunAStall("stall", 0, peers, link, false, inputs, guestDelay, othersDelay);

            Assert.LessOrEqual(run.MostWindowOpens, MostWindowOpens, $"a guest's follow window opens {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.EndDiff, $"the peers' states at the end {run}");
        }
    }
}
