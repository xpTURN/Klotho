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
    /// Peer-to-peer full state — a peer that takes one (a resync, a reconnect, a late join) ends up holding every
    /// command the host held when it served the state: the input of a player whose lead is longer than the host's,
    /// a late joiner's pre-join empty input, a pending PlayerJoinCommand. Its verified tick keeps following the
    /// host's, and a resynced guest holds a pending join before it runs the join tick.
    /// </summary>
    [TestFixture]
    public class P2PFullStateHeldCommandsTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 6;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo ActiveIdsField = typeof(KlothoEngine).GetField("_activePlayerIds", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static string Roster(KlothoEngine engine) => string.Join(",", (List<int>)ActiveIdsField.GetValue(engine));

        static int JoinsAt(KlothoEngine engine, int tick)
            => Buffer(engine).GetCommandList(tick).Count(c => c is PlayerJoinCommand);

        static int FindJoinTick(KlothoEngine engine)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(engine));
            foreach (var kv in byTick)
            {
                if (kv.Value.Any(c => c is PlayerJoinCommand))
                    return kv.Key;
            }
            return -1;
        }

        void Start(int lateJoinDelayTicks = -1, int g1LinkLatencyFrames = 0)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            if (lateJoinDelayTicks >= 0)
                _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = lateJoinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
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

        void Run(int frames, Action eachFrame = null)
        {
            for (int i = 0; i < frames; i++)
            {
                _h.Tick();
                eachFrame?.Invoke();
            }
        }

        void SetExtraDelay(TestPeer peer, int ticks)
        {
            peer.Engine.ApplyExtraDelay(ticks, ExtraDelaySource.DynamicPush);
            Assert.AreEqual(ticks, peer.Engine.RecommendedExtraDelay, "precondition: the extra delay applied");
        }

        // Requests a resync from the guest and returns a probe of the tick it completed at (-1 until it does).
        Func<int> RequestResync(TestPeer guest)
        {
            int completedAt = -1;
            guest.Engine.OnResyncCompleted += t =>
            {
                if (completedAt < 0)
                    completedAt = t;
            };
            RequestResyncMethod.Invoke(guest.Engine, null);
            return () => completedAt;
        }

        // Runs the session on and requires the peer's verified tick to end within a few ticks of the host's.
        void AssertFollowsTheHost(TestPeer peer, string who, int frames = 200)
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

        void AssertNoErrors()
        {
            var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), "errors: " + string.Join(" | ", errors));
        }

        // ── Resync ──

        [Test]
        public void AResyncedGuest_FollowsTheHost_WhenAnotherPlayersLeadIsLongerThanTheHosts()
        {
            Start();
            SetExtraDelay(G2, 2);
            Assert.AreEqual(0, Host.Engine.RecommendedExtraDelay, "precondition: the host's lead is the shorter one");
            Run(20);

            var completedAt = RequestResync(G1);
            Run(6);
            Assert.GreaterOrEqual(completedAt(), 0, "precondition: the resync completed");

            AssertFollowsTheHost(G1, "resynced guest");
            AssertNoErrors();
        }

        [Test]
        public void AResyncedGuest_FollowsTheHost_WhenItsOwnLeadIsLongerThanTheHosts()
        {
            Start();
            SetExtraDelay(G1, 2);
            Assert.AreEqual(0, Host.Engine.RecommendedExtraDelay, "precondition: the host's lead is the shorter one");
            Run(20);

            var completedAt = RequestResync(G1);
            Run(6);
            Assert.GreaterOrEqual(completedAt(), 0, "precondition: the resync completed");

            AssertFollowsTheHost(G1, "resynced guest");
            AssertNoErrors();
        }

        // A reconnect seeds the guest's extra delay above the host's, so its lead stays the longer one afterwards.
        [Test]
        public void AResyncedGuest_FollowsTheHost_AfterAnotherGuestReconnected()
        {
            Start();
            _h.DisconnectPeer(G1);
            Run(10);
            _h.ReconnectPeer(G1);
            Run(60);
            Assert.Greater(G1.Engine.RecommendedExtraDelay, Host.Engine.RecommendedExtraDelay,
                "precondition: the reconnected guest's lead is longer than the host's");
            Assert.GreaterOrEqual(G1.Engine.LastVerifiedTick, Host.Engine.LastVerifiedTick - FollowSlackTicks,
                "precondition: the reconnected guest follows the host");

            var completedAt = RequestResync(G2);
            Run(6);
            Assert.GreaterOrEqual(completedAt(), 0, "precondition: the resync completed");

            AssertFollowsTheHost(G2, "resynced guest");
            AssertNoErrors();
        }

        [Test]
        public void AResyncedGuest_FollowsTheHost_AfterALateJoin()
        {
            Start();
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            Run(40);
            Assert.Greater(late.Engine.RecommendedExtraDelay, Host.Engine.RecommendedExtraDelay,
                "precondition: the late joiner's lead is longer than the host's");

            var completedAt = RequestResync(G1);
            Run(6);
            Assert.GreaterOrEqual(completedAt(), 0, "precondition: the resync completed");

            AssertFollowsTheHost(G1, "resynced guest");
            AssertNoErrors();
        }

        // The join is broadcast, then the guest resyncs and clears it. With three frames of latency on the guest's
        // link, a batch the host sends as it verifies the join tick arrives after the guest has predicted that tick.
        [TestCase(0)]
        [TestCase(3)]
        public void AResyncedGuest_RunsAPendingJoinOnItsTick(int linkLatencyFrames)
        {
            Start(g1LinkLatencyFrames: linkLatencyFrames);
            _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host placed the join");
            Run(1);

            int joinsRun = 0;
            int holdsAtJoinTick = 0;
            var completedAt = RequestResync(G1);
            G1.Simulation.OnPlayerJoinedNotification += id =>
            {
                if (completedAt() >= 0)
                    joinsRun++;
            };
            Run(2 * linkLatencyFrames + 6, () =>
            {
                if (completedAt() >= 0)
                    holdsAtJoinTick = Math.Max(holdsAtJoinTick, JoinsAt(G1.Engine, joinTick));
            });
            Assert.GreaterOrEqual(completedAt(), 0, "precondition: the resync completed");
            Assert.Less(completedAt(), joinTick, "precondition: the resync completed before the join tick");
            Run(40, () => holdsAtJoinTick = Math.Max(holdsAtJoinTick, JoinsAt(G1.Engine, joinTick)));

            Assert.AreEqual(1, holdsAtJoinTick, "the resynced guest does not hold the join exactly once on the join tick");
            Assert.AreEqual(1, joinsRun, "the resynced guest did not run the join exactly once");
            Assert.AreEqual(Roster(Host.Engine), Roster(G1.Engine), "the resynced guest's roster differs from the host's");
            AssertFollowsTheHost(G1, "resynced guest");
            AssertNoErrors();
        }

        // ── Reconnect ──

        [Test]
        public void AReconnectedGuest_FollowsTheHost_WhenAnotherPlayersLeadIsLongerThanTheHosts()
        {
            Start();
            SetExtraDelay(G2, 2);
            Assert.AreEqual(0, Host.Engine.RecommendedExtraDelay, "precondition: the host's lead is the shorter one");
            Run(20);

            _h.DisconnectPeer(G1);
            Run(10);
            _h.ReconnectPeer(G1);

            AssertFollowsTheHost(G1, "reconnected guest");
            AssertNoErrors();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AGuestReconnectedThroughAConnection_FollowsTheHost_WhenAnotherPlayersLeadIsLongerThanTheHosts(bool insideConnectionCallback)
        {
            Start();
            SetExtraDelay(G2, 2);
            Assert.AreEqual(0, Host.Engine.RecommendedExtraDelay, "precondition: the host's lead is the shorter one");
            Run(20);

            var disconnected = G1;
            _h.DisconnectPeer(disconnected);
            Run(10);
            var reconnected = _h.ColdReconnectGuest(disconnected, new TestTransport(), insideConnectionCallback, deterministicHash: false);

            AssertFollowsTheHost(reconnected, "reconnected guest");
            AssertNoErrors();
        }

        // The join is broadcast while the guest is connected; it drops and comes back before the join tick.
        [TestCase(true)]
        [TestCase(false)]
        public void AGuestReconnectedThroughAConnection_RunsAPendingJoin_AndFollowsTheHost(bool insideConnectionCallback)
        {
            Start();
            _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host placed the join");

            var disconnected = G1;
            _h.DisconnectPeer(disconnected);
            Run(1);
            Assert.Less(Host.Engine.CurrentTick, joinTick, "precondition: the guest comes back before the join tick");
            var reconnected = _h.ColdReconnectGuest(disconnected, new TestTransport(), insideConnectionCallback, deterministicHash: false);
            int joinsRun = 0;
            reconnected.Simulation.OnPlayerJoinedNotification += id => joinsRun++;

            AssertFollowsTheHost(reconnected, "reconnected guest");
            Assert.AreEqual(1, joinsRun, "the reconnected guest did not run the join exactly once");
            Assert.AreEqual(Roster(Host.Engine), Roster(reconnected.Engine), "the reconnected guest's roster differs from the host's");
            AssertNoErrors();
        }

        // ── Late join ──

        // The players' input reaches InputDelay + extra delay ticks ahead; past LateJoinDelayTicks it lies beyond
        // the join tick. The host places a join past its own slots, so only the guests' delay is raised.
        [TestCase(10, 10)]
        [TestCase(4, 4)]
        public void ALateJoiner_FollowsTheHost_WhenThePlayersLeadReachesPastTheJoinTick(int extraDelay, int lateJoinDelayTicks)
        {
            Start(lateJoinDelayTicks);
            SetExtraDelay(G1, extraDelay);
            SetExtraDelay(G2, extraDelay);
            Run(30);

            int heldThrough = Buffer(Host.Engine).NewestTick;
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host placed the join");
            Assert.Greater(heldThrough, joinTick, "precondition: the host held input past the join tick when the joiner connected");

            AssertFollowsTheHost(late, "late joiner");
            AssertNoErrors();
        }

        // The host's own slots stop a tick short of the join tick.
        [Test]
        public void ALateJoiner_KeepsItsJoinTick_WhenThePlayersLeadStopsAtIt()
        {
            Start(lateJoinDelayTicks: 10);
            SetExtraDelay(Host, 6);
            SetExtraDelay(G1, 8);
            SetExtraDelay(G2, 8);
            Run(30);

            int hostTick = Host.Engine.CurrentTick;
            int heldThrough = Buffer(Host.Engine).NewestTick;
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.AreEqual(hostTick + 10, joinTick, "the join tick is not LateJoinDelayTicks ahead of the host's tick");
            Assert.AreEqual(joinTick, heldThrough, "precondition: the host held input up to the join tick");

            AssertFollowsTheHost(late, "late joiner");
            AssertNoErrors();
        }

        // ── A peer whose catch-up is still registered ──

        // A resync's own catch-up ends a few ticks ahead; the late joiner's join tick and its pre-join input lie
        // past that.
        [Test]
        public void ALateJoinerThatResyncsBeforeItsJoinTick_RunsItsJoin_AndFollowsTheHost()
        {
            Start();
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host placed the join");
            Run(3);
            Assert.IsFalse(_h.IsCatchingUp(late), "precondition: the late joiner left catch-up mode");
            Assert.AreEqual(1, _h.GetLateJoinCatchupsCount(), "precondition: the host's catch-up for the late joiner is still registered");

            int joinsRun = 0;
            late.Simulation.OnPlayerJoinedNotification += id => joinsRun++;
            var completedAt = RequestResync(late);
            Run(6);
            Assert.GreaterOrEqual(completedAt(), 0, "precondition: the resync completed");
            Assert.Less(completedAt(), joinTick, "precondition: the resync completed before the join tick");

            AssertFollowsTheHost(late, "late joiner");
            Assert.AreEqual(1, joinsRun, "the late joiner did not run its join exactly once");
            AssertNoErrors();
        }

        // A peer in catch-up mode runs every tick of an input batch as confirmed, so the host answers its full
        // state request with verified ticks only.
        [Test]
        public void APeerInCatchUpModeThatRequestsAFullState_NeverVerifiesPastTheHost()
        {
            Start();
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            Assert.IsTrue(_h.IsCatchingUp(late), "precondition: the late joiner is in catch-up mode");

            int served = 0;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) => served++;
            RequestResyncMethod.Invoke(late.Engine, null);
            int ahead = int.MinValue;
            Run(60, () => ahead = Math.Max(ahead, late.Engine.LastVerifiedTick - Host.Engine.LastVerifiedTick));

            Assert.AreEqual(1, served, "precondition: the host served the request");
            Assert.LessOrEqual(ahead, 0, "the peer verified ticks the host had not verified yet");
        }

        // ── Unchanged ──

        [Test]
        public void AResyncedGuest_FollowsTheHost_WhenNoLeadIsLongerThanTheHosts()
        {
            Start();
            SetExtraDelay(Host, 2);
            Run(20);

            var completedAt = RequestResync(G1);
            Run(6);
            Assert.GreaterOrEqual(completedAt(), 0, "precondition: the resync completed");

            AssertFollowsTheHost(G1, "resynced guest");
            AssertNoErrors();
        }

        [Test]
        public void AReconnectedGuest_FollowsTheHost_WhenEveryLeadIsTheSame()
        {
            Start();
            _h.DisconnectPeer(G1);
            Run(10);
            _h.ReconnectPeer(G1);

            AssertFollowsTheHost(G1, "reconnected guest");
            AssertNoErrors();
        }
    }
}
