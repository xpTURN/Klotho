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
    /// <summary>
    /// Peer-to-peer late joiner — it starts from the host's full state at tick T and leaves catch-up mode at tick F.
    /// Its own commands start at F, while its roster holds it from T on. A desync recovery rolls it back no earlier
    /// than F, so it keeps verifying.
    /// </summary>
    [TestFixture]
    public class P2PLateJoinRollbackAnchorTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 6;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo MatchedSyncTickField = typeof(KlothoEngine).GetField("_lastMatchedSyncTick", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static int MatchedSyncTick(KlothoEngine engine) => (int)MatchedSyncTickField.GetValue(engine);

        void Start(bool hashCommands, int g1LinkLatencyFrames = 0)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = hashCommands;
            _h.StartPlaying();
            G1.Transport.LinkLatencyFrames = g1LinkLatencyFrames;
            Run(20);
            _log.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
                _h.Tick();
        }

        // Connects a late joiner and runs it out of catch-up mode; returns it with its full state tick and the tick it
        // left catch-up mode at.
        (TestPeer late, int fullStateTick, int catchUpEndTick) ConnectLateJoinerAndCatchUp(int lateLinkLatencyFrames)
        {
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            late.Transport.LinkLatencyFrames = lateLinkLatencyFrames;
            int fullStateTick = late.Engine.CurrentTick;
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 50 && _h.IsCatchingUp(late); i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, fullStateTick, "precondition: the late joiner left catch-up mode");
            Run(2);
            return (late, fullStateTick, catchUpEndTick);
        }

        void AssertFollowsTheHost(TestPeer peer, string who, int frames = 300)
        {
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(frames);
            int hostVerified = Host.Engine.LastVerifiedTick;
            Assert.GreaterOrEqual(hostVerified, hostVerifiedBefore + frames / 2, "precondition: the host kept verifying");
            Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, hostVerified - FollowSlackTicks,
                $"the {who} stopped verifying: it has ticks {DescribeAround(peer.Engine, peer.Engine.LastVerifiedTick + 1)}, " +
                $"the host verified {hostVerified}");
        }

        static string DescribeAround(KlothoEngine engine, int tick)
            => string.Join(" ; ", Enumerable.Range(tick, 2).Select(t =>
                $"t{t}=[{string.Join(" ", Buffer(engine).GetCommandList(t).Select(c => $"{c.CommandTypeId}:{c.PlayerId}"))}]"));

        // With every peer hashing its commands and a slow guest that resyncs, the late joiner's state is made to differ
        // two frames after its catch-up ends, so it sees a desync before its first sync check matches.
        [Test]
        public void ALateJoinerThatSeesADesyncBeforeItsFirstSyncCheck_RollsBackToItsCatchUpEnd_AndFollowsTheHost()
        {
            Start(hashCommands: true, g1LinkLatencyFrames: 3);
            Run(20);
            _log.Clear();
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int fullStateTick = late.Engine.CurrentTick;
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            var rollbackTargets = new List<int>();
            late.Engine.OnRollbackExecuted += (from, to) => rollbackTargets.Add(to);
            Run(1);
            RequestResyncMethod.Invoke(G1.Engine, null);
            for (int i = 0; i < 50 && catchUpEndTick < 0; i++)
                Run(1);
            Run(2);
            Assert.AreEqual(catchUpEndTick, MatchedSyncTick(late.Engine), "precondition: the late joiner's last matched sync check is its catch-up end");
            int rollbacksBeforeDesync = -1;
            late.Engine.OnDesyncDetected += (local, remote) =>
            {
                if (rollbacksBeforeDesync < 0)
                    rollbacksBeforeDesync = rollbackTargets.Count;
            };
            late.Simulation.DivergeState();

            AssertFollowsTheHost(late, "late joiner");
            Assert.Greater(catchUpEndTick, fullStateTick, "precondition: the late joiner ran ticks in catch-up mode");
            Assert.GreaterOrEqual(rollbacksBeforeDesync, 0, "precondition: the late joiner saw a desync");
            Assert.Greater(rollbackTargets.Count, rollbacksBeforeDesync, "precondition: the late joiner rolled back after its desync");
            Assert.AreEqual(catchUpEndTick, rollbackTargets[rollbacksBeforeDesync], "the late joiner's desync recovery did not roll back to its catch-up end");
        }

        // A late joiner whose full state did not match keeps no desync-recovery target, and the ticks it runs on top
        // of that state are no better. The connection flow always sets one, so the test takes it away.
        [Test]
        public void ALateJoinerWithNoKnownGoodTick_GetsNoRecoveryTargetWhenItsCatchUpEnds()
        {
            Start(hashCommands: false);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            Assert.IsTrue(_h.IsCatchingUp(late), "precondition: the late joiner is in catch-up mode");
            MatchedSyncTickField.SetValue(late.Engine, 0);
            int targetAtCatchUpEnd = -1;
            late.Engine.OnCatchupComplete += () => targetAtCatchUpEnd = MatchedSyncTick(late.Engine);

            for (int i = 0; i < 50 && _h.IsCatchingUp(late); i++)
                Run(1);

            Assert.GreaterOrEqual(targetAtCatchUpEnd, 0, "precondition: the late joiner left catch-up mode");
            Assert.AreEqual(0, targetAtCatchUpEnd, "the late joiner got a desync-recovery target with no known-good tick behind it");
        }

        // A desync recovery rolls back to this tick.
        [Test]
        public void ALateJoinersDesyncRecoveryTarget_IsTheTickItsCatchUpEnded_AndARollbackThereFollowsTheHost()
        {
            Start(hashCommands: false);
            var (late, fullStateTick, catchUpEndTick) = ConnectLateJoinerAndCatchUp(lateLinkLatencyFrames: 0);
            Assert.Greater(catchUpEndTick, fullStateTick, "precondition: the late joiner ran ticks in catch-up mode");

            int target = MatchedSyncTick(late.Engine);
            Assert.AreEqual(catchUpEndTick, target, "the late joiner's desync-recovery target is not the tick its catch-up ended at");
            late.Engine.RequestRollback(target);

            AssertFollowsTheHost(late, "late joiner");
        }

        // On a slow link no batch arrives before the first update, so catch-up mode ends at the full state tick and the
        // late joiner's own commands start there. The target then moves on with the first sync check that matches.
        [Test]
        public void ALateJoinerOnASlowLink_EndsCatchUpAtItsFullStateTick_AndARollbackThereFollowsTheHost()
        {
            Start(hashCommands: false);
            var (late, fullStateTick, catchUpEndTick) = ConnectLateJoinerAndCatchUp(lateLinkLatencyFrames: 3);
            Assert.AreEqual(fullStateTick, catchUpEndTick, "precondition: catch-up mode ended at the full state tick");

            int target = MatchedSyncTick(late.Engine);
            Assert.AreEqual(fullStateTick, target, "the late joiner's desync-recovery target is not its full state tick");
            late.Engine.RequestRollback(target);

            AssertFollowsTheHost(late, "late joiner");
            Assert.Greater(MatchedSyncTick(late.Engine), catchUpEndTick, "the target did not move on with a matching sync check");
        }
    }
}
