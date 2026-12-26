using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer sync hash mismatch is reported only if the two hashes still differ a few ticks after it is first
    /// seen. A rollback across a check tick that was already compared sends that tick's hash again, while the other
    /// side's older hash for it may still be stored or on its way: a late joiner's own join that reaches it after a
    /// check tick, a reliable command a late joiner issues on a check tick, and the host comparing another guest's
    /// older hash. None of these is reported. A newer hash that is lost leaves the mismatch reported when its time
    /// comes. A divergence that persists is reported that many ticks later, its rung-1 rollback still targets a tick
    /// before it, and it reaches a resync; the mismatches held while that resync is awaited are not reported when it
    /// is applied. One that a rollback puts right is never reported by the side that kept the right state, and never
    /// reaches a resync. After a resync neither the guest that took it nor the host compares hashes for the ticks before
    /// the served state. The host reports one guest's divergence on long links too, even ones longer than the rollback
    /// window covers. Holding and comparing again allocates nothing.
    /// </summary>
    [TestFixture]
    public class P2PConfirmedDesyncReportTests
    {
        /// <summary>
        /// Fixed: the state hash is a fixed value a test may change. Deterministic: the state hash is a state word a
        /// test may disturb. ParticipantsHashed: the participants are the state hash. ReliableCommandsHashed: the
        /// participants and every reliable command run are the state hash.
        /// </summary>
        public enum Sim { Fixed, Deterministic, ParticipantsHashed, ReliableCommandsHashed }

        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int ConfirmTicks = KlothoNetworkService.SyncHashMismatchConfirmTicks;
        const int DefaultSyncCheckInterval = 20;
        const int FollowSlackTicks = 6;
        const long DivergedStateHash = 0xBAD;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo HeldMismatchesField = typeof(KlothoNetworkService).GetField("_heldSyncHashMismatches", Priv);
        static readonly FieldInfo SyncHashesField = typeof(KlothoNetworkService).GetField("_syncHashes", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo HandleSyncHashMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleSyncHashMessage", Priv);
        static readonly FieldInfo EngineLoggerField = typeof(KlothoEngine).GetField("_logger", Priv);
        static readonly FieldInfo PendingRollbackTickField = typeof(KlothoEngine).GetField("_pendingRollbackTick", Priv);
        static readonly FieldInfo LastMatchedSyncTickField = typeof(KlothoEngine).GetField("_lastMatchedSyncTick", Priv);
        static readonly MethodInfo HandleNetworkDesyncMethod = typeof(KlothoEngine).GetMethod("HandleNetworkDesync", Priv);
        static readonly MethodInfo ClearPerPeerDesyncStateMethod = typeof(KlothoEngine).GetMethod("ClearPerPeerDesyncState", Priv);
        static readonly MethodInfo NoteMatchedTickMethod = typeof(KlothoEngine).GetMethod("NoteMatchedTick", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        readonly Dictionary<TestPeer, PeerWatch> _watches = new Dictionary<TestPeer, PeerWatch>();
        int _sequence;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, SyncHashesField, ServiceLoggerField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(HandleSyncHashMessageMethod, "HandleSyncHashMessage is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
            _watches.Clear();
            _sequence = 0;
        }

        // One sync hash comparison or report a peer's network service made: the tick compared, the remote player, the
        // peer's current tick then, and the order among every event the test watched.
        readonly struct Seen
        {
            public readonly int Tick;
            public readonly int RemotePlayerId;
            public readonly int At;
            public readonly int Sequence;

            public Seen(int tick, int remotePlayerId, int at, int sequence)
            {
                Tick = tick;
                RemotePlayerId = remotePlayerId;
                At = at;
                Sequence = sequence;
            }
        }

        // What one peer saw: its engine's desyncs, its network service's comparisons and reports, its rollbacks, and per
        // tick the system commands of the tick's last run.
        sealed class PeerWatch
        {
            public readonly string Name;
            public readonly int ResyncRequestsBefore;
            public int Desyncs;
            public readonly List<Seen> Mismatches = new List<Seen>();
            public readonly List<Seen> Matches = new List<Seen>();
            public readonly List<Seen> Reports = new List<Seen>();
            public readonly List<(int to, int sequence)> Rollbacks = new List<(int, int)>();
            public readonly Dictionary<int, List<string>> LastRun = new Dictionary<int, List<string>>();

            public PeerWatch(string name, int resyncRequestsBefore)
            {
                Name = name;
                ResyncRequestsBefore = resyncRequestsBefore;
            }

            public bool Ran(int tick, string command) => LastRun.TryGetValue(tick, out var run) && run.Contains(command);

            // The target of the first rollback after the first report: the rung-1 rollback of that report.
            public int FirstRollbackAfterTheFirstReport()
            {
                Assert.IsNotEmpty(Reports, $"precondition: the {Name} reported a desync");
                int reported = Reports[0].Sequence;
                foreach (var rollback in Rollbacks)
                {
                    if (rollback.sequence > reported)
                        return rollback.to;
                }
                Assert.Fail($"the {Name} did not roll back after its first report");
                return -1;
            }
        }

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static IEnumerable<ICommand> SystemCommandsAt(KlothoEngine engine, int tick)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(engine));
            return byTick.TryGetValue(tick, out var list) ? list : Enumerable.Empty<ICommand>();
        }

        static bool HoldsJoin(TestPeer peer, int tick, int joinedPlayerId)
            => SystemCommandsAt(peer.Engine, tick).Any(c => c is PlayerJoinCommand j && j.JoinedPlayerId == joinedPlayerId);

        static bool HoldsReliable(TestPeer peer, int tick, int playerId)
            => SystemCommandsAt(peer.Engine, tick).Any(c => c is InboundProbeReliableCommand && c.PlayerId == playerId);

        static int FindJoinTick(KlothoEngine engine, int joinedPlayerId)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(engine));
            foreach (var kv in byTick)
            {
                if (kv.Value.Any(c => c is PlayerJoinCommand j && j.JoinedPlayerId == joinedPlayerId))
                    return kv.Key;
            }
            return -1;
        }

        static string JoinOf(int joinedPlayerId) => $"join{joinedPlayerId}";

        static string ReliableOf(int playerId, int sequenceNumber) => $"rel{playerId}.{sequenceNumber}";

        static string Describe(ICommand command)
            => command is PlayerJoinCommand join ? JoinOf(join.JoinedPlayerId)
                : command is InboundProbeReliableCommand reliable ? ReliableOf(command.PlayerId, reliable.SequenceNumber)
                : command.GetType().Name;

        void Start(Sim sim, int syncCheckInterval = DefaultSyncCheckInterval, int framesBeforeTheLateJoiner = 0,
            int guestLinkLatencyFrames = 0, bool forwardGuestBroadcasts = true, bool secondGuest = true)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { SyncCheckInterval = syncCheckInterval });
            if (sim == Sim.ParticipantsHashed)
                _h.WithParticipantTracking(hashParticipants: true);
            if (sim == Sim.ReliableCommandsHashed)
                _h.WithParticipantTracking(hashParticipants: true, trackReliableCommands: true);
            _h.CreateHost(4);
            _h.AddGuest();
            if (secondGuest)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = sim == Sim.Deterministic;
            Host.Transport.ForwardGuestBroadcasts = forwardGuestBroadcasts;
            _h.StartPlaying();
            G1.Transport.LinkLatencyFrames = guestLinkLatencyFrames;
            if (secondGuest)
                G2.Transport.LinkLatencyFrames = guestLinkLatencyFrames;
            Watch(Host, "host");
            Watch(G1, "first guest");
            if (secondGuest)
                Watch(G2, "second guest");
            Run(20 + framesBeforeTheLateJoiner);
            _log.Clear();
        }

        PeerWatch Watch(TestPeer peer, string name)
        {
            var watch = new PeerWatch(name, peer.Engine.ResyncRequestTotalCount);
            _watches[peer] = watch;
            peer.Engine.OnDesyncDetected += (local, remote) => watch.Desyncs++;
            peer.Engine.OnRollbackExecuted += (from, to) => watch.Rollbacks.Add((to, ++_sequence));
            peer.Engine.OnResyncCompleted += t => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnMatchReset += r => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.NetworkService.OnSyncHashCompared += (tick, remote, matched) =>
                (matched ? watch.Matches : watch.Mismatches).Add(new Seen(tick, remote, peer.Engine.CurrentTick, ++_sequence));
            peer.NetworkService.OnDesyncDetected += (remote, tick, local, remoteHash) =>
                watch.Reports.Add(new Seen(tick, remote, peer.Engine.CurrentTick, ++_sequence));
            peer.Simulation.OnTickCommands = (tick, commands) =>
            {
                var systemCommands = new List<string>();
                foreach (var command in commands)
                {
                    if (command is ISystemCommand)
                        systemCommands.Add(Describe(command));
                }
                watch.LastRun[tick] = systemCommands;
            };
            return watch;
        }

        TestPeer ConnectLateJoiner(bool insideConnectionCallback, int linkLatencyFrames)
        {
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback, false);
            late.Transport.LinkLatencyFrames = linkLatencyFrames;
            Watch(late, "late joiner");
            return late;
        }

        void RunUntilTheCatchUpEnds(TestPeer late)
        {
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
        }

        (int tick, int sequenceNumber) IssueReliable(TestPeer peer)
        {
            InboundProbeReliableCommand made = null;
            peer.Engine.IssueOnce(() => made = CommandPool.Get<InboundProbeReliableCommand>());
            Assert.IsNotNull(made, "precondition: the peer made the reliable command");
            return (made.Tick, made.SequenceNumber);
        }

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
                _h.Tick();
        }

        // The host kept verifying over `frames` frames, and every watched peer keeps up with it — within its link delay
        // both ways.
        void AssertEveryPeerFollowsTheHost(int hostVerifiedBefore, int frames)
        {
            int hostVerified = Host.Engine.LastVerifiedTick;
            Assert.GreaterOrEqual(hostVerified, hostVerifiedBefore + frames / 2, "precondition: the host kept verifying");
            foreach (var kv in _watches)
            {
                Assert.GreaterOrEqual(kv.Key.Engine.LastVerifiedTick, hostVerified - FollowSlackTicks - 2 * kv.Key.Transport.LinkLatencyFrames,
                    $"the {kv.Value.Name} stopped verifying at {kv.Key.Engine.LastVerifiedTick}, the host verified {hostVerified}");
            }
        }

        // An older hash met a newer one somewhere: some peer saw a mismatch.
        void AssertAMismatchWasSeen()
        {
            Assert.IsTrue(_watches.Values.Any(w => w.Mismatches.Count > 0), "precondition: some peer saw a sync hash mismatch");
        }

        // No desync: no peer's engine saw one, no error line, no resync request.
        void AssertNoDesyncs()
        {
            foreach (var kv in _watches)
            {
                Assert.AreEqual(0, kv.Value.Desyncs, $"the {kv.Value.Name} saw a desync");
                Assert.AreEqual(kv.Value.ResyncRequestsBefore, kv.Key.Engine.ResyncRequestTotalCount, $"the {kv.Value.Name} requested a resync");
            }
            var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), "errors: " + string.Join(" | ", errors));
        }

        // The tick of the first mismatch the peer saw with the diverging peer — with anyone, for the diverging peer
        // itself. The hashes sent again after a rollback are compared later and do not count.
        int FirstMismatchedTick(TestPeer peer, TestPeer diverging)
        {
            var ticks = _watches[peer].Mismatches
                .Where(m => peer == diverging || m.RemotePlayerId == diverging.LocalPlayerId)
                .Select(m => m.Tick).ToList();
            Assert.IsNotEmpty(ticks, $"precondition: the {_watches[peer].Name} saw a mismatch with the diverging peer");
            return ticks[0];
        }

        // ── T1: a late joiner's own join that reaches it after a check tick ──

        // The late joiner is built after its connection's poll, so its own join reaches it after its tick ran. When the
        // join tick falls just before a check tick, the late joiner rolls back across that check tick and sends its hash
        // again; the other peers still hold, or still receive, the one it sent before.
        [Test]
        public void ALateJoinersOwnJoinJustBeforeACheckTick_ThatArrivesAfterItsTick_IsNotReportedAsADesync(
            [Values(5, 7, 9)] int framesBeforeTheLateJoiner,
            [Values(6, 10, 16)] int linkLatencyFrames)
        {
            Start(Sim.ParticipantsHashed, framesBeforeTheLateJoiner: framesBeforeTheLateJoiner);
            _h.DropMessagesBeforeBuild = true;
            var late = ConnectLateJoiner(insideConnectionCallback: false, linkLatencyFrames);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            int checkTick = (joinTick + DefaultSyncCheckInterval - 1) / DefaultSyncCheckInterval * DefaultSyncCheckInterval;
            Assert.That(checkTick - joinTick, Is.InRange(0, 4), $"precondition: the join tick {joinTick} is within the five ticks up to the check tick {checkTick}");
            bool heldAtStart = HoldsJoin(late, joinTick, late.LocalPlayerId);
            int arrivedAt = -1;
            late.Transport.OnDataReceived += (from, data, length) =>
            {
                if (arrivedAt < 0 && HoldsJoin(late, joinTick, late.LocalPlayerId))
                    arrivedAt = late.Engine.CurrentTick;
            };

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(400);

            Assert.IsFalse(heldAtStart, "precondition: the late joiner did not hold its own join when it was built");
            Assert.Greater(arrivedAt, joinTick, $"precondition: the late joiner's own join arrived after its tick {joinTick} ran");
            AssertAMismatchWasSeen();
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 400);
            Assert.IsTrue(_watches[late].Ran(joinTick, JoinOf(late.LocalPlayerId)), $"the late joiner did not run its own join at tick {joinTick}");
            AssertNoDesyncs();
        }

        // ── T2: a reliable command a late joiner issues on a check tick ──

        // The late joiner is built inside its connection's callback, and issues a reliable command as its catch-up ends.
        // The command lands on its join tick, a check tick, and reaches the other peers after they ran it.
        [Test]
        public void AReliableCommandALateJoinerIssuesOnACheckTick_ThatArrivesAfterItsTick_IsNotReportedAsADesync(
            [Values(12, 16)] int linkLatencyFrames)
        {
            Start(Sim.ReliableCommandsHashed, framesBeforeTheLateJoiner: CommandOnACheckTickFrames);
            var late = ConnectLateJoiner(insideConnectionCallback: true, linkLatencyFrames);
            RunUntilTheCatchUpEnds(late);
            var (tick, sequenceNumber) = IssueReliable(late);
            Assert.AreEqual(0, tick % DefaultSyncCheckInterval, $"precondition: the reliable command is on a check tick (tick {tick})");
            var arrivedAt = new Dictionary<TestPeer, int>();
            foreach (var other in new[] { Host, G1, G2 })
            {
                var peer = other;
                peer.Transport.OnDataReceived += (from, data, length) =>
                {
                    if (!arrivedAt.ContainsKey(peer) && HoldsReliable(peer, tick, late.LocalPlayerId))
                        arrivedAt[peer] = peer.Engine.CurrentTick;
                };
            }

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(400);

            Assert.AreEqual(3, arrivedAt.Count, "precondition: the reliable command reached every other peer");
            foreach (var kv in arrivedAt)
                Assert.Greater(kv.Value, tick, $"precondition: the reliable command reached the {_watches[kv.Key].Name} after its tick {tick} ran");
            AssertAMismatchWasSeen();
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 400);
            string reliable = ReliableOf(late.LocalPlayerId, sequenceNumber);
            foreach (var watch in _watches.Values)
                Assert.IsTrue(watch.Ran(tick, reliable), $"the {watch.Name} did not run the reliable command at tick {tick}");
            AssertNoDesyncs();
        }

        // Frames run before the late joiner of T2 is connected, which put its join tick on a check tick.
        const int CommandOnACheckTickFrames = 9;

        // ── T4: the host compares another guest's older hash ──

        // The late joiner issues a reliable command right after its catch-up, with a sync check every tick. The other
        // guests roll back for it too and send their hashes again, over their own links, with or without the host
        // relaying the guests' broadcasts.
        [Test]
        public void AReliableCommandALateJoinerIssuesRightAfterItsCatchUp_WithLinksOnTheOtherGuests_IsNotReportedAsADesync(
            [Values(12, 8)] int linkLatencyFrames,
            [Values(0, 4, 8, 12)] int guestLinkLatencyFrames,
            [Values] bool forwardGuestBroadcasts)
        {
            int framesAfterCatchUp = linkLatencyFrames == 8 ? 4 : 0;
            Start(Sim.ReliableCommandsHashed, syncCheckInterval: 1, guestLinkLatencyFrames: guestLinkLatencyFrames,
                forwardGuestBroadcasts: forwardGuestBroadcasts);
            _h.DropMessagesBeforeBuild = true;
            var late = ConnectLateJoiner(insideConnectionCallback: false, linkLatencyFrames);
            RunUntilTheCatchUpEnds(late);
            Run(framesAfterCatchUp);
            var (tick, sequenceNumber) = IssueReliable(late);

            var verifiedBefore = _watches.Keys.ToDictionary(peer => peer, peer => peer.Engine.LastVerifiedTick);
            Run(300);

            AssertAMismatchWasSeen();
            // A link of 12 frames on the guests leaves them behind the host, as it did before: each peer keeps verifying.
            foreach (var kv in verifiedBefore)
                Assert.GreaterOrEqual(kv.Key.Engine.LastVerifiedTick, kv.Value + 300 / 2, $"the {_watches[kv.Key].Name} stopped verifying");
            string reliable = ReliableOf(late.LocalPlayerId, sequenceNumber);
            foreach (var watch in _watches.Values)
                Assert.IsTrue(watch.Ran(tick, reliable), $"the {watch.Name} did not run the reliable command at tick {tick}");
            AssertNoDesyncs();
        }

        // ── T5: a divergence that persists ──

        [Test]
        public void ADivergenceThatPersists_IsReportedTheConfirmTicksAfterItIsFirstSeen_RollsBackBeforeIt_AndReachesAResync(
            [Values(1, 5, 20)] int syncCheckInterval,
            [Values(0, 8)] int guestLinkLatencyFrames)
        {
            Start(Sim.Fixed, syncCheckInterval, guestLinkLatencyFrames: guestLinkLatencyFrames);
            Run(40);
            G2.Simulation.StateHash = DivergedStateHash;
            Run(150);

            var g2 = _watches[G2];
            Assert.IsNotEmpty(g2.Mismatches, "precondition: the second guest saw a mismatch");
            Assert.IsNotEmpty(g2.Reports, "the second guest reported no desync");
            int heldFor = g2.Reports[0].At - g2.Mismatches[0].At;
            Assert.That(heldFor, Is.InRange(ConfirmTicks, ConfirmTicks + 2),
                $"the second guest reported its first desync {heldFor} ticks after it first saw a mismatch");
            Assert.Less(g2.FirstRollbackAfterTheFirstReport(), FirstMismatchedTick(G2, G2), "the second guest's rung-1 rollback target");
            Assert.Greater(G2.Engine.ResyncRequestTotalCount, g2.ResyncRequestsBefore, "the second guest did not request a resync");
        }

        // ── T6: a newer hash that is lost ──

        // T1's late joiner sends its hash for a check tick again after its rollback, and the host loses every hash it
        // sends again: the host's mismatch with the older one is reported when its time comes.
        [Test]
        public void ALateJoinersHashSentAgainThatTheHostLoses_LeavesTheHostsMismatchReported(
            [Values(5, 7, 9)] int framesBeforeTheLateJoiner,
            [Values(6, 10, 16)] int linkLatencyFrames)
        {
            Start(Sim.ParticipantsHashed, framesBeforeTheLateJoiner: framesBeforeTheLateJoiner);
            _h.DropMessagesBeforeBuild = true;
            var late = ConnectLateJoiner(insideConnectionCallback: false, linkLatencyFrames);
            var serializer = new MessageSerializer();
            var hashesByTick = new Dictionary<int, int>();
            var lostTicks = new HashSet<int>();
            Host.Transport.DropIncoming = (from, data) =>
            {
                if (!(serializer.Deserialize(data) is SyncHashMessage hash) || hash.PlayerId != late.LocalPlayerId)
                    return false;
                int count = hashesByTick.TryGetValue(hash.Tick, out var c) ? c + 1 : 1;
                hashesByTick[hash.Tick] = count;
                if (count < 2)
                    return false;
                lostTicks.Add(hash.Tick);
                return true;
            };

            Run(400);

            Assert.IsNotEmpty(lostTicks, "precondition: the host lost a hash the late joiner sent again");
            var hostReports = _watches[Host].Reports.Where(r => r.RemotePlayerId == late.LocalPlayerId).ToList();
            Assert.IsTrue(hostReports.Any(r => lostTicks.Contains(r.Tick)),
                $"the host reported no mismatch for a tick whose newer hash it lost ({string.Join(",", lostTicks)}); reported: {string.Join(",", hostReports.Select(r => r.Tick))}");
        }

        // ── T7: the anchor while a mismatch is held ──

        // The second guest diverges for good, with a sync check every tick. While the host holds its mismatch with the
        // second guest, matches with the first guest for later ticks arrive: the host's own ticks stand, so it skips its
        // rung-1 rollback, and the second guest's rung-1 rollback targets a tick before the divergence.
        [Test]
        public void WhileAMismatchIsHeld_MatchesWithAnotherGuest_LeaveTheHostNoRung1_AndTheGuestsRung1TargetBeforeTheDivergence()
        {
            Start(Sim.Fixed, syncCheckInterval: 1, guestLinkLatencyFrames: 8);
            Run(40);
            G2.Simulation.StateHash = DivergedStateHash;
            Run(150);

            var host = _watches[Host];
            int hostDivergedTick = FirstMismatchedTick(Host, G2);
            Assert.IsNotEmpty(host.Reports, "precondition: the host reported a desync");
            int hostReported = host.Reports[0].Sequence;
            Assert.IsTrue(host.Matches.Any(m => m.RemotePlayerId == G1.LocalPlayerId && m.Tick > hostDivergedTick && m.Sequence < hostReported),
                "precondition: a match with the first guest past the divergence came before the host's first report");
            Assert.IsEmpty(host.Rollbacks.Where(r => r.sequence > hostReported).Select(r => r.to), "the host's rollbacks after its first report");
            Assert.Less(_watches[G2].FirstRollbackAfterTheFirstReport(), FirstMismatchedTick(G2, G2), "the second guest's rung-1 rollback target");
        }

        // ── T7b: the host's rung-1 rollback when another peer matched ──

        // The second guest's state differs for good ("persist") or until it asks for a resync ("fix"). The first guest
        // matches the host past every tick the host compares with the second guest, so the host skips each rung-1
        // rollback; the second guest still counts its desyncs up to a resync, and every peer follows the host.
        [Test]
        public void ADivergenceOfOneGuest_WhileAnotherMatchesTheHost_LeavesTheHostNoRung1Rollback(
            [Values("persist", "fix")] string mode,
            [Values(1, 5)] int syncCheckInterval,
            [Values(8, 20)] int guestLinkLatencyFrames)
        {
            Start(Sim.Fixed, syncCheckInterval, guestLinkLatencyFrames: guestLinkLatencyFrames);
            Run(40);
            long original = G2.Simulation.StateHash;
            int requestsBefore = G2.Engine.ResyncRequestTotalCount;
            G2.Simulation.StateHash = DivergedStateHash;
            for (int frame = 0; frame < 400; frame++)
            {
                Run(1);
                if (mode == "fix" && G2.Engine.ResyncRequestTotalCount != requestsBefore)
                    G2.Simulation.StateHash = original;
            }

            var host = _watches[Host];
            Assert.IsTrue(host.Reports.Any(r => r.RemotePlayerId == G2.LocalPlayerId), "precondition: the host reported a desync with the second guest");
            Assert.IsEmpty(host.Rollbacks, $"the host rolled back to {string.Join(",", host.Rollbacks.Select(r => r.to))}");
            Assert.Greater(G2.Engine.ResyncRequestTotalCount, requestsBefore, "the second guest did not request a resync");
            if (mode == "fix")
                AssertEveryPeerFollowsTheHost(0, 0);
        }

        // ── T7c: the host's rung-1 rollback with no other peer ──

        // The host and one guest, whose state differs for good: no other peer matched the host, so the host's rung-1
        // rollback targets a tick before the divergence, as the guest's does.
        [Test]
        public void ADivergenceOfTheOnlyGuest_LeavesTheHostItsRung1Rollback([Values(1, 5)] int syncCheckInterval)
        {
            Start(Sim.Fixed, syncCheckInterval, guestLinkLatencyFrames: 8, secondGuest: false);
            Run(40);
            G1.Simulation.StateHash = DivergedStateHash;
            Run(150);

            foreach (var peer in new[] { Host, G1 })
                Assert.Less(_watches[peer].FirstRollbackAfterTheFirstReport(), FirstMismatchedTick(peer, G1), $"the {_watches[peer].Name}'s rung-1 rollback target");
        }

        // ── T7d: the host's report on long links ──

        // The second guest's state differs for good, every guest on a 40-frame link: the second guest's hashes reach the
        // host about three links after their ticks, and the host still reports the desync with it.
        [Test]
        public void ADivergenceOfOneGuestOnLongLinks_IsReportedByTheHost([Values(1, 5, 20)] int syncCheckInterval)
        {
            Start(Sim.Fixed, syncCheckInterval, guestLinkLatencyFrames: 40);
            Run(400);
            G2.Simulation.StateHash = DivergedStateHash;
            Run(400);

            Assert.IsTrue(_watches[Host].Reports.Any(r => r.RemotePlayerId == G2.LocalPlayerId), "the host reported no desync with the second guest");
        }

        // ── T7e: the host's report on links longer than MaxRollbackTicks covers ──

        // As T7d, every guest on a link of 65 to 80 frames, longer than the default MaxRollbackTicks (50) covers: the second
        // guest's hashes reach the host more than twice the window after their ticks, and the host still reports the desync
        // with it.
        [Test]
        public void ADivergenceOfOneGuestOnLinksLongerThanTheRollbackWindowCovers_IsReportedByTheHost(
            [Values(65, 70, 80)] int guestLinkLatencyFrames, [Values(1, 5, 20)] int syncCheckInterval)
        {
            Start(Sim.Fixed, syncCheckInterval, guestLinkLatencyFrames: guestLinkLatencyFrames);
            Assert.AreEqual(50, Host.Engine.SimulationConfig.MaxRollbackTicks, "precondition: the default rollback window");
            Run(400);
            G2.Simulation.StateHash = DivergedStateHash;
            Run(600);

            Assert.IsTrue(_watches[Host].Reports.Any(r => r.RemotePlayerId == G2.LocalPlayerId), "the host reported no desync with the second guest");
        }

        // ── T8: the mismatches held while a resync is awaited ──

        // The second guest diverges for good and asks for a resync. Its ticks stand until the full state arrives, while
        // the host's hashes keep arriving and are held.
        [Test]
        public void TheMismatchesHeldWhileAResyncIsAwaited_AreNotReportedWhenItIsApplied()
        {
            Start(Sim.Fixed, syncCheckInterval: 1, guestLinkLatencyFrames: 8);
            Run(40);
            G2.Simulation.StateHash = DivergedStateHash;
            var g2 = _watches[G2];
            int requestsBefore = G2.Engine.ResyncRequestTotalCount;
            int requestedSequence = -1, appliedFrameReports = -1, appliedSequence = -1;
            for (int frame = 0; frame < 150 && appliedSequence < 0; frame++)
            {
                int logBefore = _log.Entries.Count;
                int reportsBefore = g2.Reports.Count;
                Run(1);
                if (requestedSequence < 0 && G2.Engine.ResyncRequestTotalCount != requestsBefore)
                    requestedSequence = _sequence;
                for (int i = logBefore; i < _log.Entries.Count && appliedSequence < 0; i++)
                {
                    string message = _log.Entries[i].Message;
                    if (message.Contains("applied with hash mismatch at tick=") || message.Contains("FullStateResync] complete: tick="))
                    {
                        appliedSequence = _sequence;
                        appliedFrameReports = g2.Reports.Count - reportsBefore;
                    }
                }
            }

            Assert.GreaterOrEqual(requestedSequence, 0, "precondition: the second guest requested a resync");
            Assert.GreaterOrEqual(appliedSequence, 0, "precondition: the second guest applied a full state");
            Assert.IsTrue(g2.Mismatches.Any(m => m.Sequence > requestedSequence && m.Sequence < appliedSequence),
                "precondition: the second guest held a mismatch while it awaited the full state");
            Assert.AreEqual(0, appliedFrameReports, "the second guest reported desyncs in the frame it applied the full state");
        }

        // ── T9: holding and comparing again allocate nothing ──

        [Test]
        public void HoldingAMismatchAndComparingItAgain_AllocateNothing()
        {
            Assert.IsNotNull(HeldMismatchesField, "the network service holds no list of mismatches");
            Start(Sim.Fixed);
            var service = G1.NetworkService;
            int hostPeerId = 0;
            var handle = (Action<SyncHashMessage, int>)HandleSyncHashMessageMethod.CreateDelegate(typeof(Action<SyncHashMessage, int>), service);
            var hashes = (Dictionary<(int tick, int playerId), (long state, long cmd)>)SyncHashesField.GetValue(service);
            var held = (System.Collections.ICollection)HeldMismatchesField.GetValue(service);
            const long LocalHash = 0x1234;
            int firstTick = G1.Engine.CurrentTick - ConfirmTicks;
            int confirmTick = G1.Engine.CurrentTick + ConfirmTicks;
            int mismatches = 0;
            service.OnSyncHashCompared += (tick, remote, matched) => { if (!matched) mismatches++; };
            var message = new SyncHashMessage { PlayerId = Host.LocalPlayerId };
            // The test's own watch keeps every comparison: give its lists room for the measured window up front.
            _watches[G1].Matches.Capacity = 4096;
            _watches[G1].Mismatches.Capacity = 4096;
            for (int t = firstTick; t < firstTick + ConfirmTicks; t++)
                hashes[(t, G1.LocalPlayerId)] = (LocalHash, 0);
            var logger = ServiceLoggerField.GetValue(service);
            ServiceLoggerField.SetValue(service, null);
            try
            {
                void HoldAndCompareAgain()
                {
                    for (int t = firstTick; t < firstTick + ConfirmTicks; t++)
                    {
                        message.Tick = t;
                        message.Hash = LocalHash + 1;
                        handle(message, hostPeerId);
                        message.Hash = LocalHash;
                        handle(message, hostPeerId);
                    }
                    service.SetLocalTick(confirmTick);
                }

                HoldAndCompareAgain();
                Assert.AreEqual(ConfirmTicks, mismatches, "precondition: every first hash was a mismatch");
                Assert.AreEqual(0, held.Count, "the mismatches the newer hashes matched were still held");
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 50; i++)
                        HoldAndCompareAgain();
                });
                Assert.Greater(mismatches, ConfirmTicks, "precondition: the measured window held mismatches");
                Assert.AreEqual(0, bytes, "bytes allocated holding mismatches and comparing them again");
            }
            finally
            {
                ServiceLoggerField.SetValue(service, logger);
            }
        }

        // The list of held mismatches has room from the start for a mismatch with two other peers at every tick held, with
        // a sync check every tick: holding them does not grow it.
        [Test]
        public void TheHeldMismatches_HaveRoomForTwoOtherPeersAtEveryTickHeld()
        {
            Assert.IsNotNull(HeldMismatchesField, "the network service holds no list of mismatches");
            Start(Sim.Fixed);
            foreach (var peer in _h.AllPeers)
            {
                var held = HeldMismatchesField.GetValue(peer.NetworkService);
                int capacity = (int)held.GetType().GetProperty("Capacity").GetValue(held);
                Assert.GreaterOrEqual(capacity, 2 * ConfirmTicks, $"p{peer.LocalPlayerId}'s room for held mismatches");
            }
        }

        // The host's skip of the rung-1 rollback of a desync with one guest, when another guest matched at that tick or
        // later, allocates nothing.
        [Test]
        public void TheHostsRung1Skip_AllocatesNothing()
        {
            Assert.IsNotNull(HandleNetworkDesyncMethod, "the engine has no network desync handler");
            Assert.IsNotNull(NoteMatchedTickMethod, "the engine keeps no newest matched tick per peer");
            Start(Sim.Fixed, syncCheckInterval: 1);
            var engine = Host.Engine;
            var handle = (Action<int, int, long, long>)HandleNetworkDesyncMethod.CreateDelegate(typeof(Action<int, int, long, long>), engine);
            var clear = (Action)ClearPerPeerDesyncStateMethod.CreateDelegate(typeof(Action), engine);
            var note = (Action<int, int>)NoteMatchedTickMethod.CreateDelegate(typeof(Action<int, int>), engine);
            int diverged = G1.LocalPlayerId;
            int tick = engine.CurrentTick + 1000;
            int lastMatched = (int)LastMatchedSyncTickField.GetValue(engine);
            Assert.That(lastMatched, Is.GreaterThan(0).And.LessThan(tick), "precondition: a rung-1 rollback would have a target before the desync");
            Assert.Less(1, engine.SimulationConfig.DesyncThresholdForResync, "precondition: a second desync is counted, not escalated");
            note(G2.LocalPlayerId, tick + 1);
            int requestsBefore = engine.ResyncRequestTotalCount;
            var logger = EngineLoggerField.GetValue(engine);
            EngineLoggerField.SetValue(engine, null);
            try
            {
                void DesyncTwice()
                {
                    clear();
                    handle(diverged, tick, 1, 2);
                    handle(diverged, tick + 1, 1, 2);
                }

                for (int i = 0; i < 5; i++)
                    DesyncTwice();
                Assert.AreEqual(-1, (int)PendingRollbackTickField.GetValue(engine), "the host asked for a rung-1 rollback");
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 50; i++)
                        DesyncTwice();
                });
                Assert.AreEqual(-1, (int)PendingRollbackTickField.GetValue(engine), "the host asked for a rung-1 rollback");
                Assert.AreEqual(requestsBefore, engine.ResyncRequestTotalCount, "precondition: no desync escalated to a resync");
                Assert.AreEqual(0, bytes, "bytes allocated skipping the rung-1 rollback");
            }
            finally
            {
                EngineLoggerField.SetValue(engine, logger);
            }
        }

        // ── T12 / T14: the ticks before a resync ──

        // The second guest diverges until it asks for a resync, then is put right, so the full state it applies matches.
        // Returns the tick the resync served; -1 when none completed.
        int RunAResyncThatPutsTheSecondGuestRight(int frames, out int completions, Action afterEachFrame = null)
        {
            long original = G2.Simulation.StateHash;
            int requestsBefore = G2.Engine.ResyncRequestTotalCount;
            int servedTick = -1, completed = 0;
            G2.Engine.OnResyncCompleted += t => { servedTick = t; completed++; };
            G2.Simulation.StateHash = DivergedStateHash;
            bool putRight = false;
            for (int frame = 0; frame < frames; frame++)
            {
                Run(1);
                if (!putRight && G2.Engine.ResyncRequestTotalCount != requestsBefore)
                {
                    G2.Simulation.StateHash = original;
                    putRight = true;
                }
                afterEachFrame?.Invoke();
            }
            completions = completed;
            return servedTick;
        }

        [Test]
        public void AResyncThatPutsAGuestRight_LeavesTheGuestNoReportOrRequestForTheTicksBeforeIt(
            [Values(1, 5, 20)] int syncCheckInterval,
            [Values(4, 8)] int guestLinkLatencyFrames)
        {
            Start(Sim.Fixed, syncCheckInterval, guestLinkLatencyFrames: guestLinkLatencyFrames);
            Run(40);
            var serializer = new MessageSerializer();
            int servedTick = -1, olderHashesAfter = 0, appliedSequence = -1;
            G2.Engine.OnResyncCompleted += t => { servedTick = t; appliedSequence = ++_sequence; };
            G2.Transport.OnDataReceived += (from, data, length) =>
            {
                if (servedTick >= 0 && serializer.Deserialize(data) is SyncHashMessage hash && hash.Tick < servedTick)
                    olderHashesAfter++;
            };
            int requestsBefore = G2.Engine.ResyncRequestTotalCount;
            // Once the second guest has applied the full state, the host sends again — as a rollback of its own would —
            // its hashes for the ticks before the served one for which the second guest still holds a hash of its own
            // that differs.
            var hostHashes = (Dictionary<(int tick, int playerId), (long state, long cmd)>)SyncHashesField.GetValue(Host.NetworkService);
            var g2Hashes = (Dictionary<(int tick, int playerId), (long state, long cmd)>)SyncHashesField.GetValue(G2.NetworkService);
            int resent = -1;
            void SendOlderHashesAgain()
            {
                if (servedTick < 0 || resent >= 0)
                    return;
                resent = 0;
                foreach (var kv in hostHashes.Where(e => e.Key.playerId == Host.LocalPlayerId && e.Key.tick < servedTick).ToList())
                {
                    if (g2Hashes.TryGetValue((kv.Key.tick, G2.LocalPlayerId), out var own) && own.state != kv.Value.state)
                    {
                        Host.NetworkService.SendSyncHash(kv.Key.tick, kv.Value.state, kv.Value.cmd);
                        resent++;
                    }
                }
            }

            RunAResyncThatPutsTheSecondGuestRight(250, out int completions, SendOlderHashesAgain);

            Assert.AreEqual(1, completions, "the second guest's resyncs that completed");
            Assert.Greater(resent, 0, "precondition: the host held hashes for ticks before the served one that differ from the second guest's own");
            Assert.Greater(olderHashesAfter, 0, "precondition: the host's hashes for ticks before the served one reached the second guest after it applied it");
            var g2 = _watches[G2];
            var olderReports = g2.Reports.Where(r => r.Sequence > appliedSequence && r.Tick < servedTick).Select(r => r.Tick).ToList();
            Assert.IsEmpty(olderReports, $"the second guest reported ticks before the served tick {servedTick} after it applied it");
            Assert.AreEqual(1, G2.Engine.ResyncRequestTotalCount - requestsBefore, "the second guest's resync requests");
        }

        [Test]
        public void AResyncThatPutsAGuestRight_LeavesTheHostNoReportForTheTicksBeforeIt(
            [Values(1, 5, 20)] int syncCheckInterval)
        {
            Start(Sim.Fixed, syncCheckInterval);
            Run(40);
            int servedTick = -1, appliedSequence = -1;
            G2.Engine.OnResyncCompleted += t => { servedTick = t; appliedSequence = ++_sequence; };

            RunAResyncThatPutsTheSecondGuestRight(250, out int completions);

            Assert.AreEqual(1, completions, "precondition: the second guest's resync completed");
            var host = _watches[Host];
            Assert.IsTrue(host.Mismatches.Any(m => m.RemotePlayerId == G2.LocalPlayerId && m.Sequence < appliedSequence),
                "precondition: the host saw a mismatch with the second guest before its resync");
            var olderReports = host.Reports.Where(r => r.RemotePlayerId == G2.LocalPlayerId && r.Sequence > appliedSequence && r.Tick < servedTick)
                .Select(r => r.Tick).ToList();
            Assert.IsEmpty(olderReports, $"the host reported the second guest's ticks before the served tick {servedTick} after it applied it");
        }

        // ── T13: a divergence a rollback puts right ──

        // The second guest's state word is disturbed once. Its own report rolls it back before the disturbance, and the
        // hashes it sends again match the others' before they report theirs.
        [Test]
        public void ADivergenceARollbackPutsRight_ReachesNoResync_AndEveryPeerFollows(
            [Values(1, 5, 20)] int syncCheckInterval,
            [Values(0, 4, 8, 12)] int guestLinkLatencyFrames)
        {
            Start(Sim.Deterministic, syncCheckInterval, guestLinkLatencyFrames: guestLinkLatencyFrames);
            Run(40);
            G2.Simulation.DivergeState();

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(200);

            var g2 = _watches[G2];
            int divergedTick = FirstMismatchedTick(G2, G2);
            int rollbackTarget = g2.FirstRollbackAfterTheFirstReport();
            Assert.Less(rollbackTarget, divergedTick, "precondition: the second guest's rung-1 rollback went before the divergence");
            Assert.IsTrue(g2.Matches.Any(m => m.Tick >= divergedTick && m.Sequence > g2.Reports[0].Sequence),
                "precondition: the second guest matched a tick at or past the divergence after its report");
            Assert.AreEqual(g2.ResyncRequestsBefore, G2.Engine.ResyncRequestTotalCount, "the second guest requested a resync");
            Assert.AreEqual(0, _log.Entries.Count(e => e.Message.Contains("rung-1 skipped")), "rung-1 rollbacks skipped");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 200);
        }
    }
}
