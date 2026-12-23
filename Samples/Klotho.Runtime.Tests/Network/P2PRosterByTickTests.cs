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
    /// Peer-to-peer — the engine roster as a function of the tick. A late joiner's full state rebuilds its roster from
    /// the state, so up to its join tick the roster holds neither the joiner nor another joiner still waiting for its
    /// own join tick, as on every other peer. A rollback leaves out a player that has left since the snapshot it
    /// restores. Either way a rollback into the past waits only for the players that ran those ticks, and the peer
    /// keeps verifying.
    /// The sessions here are a host, two guests (G1, G2) and where needed one or two late joiners.
    /// </summary>
    [TestFixture]
    public class P2PRosterByTickTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 6;

        static readonly FieldInfo ActiveIdsField = typeof(KlothoEngine).GetField("_activePlayerIds", Priv);
        static readonly FieldInfo EngineSnapshotsField = typeof(KlothoEngine).GetField("_engineSnapshots", Priv);
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo MatchedSyncTickField = typeof(KlothoEngine).GetField("_lastMatchedSyncTick", Priv);
        static readonly FieldInfo ReconnectStateField = typeof(KlothoNetworkService).GetField("_reconnectState", Priv);
        static readonly FieldInfo DisconnectedPoolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly FieldInfo LastPingTimeField = typeof(KlothoNetworkService).GetField("_lastPingTime", Priv);
        static readonly FieldInfo LastBroadcastTimeField = typeof(KlothoNetworkService).GetField("_lastBroadcastTimeMs", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        Dictionary<TestPeer, int> _desyncs;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        bool _ageThePingAndPushClocks;

        static int[] Roster(TestPeer peer) => ((List<int>)ActiveIdsField.GetValue(peer.Engine)).ToArray();
        static int[] Players(TestPeer peer) => peer.NetworkService.Players.Select(p => p.PlayerId).ToArray();
        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);
        static int MatchedSyncTick(TestPeer peer) => (int)MatchedSyncTickField.GetValue(peer.Engine);

        // The roster the peer's engine snapshot of `tick` holds.
        static int[] SnapshotRoster(TestPeer peer, int tick)
        {
            var snapshots = (Array)EngineSnapshotsField.GetValue(peer.Engine);
            object snapshot = snapshots.GetValue(tick % snapshots.Length);
            var ids = (List<int>)snapshot.GetType().GetField("ActivePlayerIds").GetValue(snapshot);
            return ids == null ? Array.Empty<int>() : ids.ToArray();
        }

        // The tick of the host's join command for `playerId`.
        int FindJoinTick(int playerId)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(Host.Engine));
            foreach (var kv in byTick)
            {
                if (kv.Value.Any(c => c is PlayerJoinCommand join && join.JoinedPlayerId == playerId))
                    return kv.Key;
            }
            Assert.Fail($"precondition: the host holds the join command of player {playerId}");
            return -1;
        }

        void Start(bool hashCommands, bool trackParticipants)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            if (trackParticipants)
                _h.WithParticipantTracking();
            _h.CreateHost(6);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = hashCommands;
            _h.StartPlaying();
            Run(40);
            _log.Clear();
            _desyncs = new Dictionary<TestPeer, int>();
            foreach (var peer in _h.AllPeers)
                Watch(peer);
        }

        [TearDown]
        public void TearDown()
        {
            _ageThePingAndPushClocks = false;
            _h?.Reset();
            TestTransport.Reset();
        }

        // Counts the peer's desyncs. The test simulation's full state carries no tick.
        void Watch(TestPeer peer)
        {
            _desyncs[peer] = 0;
            peer.Engine.OnDesyncDetected += (local, remote) => _desyncs[peer]++;
            peer.Engine.OnMatchReset += r => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnResyncCompleted += t => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
        }

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                if (_ageThePingAndPushClocks)
                    AgeThePingAndPushClocks();
                _h.Tick();
            }
        }

        void AgeThePingAndPushClocks()
        {
            foreach (var p in _h.AllPeers)
            {
                long ping = (long)LastPingTimeField.GetValue(p.NetworkService);
                if (ping > 0)
                    LastPingTimeField.SetValue(p.NetworkService, ping - 25);
            }
            long push = (long)LastBroadcastTimeField.GetValue(Host.NetworkService);
            if (push > 0)
                LastBroadcastTimeField.SetValue(Host.NetworkService, push - 25);
        }

        void RunUntilEveryPeerReaches(int tick)
        {
            for (int i = 0; i < 400 && _h.AllPeers.Any(p => p.Engine.CurrentTick < tick); i++)
                Run(1);
            foreach (var peer in _h.AllPeers)
                Assert.GreaterOrEqual(peer.Engine.CurrentTick, tick, $"precondition: player {peer.LocalPlayerId} reached tick {tick}");
        }

        TestPeer ConnectLateJoiner(bool hashCommands)
        {
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: hashCommands);
            Watch(late);
            return late;
        }

        // Runs the late joiner out of catch-up mode; returns the tick it left catch-up mode at.
        int CatchUp(TestPeer late)
        {
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 50 && _h.IsCatchingUp(late); i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
            Run(2);
            return catchUpEndTick;
        }

        static void SendInputsThatDiffer(TestPeer peer)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                if (!peer.Transport.IsConnected)
                    return;
                ICommand command = (n++ % 2 == 0)
                    ? (ICommand)CommandPool.Get<LateJoinReconnectACommand>()
                    : CommandPool.Get<LateJoinReconnectBCommand>();
                peer.Engine.InputCommand(command);
            };
        }

        // Moves the host's record of when `left` disconnected past the reconnect timeout, so the host drops it.
        void MoveTheDisconnectPastTheTimeout(TestPeer left)
        {
            var pool = (Array)DisconnectedPoolField.GetValue(Host.NetworkService);
            int moved = 0;
            foreach (var info in pool)
            {
                var type = info.GetType();
                if ((bool)type.GetProperty("IsActive").GetValue(info) && (int)type.GetField("PlayerId").GetValue(info) == left.LocalPlayerId)
                {
                    type.GetField("DisconnectTimeMs").SetValue(info, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 61000);
                    moved++;
                }
            }
            Assert.AreEqual(1, moved, "precondition: the host tracked the disconnect");
        }

        // Runs until the leave of `left` has reached every peer watched. Returns, for each, the tick it was at when the
        // leave reached it: the ticks below it ran with the player in its roster.
        Dictionary<TestPeer, int> RunUntilTheLeaveReaches(TestPeer left, params TestPeer[] watch)
        {
            var leaveTicks = new Dictionary<TestPeer, int>();
            for (int i = 0; i < 40 && leaveTicks.Count < watch.Length; i++)
            {
                var before = watch.ToDictionary(p => p, p => p.Engine.CurrentTick);
                Run(1);
                foreach (var peer in watch)
                {
                    if (!leaveTicks.ContainsKey(peer) && !Players(peer).Contains(left.LocalPlayerId))
                        leaveTicks[peer] = before[peer];
                }
            }
            foreach (var peer in watch)
                Assert.IsTrue(leaveTicks.ContainsKey(peer), $"precondition: the leave reached player {peer.LocalPlayerId}");
            return leaveTicks;
        }

        Dictionary<TestPeer, int> LeaveForGood(TestPeer left, params TestPeer[] watch)
        {
            _h.DisconnectPeer(left);
            Run(2);
            MoveTheDisconnectPastTheTimeout(left);
            var leaveTicks = RunUntilTheLeaveReaches(left, watch);
            foreach (var peer in watch)
                CollectionAssert.DoesNotContain(Roster(peer), left.LocalPlayerId, $"precondition: the roster of player {peer.LocalPlayerId} dropped the leaver");
            return leaveTicks;
        }

        // Drives the disconnected guest's own reconnect until it is back in the session on the same engine.
        void ReconnectInSession(TestPeer guest)
        {
            for (int i = 0; i < 200 && ReconnectStateField.GetValue(guest.NetworkService).ToString() != "None"; i++)
            {
                guest.NetworkService.Update();
                Run(1);
            }
            Assert.AreEqual("None", ReconnectStateField.GetValue(guest.NetworkService).ToString(), "precondition: the reconnect finished");
            Assert.IsTrue(guest.Transport.IsConnected, "precondition: the guest is connected again");
        }

        // Runs `frames` frames: the host keeps verifying, and every peer named is running and verifies within a few
        // ticks of the host.
        void AssertFollowTheHost(int frames, params TestPeer[] peers)
        {
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(frames);
            int hostVerified = Host.Engine.LastVerifiedTick;
            Assert.AreEqual(KlothoState.Running, Host.Engine.State, "the host's state");
            Assert.Greater(hostVerified, hostVerifiedBefore + frames / 2,
                $"the host stopped verifying: it has ticks {DescribeAround(Host.Engine, hostVerified + 1)}, roster [{string.Join(",", Roster(Host))}]");
            foreach (var peer in peers)
            {
                Assert.AreEqual(KlothoState.Running, peer.Engine.State, $"the state of player {peer.LocalPlayerId}");
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, hostVerified - FollowSlackTicks,
                    $"player {peer.LocalPlayerId} stopped verifying: it has ticks {DescribeAround(peer.Engine, peer.Engine.LastVerifiedTick + 1)}, " +
                    $"roster [{string.Join(",", Roster(peer))}], the host verified {hostVerified}");
            }
        }

        static string DescribeAround(KlothoEngine engine, int tick)
            => string.Join(" ; ", Enumerable.Range(tick, 2).Select(t =>
                $"t{t}=[{string.Join(" ", Buffer(engine).GetCommandList(t).Select(c => $"{c.CommandTypeId}:{c.PlayerId}"))}]"));

        void AssertEveryRoster(int[] expected, string when)
        {
            foreach (var peer in _h.AllPeers)
                CollectionAssert.AreEquivalent(expected, Roster(peer), $"roster of player {peer.LocalPlayerId} {when}");
        }

        void AssertNoErrorLogged()
            => Assert.AreEqual(0, _log.CountAt(KLogLevel.Error),
                string.Join(" || ", _log.Entries.Where(e => e.Level >= KLogLevel.Error).Take(3).Select(e => e.Message)));

        void AssertNoDesync(params TestPeer[] peers)
        {
            foreach (var peer in peers)
                Assert.AreEqual(0, _desyncs[peer], $"desyncs on player {peer.LocalPlayerId}");
        }

        #region Late joiners

        // The first late joiner L1 pauses its loop right after its full state; the second, L2, is accepted before L1's
        // join tick and leaves catch-up mode first. Nobody sends L1's inputs below L1's join tick, and L2's roster does
        // not wait for them.
        [Test]
        public void ASecondLateJoinerAcceptedBeforeTheFirstOnesJoinTick_FollowsTheHost_WhileTheFirstOnePauses(
            [Values(40, 160)] int pauseFrames, [Values(2, 8)] int gapFrames)
        {
            Start(hashCommands: false, trackParticipants: true);
            var l1 = ConnectLateJoiner(hashCommands: false);
            int l1JoinTick = FindJoinTick(l1.LocalPlayerId);
            int l1CatchUpEndTick = -1, l2CatchUpEndTick = -1;
            l1.Engine.OnCatchupComplete += () => l1CatchUpEndTick = l1.Engine.CurrentTick;

            TestPeer l2 = null;
            for (int frame = 0; frame < pauseFrames; frame++)
            {
                if (frame == gapFrames)
                {
                    l2 = ConnectLateJoiner(hashCommands: false);
                    var joiner = l2;
                    l2.Engine.OnCatchupComplete += () => l2CatchUpEndTick = joiner.Engine.CurrentTick;
                    Assert.Less(l2.Engine.CurrentTick, l1JoinTick, "precondition: L2 was accepted before L1's join tick");
                    CollectionAssert.DoesNotContain(Roster(l2), l1.LocalPlayerId, "L2's roster right after its full state");
                }
                _h.TickExcept(l1);
            }
            Run(1);
            int l1VerifiedBefore = l1.Engine.LastVerifiedTick;

            AssertFollowTheHost(400, G1, G2, l2);
            Assert.GreaterOrEqual(l2CatchUpEndTick, 0, "precondition: L2 left catch-up mode");
            Assert.Greater(l1CatchUpEndTick, l2CatchUpEndTick, "precondition: L1 left catch-up mode after L2");
            Assert.Greater(l1.Engine.LastVerifiedTick, l1VerifiedBefore + 150, "L1 keeps verifying after its pause");
            AssertEveryRoster(new[] { 0, 1, 2, 3, 4 }, "after both join ticks");
            AssertNoErrorLogged();
        }

        // The full state tick T is before the catch-up end F, and the snapshot of T holds the roster of T.
        [Test]
        public void ALateJoinerRolledBackToItsFullStateTick_FollowsTheHost()
        {
            Start(hashCommands: false, trackParticipants: true);
            var late = ConnectLateJoiner(hashCommands: false);
            int fullStateTick = late.Engine.CurrentTick;
            int catchUpEndTick = CatchUp(late);
            Assert.Greater(catchUpEndTick, fullStateTick, "precondition: the late joiner ran ticks in catch-up mode");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, SnapshotRoster(late, fullStateTick), "the roster of the full state tick's snapshot");

            int rolledBackTo = -1;
            late.Engine.OnRollbackExecuted += (from, to) => rolledBackTo = to;
            late.Engine.RequestRollback(fullStateTick);
            Run(1);
            Assert.AreEqual(fullStateTick, rolledBackTo, "precondition: the late joiner rolled back to its full state tick");

            AssertFollowTheHost(300, late);
            AssertEveryRoster(new[] { 0, 1, 2, 3 }, "after the join tick");
            AssertNoErrorLogged();
        }

        // The late joiner comes in through a KlothoConnection, through JoinRoom without one, as the second of two
        // overlapping late joiners, or through a cold reconnect before its join tick.
        [Test]
        public void ALateJoinersRoster_IsTheStatesParticipantsUpToItsJoinTick_ThenMatchesEveryPeer(
            [Values("connection", "joinRoom", "secondJoiner", "coldReconnect")] string path)
        {
            Start(hashCommands: false, trackParticipants: true);
            TestPeer late;
            int[] rosterAfterTheJoin = { 0, 1, 2, 3 };
            switch (path)
            {
                case "joinRoom":
                    late = _h.AddLateJoinGuest();
                    for (int i = 0; i < 120 && late.Engine.CurrentTick == 0; i++)
                        Run(1);
                    Assert.Greater(late.Engine.CurrentTick, 0, "precondition: the late joiner applied the full state");
                    Watch(late);
                    break;
                case "secondJoiner":
                    ConnectLateJoiner(hashCommands: false);
                    Run(2);
                    late = ConnectLateJoiner(hashCommands: false);
                    rosterAfterTheJoin = new[] { 0, 1, 2, 3, 4 };
                    break;
                case "coldReconnect":
                    var first = ConnectLateJoiner(hashCommands: false);
                    CatchUp(first);
                    _h.DisconnectPeer(first);
                    Run(1);
                    late = _h.ColdReconnectGuest(first, new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
                    Watch(late);
                    break;
                default:
                    late = ConnectLateJoiner(hashCommands: false);
                    break;
            }
            int joinTick = FindJoinTick(late.LocalPlayerId);
            Assert.Less(late.Engine.CurrentTick, joinTick, "precondition: the late joiner is before its join tick");

            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(late), "the late joiner's roster right after its full state");

            RunUntilEveryPeerReaches(joinTick + 3);
            AssertEveryRoster(rosterAfterTheJoin, "after the join tick");
            AssertFollowTheHost(300, _h.Guests.ToArray());
            AssertNoErrorLogged();
        }

        // Neither late joiner pauses.
        [Test]
        public void OverlappingLateJoinersThatDoNotPause_FollowTheHost(
            [Values(0, 2, 6)] int gapFrames, [Values(0, 3)] int firstLinkLatencyFrames, [Values(0, 3)] int secondLinkLatencyFrames)
        {
            Start(hashCommands: false, trackParticipants: true);
            var l1 = ConnectLateJoiner(hashCommands: false);
            l1.Transport.LinkLatencyFrames = firstLinkLatencyFrames;
            int l1JoinTick = FindJoinTick(l1.LocalPlayerId);
            Run(gapFrames);
            var l2 = ConnectLateJoiner(hashCommands: false);
            l2.Transport.LinkLatencyFrames = secondLinkLatencyFrames;
            Assert.Less(l2.Engine.CurrentTick, l1JoinTick, "precondition: L2 was accepted before L1's join tick");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(l2), "L2's roster right after its full state");

            AssertFollowTheHost(300, G1, G2, l1, l2);
            AssertEveryRoster(new[] { 0, 1, 2, 3, 4 }, "after both join ticks");
            AssertNoErrorLogged();
        }

        // A player that has run its join tick is a participant of the state it comes back with.
        [Test]
        public void AColdReconnectOfAPlayerAlreadyIn_KeepsItInItsRoster_AndFollowsTheHost(
            [Values("guest", "lateJoinerPastItsJoinTick")] string who, [Values(false, true)] bool insideConnectionCallback)
        {
            Start(hashCommands: false, trackParticipants: true);
            TestPeer target = G1;
            int[] roster = { 0, 1, 2 };
            if (who != "guest")
            {
                target = ConnectLateJoiner(hashCommands: false);
                int joinTick = FindJoinTick(target.LocalPlayerId);
                CatchUp(target);
                RunUntilEveryPeerReaches(joinTick + 5);
                roster = new[] { 0, 1, 2, 3 };
            }
            _h.DisconnectPeer(target);
            Run(1);
            var back = _h.ColdReconnectGuest(target, new TestTransport(), insideConnectionCallback, deterministicHash: false);
            Watch(back);

            CollectionAssert.AreEqual(roster, Roster(back), "the roster right after the reconnect's full state");
            AssertFollowTheHost(300, _h.Guests.ToArray());
            AssertEveryRoster(roster, "300 frames after the reconnect");
            AssertNoErrorLogged();
        }

        // A simulation that does not report its participants leaves the late joiner's roster as the acceptance seeded it.
        [Test]
        public void WithoutParticipantTracking_ALateJoinerKeepsItselfInItsRoster_AndARollbackToItsCatchUpEndFollows()
        {
            Start(hashCommands: false, trackParticipants: false);
            var late = ConnectLateJoiner(hashCommands: false);
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(late), "the late joiner's roster right after its full state");
            int catchUpEndTick = CatchUp(late);

            int rolledBackTo = -1;
            late.Engine.OnRollbackExecuted += (from, to) => rolledBackTo = to;
            late.Engine.RequestRollback(catchUpEndTick);
            Run(1);
            Assert.AreEqual(catchUpEndTick, rolledBackTo, "precondition: the late joiner rolled back to its catch-up end");

            AssertFollowTheHost(300, late);
            AssertNoErrorLogged();
        }

        // G1 gets the join from a full state before the join tick: a cold reconnect, an in-session reconnect or a
        // resync. Rollbacks to just after and just before the join tick keep the joiner in its roster.
        [Test]
        public void AJoinThatReachesAGuestThroughAFullState_StaysInItsRosterAcrossRollbacks(
            [Values("coldReconnect", "inSessionReconnect", "resync")] string path)
        {
            Start(hashCommands: false, trackParticipants: true);
            var late = ConnectLateJoiner(hashCommands: false);
            int joinTick = FindJoinTick(late.LocalPlayerId);
            switch (path)
            {
                case "coldReconnect":
                    var old = G1;
                    _h.DisconnectPeer(old);
                    Run(1);
                    Watch(_h.ColdReconnectGuest(old, new TestTransport(), insideConnectionCallback: false, deterministicHash: false));
                    break;
                case "inSessionReconnect":
                    _h.DisconnectPeer(G1);
                    Run(3);
                    ReconnectInSession(G1);
                    break;
                default:
                    Run(1);
                    int completed = 0;
                    G1.Engine.OnResyncCompleted += t => completed++;
                    RequestResyncMethod.Invoke(G1.Engine, null);
                    Run(3);
                    Assert.AreEqual(1, completed, "precondition: G1's resync completed");
                    break;
            }
            var g1 = G1;
            Assert.Less(g1.Engine.CurrentTick, joinTick, "precondition: G1's full state is from before the join tick");
            CollectionAssert.Contains(Players(g1), late.LocalPlayerId, "precondition: G1 lists the joiner");

            RunUntilEveryPeerReaches(joinTick + 6);
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(g1), "G1's roster after the join tick");
            CollectionAssert.AreEqual(Roster(Host), Roster(g1), "G1's roster against the host's");

            var rosterAt = new Dictionary<int, int[]>();
            g1.Engine.OnRollbackExecuted += (from, to) => rosterAt[to] = Roster(g1);
            foreach (int target in new[] { joinTick + 1, joinTick - 1 })
            {
                g1.Engine.RequestRollback(target);
                Run(1);
                Assert.IsTrue(rosterAt.ContainsKey(target), $"precondition: G1 rolled back to {target}");
                CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, rosterAt[target], $"G1's roster after the rollback to {target}");
            }

            AssertFollowTheHost(300, g1, late);
            AssertNoErrorLogged();
        }

        #endregion

        #region A leave and a rollback past it

        // G2 leaves for good; the peer then rolls back to a tick before the leave, whose snapshot holds G2.
        void RollBackPastALeave(bool onHost, int ticksBack, bool hashCommands)
        {
            Start(hashCommands, trackParticipants: false);
            var peer = onHost ? Host : G1;
            int leaver = G2.LocalPlayerId;
            int leaveTick = LeaveForGood(G2, peer)[peer];
            Run(2);
            int target = leaveTick - ticksBack;
            CollectionAssert.Contains(SnapshotRoster(peer, target), leaver, "precondition: the snapshot of the tick before the leave holds the leaver");

            int rolledBackTo = -1;
            int[] rosterAfterTheRollback = null;
            peer.Engine.OnRollbackExecuted += (from, to) =>
            {
                if (rolledBackTo >= 0)
                    return;
                rolledBackTo = to;
                rosterAfterTheRollback = Roster(peer);
            };
            peer.Engine.RequestRollback(target);
            Run(1);
            Assert.AreEqual(target, rolledBackTo, "precondition: the rollback went to the tick before the leave");
            CollectionAssert.DoesNotContain(rosterAfterTheRollback, leaver, "the roster after the rollback");

            AssertFollowTheHost(300, G1);
            AssertNoDesync(Host, G1);
            AssertNoErrorLogged();
        }

        [Test]
        public void AGuestRolledBackPastALeave_LeavesTheLeaverOut_AndFollowsTheHost(
            [Values(3, 10)] int ticksBack, [Values(false, true)] bool hashCommands)
            => RollBackPastALeave(onHost: false, ticksBack, hashCommands);

        [Test]
        public void TheHostRolledBackPastALeave_LeavesTheLeaverOut_AndKeepsVerifying(
            [Values(3, 10)] int ticksBack, [Values(false, true)] bool hashCommands)
            => RollBackPastALeave(onHost: true, ticksBack, hashCommands);

        // The recovery of a desync right after a leave rolls G1 back to the last matched sync check, before the leave. G1
        // sends its hashes again before the host's mismatch with it is due a report, so the host reports none.
        [Test]
        public void ADesyncRightAfterALeave_RollsBackPastIt_AndTheHostAndTheGuestFollow([Values(0, 5, 12)] int framesAfterTheLeave)
        {
            Start(hashCommands: true, trackParticipants: false);
            int leaver = G2.LocalPlayerId;
            int leaveTick = LeaveForGood(G2, G1)[G1];
            Run(framesAfterTheLeave);
            int anchor = MatchedSyncTick(G1);
            Assert.Less(anchor, leaveTick, "precondition: G1's recovery anchor is before the leave");
            CollectionAssert.Contains(SnapshotRoster(G1, anchor), leaver, "precondition: G1's snapshot of the anchor holds the leaver");

            var rollbackTargets = new List<int>();
            G1.Engine.OnRollbackExecuted += (from, to) => rollbackTargets.Add(to);
            G1.Simulation.DivergeState();

            AssertFollowTheHost(300, G1);
            CollectionAssert.Contains(rollbackTargets, anchor, "precondition: G1 rolled back to its anchor");
            CollectionAssert.DoesNotContain(Roster(Host), leaver, "the host's roster");
            CollectionAssert.DoesNotContain(Roster(G1), leaver, "G1's roster");
            var errors = _log.Entries.Where(e => e.Level >= KLogLevel.Error).Select(e => e.Message).ToList();
            Assert.AreEqual(1, errors.Count, "error lines: " + string.Join(" || ", errors.Take(3)));
            Assert.IsTrue(errors.All(m => m.Contains("Desync detected")), "the error lines are the desync detections: " + string.Join(" || ", errors));
        }

        // Every peer sends inputs that differ from tick to tick. G1's link delay jumps from 0 to `spikeLatencyFrames`
        // `spikeFramesBeforeTheLeave` frames before the host drops G2, so inputs sent before the leave reach a peer that
        // has already dropped G2 and roll it back to a tick before the leave.
        [Test]
        public void ALagSpikeAroundALeave_RollsBackPastIt_AndTheHostAndTheGuestFollow(
            [Values(0, 2, 4, 6)] int spikeFramesBeforeTheLeave, [Values(8, 12)] int spikeLatencyFrames)
        {
            _ageThePingAndPushClocks = true;
            Start(hashCommands: true, trackParticipants: false);
            foreach (var peer in _h.AllPeers)
                SendInputsThatDiffer(peer);
            Run(40);
            int leaver = G2.LocalPlayerId;
            var hostRollbacks = new List<(int at, int to)>();
            var g1Rollbacks = new List<(int at, int to)>();
            Host.Engine.OnRollbackExecuted += (from, to) => hostRollbacks.Add((Host.Engine.CurrentTick, to));
            G1.Engine.OnRollbackExecuted += (from, to) => g1Rollbacks.Add((G1.Engine.CurrentTick, to));

            _h.DisconnectPeer(G2);
            Run(2);
            G1.Transport.LinkLatencyFrames = spikeLatencyFrames;
            Run(spikeFramesBeforeTheLeave);
            MoveTheDisconnectPastTheTimeout(G2);
            var leaveTicks = RunUntilTheLeaveReaches(G2, Host, G1);

            AssertFollowTheHost(300, G1);
            int pastTheLeave = hostRollbacks.Count(r => r.to < leaveTicks[Host] && r.at >= leaveTicks[Host])
                               + g1Rollbacks.Count(r => r.to < leaveTicks[G1] && r.at >= leaveTicks[G1]);
            Assert.Greater(pastTheLeave, 0, "precondition: a peer the leave had reached rolled back to a tick before it");
            CollectionAssert.DoesNotContain(Roster(Host), leaver, "the host's roster");
            CollectionAssert.DoesNotContain(Roster(G1), leaver, "G1's roster");
            AssertNoDesync(Host, G1);
            AssertNoErrorLogged();
        }

        // G2 is disconnected but has not left, and the host fills its inputs.
        [Test]
        public void ARollbackWhileAGuestIsDisconnected_KeepsItInTheRoster_AndEveryoneFollowsOnceItIsBack([Values(false, true)] bool onHost)
        {
            Start(hashCommands: false, trackParticipants: false);
            var peer = onHost ? Host : G1;
            _h.DisconnectPeer(G2);
            Run(20);
            CollectionAssert.Contains(Players(peer), G2.LocalPlayerId, "precondition: the disconnected guest is still listed");

            int target = peer.Engine.CurrentTick - 5;
            int rolledBackTo = -1;
            int[] rosterAfterTheRollback = null;
            peer.Engine.OnRollbackExecuted += (from, to) =>
            {
                if (rolledBackTo >= 0)
                    return;
                rolledBackTo = to;
                rosterAfterTheRollback = Roster(peer);
            };
            peer.Engine.RequestRollback(target);
            Run(1);
            Assert.AreEqual(target, rolledBackTo, "precondition: the rollback went to the target tick");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, rosterAfterTheRollback, "the roster after the rollback");

            Run(30);
            ReconnectInSession(G2);
            AssertFollowTheHost(300, G1, G2);
            AssertEveryRoster(new[] { 0, 1, 2 }, "after the reconnect");
            AssertNoErrorLogged();
        }

        // A late joiner leaves for good before its join tick. Every peer still runs its join command, at the join tick
        // and again in a rollback to a tick before it, and leaves the player out of the roster: nobody sends its inputs.
        [Test]
        public void ALateJoinerThatLeavesBeforeItsJoinTick_StaysOutOfEveryRoster_AndEveryoneFollows(
            [Values("none", "guest", "host")] string rollBack)
        {
            Start(hashCommands: false, trackParticipants: true);
            var late = ConnectLateJoiner(hashCommands: false);
            int leaver = late.LocalPlayerId;
            int joinTick = FindJoinTick(leaver);
            var peers = new[] { Host, G1, G2 };
            var joinsRun = peers.ToDictionary(p => p, p => 0);
            foreach (var peer in peers)
            {
                var p = peer;
                p.Simulation.OnPlayerJoinedNotification += id => { if (id == leaver) joinsRun[p]++; };
            }
            var leaveTicks = LeaveForGood(late, peers);
            Assert.Less(leaveTicks[Host], joinTick, "precondition: the leave reached the host before the join tick");

            for (int i = 0; i < 100 && peers.Any(p => p.Engine.CurrentTick < joinTick + 6); i++)
                Run(1);
            foreach (var peer in peers)
                Assert.Greater(joinsRun[peer], 0, $"precondition: player {peer.LocalPlayerId} ran the join command");

            if (rollBack != "none")
            {
                var peer = rollBack == "host" ? Host : G1;
                int target = joinTick - 1;
                int joinsBefore = joinsRun[peer];
                int rolledBackTo = -1;
                int[] rosterAfterTheRollback = null;
                peer.Engine.OnRollbackExecuted += (from, to) =>
                {
                    if (rolledBackTo >= 0)
                        return;
                    rolledBackTo = to;
                    rosterAfterTheRollback = Roster(peer);
                };
                peer.Engine.RequestRollback(target);
                Run(1);
                Assert.AreEqual(target, rolledBackTo, "precondition: the rollback went to the tick before the join tick");
                Assert.Greater(joinsRun[peer], joinsBefore, "precondition: the rollback ran the join command again");
                CollectionAssert.DoesNotContain(rosterAfterTheRollback, leaver, "the roster after the rollback");
            }

            AssertFollowTheHost(300, G1, G2);
            foreach (var peer in peers)
                CollectionAssert.AreEquivalent(new[] { 0, 1, 2 }, Roster(peer), $"roster of player {peer.LocalPlayerId}");
            AssertNoDesync(peers);
            AssertNoErrorLogged();
        }

        #endregion
    }
}
