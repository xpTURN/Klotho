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
    /// A peer-to-peer peer that is ahead while no input is pressed holds back its ticks. The wait it reads is the mean of
    /// the last frame advantages, which trails the true advantage; re-arming on that mean after a wait would run past zero
    /// by about fifteen ticks plus the link, and between two peers each overrun is the other's lead — a swing that never
    /// ends, and once input starts, the peer ahead rolls back every frame to the end of the match. A wait that uses up its
    /// budget clears the advantage samples, so the next one reads only what came after it.
    /// </summary>
    [TestFixture]
    public class P2PThrottleOvershootTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const int FramesAfter = 400;
        const int LateFrames = 200;
        const int InputDelay = 4;
        const int MostSwing = 2;
        const int MostLag = 2;
        const int LeastShakeLag = 4;

        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo EngineLoggerField = typeof(KlothoEngine).GetField("_logger", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly FieldInfo ThrottleBudgetField = typeof(KlothoEngine).GetField("_throttleBudget", Priv);
        static readonly FieldInfo ThrottleNeedsTickField = typeof(KlothoEngine).GetField("_throttleNeedsTick", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        int _seqBase;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { LastResyncResponseTimeField, LastCorrectiveResetMsField, LastResyncFailureReportMsField,
                         EngineLoggerField, ServiceLoggerField, ThrottleBudgetField, ThrottleNeedsTickField })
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

        void Start(int peers)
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
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
            _seqBase = 0;
        }

        // "none" sends nothing. "alt" sends A and B in turn on every pre-tick; "na@F" from frame F on (input starts),
        // "an@F" until frame F (input stops). `first` gets the tick of the first command stamped.
        void SendInputs(TestPeer peer, string inputs, Func<int> frame, Action<int> first = null)
        {
            if (inputs == "none")
                return;
            int from = 0, until = int.MaxValue;
            if (inputs.StartsWith("na@"))
                from = int.Parse(inputs.Substring(3));
            else if (inputs.StartsWith("an@"))
                until = int.Parse(inputs.Substring(3));
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                int f = frame();
                if (f < from || f >= until)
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
                peer.Engine.InputCommand(command);
                if (n == 0)
                    first?.Invoke(command.Tick);
                n++;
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

        // ── A shake, then 400 frames ──

        sealed class Run
        {
            public string Form;
            public int Link;
            public int LagAtTheShakeEnd = int.MinValue;
            public int HostStood, G1Stood;
            public int LateLeast = int.MaxValue, LateMost = int.MinValue, Lag;
            public int LateRollbacks, Desyncs;
            public int G1FirstCommandTick = -1;
            public bool G1CommandVerified;

            public int Swing => LateMost - LateLeast;
            public int Delay => InputDelay + RoundTripExtraDelay(Link);

            public override string ToString()
                => $"[{Form}] lag at the shake end {LagAtTheShakeEnd} stood host {HostStood} g1 {G1Stood} late lag {LateLeast}..{LateMost} " +
                   $"lag {Lag} delay {Delay} late rollbacks {LateRollbacks} desync {Desyncs} g1 first command {G1FirstCommandTick} verified {G1CommandVerified}";
        }

        // `peers` (host included) with g1's link `link` and every peer at its round-trip extra delay, inputs `inputs`. At
        // frame 120: g1's loop stops for `amount` frames ("stall"), the host's does ("hstall"), or g1 asks for a resync and
        // its loop stops for `amount` frames from the frame the host serves it ("resync"). 400 frames follow. Lag is the
        // host's current tick minus g1's, read each frame. A peer "stood" in a frame its loop ran without its tick moving.
        Run RunAShake(int peers, int link, string shake, int amount, string inputs)
        {
            Start(peers);
            var run = new Run { Form = $"peers {peers} link {link} {shake} {amount} {inputs}", Link = link };
            var all = _h.AllPeers.ToList();
            Assert.AreEqual(InputDelay, G1.Engine.InputDelay, "precondition: the harness's input delay");
            int frame = 0;
            int total = EventFrame + FramesAfter;
            int lateFrom = total - LateFrames + 1;
            foreach (var peer in all)
            {
                var p = peer;
                SendInputs(p, inputs, () => frame, p == G1 ? (Action<int>)(t => run.G1FirstCommandTick = t) : null);
                p.Engine.OnRollbackExecuted += (a, b) => { if (frame >= lateFrom) run.LateRollbacks++; };
                p.Engine.OnDesyncDetected += (l, r) => { if (frame >= EventFrame) run.Desyncs++; };
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }

            G1.Transport.LinkLatencyFrames = link;
            int extraDelay = RoundTripExtraDelay(link);
            foreach (var peer in all)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);

            var stalled = shake == "hstall" ? Host : G1;
            int stallLeft = 0;
            bool served = false;
            bool applied = shake != "resync";
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || frame < EventFrame || peerId != G1.Transport.LocalPeerId)
                    return;
                served = true;
                stallLeft = amount;
            };
            G1.Engine.OnResyncCompleted += t => { if (frame >= EventFrame) applied = true; };

            bool over = false;
            int prevHost = Host.Engine.CurrentTick, prevG1 = G1.Engine.CurrentTick;
            for (frame = 1; frame <= total; frame++)
            {
                if (frame == EventFrame)
                {
                    if (shake == "resync")
                        RequestResyncMethod.Invoke(G1.Engine, null);
                    else
                        stallLeft = amount;
                }

                bool hostRan = true, g1Ran = true;
                if (stallLeft > 0)
                {
                    stallLeft--;
                    _h.TickExcept(stalled);
                    hostRan = stalled != Host;
                    g1Ran = stalled != G1;
                }
                else
                    _h.Tick();
                AgeTheHostsWallClockCooldowns();

                int hostNow = Host.Engine.CurrentTick, g1Now = G1.Engine.CurrentTick;
                int lag = hostNow - g1Now;
                if (over)
                {
                    if (hostRan && hostNow == prevHost)
                        run.HostStood++;
                    if (g1Ran && g1Now == prevG1)
                        run.G1Stood++;
                }
                else if (frame >= EventFrame && applied && stallLeft == 0)
                {
                    over = true;
                    run.LagAtTheShakeEnd = lag;
                }
                if (frame >= lateFrom)
                {
                    run.LateLeast = Math.Min(run.LateLeast, lag);
                    run.LateMost = Math.Max(run.LateMost, lag);
                }
                prevHost = hostNow;
                prevG1 = g1Now;
            }

            run.Lag = Host.Engine.CurrentTick - G1.Engine.CurrentTick;
            run.G1CommandVerified = run.G1FirstCommandTick >= 0 && Host.Engine.LastVerifiedTick >= run.G1FirstCommandTick;
            return run;
        }

        static void AssertTheShakeLeftALag(Run run)
            => Assert.GreaterOrEqual(Math.Abs(run.LagAtTheShakeEnd), LeastShakeLag, $"precondition: the shake left a lag {run}");

        static void AssertAPeerHeldBack(Run run)
            => Assert.Greater(run.HostStood + run.G1Stood, 0, $"precondition: a peer held back {run}");

        static void AssertNoSwing(Run run)
        {
            Assert.LessOrEqual(run.Swing, MostSwing, $"the lag swings {run}");
            Assert.LessOrEqual(Math.Abs(run.Lag), MostLag, $"the lag at the end {run}");
        }

        // ── Red at the start: the overrun ──

        // T1
        [TestCase(1, 4)] [TestCase(1, 10)] [TestCase(1, 20)]
        [TestCase(4, 4)] [TestCase(4, 10)] [TestCase(4, 20)]
        [TestCase(8, 4)] [TestCase(8, 10)] [TestCase(8, 20)]
        [TestCase(12, 4)] [TestCase(12, 10)] [TestCase(12, 20)]
        public void TwoPeersWithNoInput_AfterAGuestStalls_TheLagSettles(int link, int stall)
        {
            var run = RunAShake(2, link, "stall", stall, "none");

            AssertTheShakeLeftALag(run);
            AssertAPeerHeldBack(run);
            AssertNoSwing(run);
        }

        // T2 — a resync with no stall is the shape a release build reaches: a frozen loop's time comes back with its next
        // frame there, but the state the guest applies is a link behind.
        [TestCase(1, "hstall", 10)] [TestCase(4, "hstall", 10)] [TestCase(8, "hstall", 10)] [TestCase(12, "hstall", 10)]
        [TestCase(4, "resync", 0)] [TestCase(8, "resync", 0)]
        public void TwoPeersWithNoInput_AfterTheHostStallsOrAGuestResyncs_TheLagSettles(int link, string shake, int amount)
        {
            var run = RunAShake(2, link, shake, amount, "none");

            AssertTheShakeLeftALag(run);
            AssertAPeerHeldBack(run);
            AssertNoSwing(run);
        }

        // T3
        [TestCase(4, "stall", 10, 200)] [TestCase(4, "stall", 10, 300)] [TestCase(4, "resync", 10, 200)] [TestCase(4, "resync", 10, 300)]
        [TestCase(4, "resync", 0, 300)]
        [TestCase(8, "stall", 10, 200)] [TestCase(8, "stall", 10, 300)] [TestCase(8, "resync", 10, 200)] [TestCase(8, "resync", 10, 300)]
        [TestCase(8, "resync", 0, 300)]
        public void TwoPeers_InputStartingAfterAShake_RollsNothingBack(int link, string shake, int amount, int inputFrom)
        {
            var run = RunAShake(2, link, shake, amount, $"na@{inputFrom}");

            AssertTheShakeLeftALag(run);
            AssertAPeerHeldBack(run);
            Assert.IsTrue(run.G1CommandVerified, $"precondition: g1's input ran {run}");
            Assert.AreEqual(0, run.LateRollbacks, $"rollbacks in the last {LateFrames} frames {run}");
        }

        static IEnumerable<TestCaseData> ThreePeerForms()
        {
            foreach (var (shake, amount) in new[] { ("stall", 10), ("stall", 20), ("resync", 10) })
                foreach (int link in new[] { 1, 4, 8, 12, 15 })
                    foreach (var inputs in new[] { "none", "na@300" })
                        yield return new TestCaseData(link, shake, amount, inputs);
        }

        // T4 — with three, a guest's lag reads at three eighths to the others, so a small one is left as it is; it stays
        // within the delay.
        [TestCaseSource(nameof(ThreePeerForms))]
        public void ThreePeers_AfterAGuestsShake_NothingSwingsOrRollsBack(int link, string shake, int amount, string inputs)
        {
            var run = RunAShake(3, link, shake, amount, inputs);

            AssertTheShakeLeftALag(run);
            // Neither build holds back at link 8 after a stall of 10: that form pins the delay side alone.
            if (!(link == 8 && shake == "stall" && amount == 10))
                AssertAPeerHeldBack(run);
            if (inputs != "none")
                Assert.IsTrue(run.G1CommandVerified, $"precondition: g1's input ran {run}");
            Assert.LessOrEqual(run.Swing, MostSwing, $"the lag swings {run}");
            Assert.LessOrEqual(run.Lag + link, run.Delay, $"the lag and the link fit the delay {run}");
            Assert.AreEqual(0, run.LateRollbacks, $"rollbacks in the last {LateFrames} frames {run}");
        }

        // ── Green: what stays ──

        // T5 — below the throttle's threshold nothing holds back, before or after.
        [TestCase(1, 0)] [TestCase(1, 1)] [TestCase(1, 2)] [TestCase(1, 3)]
        [TestCase(4, 0)] [TestCase(4, 1)] [TestCase(4, 2)] [TestCase(4, 3)]
        [TestCase(12, 0)] [TestCase(12, 1)] [TestCase(12, 2)] [TestCase(12, 3)]
        public void TwoPeersWithNoInput_AfterASmallStall_TheLagStays(int link, int stall)
        {
            var run = RunAShake(2, link, "stall", stall, "none");

            AssertNoSwing(run);
        }

        // T6 — the throttle waits only while no input is pressed.
        [TestCase(4, "stall", 10)] [TestCase(4, "resync", 10)]
        [TestCase(12, "stall", 10)] [TestCase(12, "resync", 10)]
        public void TwoPeersPressingEveryTick_NeverHoldBack(int link, string shake, int amount)
        {
            var run = RunAShake(2, link, shake, amount, "alt");

            if (shake == "stall")
                Assert.GreaterOrEqual(run.Lag, LeastShakeLag, $"precondition: the stall's lag is left as it is {run}");
            Assert.AreEqual(0, run.HostStood + run.G1Stood, $"frames a peer held back {run}");
            Assert.AreEqual(0, run.LateRollbacks, $"rollbacks in the last {LateFrames} frames {run}");
        }

        // T7
        [TestCase(4, "stall", 10, 200)] [TestCase(4, "stall", 10, 300)] [TestCase(4, "resync", 10, 200)] [TestCase(4, "resync", 10, 300)]
        [TestCase(8, "stall", 10, 200)] [TestCase(8, "stall", 10, 300)] [TestCase(8, "resync", 10, 200)] [TestCase(8, "resync", 10, 300)]
        public void TwoPeers_InputStoppingAfterAShake_RollsNothingBack(int link, string shake, int amount, int inputUntil)
        {
            var run = RunAShake(2, link, shake, amount, $"an@{inputUntil}");

            AssertTheShakeLeftALag(run);
            Assert.AreEqual(0, run.LateRollbacks, $"rollbacks in the last {LateFrames} frames {run}");
        }

        // T10 — the frames a wait holds back, through the one that uses up its budget and clears the samples. Only the
        // host's engine runs in them.
        [Test]
        public void AWaitThatUsesUpItsBudget_AllocatesNothing()
        {
            Start(2);
            var engine = Host.Engine;
            Assert.IsTrue(engine.IsTimeSyncEnabled, "precondition: time sync is on");
            int Budget() => (int)ThrottleBudgetField.GetValue(engine);
            bool UsedUp() => (bool)ThrottleNeedsTickField.GetValue(engine);
            bool Armed() => Budget() > 0 && !UsedUp();

            // g1's loop runs every other frame: the host gets ahead, and g1's samples keep coming for the next wait. The
            // wait is taken up after a frame g1 did not run, so no message of g1's is left for the host to read in it.
            // Each held-back frame takes one from the budget, so the wait is over in as many frames as are left of it.
            int framesLeft = 0;
            void ToTheNextWait()
            {
                for (int i = 0; i < 200 && !Armed(); i++)
                {
                    _h.Tick();
                    _h.TickExcept(G1);
                }
                Assert.IsTrue(Armed(), "precondition: the host holds back");
                framesLeft = Budget();
            }

            void HoldBack()
            {
                for (int i = 0; i < framesLeft; i++)
                    engine.Update(0.025f);
            }

            var engineLogger = EngineLoggerField.GetValue(engine);
            var serviceLogger = ServiceLoggerField.GetValue(Host.NetworkService);
            EngineLoggerField.SetValue(engine, null);
            ServiceLoggerField.SetValue(Host.NetworkService, null);
            try
            {
                ToTheNextWait();
                HoldBack();
                Assert.IsTrue(UsedUp(), "precondition: the wait used up its budget");
                int tickBefore = 0;
                long bytes = AllocProbe.SmallestWindow(HoldBack, () =>
                {
                    ToTheNextWait();
                    tickBefore = engine.CurrentTick;
                });
                Assert.IsTrue(UsedUp(), "precondition: the measured wait used up its budget");
                Assert.AreEqual(tickBefore, engine.CurrentTick, "precondition: the measured frames held back");
                Assert.AreEqual(0, bytes, "bytes allocated by the frames of a wait, through the one that uses up its budget");
            }
            finally
            {
                EngineLoggerField.SetValue(engine, engineLogger);
                ServiceLoggerField.SetValue(Host.NetworkService, serviceLogger);
            }
        }
    }
}
