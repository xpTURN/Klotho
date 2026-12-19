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
    /// A peer-to-peer host serves an in-session resync and a late join at the end of its verified ticks, so the state
    /// holds no prediction of the requester's inputs: no peer's state diverges after the requester applies it, and its
    /// catch-up starts at the served tick.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class ResyncPredictedStateTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);

        // Frames before the links lengthen, frames with inputs before the event, the frame of the resync request, and
        // the frames that follow. The bound on a peer's verified tick behind the host's at the end.
        const int WarmUpFrames = 20;
        const int InputFrames = 60;
        const int RequestFrame = 20;
        const int FramesAfter = 400;
        const int MostVerifiedLag = 20;

        LogCapture _log;
        KlothoTestHarness _h;
        int _seqBase;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void Start(int inputDelay = 4)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, InputDelayTicks = inputDelay });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 10 });
            _h.CreateHost(4);
            for (int i = 0; i < 2; i++)
                _h.AddGuest();
            foreach (var p in _h.AllPeers)
            {
                p.Simulation.UseDeterministicHash = true;
                Align(p);
            }
            _h.StartPlaying();
        }

        // The test simulation's full state carries no tick: the peer sets it to the engine's tick after a state replaces
        // its own, so its snapshots are keyed as the other peers' are.
        static void Align(TestPeer p)
        {
            p.NetworkService.OnFullStateReceived += (t, d, h, k) => p.Simulation.AlignTick(p.Engine.CurrentTick);
            p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
        }

        // A command with its own sequence number each pre-tick.
        void SendInputs(TestPeer peer)
        {
            int n = 0;
            int b = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                var a = CommandPool.Get<ColdReconnectACommand>();
                a.Seq = b + n++;
                peer.Engine.InputCommand(a);
            };
        }

        void AgeResponseCooldown()
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(_h.Host.NetworkService);
            foreach (var k in responses.Keys.ToList())
                responses[k] -= 25;
        }

        // Every peer on a link of `link` frames from frame WarmUpFrames, and a command each tick when `inputs`.
        void RunUpTo(int link, bool inputs) => RunUpTo(link, link, inputs, 4);

        // g1 on a link of `linkG1` frames and the host and g2 on `linkOthers` from frame WarmUpFrames.
        void RunUpTo(int linkG1, int linkOthers, bool inputs, int inputDelay)
        {
            Start(inputDelay);
            for (int i = 0; i < WarmUpFrames; i++)
                _h.Tick();
            foreach (var p in _h.AllPeers)
                p.Transport.LinkLatencyFrames = linkOthers;
            _h.Guests[0].Transport.LinkLatencyFrames = linkG1;
            if (inputs)
                foreach (var p in _h.AllPeers)
                    SendInputs(p);
            for (int i = 0; i < InputFrames; i++)
                _h.Tick();
        }

        sealed class Run
        {
            public int Desyncs;
            public int HostTickAtServe = -1, HostVerifiedAtServe = -1, ServedTick = -1, NewestHeldTick = int.MinValue;
            public int HostVerified;
            public int G1VerifiedAtRequest = -1, Serves, GapRollbacks;
            public List<int> VerifiedLags = new List<int>();

            public override string ToString()
                => $"desyncs {Desyncs} host tick at the serve {HostTickAtServe} host verified at the serve {HostVerifiedAtServe} " +
                   $"served tick {ServedTick} newest held tick {NewestHeldTick} host verified {HostVerified} " +
                   $"g1 verified at the request {G1VerifiedAtRequest} serves {Serves} rollbacks into the served ticks {GapRollbacks} " +
                   $"verified lags [{string.Join(",", VerifiedLags)}]";
        }

        void WatchTheServe(Run run)
        {
            _h.Host.NetworkService.OnFullStateRequested += (peerId, requestTick) =>
            {
                run.Serves++;
                if (run.HostTickAtServe >= 0)
                    return;
                run.HostTickAtServe = _h.Host.Engine.CurrentTick;
                run.HostVerifiedAtServe = _h.Host.Engine.LastVerifiedTick;
            };
        }

        void Finish(Run run, IEnumerable<TestPeer> peers)
        {
            run.HostVerified = _h.Host.Engine.LastVerifiedTick;
            foreach (var p in peers)
                run.VerifiedLags.Add(run.HostVerified - p.Engine.LastVerifiedTick);
        }

        // g1 asks for a resync at frame RequestFrame after the inputs began.
        Run RunAResync(int link, bool inputs) => RunAResync(link, link, inputs, 4);

        Run RunAResync(int linkG1, int linkOthers, bool inputs, int inputDelay)
        {
            RunUpTo(linkG1, linkOthers, inputs, inputDelay);
            var g1 = _h.Guests[0];
            var run = new Run();
            bool after = false;
            foreach (var p in _h.AllPeers)
                p.Engine.OnDesyncDetected += (l, r) => { if (after) run.Desyncs++; };
            WatchTheServe(run);
            g1.NetworkService.OnFullStateReceived += (t, d, h, k) =>
            {
                if (run.ServedTick >= 0)
                    return;
                run.ServedTick = t;
                run.NewestHeldTick = g1.NetworkService.FullStateNewestHeldTick;
            };
            // A rollback to a tick from the served tick up to the host's tick when it served: g1 ran that tick
            // without a command the host already held.
            g1.Engine.OnRollbackExecuted += (from, to) =>
            {
                if (run.ServedTick >= 0 && from >= run.ServedTick && from < run.HostTickAtServe)
                    run.GapRollbacks++;
            };
            for (int f = 0; f < FramesAfter; f++)
            {
                AgeResponseCooldown();
                if (f == RequestFrame)
                {
                    after = true;
                    run.G1VerifiedAtRequest = g1.Engine.LastVerifiedTick;
                    RequestResyncMethod.Invoke(g1.Engine, null);
                }
                _h.Tick();
            }
            Finish(run, _h.Guests);
            return run;
        }

        // A late joiner connects with every link at 0, then every link is `link` frames.
        Run RunALateJoin(int link, bool inputs)
        {
            RunUpTo(link, inputs);
            var run = new Run();
            foreach (var p in _h.AllPeers)
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
            WatchTheServe(run);
            foreach (var p in _h.AllPeers)
                p.Transport.LinkLatencyFrames = 0;
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            foreach (var p in _h.AllPeers)
                p.Transport.LinkLatencyFrames = link;
            late.Transport.LinkLatencyFrames = link;
            run.ServedTick = late.Engine.CurrentTick;
            Align(late);
            late.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
            if (inputs)
                SendInputs(late);
            for (int f = 0; f < FramesAfter; f++)
            {
                AgeResponseCooldown();
                _h.Tick();
            }
            Finish(run, _h.Guests.Concat(new[] { late }));
            return run;
        }

        static void AssertNoDesync_AndTheyKeepVerifying(Run run)
        {
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            foreach (int lag in run.VerifiedLags)
                Assert.LessOrEqual(Math.Abs(lag), MostVerifiedLag, $"a peer's verified tick behind the host's at the end {run}");
        }

        // T1 — a resync on a link the host's verified tick lags behind: no desync after it, and every guest keeps verifying.
        [Test]
        public void AResync_WithInputs_LeavesNoDesync([Values(6, 8)] int link)
        {
            var run = RunAResync(link, inputs: true);
            Assert.Less(run.HostVerifiedAtServe + 1, run.HostTickAtServe, $"precondition: the host ran past its verified ticks {run}");
            AssertNoDesync_AndTheyKeepVerifying(run);
        }

        // T2 · T6 — the resync's state is the one at the end of the host's verified ticks, and the newest tick it holds of
        // the requester is no lower than the tick before it.
        [Test]
        public void AResync_IsServedAtTheEndOfTheHostsVerifiedTicks([Values(6, 8)] int link)
        {
            var run = RunAResync(link, inputs: true);
            Assert.Less(run.HostVerifiedAtServe + 1, run.HostTickAtServe, $"precondition: the host ran past its verified ticks {run}");
            Assert.AreEqual(run.HostVerifiedAtServe + 1, run.ServedTick, $"served tick {run}");
            Assert.GreaterOrEqual(run.NewestHeldTick, run.ServedTick - 1, $"newest held tick {run}");
        }

        // T3 — a link the host's verified tick keeps up on, and a longer link with no inputs.
        [TestCase(4, true)]
        [TestCase(8, false)]
        public void AResync_OnAShortLinkOrWithNoInputs_LeavesNoDesync(int link, bool inputs)
        {
            var run = RunAResync(link, inputs);
            Assert.GreaterOrEqual(run.ServedTick, 0, $"precondition: g1 received a full state {run}");
            AssertNoDesync_AndTheyKeepVerifying(run);
        }

        // T7 — the requester's verified ticks lie below the end of the host's: every command for them reached the host
        // before the request. The state is applied on the first response, never skipped as a retreat.
        [TestCase(0, 8, 0)]
        [TestCase(0, 0, 8)]
        [TestCase(0, 12, 2)]
        [TestCase(0, 2, 12)]
        [TestCase(4, 8, 0)]
        [TestCase(4, 0, 8)]
        [TestCase(4, 12, 2)]
        [TestCase(4, 2, 12)]
        public void AResync_IsServedPastTheRequestersVerifiedTicks(int inputDelay, int linkG1, int linkOthers)
        {
            var run = RunAResync(linkG1, linkOthers, inputs: true, inputDelay);
            Assert.Less(run.G1VerifiedAtRequest, run.ServedTick, $"served tick {run}");
            Assert.AreEqual(1, run.Serves, $"serves {run}");
            Assert.IsFalse(_log.Contains(KLogLevel.Warning, "skip retreat"), $"a retreat skip {run}");
            AssertNoDesync_AndTheyKeepVerifying(run);
        }

        // T8 — the commands the host held from the served tick on follow the state, so the requester runs those ticks
        // with them and never rolls back into them.
        [TestCase(0, 8)]
        [TestCase(2, 12)]
        public void AResync_SendsTheHeldCommandsFromTheServedTick(int linkG1, int linkOthers)
        {
            var run = RunAResync(linkG1, linkOthers, inputs: true, 4);
            Assert.Less(run.ServedTick, run.HostTickAtServe, $"precondition: served below the host's tick {run}");
            Assert.AreEqual(0, run.GapRollbacks, $"rollbacks into the served ticks {run}");
            AssertNoDesync_AndTheyKeepVerifying(run);
        }

        // T4 — a late join on a link the host's verified tick lags behind: no desync, and the late joiner keeps verifying.
        [Test]
        public void ALateJoin_WithInputs_LeavesNoDesync()
        {
            var run = RunALateJoin(8, inputs: true);
            Assert.Less(run.HostVerifiedAtServe + 1, run.HostTickAtServe, $"precondition: the host ran past its verified ticks {run}");
            AssertNoDesync_AndTheyKeepVerifying(run);
        }

        // T6 — the late join's state is the one at the end of the host's verified ticks.
        [Test]
        public void ALateJoin_IsServedAtTheEndOfTheHostsVerifiedTicks()
        {
            var run = RunALateJoin(8, inputs: true);
            Assert.Less(run.HostVerifiedAtServe + 1, run.HostTickAtServe, $"precondition: the host ran past its verified ticks {run}");
            Assert.AreEqual(run.HostVerifiedAtServe + 1, run.ServedTick, $"served tick {run}");
        }
    }
}
