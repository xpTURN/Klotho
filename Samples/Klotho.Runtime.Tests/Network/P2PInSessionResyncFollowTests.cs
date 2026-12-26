using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest that applies a full state mid-match (its resync, its reconnect within the session, the host's
    /// corrective reset) restarts at the state's tick while the host has moved on. Within a window after the state it runs
    /// one tick more per tick interval of time, at most one a frame, while it reads as behind, so its inputs reach the
    /// others in time again and no peer keeps rolling back to the end of the match. A reading that it is ahead by the
    /// throttle's least lead closes the window, so an idle guest a long frame ran ahead is slowed back within it; a reading
    /// that it is no longer behind but less ahead takes no tick and leaves the window open to its cap, so a lag that comes
    /// back within the window — after a long frame, or over a link that holds its messages and lets them go in one frame —
    /// is followed as well. The window
    /// counts time, so a guest with several frames a tick follows the same way. A host that stands for a while and runs
    /// that time in one frame leaves no guest ahead of it (a dev build's tick clamp aside). A late joiner's or a new app's
    /// catch-up end opens no window, and a peer that stops later, past the window, is not pulled back up.
    /// </summary>
    [TestFixture]
    public class P2PInSessionResyncFollowTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const int FramesAfter = 400;
        const int LateFrames = 200;
        const int FirstFrames = 100;
        const int WindowFrames = 160;
        const int MostAhead = 4;
        const int MostBehindSlack = 1;
        const int CatchupEndBehind = 4;
        const float TickSeconds = 0.025f;
        const int LongFrameIntervals = 5;
        // The least lead the throttle slows an idle guest for, and the tick intervals after the apply it does so within.
        const int ThrottledLead = 3;
        const int SlowedWithinIntervals = 120;
        static readonly int[] FramesATick = { 2, 4 };

        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo BaselineExtraDelayField = typeof(KlothoEngine).GetField("_baselineExtraDelay", Priv);
        static readonly FieldInfo TimeSyncField = typeof(KlothoEngine).GetField("_timeSync", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly MethodInfo OpenFollowWindowMethod = typeof(KlothoEngine).GetMethod("OpenFollowWindow", Priv);
        static readonly MethodInfo TakeFollowWindowTickMethod = typeof(KlothoEngine).GetMethod("TakeFollowWindowTick", Priv);
        static readonly MethodInfo EndFollowWindowTickMethod = typeof(KlothoEngine).GetMethod("EndFollowWindowTick", Priv);
        static readonly FieldInfo FollowWindowOpenField = typeof(KlothoEngine).GetField("_followWindowOpen", Priv);
        static readonly FieldInfo FollowWindowWarmField = typeof(KlothoEngine).GetField("_followWindowWarm", Priv);
        static readonly FieldInfo RemoteTicksField = typeof(KlothoEngine).GetField("_remoteTicks", Priv);
        static readonly FieldInfo HostRttSmootherField = typeof(KlothoNetworkService).GetField("_hostRttSmoother", Priv);

        // Runs kept for the tests that read the same form.
        static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>();

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        int _seqBase;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { LastTransportReconnectField, LastResyncResponseTimeField, LastCorrectiveResetMsField,
                         LastResyncFailureReportMsField, BaselineExtraDelayField, TimeSyncField })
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

        // `framesATick` frames to a tick interval of time.
        void Start(int peers, int framesATick = 1)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 120 });
            _h.CreateHost(4);
            for (int i = 1; i < peers; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20 * framesATick; i++)
                _h.Tick(TickSeconds / framesATick);
            _log.Clear();
            _seqBase = 0;
        }

        // Each pre-tick: A and B in turn ("alt") or nothing ("none"). `sent` gets the tick each command was stamped with.
        void SendInputs(TestPeer peer, string mode, List<int> sent = null)
        {
            if (mode == "none")
                return;
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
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
                // The engine takes no input while the guest awaits the end of the host's stand-ins.
                if (command.Tick != 0)
                    sent?.Add(command.Tick);
            };
        }

        void AgeTheHostsWallClockCooldowns(float deltaTime = TickSeconds)
        {
            long frameMs = Math.Max(1L, (long)(deltaTime * 1000f));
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

        // One frame in which `held` neither pumps its network service nor runs its engine, as a peer whose loop stops.
        void TickWithout(TestPeer held)
        {
            _h.AgeGuestPings(0.025f);
            TestTransport.AdvanceFrame();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                    p.NetworkService.Update();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                    p.Engine.Update(0.025f);
        }

        // One frame of `hostSeconds` for the host and of `frameSeconds` for the other peers.
        void TickWithTheHostsFrame(float hostSeconds, float frameSeconds)
        {
            _h.AgeGuestPings(frameSeconds);
            TestTransport.AdvanceFrame();
            foreach (var p in _h.AllPeers)
                if (p.Transport.IsConnected && !_h.IsCatchingUp(p))
                    p.NetworkService.Update();
            foreach (var p in _h.AllPeers)
                if (p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                    p.Engine.Update(p == Host ? hostSeconds : frameSeconds);
        }

        void RunWhileDisconnected(TestPeer peer, float deltaTime)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!_h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(deltaTime);
            }
        }

        static string Describe(TestPeer peer) => $"p{peer.LocalPlayerId} verified {peer.Engine.LastVerifiedTick} current {peer.Engine.CurrentTick} {peer.Engine.State}";

        // ── A guest that applies a full state mid-match ──

        sealed class Run
        {
            public string Form;
            public int Link;
            public int ApplyFrame = -1, LagAtTheApply = int.MinValue, DelayAtTheApply;
            public int HostRollbacksEarly, LateRollbacks;
            public int Lag, AheadMost, TicksInAFrameMost;
            public int Desyncs, ResyncRequests, GuestsReset;
            public int OwnRepeats, OwnGaps, OwnSent;
            public bool ExtraDelayHeld = true;
            public int LongFrameTicks = -1, HostLongFrameTicks = -1;
            // Frames from the long frame on that g1 ran ThrottledLead ticks or more ahead of the host, and the last of them
            // (frames after the apply).
            public int ThrottledLeadFrames, LastThrottledLeadFrame = -1;
            public string Stopped = "";
            public int RoundTripMs = -1;

            public bool Follows => Stopped.Length == 0;

            public override string ToString()
                => $"[{Form}] applied at frame {ApplyFrame} lag at the apply {LagAtTheApply} delay {DelayAtTheApply} host rollbacks early {HostRollbacksEarly} late rollbacks {LateRollbacks} " +
                   $"g1's round trip {RoundTripMs} ms " +
                   $"lag {Lag} ahead {AheadMost} ticks in a frame {TicksInAFrameMost} desync {Desyncs} resync {ResyncRequests} guests reset {GuestsReset} " +
                   $"own sent {OwnSent} repeats {OwnRepeats} gaps {OwnGaps} extra delay held {ExtraDelayHeld} long frame ticks {LongFrameTicks} host {HostLongFrameTicks} stopped [{Stopped}]";
        }

        static string FormKey(int peers, int link, string ev, int stall, int hold, string inputs, int laterStall, int framesATick, int longFrameAt,
            int longFrameIntervals, string longFrameOf)
            => $"peers {peers} link {link} {ev}{(ev == "reconnect" ? $" hold {hold}" : "")} stall {stall} {inputs}" +
               $"{(laterStall > 0 ? $" later stall {laterStall}" : "")}" +
               $"{(framesATick > 1 ? $" {framesATick} frames a tick" : "")}" +
               $"{(longFrameAt >= 0 ? $" long frame at {longFrameAt}" : "")}" +
               $"{(longFrameAt >= 0 && (longFrameOf != "all" || longFrameIntervals != LongFrameIntervals) ? $" of {longFrameOf} {longFrameIntervals}" : "")}";

        // `peers` (host included) with the round-trip extra delay of g1's link, inputs `inputs`. At frame 120 g1 asks for a
        // resync ("resync"), drops for `hold` frames and comes back within the session ("reconnect"), or the host resets
        // the match ("reset"). g1's loop stops for `stall` frames before it applies the state: from the frame the host
        // serves its request, or from the reset. 400 frames follow. With `laterStall`, g1's loop stops again for that many
        // frames, with no full state, once the window it opened at the apply is past its cap.
        // With `framesATick`, every peer runs that many frames to a tick interval of time: the frame counts above, the
        // link, the stall and the hold are that many times as many frames, so the run takes the same time. With
        // `longFrameAt`, one frame that many tick intervals after the apply lasts `longFrameIntervals` intervals for every
        // peer ("all"); or from then g1's link holds its messages that long and lets them go in one frame ("link"); or the
        // host stands that long and runs the time in its next frame ("host").
        Run RunAFullStateJump(int peers, int link, string ev, int stall, int hold = 0, string inputs = "alt", int laterStall = 0,
            int framesATick = 1, int longFrameAt = -1, int longFrameIntervals = LongFrameIntervals, string longFrameOf = "all",
            bool ageGuestPings = false)
        {
            string key = FormKey(peers, link, ev, stall, hold, inputs, laterStall, framesATick, longFrameAt, longFrameIntervals, longFrameOf)
                + (ageGuestPings ? " guest pings aged" : "");
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            int k = framesATick;
            float frameSeconds = TickSeconds / k;
            Start(peers, k);
            _h.AgeGuestPingClocks = ageGuestPings;
            var run = new Run { Form = key, Link = link };
            var own = new List<int>();
            int ownFrom = -1;
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, inputs, peer == G1 ? own : null);

            var all = _h.AllPeers.ToList();
            var others = all.Where(p => p != G1).ToList();
            int frame = 0;
            bool afterEvent = false;
            int lateFrom = (EventFrame + FramesAfter - LateFrames) * k + 1;
            foreach (var peer in all)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => { if (afterEvent) run.Desyncs++; };
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                if (p != G1)
                {
                    p.Engine.OnRollbackExecuted += (a, b) =>
                    {
                        if (run.ApplyFrame < 0)
                            return;
                        if (p == Host && frame - run.ApplyFrame <= FirstFrames * k)
                            run.HostRollbacksEarly++;
                        if (frame >= lateFrom)
                            run.LateRollbacks++;
                    };
                }
                if (p != Host)
                    p.Engine.OnMatchReset += r => { if (afterEvent) run.GuestsReset++; };
            }

            G1.Transport.LinkLatencyFrames = link * k;
            int extraDelay = RoundTripExtraDelay(link);
            foreach (var peer in all)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            // The harness's reconnect accept measures no round trip; a real one gives back the same value.
            G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);

            int stallLeft = 0;
            bool served = false;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || !afterEvent || peerId != G1.Transport.LocalPeerId)
                    return;
                served = true;
                stallLeft = stall * k;
            };
            void Applied()
            {
                if (run.ApplyFrame >= 0 || !afterEvent)
                    return;
                run.ApplyFrame = frame;
                ownFrom = own.Count;
            }
            G1.Engine.OnResyncCompleted += t => { if (ev != "reset") Applied(); };
            G1.Engine.OnMatchReset += r => { if (ev == "reset") Applied(); };

            int resyncsAfterTheEvent = 0;
            int delayAtTheEvent = 0;
            int prevG1 = G1.Engine.CurrentTick;
            int total = (EventFrame + FramesAfter) * k;
            int longFrames = longFrameIntervals * k;
            for (frame = 1; frame <= total; frame++)
            {
                int sinceLong = longFrameAt >= 0 && run.ApplyFrame >= 0 ? frame - (run.ApplyFrame + longFrameAt * k) : -1;
                bool hostStands = longFrameOf == "host" && sinceLong >= 0 && sinceLong < longFrames - 1;
                bool longFrame = longFrameOf == "host" ? sinceLong == longFrames - 1 : longFrameOf == "all" && sinceLong == 0;
                if (longFrameOf == "link" && sinceLong >= 0 && sinceLong <= longFrames)
                    G1.Transport.LinkLatencyFrames = (link + longFrameIntervals) * k - sinceLong;
                float deltaTime = longFrame ? TickSeconds * longFrameIntervals : frameSeconds;
                int hostBefore = Host.Engine.CurrentTick;
                if (frame == EventFrame * k)
                {
                    afterEvent = true;
                    delayAtTheEvent = G1.Engine.RecommendedExtraDelay;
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
                        stallLeft = stall * k;
                    }
                    resyncsAfterTheEvent = all.Sum(p => p.Engine.ResyncRequestTotalCount);
                }
                if (ev == "reconnect" && frame == (EventFrame + hold) * k)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                if (laterStall > 0 && run.ApplyFrame >= 0 && frame == run.ApplyFrame + (WindowFrames + 20) * k)
                    stallLeft = laterStall * k;

                bool applied = run.ApplyFrame >= 0;
                if (stallLeft > 0)
                {
                    stallLeft--;
                    _h.TickExcept(G1, deltaTime);
                }
                else if (hostStands)
                    _h.TickExcept(Host, frameSeconds);
                else if (longFrame && longFrameOf == "host")
                    TickWithTheHostsFrame(deltaTime, frameSeconds);
                else
                    _h.Tick(deltaTime);
                RunWhileDisconnected(G1, deltaTime);
                AgeTheHostsWallClockCooldowns(deltaTime);

                int hostNow = Host.Engine.CurrentTick, g1Now = G1.Engine.CurrentTick;
                if (longFrameAt >= 0 && run.ApplyFrame >= 0 && frame - run.ApplyFrame >= longFrameAt * k && g1Now - hostNow >= ThrottledLead)
                {
                    run.ThrottledLeadFrames++;
                    run.LastThrottledLeadFrame = frame - run.ApplyFrame;
                }
                if (run.ApplyFrame == frame)
                {
                    run.LagAtTheApply = hostNow - g1Now;
                    run.DelayAtTheApply = G1.Engine.InputDelay + G1.Engine.RecommendedExtraDelay;
                }
                else if (longFrame)
                {
                    run.LongFrameTicks = g1Now - prevG1;
                    run.HostLongFrameTicks = hostNow - hostBefore;
                    if (longFrameOf == "host")
                        run.AheadMost = Math.Max(run.AheadMost, g1Now - hostNow);
                }
                else if (applied && !hostStands)
                {
                    run.TicksInAFrameMost = Math.Max(run.TicksInAFrameMost, g1Now - prevG1);
                    run.AheadMost = Math.Max(run.AheadMost, g1Now - hostNow);
                }
                if (afterEvent && G1.Engine.RecommendedExtraDelay != delayAtTheEvent)
                    run.ExtraDelayHeld = false;
                prevG1 = g1Now;
            }

            // The ticks of the commands g1 stamped after it applied the state.
            if (ownFrom >= 0)
            {
                var after = own.Skip(ownFrom).ToList();
                run.OwnSent = after.Count;
                run.OwnRepeats = after.Count - after.Distinct().Count();
                for (int i = 1; i < after.Count; i++)
                {
                    if (after[i] - after[i - 1] > 1)
                        run.OwnGaps += after[i] - after[i - 1] - 1;
                }
            }
            run.Lag = Host.Engine.CurrentTick - G1.Engine.CurrentTick;
            if (G1.NetworkService.TryGetHostRoundTripMs(out int roundTrip))
                run.RoundTripMs = roundTrip;
            run.ResyncRequests = all.Sum(p => p.Engine.ResyncRequestTotalCount) - resyncsAfterTheEvent;
            int slack = 5 + link;
            run.Stopped = string.Join(", ", all.Where(p => p.Engine.LastVerifiedTick < Host.Engine.CurrentTick - slack || p.Engine.State != KlothoState.Running).Select(Describe));

            Runs[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        static void AssertFollows(Run run)
        {
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.Greater(run.LagAtTheApply + run.Link, run.DelayAtTheApply, $"precondition: g1's inputs reach the host late after the apply {run}");
            Assert.Greater(run.HostRollbacksEarly, 0, $"precondition: the host rolled back in the first {FirstFrames} frames after the apply {run}");
            Assert.AreEqual(0, run.LateRollbacks, $"rollbacks of the host and the other peers in the last {LateFrames} frames {run}");
            Assert.GreaterOrEqual(run.Lag, -MostAhead, $"g1 ahead of the host at the end {run}");
            Assert.LessOrEqual(run.Lag, run.Link + MostBehindSlack, $"g1 behind the host at the end {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.IsTrue(run.Follows, $"a peer does not follow the host {run}");
        }

        // T29 — four peers, g1's link 12 and its round trip to the host measured from its own pings, a long frame of 10
        // intervals for every peer after a resync: g1 follows the host.
        [TestCase(1, 80)] [TestCase(2, 80)] [TestCase(4, 80)] [TestCase(1, 120)] [TestCase(2, 120)] [TestCase(4, 120)]
        public void FourPeers_ALongFrameAfterTheApply_TheGuestStillFollows(int framesATick, int at)
        {
            var run = RunAFullStateJump(4, 12, "resync", 20, framesATick: framesATick, longFrameAt: at, longFrameIntervals: 10, ageGuestPings: true);

            Assert.That(run.RoundTripMs, Is.InRange(2 * run.Link * (int)(TickSeconds * 1000), 2 * (run.Link + 1) * (int)(TickSeconds * 1000)),
                $"precondition: g1's round trip to the host follows its link {run}");
            AssertFollows(run);
        }

        // T30 — the same with no input: g1 ends at most its link and one tick behind the host, and no peer rolls back late.
        [TestCase(1, 80)] [TestCase(2, 80)] [TestCase(4, 80)] [TestCase(1, 120)] [TestCase(2, 120)] [TestCase(4, 120)]
        public void FourPeers_ALongFrameAfterTheApply_NoInput_TheGuestStillFollows(int framesATick, int at)
        {
            var run = RunAFullStateJump(4, 12, "resync", 20, inputs: "none", framesATick: framesATick, longFrameAt: at, longFrameIntervals: 10,
                ageGuestPings: true);

            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.That(run.RoundTripMs, Is.InRange(2 * run.Link * (int)(TickSeconds * 1000), 2 * (run.Link + 1) * (int)(TickSeconds * 1000)),
                $"precondition: g1's round trip to the host follows its link {run}");
            Assert.AreEqual(0, run.LateRollbacks, $"late rollbacks {run}");
            Assert.LessOrEqual(run.Lag, run.Link + MostBehindSlack, $"g1 behind the host at the end {run}");
            Assert.GreaterOrEqual(run.Lag, -MostAhead, $"g1 ahead of the host at the end {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // The stall before the apply and g1's link, as the plan's runs: a stall of 10 at links 1 and 4, of 20 at links 4 to 12.
        static readonly (int Stall, int Link)[] StalledForms = { (10, 1), (10, 4), (20, 4), (20, 8), (20, 12) };

        static IEnumerable<TestCaseData> Resyncs()
        {
            foreach (int peers in new[] { 2, 3, 4 })
                foreach (var (stall, link) in StalledForms)
                    yield return new TestCaseData(peers, link, stall);
            // A link of 15 needs no stall. Four peers at that link fall behind with no full state at all.
            foreach (int peers in new[] { 2, 3 })
                yield return new TestCaseData(peers, 15, 0);
        }

        static IEnumerable<TestCaseData> Reconnects()
        {
            foreach (int hold in new[] { 2, 20 })
                foreach (int peers in new[] { 2, 3, 4 })
                    foreach (var (stall, link) in StalledForms)
                        yield return new TestCaseData(peers, link, stall, hold);
            foreach (int peers in new[] { 2, 3 })
                yield return new TestCaseData(peers, 15, 0, 2);
        }

        static IEnumerable<TestCaseData> Resets()
        {
            foreach (int peers in new[] { 2, 3, 4 })
                foreach (var (stall, link) in new[] { (10, 1), (20, 1), (20, 4), (20, 8), (20, 12) })
                    yield return new TestCaseData(peers, link, stall);
        }

        // T1 — a guest that resyncs follows the host back up: no peer keeps rolling back, and the guest ends within its link.
        [TestCaseSource(nameof(Resyncs))]
        public void AGuestThatResyncs_FollowsTheHost(int peers, int link, int stall)
            => AssertFollows(RunAFullStateJump(peers, link, "resync", stall));

        // T2 — the same for a guest that reconnects within the session.
        [TestCaseSource(nameof(Reconnects))]
        public void AGuestThatReconnectsWithinTheSession_FollowsTheHost(int peers, int link, int stall, int hold)
            => AssertFollows(RunAFullStateJump(peers, link, "reconnect", stall, hold));

        // T3 — the same for a guest that applies the host's corrective reset late.
        [TestCaseSource(nameof(Resets))]
        public void AGuestThatAppliesACorrectiveResetLate_FollowsTheHost(int peers, int link, int stall)
        {
            var run = RunAFullStateJump(peers, link, "reset", stall);
            Assert.AreEqual(peers - 1, run.GuestsReset, $"precondition: the reset reached every guest {run}");
            AssertFollows(run);
        }

        static IEnumerable<TestCaseData> TwoPeerJumps()
        {
            var seen = new HashSet<string>();
            IEnumerable<object[]> Forms()
            {
                foreach (var (stall, link) in StalledForms)
                {
                    yield return new object[] { link, "resync", stall, 0 };
                    yield return new object[] { link, "reconnect", stall, 2 };
                    yield return new object[] { link, "reconnect", stall, 20 };
                }
                foreach (var (stall, link) in new[] { (10, 1), (20, 1), (20, 4), (20, 8), (20, 12) })
                    yield return new object[] { link, "reset", stall, 0 };
                foreach (int link in new[] { 8, 12, 15 })
                {
                    foreach (int stall in new[] { 0, 20 })
                    {
                        yield return new object[] { link, "resync", stall, 0 };
                        yield return new object[] { link, "reconnect", stall, 2 };
                    }
                }
            }
            foreach (var f in Forms())
            {
                if (seen.Add(string.Join(" ", f)))
                    yield return new TestCaseData(f);
            }
        }

        // T4 — with two peers the window does not run the guest ahead of the host.
        [TestCaseSource(nameof(TwoPeerJumps))]
        public void TwoPeers_TheGuestDoesNotRunAheadOfTheHost(int link, string ev, int stall, int hold)
        {
            var run = RunAFullStateJump(2, link, ev, stall, hold);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.LessOrEqual(run.AheadMost, MostAhead, $"g1 ahead of the host after the apply {run}");
        }

        // T5 — with no full state mid-match the guest runs with the host.
        [Test]
        public void NoFullState_TheGuestRunsWithTheHost([Values(2, 3)] int peers, [Values(4, 12)] int link)
        {
            var run = RunAFullStateJump(peers, link, "none", 0);
            Assert.AreEqual(-1, run.ApplyFrame, $"precondition: g1 applied no state {run}");
            Assert.That(run.Lag, Is.InRange(0, 1), $"g1 behind the host at the end {run}");
        }

        // T1 — with four peers and no full state, a guest that has not measured its round trip to the host yet and whose link
        // carries its messages 12 frames late runs part of that link behind the host (7 ticks, as Specification gives): the
        // median of the other peers' readings hides its link, so it reads part of the link as lead.
        [Test]
        public void NoFullState_FourPeers_AGuestOnASlowLinkRunsPartOfItBehind()
        {
            var run = RunAFullStateJump(4, 12, "none", 0, inputs: "none");
            Assert.AreEqual(-1, run.ApplyFrame, $"precondition: g1 applied no state {run}");
            Assert.That(run.Lag, Is.InRange(6, 8), $"g1 behind the host at the end {run}");
        }

        // T5 — a guest that has not measured its round trip to the host yet and whose loop stops again past its window, with
        // no full state, is not pulled back up: three peers with inputs leave the lag where the stall put it.
        [Test]
        public void AStallPastTheWindow_StaysBehind([Values(1, 4)] int link)
        {
            const int laterStall = 5;
            var run = RunAFullStateJump(3, link, "resync", 0, laterStall: laterStall);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.Less(run.ApplyFrame + WindowFrames + 20 + laterStall, EventFrame + FramesAfter, $"precondition: the later stall ended in the run {run}");
            Assert.GreaterOrEqual(run.Lag, laterStall, $"g1 behind the host at the end {run}");
        }

        // T5 — a late joiner's catch-up end opens no window while the joiner has not measured its round trip to the host: it
        // ends about the catch-up's end threshold behind the newest confirmed tick, itself a link behind the host.
        [Test]
        public void ALateJoinersCatchupEnd_OpensNoWindow([Values(3, 8, 12)] int link)
        {
            const int hold = 20;
            Start(3);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt");
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            late.Transport.LinkLatencyFrames = link;
            SendInputs(late, "alt");
            for (int i = 0; i < hold; i++)
                TickWithout(late);
            bool active = false;
            for (int frame = 1; frame <= FramesAfter; frame++)
            {
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
                if (!active && late.Phase == SessionPhase.Playing && !_h.IsCatchingUp(late) && late.Engine.CurrentTick > 0)
                {
                    active = true;
                    foreach (var p in _h.AllPeers)
                        p.Engine.ApplyExtraDelay(RoundTripExtraDelay(link), ExtraDelaySource.DynamicPush);
                }
            }
            int lag = Host.Engine.CurrentTick - late.Engine.CurrentTick;
            Assert.IsTrue(active, "precondition: the late joiner finished its catch-up");
            Assert.GreaterOrEqual(lag, link + CatchupEndBehind - 1, $"the late joiner's lag behind the host at the end ({Describe(late)} host {Describe(Host)})");
        }

        // T5 — the same for an app restarted to reconnect.
        [Test]
        public void ANewAppsCatchupEnd_OpensNoWindow([Values(3, 8)] int link)
        {
            const int stall = 20;
            Start(3);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt");
            var old = G1;
            old.Transport.LinkLatencyFrames = link;
            TestPeer current = old;
            int stallLeft = -1;
            for (int frame = 1; frame <= FramesAfter; frame++)
            {
                if (frame == 30)
                    old.Transport.Disconnect();
                if (frame == 32)
                {
                    var transport = new TestTransport();
                    current = _h.ColdReconnectGuest(old, transport, insideConnectionCallback: false, deterministicHash: true);
                    SendInputs(current, "alt");
                    transport.LinkLatencyFrames = link;
                    BaselineExtraDelayField.SetValue(current.Engine, RoundTripExtraDelay(link));
                    stallLeft = stall;
                }
                if (stallLeft > 0)
                {
                    TickWithout(current);
                    stallLeft--;
                }
                else
                {
                    _h.Tick();
                    AgeTheHostsWallClockCooldowns();
                }
            }
            int lag = Host.Engine.CurrentTick - current.Engine.CurrentTick;
            Assert.AreNotSame(old, current, "precondition: a new app reconnected");
            Assert.IsFalse(_h.IsCatchingUp(current), "precondition: the new app finished its catch-up");
            Assert.GreaterOrEqual(lag, link + CatchupEndBehind - 1, $"the new app's lag behind the host at the end ({Describe(current)} host {Describe(Host)})");
        }

        // T6 — after a resync the guest's own commands land on every tick once, with its extra delay unchanged.
        [TestCaseSource(nameof(Resyncs))]
        public void AGuestThatResyncs_SendsEachOfItsTicksOnce(int peers, int link, int stall)
        {
            var run = RunAFullStateJump(peers, link, "resync", stall);
            Assert.IsTrue(run.ExtraDelayHeld, $"precondition: g1's extra delay held from the event to the end {run}");
            Assert.Greater(run.OwnSent, 0, $"precondition: g1 sent commands after the apply {run}");
            Assert.AreEqual(0, run.OwnRepeats, $"g1's own commands stamped on a tick already sent {run}");
            Assert.AreEqual(0, run.OwnGaps, $"ticks g1's own commands skipped {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // T7 — the window runs at most one tick more than a frame's own: two in a frame with the harness's frame time.
        [TestCaseSource(nameof(Resyncs))]
        public void AGuestThatResyncs_RunsAtMostTwoTicksAFrame(int peers, int link, int stall)
        {
            var run = RunAFullStateJump(peers, link, "resync", stall);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.LessOrEqual(run.TicksInAFrameMost, 2, $"ticks g1 ran in a frame after the apply {run}");
        }

        // ── Several frames a tick: the window counts time ──

        static IEnumerable<TestCaseData> StalledJumpsWithSeveralFramesATick(IEnumerable<(int Stall, int Link)> forms)
        {
            foreach (int framesATick in FramesATick)
                foreach (int peers in new[] { 2, 3, 4 })
                    foreach (var (stall, link) in forms)
                        yield return new TestCaseData(peers, link, stall, framesATick);
        }

        static IEnumerable<TestCaseData> ResyncsWithSeveralFramesATick() => StalledJumpsWithSeveralFramesATick(StalledForms);

        static IEnumerable<TestCaseData> ResetsWithSeveralFramesATick()
            => StalledJumpsWithSeveralFramesATick(new[] { (10, 1), (20, 1), (20, 4), (20, 8), (20, 12) });

        // With several frames a tick, a guest that resyncs follows the host as with one: the window lasts as long and
        // takes one tick more per tick interval.
        [TestCaseSource(nameof(ResyncsWithSeveralFramesATick))]
        public void AGuestThatResyncs_FollowsTheHost_WithSeveralFramesATick(int peers, int link, int stall, int framesATick)
            => AssertFollows(RunAFullStateJump(peers, link, "resync", stall, framesATick: framesATick));

        // The same for a guest that reconnects within the session, its link down for 20 ticks' time.
        [TestCaseSource(nameof(ResyncsWithSeveralFramesATick))]
        public void AGuestThatReconnectsWithinTheSession_FollowsTheHost_WithSeveralFramesATick(int peers, int link, int stall, int framesATick)
            => AssertFollows(RunAFullStateJump(peers, link, "reconnect", stall, 20, framesATick: framesATick));

        // The same for a guest that applies the host's corrective reset late.
        [TestCaseSource(nameof(ResetsWithSeveralFramesATick))]
        public void AGuestThatAppliesACorrectiveResetLate_FollowsTheHost_WithSeveralFramesATick(int peers, int link, int stall, int framesATick)
        {
            var run = RunAFullStateJump(peers, link, "reset", stall, framesATick: framesATick);
            Assert.AreEqual(peers - 1, run.GuestsReset, $"precondition: the reset reached every guest {run}");
            AssertFollows(run);
        }

        static IEnumerable<TestCaseData> TwoPeerJumpsWithSeveralFramesATick()
        {
            foreach (int framesATick in FramesATick)
                foreach (var data in TwoPeerJumps())
                    yield return new TestCaseData(data.Arguments.Append(framesATick).ToArray());
        }

        // With two peers and several frames a tick the guest runs at most one tick further ahead of the host than with
        // one: the host's ticks and the guest's extra ones fall on different frames of an interval.
        [TestCaseSource(nameof(TwoPeerJumpsWithSeveralFramesATick))]
        public void TwoPeers_TheGuestDoesNotRunAheadOfTheHost_WithSeveralFramesATick(int link, string ev, int stall, int hold, int framesATick)
        {
            var run = RunAFullStateJump(2, link, ev, stall, hold, framesATick: framesATick);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.LessOrEqual(run.AheadMost, MostAhead + 1, $"g1 ahead of the host after the apply {run}");
        }

        static IEnumerable<TestCaseData> LongFrames()
        {
            foreach (int framesATick in new[] { 1, 4 })
                foreach (int at in new[] { 38, 60, 158 })
                    foreach (int peers in at == 158 ? new[] { 2, 3 } : new[] { 2, 3, 4 })
                        foreach (var (stall, link) in StalledForms)
                            yield return new TestCaseData(peers, link, stall, at, framesATick);
        }

        // One frame of several tick intervals while the window is open — across the warm-up's end (38), mid-window (60)
        // or across the cap (158) — runs at most one tick more than the host's in that frame, and the guest follows. Four
        // peers run at 38 and 60 only: across the cap, the window can close on a lag four peers' estimate has not caught.
        [TestCaseSource(nameof(LongFrames))]
        public void AGuestThatResyncs_FollowsTheHostThroughALongFrame(int peers, int link, int stall, int at, int framesATick)
        {
            var run = RunAFullStateJump(peers, link, "resync", stall, framesATick: framesATick, longFrameAt: at);
            Assert.GreaterOrEqual(run.LongFrameTicks, 0, $"precondition: the long frame came in the run {run}");
            Assert.LessOrEqual(run.LongFrameTicks, run.HostLongFrameTicks + 1, $"ticks g1 ran in the long frame, against the host's {run}");
            AssertFollows(run);
        }

        // ── A lag that comes back within the window ──

        const int BundleIntervals = 10;
        const int StandIntervals = 10;

        static IEnumerable<TestCaseData> BundledLinks()
        {
            foreach (int framesATick in new[] { 1, 2, 4 })
                foreach (int at in new[] { 45, 50, 80 })
                    foreach (var (stall, link) in StalledForms)
                        yield return new TestCaseData(4, link, stall, at, framesATick);
        }

        // T2 — with four peers, g1's link holds its messages both ways for 10 tick intervals while the window is open (45,
        // 50 or 80 intervals after the apply) and lets them go in one frame: the guest reads as no longer behind while the
        // link holds, and follows the host once the messages arrive.
        [TestCaseSource(nameof(BundledLinks))]
        public void AGuestThatResyncs_FollowsTheHostThroughABundledLink(int peers, int link, int stall, int at, int framesATick)
            => AssertFollows(RunAFullStateJump(peers, link, "resync", stall, framesATick: framesATick, longFrameAt: at,
                longFrameIntervals: BundleIntervals, longFrameOf: "link"));

        static IEnumerable<TestCaseData> HostStands()
        {
            foreach (int framesATick in new[] { 1, 4 })
                foreach (int peers in new[] { 2, 4 })
                    foreach (int at in new[] { 80, 120 })
                        yield return new TestCaseData(peers, 4, 20, at, framesATick);
        }

        // T4 — the host stands for 10 tick intervals after g1's apply (80 or 120 intervals) and runs that time in one
        // frame: it runs every tick of it, so no peer rolls back late and g1 is not left ahead. A dev build clamps the
        // ticks of a long frame (TickDriftWarnMultiplier) and leaves g1 ahead here, so the form runs in a build without it.
        [TestCaseSource(nameof(HostStands))]
        public void AHostThatStandsAndRunsTheTimeInOneFrame_LeavesNoGuestAhead(int peers, int link, int stall, int at, int framesATick)
        {
#if DEBUG || UNITY_EDITOR
            Assert.Ignore("a dev build clamps the ticks of a long frame");
#else
            var run = RunAFullStateJump(peers, link, "resync", stall, framesATick: framesATick, longFrameAt: at,
                longFrameIntervals: StandIntervals, longFrameOf: "host");
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.GreaterOrEqual(run.HostLongFrameTicks, 0, $"precondition: the host's long frame came in the run {run}");
            Assert.AreEqual(0, run.LateRollbacks, $"rollbacks of the host and the other peers in the last {LateFrames} frames {run}");
            Assert.LessOrEqual(run.AheadMost, MostAhead + (framesATick > 1 ? 1 : 0), $"g1 ahead of the host after the apply {run}");
            Assert.GreaterOrEqual(run.Lag, -MostAhead, $"g1 ahead of the host at the end {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
#endif
        }

        // T15 — past the warm-up, a round that reads the guest as not behind takes no tick, clears the samples and leaves
        // the window open; samples that read it as behind then take ticks, and the window closes at its cap.
        [Test]
        public void ARoundThatReadsTheGuestNotBehind_ClearsTheSamples_AndTheWindowClosesAtItsCap([Values(1, 4)] int framesATick)
        {
            Assert.IsNotNull(FollowWindowOpenField, "_followWindowOpen is missing");
            Assert.IsNotNull(FollowWindowWarmField, "_followWindowWarm is missing");
            Start(2);
            var engine = G1.Engine;
            var timeSync = (TimeSyncService)TimeSyncField.GetValue(engine);
            var open = (Action)OpenFollowWindowMethod.CreateDelegate(typeof(Action), engine);
            var take = (Func<float, bool>)TakeFollowWindowTickMethod.CreateDelegate(typeof(Func<float, bool>), engine);
            var end = (Action<bool>)EndFollowWindowTickMethod.CreateDelegate(typeof(Action<bool>), engine);
            bool IsOpen() => (bool)FollowWindowOpenField.GetValue(engine);
            float frameSeconds = TickSeconds / framesATick;
            int frames = 0;
            // One frame with a sample of `local` and `remote` advantage; whether the window took a tick.
            bool Frame(float local, float remote)
            {
                frames++;
                timeSync.AdvanceFrame(local, remote);
                if (!take(frameSeconds))
                    return false;
                end(true);
                return true;
            }

            open();
            while (!(bool)FollowWindowWarmField.GetValue(engine) && frames < WindowFrames * framesATick)
                Frame(0f, 0f);
            Assert.IsTrue((bool)FollowWindowWarmField.GetValue(engine), "precondition: the warm-up ended");
            Assert.AreEqual(0, timeSync.SampleCount, "precondition: the warm-up's end cleared the samples");

            int taken = 0;
            for (int i = 0; i < TimeSyncService.MIN_UNIQUE_FRAMES; i++)
                if (Frame(0f, 0f))
                    taken++;
            Assert.AreEqual(0, taken, "ticks taken on samples that read the guest as not behind");
            Assert.IsTrue(IsOpen(), "the window after a round that read the guest as not behind");
            Assert.AreEqual(0, timeSync.SampleCount, "samples left after a round that read the guest as not behind");

            // Samples that read the guest as four ticks behind.
            for (int i = 0; i < 12 * framesATick; i++)
                if (Frame(4f, -4f))
                    taken++;
            Assert.Greater(taken, 0, "ticks taken within 12 intervals of samples that read the guest as behind");

            while (frames < (WindowFrames - 5) * framesATick)
                Frame(4f, -4f);
            Assert.IsTrue(IsOpen(), "the window short of its cap");
            while (frames < (WindowFrames + 5) * framesATick)
                Frame(4f, -4f);
            Assert.IsFalse(IsOpen(), "the window past its cap");
        }

        static IEnumerable<TestCaseData> IdleLongFrames()
        {
            foreach (int link in new[] { 4, 12 })
                foreach (int framesATick in new[] { 1, 4 })
                    foreach (int at in new[] { 38, 60 })
                        foreach (int intervals in new[] { 5, 10 })
                            if (!(link == 4 && framesATick == 1 && at == 60))
                                yield return new TestCaseData(link, framesATick, at, intervals);
        }

        // T16 — two peers with no inputs, and a long frame of every peer while the window is open (38 or 60 intervals
        // after the apply, 5 or 10 intervals long): g1 runs three ticks or more ahead of the host after it, and the last
        // frame it does falls within 120 intervals of the apply — a round that reads it that far ahead closes the window
        // and the throttle slows it. (At link 4 with one frame a tick, the long frame at 60 leaves no lead of three.)
        [TestCaseSource(nameof(IdleLongFrames))]
        public void AnIdleGuestALongFrameRanAhead_IsSlowedWithinTheWindow(int link, int framesATick, int at, int intervals)
        {
            var run = RunAFullStateJump(2, link, "resync", 20, inputs: "none", framesATick: framesATick, longFrameAt: at,
                longFrameIntervals: intervals);
            Assert.Greater(run.ThrottledLeadFrames, 0, $"precondition: g1 ran {ThrottledLead} ticks or more ahead after the long frame {run}");
            Assert.LessOrEqual(run.LastThrottledLeadFrame / framesATick, SlowedWithinIntervals,
                $"intervals after the apply of g1's last frame {ThrottledLead} ticks or more ahead ({run.ThrottledLeadFrames} frames) {run}");
        }

        // T41 — with g1's round trip to the host known (400 ms, a link of 9 ticks), a round of samples that read the
        // exchanged means as level takes no tick with two peers or three, where the window reads the means the throttle
        // reads, and takes ticks with four, where it reads the local channel plus the link.
        [Test]
        public void TheWindowReadsTheLink_OnlyWithThreeRemotesOrMore([Values(2, 3, 4)] int peers)
        {
            Assert.IsNotNull(HostRttSmootherField, "_hostRttSmoother is missing");
            Assert.IsNotNull(RemoteTicksField, "_remoteTicks is missing");
            Assert.IsNotNull(FollowWindowWarmField, "_followWindowWarm is missing");
            Start(peers);
            var engine = G1.Engine;
            var timeSync = (TimeSyncService)TimeSyncField.GetValue(engine);
            var open = (Action)OpenFollowWindowMethod.CreateDelegate(typeof(Action), engine);
            var take = (Func<float, bool>)TakeFollowWindowTickMethod.CreateDelegate(typeof(Func<float, bool>), engine);
            var end = (Action<bool>)EndFollowWindowTickMethod.CreateDelegate(typeof(Action<bool>), engine);
            Assert.AreEqual(peers - 1, ((System.Collections.ICollection)RemoteTicksField.GetValue(engine)).Count,
                "precondition: g1's remotes");
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < PlayerRttSmoother.MIN_SAMPLES; i++)
                smoother.OnSample(400);
            HostRttSmootherField.SetValue(G1.NetworkService, smoother);
            Assert.IsTrue(G1.NetworkService.TryGetHostRoundTripMs(out int roundTrip) && roundTrip == 400,
                "precondition: g1's round trip to the host");
            int frames = 0;
            bool Frame()
            {
                frames++;
                timeSync.AdvanceFrame(0f, 0f);
                if (!take(TickSeconds))
                    return false;
                end(true);
                return true;
            }

            open();
            while (!(bool)FollowWindowWarmField.GetValue(engine) && frames < WindowFrames)
                Frame();
            Assert.IsTrue((bool)FollowWindowWarmField.GetValue(engine), "precondition: the warm-up ended");
            int taken = 0;
            for (int i = 0; i < 3 * TimeSyncService.MIN_UNIQUE_FRAMES; i++)
                if (Frame())
                    taken++;
            if (peers < 4)
                Assert.AreEqual(0, taken, $"ticks taken with {peers - 1} remotes on samples that read the means as level");
            else
                Assert.Greater(taken, 0, "ticks taken with three remotes on samples that read the local channel as level");
        }

        // T49 — the window reads the link only with three live remotes or more: four peers, one of g1's remotes disconnected
        // or its sample stale, and the round of level samples T41 runs takes no tick, as with three peers.
        [Test]
        public void TheWindowReadsTheLink_OnlyWithThreeLiveRemotesOrMore([Values("disconnected", "stale")] string form)
        {
            Assert.IsNotNull(HostRttSmootherField, "_hostRttSmoother is missing");
            Assert.IsNotNull(RemoteTicksField, "_remoteTicks is missing");
            Assert.IsNotNull(FollowWindowWarmField, "_followWindowWarm is missing");
            Start(4);
            var engine = G1.Engine;
            int other = _h.Guests[2].LocalPlayerId;
            if (form == "disconnected")
            {
                engine.NotifyPlayerDisconnected(other);
            }
            else
            {
                var remotes = (Dictionary<int, (int RemoteTick, int RemoteAdvantage, int ReceivedAtTick)>)RemoteTicksField.GetValue(engine);
                var sample = remotes[other];
                remotes[other] = (sample.RemoteTick, sample.RemoteAdvantage, engine.CurrentTick - 1000);
            }
            Assert.AreEqual(3, ((System.Collections.ICollection)RemoteTicksField.GetValue(engine)).Count,
                "precondition: g1's remotes, the one out of play among them");
            var timeSync = (TimeSyncService)TimeSyncField.GetValue(engine);
            var open = (Action)OpenFollowWindowMethod.CreateDelegate(typeof(Action), engine);
            var take = (Func<float, bool>)TakeFollowWindowTickMethod.CreateDelegate(typeof(Func<float, bool>), engine);
            var end = (Action<bool>)EndFollowWindowTickMethod.CreateDelegate(typeof(Action<bool>), engine);
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < PlayerRttSmoother.MIN_SAMPLES; i++)
                smoother.OnSample(400);
            HostRttSmootherField.SetValue(G1.NetworkService, smoother);
            int frames = 0;
            bool Frame()
            {
                frames++;
                timeSync.AdvanceFrame(0f, 0f);
                if (!take(TickSeconds))
                    return false;
                end(true);
                return true;
            }

            open();
            while (!(bool)FollowWindowWarmField.GetValue(engine) && frames < WindowFrames)
                Frame();
            Assert.IsTrue((bool)FollowWindowWarmField.GetValue(engine), "precondition: the warm-up ended");
            int taken = 0;
            for (int i = 0; i < 3 * TimeSyncService.MIN_UNIQUE_FRAMES; i++)
                if (Frame())
                    taken++;
            Assert.AreEqual(0, taken, $"ticks taken with two live remotes and one {form} on samples that read the means as level");
        }

        // T50 — with no live remote sample a guest's link alone opens no window: four peers, every guest on a link of 22
        // frames and with a round trip to the host of 1,100 ms, a link read as 23 ticks, past the far-behind threshold, and
        // the host held for 400 frames so every sample the guests have goes stale. g1's window never opens, and g1 runs no
        // tick ahead of g2.
        [Test]
        public void WithNoLiveRemoteSample_TheLinkAloneOpensNoWindow()
        {
            Assert.IsNotNull(HostRttSmootherField, "_hostRttSmoother is missing");
            Assert.IsNotNull(FollowWindowOpenField, "_followWindowOpen is missing");
            Start(4);
            foreach (var guest in _h.Guests)
            {
                var smoother = new PlayerRttSmoother();
                for (int i = 0; i < PlayerRttSmoother.MIN_SAMPLES; i++)
                    smoother.OnSample(1100);
                HostRttSmootherField.SetValue(guest.NetworkService, smoother);
                guest.Transport.LinkLatencyFrames = 22;
            }
            for (int i = 0; i < 120; i++)
                _h.Tick();
            Assert.IsTrue(G1.NetworkService.TryGetHostRoundTripMs(out int roundTrip) && roundTrip == 1100,
                "precondition: g1's round trip to the host");
            var g2 = _h.Guests[1];
            int g1Start = G1.Engine.CurrentTick, g2Start = g2.Engine.CurrentTick;
            int framesOpen = 0, mostAhead = 0;
            for (int f = 0; f < 400; f++)
            {
                _h.TickExcept(Host);
                if ((bool)FollowWindowOpenField.GetValue(G1.Engine))
                    framesOpen++;
                mostAhead = Math.Max(mostAhead, (G1.Engine.CurrentTick - g1Start) - (g2.Engine.CurrentTick - g2Start));
            }
            Assert.AreEqual(0, framesOpen, "frames g1's window was open");
            Assert.AreEqual(0, mostAhead, "ticks g1 ran ahead of g2 at the most");
        }

        // T8 — opening the window, warming up, estimating and taking ticks allocate nothing, at one frame a tick and at
        // several.
        [Test]
        public void TheWindowAllocatesNothing([Values(1, 4)] int framesATick)
        {
            Assert.IsNotNull(OpenFollowWindowMethod, "a reflected method is missing");
            Assert.IsNotNull(TakeFollowWindowTickMethod, "a reflected method is missing");
            Assert.IsNotNull(EndFollowWindowTickMethod, "a reflected method is missing");
            Start(2);
            var engine = G1.Engine;
            Assert.IsTrue(engine.IsTimeSyncEnabled, "precondition: time sync is on");
            var timeSync = (TimeSyncService)TimeSyncField.GetValue(engine);
            var open = (Action)OpenFollowWindowMethod.CreateDelegate(typeof(Action), engine);
            var take = (Func<float, bool>)TakeFollowWindowTickMethod.CreateDelegate(typeof(Func<float, bool>), engine);
            var end = (Action<bool>)EndFollowWindowTickMethod.CreateDelegate(typeof(Action<bool>), engine);
            float frameSeconds = TickSeconds / framesATick;
            int taken = 0;
            void Window()
            {
                open();
                for (int f = 0; f < WindowFrames * framesATick; f++)
                {
                    // Samples that read this peer as four ticks behind.
                    timeSync.AdvanceFrame(4f, -4f);
                    if (take(frameSeconds))
                    {
                        taken++;
                        end(true);
                    }
                }
            }

            Window();
            Assert.Greater(taken, 0, "precondition: the window took ticks");
            long bytes = AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 20; i++)
                    Window();
            });
            Assert.AreEqual(0, bytes, "bytes allocated opening the window, warming up, estimating and taking ticks");
        }
    }
}
