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
    /// others in time again and no peer keeps rolling back to the end of the match. The window counts time, so a guest
    /// with several frames a tick follows the same way. A late joiner's or a new app's catch-up end opens no window, and a
    /// peer that stops later, past the window, is not pulled back up.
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
            TestTransport.AdvanceFrame();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                    p.NetworkService.Update();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                    p.Engine.Update(0.025f);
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
            public string Stopped = "";

            public bool Follows => Stopped.Length == 0;

            public override string ToString()
                => $"[{Form}] applied at frame {ApplyFrame} lag at the apply {LagAtTheApply} delay {DelayAtTheApply} host rollbacks early {HostRollbacksEarly} late rollbacks {LateRollbacks} " +
                   $"lag {Lag} ahead {AheadMost} ticks in a frame {TicksInAFrameMost} desync {Desyncs} resync {ResyncRequests} guests reset {GuestsReset} " +
                   $"own sent {OwnSent} repeats {OwnRepeats} gaps {OwnGaps} extra delay held {ExtraDelayHeld} long frame ticks {LongFrameTicks} host {HostLongFrameTicks} stopped [{Stopped}]";
        }

        static string FormKey(int peers, int link, string ev, int stall, int hold, string inputs, int laterStall, int framesATick, int longFrameAt)
            => $"peers {peers} link {link} {ev}{(ev == "reconnect" ? $" hold {hold}" : "")} stall {stall} {inputs}" +
               $"{(laterStall > 0 ? $" later stall {laterStall}" : "")}" +
               $"{(framesATick > 1 ? $" {framesATick} frames a tick" : "")}" +
               $"{(longFrameAt >= 0 ? $" long frame at {longFrameAt}" : "")}";

        // `peers` (host included) with the round-trip extra delay of g1's link, inputs `inputs`. At frame 120 g1 asks for a
        // resync ("resync"), drops for `hold` frames and comes back within the session ("reconnect"), or the host resets
        // the match ("reset"). g1's loop stops for `stall` frames before it applies the state: from the frame the host
        // serves its request, or from the reset. 400 frames follow. With `laterStall`, g1's loop stops again for that many
        // frames, with no full state, once the window it opened at the apply is past its cap.
        // With `framesATick`, every peer runs that many frames to a tick interval of time: the frame counts above, the
        // link, the stall and the hold are that many times as many frames, so the run takes the same time. With
        // `longFrameAt`, one frame that many tick intervals after the apply lasts `LongFrameIntervals` intervals.
        Run RunAFullStateJump(int peers, int link, string ev, int stall, int hold = 0, string inputs = "alt", int laterStall = 0,
            int framesATick = 1, int longFrameAt = -1)
        {
            string key = FormKey(peers, link, ev, stall, hold, inputs, laterStall, framesATick, longFrameAt);
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            int k = framesATick;
            float frameSeconds = TickSeconds / k;
            Start(peers, k);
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
            for (frame = 1; frame <= total; frame++)
            {
                bool longFrame = longFrameAt >= 0 && run.ApplyFrame >= 0 && frame == run.ApplyFrame + longFrameAt * k;
                float deltaTime = longFrame ? TickSeconds * LongFrameIntervals : frameSeconds;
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
                else
                    _h.Tick(deltaTime);
                RunWhileDisconnected(G1, deltaTime);
                AgeTheHostsWallClockCooldowns(deltaTime);

                int hostNow = Host.Engine.CurrentTick, g1Now = G1.Engine.CurrentTick;
                if (run.ApplyFrame == frame)
                {
                    run.LagAtTheApply = hostNow - g1Now;
                    run.DelayAtTheApply = G1.Engine.InputDelay + G1.Engine.RecommendedExtraDelay;
                }
                else if (longFrame)
                {
                    run.LongFrameTicks = g1Now - prevG1;
                    run.HostLongFrameTicks = hostNow - hostBefore;
                }
                else if (applied)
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

        // T5 — a guest whose loop stops again past its window, with no full state, is not pulled back up: three peers with
        // inputs leave the lag where the stall put it.
        [Test]
        public void AStallPastTheWindow_StaysBehind([Values(1, 4)] int link)
        {
            const int laterStall = 5;
            var run = RunAFullStateJump(3, link, "resync", 0, laterStall: laterStall);
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.Less(run.ApplyFrame + WindowFrames + 20 + laterStall, EventFrame + FramesAfter, $"precondition: the later stall ended in the run {run}");
            Assert.GreaterOrEqual(run.Lag, laterStall, $"g1 behind the host at the end {run}");
        }

        // T5 — a late joiner's catch-up end opens no window: it ends about the catch-up's end threshold behind the newest
        // confirmed tick, itself a link behind the host.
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
                    foreach (int peers in new[] { 2, 3 })
                        foreach (var (stall, link) in StalledForms)
                            yield return new TestCaseData(peers, link, stall, at, framesATick);
        }

        // One frame of several tick intervals while the window is open — across the warm-up's end (38), mid-window (60)
        // or across the cap (158) — runs at most one tick more than the host's in that frame, and the guest follows.
        [TestCaseSource(nameof(LongFrames))]
        public void AGuestThatResyncs_FollowsTheHostThroughALongFrame(int peers, int link, int stall, int at, int framesATick)
        {
            var run = RunAFullStateJump(peers, link, "resync", stall, framesATick: framesATick, longFrameAt: at);
            Assert.GreaterOrEqual(run.LongFrameTicks, 0, $"precondition: the long frame came in the run {run}");
            Assert.LessOrEqual(run.LongFrameTicks, run.HostLongFrameTicks + 1, $"ticks g1 ran in the long frame, against the host's {run}");
            AssertFollows(run);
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
