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
    /// Peer-to-peer — the engine roster after a corrective reset or a resync has replaced the state. The roster is
    /// rebuilt from the state: its participants that the network service still lists. So a guest that had not run a
    /// join the state already holds waits for the joiner like every other peer, and a guest that reconnects in
    /// session after another player left does not wait for that player.
    /// The sessions here are a host, two guests (G1, G2) and where needed a late joiner, with the participants
    /// tracked in the test simulation's state.
    /// </summary>
    [TestFixture]
    public class P2PFullStateRosterTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo ActiveIdsField = typeof(KlothoEngine).GetField("_activePlayerIds", Priv);
        static readonly FieldInfo MatchedSyncTickField = typeof(KlothoEngine).GetField("_lastMatchedSyncTick", Priv);
        static readonly FieldInfo ReconnectStateField = typeof(KlothoNetworkService).GetField("_reconnectState", Priv);
        static readonly FieldInfo DisconnectedPoolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly MethodInfo ExecuteRollbackMethod = typeof(KlothoEngine).GetMethod("ExecuteRollback", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        Dictionary<TestPeer, int> _desyncs;

        static int[] Roster(TestPeer peer) => ((List<int>)ActiveIdsField.GetValue(peer.Engine)).ToArray();
        static int[] Players(TestPeer peer) => peer.NetworkService.Players.Select(p => p.PlayerId).ToArray();

        static int FindJoinTick(KlothoEngine engine)
        {
            var buffer = (InputBuffer)InputBufferField.GetValue(engine);
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(buffer);
            foreach (var kv in byTick)
            {
                if (kv.Value.Any(c => c is PlayerJoinCommand))
                    return kv.Key;
            }
            return -1;
        }

        void Start(bool hashCommands)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log).WithParticipantTracking();
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            Host.Simulation.UseDeterministicHash = hashCommands;
            G1.Simulation.UseDeterministicHash = hashCommands;
            G2.Simulation.UseDeterministicHash = hashCommands;
            _h.StartPlaying();
            Run(20);
            _log.Clear();
            // The test simulation's full state carries no tick.
            foreach (var peer in _h.AllPeers)
                AlignOnFullState(peer);
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        static void AlignOnFullState(TestPeer peer)
        {
            peer.Engine.OnMatchReset += r => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnResyncCompleted += t => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
        }

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
                _h.Tick();
        }

        // Frames in which `frozen` neither receives nor runs.
        void RunExcept(TestPeer frozen, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                TestTransport.AdvanceFrame();
                foreach (var p in _h.AllPeers)
                    if (p != frozen && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                        p.NetworkService.Update();
                foreach (var p in _h.AllPeers)
                    if (p != frozen && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                        p.Engine.Update(0.025f);
            }
        }

        // Corrective reset at the host's current tick; returns that tick.
        int CorrectiveReset()
        {
            int tick = Host.Engine.CurrentTick;
            Assert.IsTrue((bool)CorrectiveResetMethod.Invoke(Host.Engine, new object[] { tick }),
                "precondition: the host broadcast a corrective reset");
            return tick;
        }

        void WatchDesyncs()
        {
            _desyncs = new Dictionary<TestPeer, int>();
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                _desyncs[p] = 0;
                p.Engine.OnDesyncDetected += (local, remote) => _desyncs[p]++;
            }
        }

        static void SendInputsThatDiffer(TestPeer peer)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                ICommand command = (n++ % 2 == 0)
                    ? (ICommand)CommandPool.Get<CorrectiveResetProbeACommand>()
                    : CommandPool.Get<CorrectiveResetProbeBCommand>();
                peer.Engine.InputCommand(command);
            };
        }

        TestPeer ConnectLateJoiner(bool hashCommands)
        {
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: hashCommands);
            AlignOnFullState(late);
            return late;
        }

        // A late joiner is accepted, and G2 is held back so that it has not run the join tick J when the host,
        // already past J, hands it a full state: a corrective reset, or a resync G2 asks for.
        // Returns the late joiner.
        TestPeer JoinThenFullStateForTheGuestBehind(bool resync, out int joinTick, out int stateTick, Func<int> g2JoinCount = null)
        {
            var late = ConnectLateJoiner(hashCommands: true);
            joinTick = FindJoinTick(Host.Engine);
            Assert.Greater(joinTick, 0, "precondition: the host holds the join command");
            while (Host.Engine.CurrentTick < joinTick - 2) Run(1);
            RunExcept(G2, 3);

            Assert.Greater(Host.Engine.CurrentTick, joinTick, "precondition: the host has run the join tick");
            Assert.LessOrEqual(G2.Engine.CurrentTick, joinTick, "precondition: G2 has not run the join tick");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(G2), "precondition: G2's roster is still without the joiner");
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(Host), "precondition: the host's roster holds the joiner");

            stateTick = Host.Engine.CurrentTick;
            if (resync)
            {
                int completed = 0;
                G2.Engine.OnResyncCompleted += t => completed++;
                RequestResyncMethod.Invoke(G2.Engine, null);
                Run(3);
                Assert.AreEqual(1, completed, "precondition: G2's resync completed");
            }
            else
            {
                int resets = 0;
                G2.Engine.OnMatchReset += r => resets++;
                Assert.AreEqual(stateTick, CorrectiveReset());
                Run(3);
                Assert.AreEqual(1, resets, "precondition: G2 applied the corrective reset");
            }
            return late;
        }

        void AssertEveryRoster(int[] expected, string when)
        {
            foreach (var peer in _h.AllPeers)
                CollectionAssert.AreEquivalent(expected, Roster(peer), $"roster of player {peer.LocalPlayerId} {when}");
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

        // Moves the host's record of when `left` disconnected past the reconnect timeout, so the host drops it.
        void LeaveForGood(TestPeer left)
        {
            _h.DisconnectPeer(left);
            Run(2);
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
            Run(5);
            CollectionAssert.DoesNotContain(Players(Host), left.LocalPlayerId, "precondition: the host dropped the player");
            CollectionAssert.DoesNotContain(Roster(Host), left.LocalPlayerId, "precondition: the host's roster dropped the player");
        }

        #region A join the guest had not run

        [Test]
        public void CorrectiveResetPastAJoinTheGuestHadNotRun_PutsTheJoinerInItsRoster()
        {
            Start(hashCommands: true);
            int g2Joins = 0;
            G2.Simulation.OnPlayerJoinedNotification += id => g2Joins++;

            JoinThenFullStateForTheGuestBehind(resync: false, out int joinTick, out int resetTick);
            Assert.Less(joinTick, resetTick, "precondition: the join tick is before the reset tick");

            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(G2), "G2's roster right after the reset");
            Run(300);
            AssertEveryRoster(new[] { 0, 1, 2, 3 }, "300 frames after the reset");
            CollectionAssert.AreEqual(Roster(Host), Roster(G2), "G2's roster against the host's");
            Assert.AreEqual(0, g2Joins, "the join the state already holds is not announced again on G2");
        }

        [Test]
        public void ResyncPastAJoinTheGuestHadNotRun_PutsTheJoinerInItsRoster()
        {
            Start(hashCommands: true);

            JoinThenFullStateForTheGuestBehind(resync: true, out int joinTick, out int stateTick);
            Assert.Less(joinTick, stateTick, "precondition: the join tick is before the resync tick");

            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(G2), "G2's roster right after the resync");
            Run(300);
            AssertEveryRoster(new[] { 0, 1, 2, 3 }, "300 frames after the resync");
        }

        // The joiner's inputs differ from frame to frame and reach the others 12 frames late, so each peer runs those
        // ticks on a prediction first. A peer whose roster lacks the joiner predicts nothing for it and never rolls
        // back when the input arrives. With G2 not held back the same session has no desync either way.
        [TestCase(false)]
        [TestCase(true)]
        public void TheJoinersLateInputs_DoNotDesyncTheGuestThatHadNotRunTheJoin(bool g2Behind)
        {
            Start(hashCommands: true);
            TestPeer late;
            if (g2Behind)
                late = JoinThenFullStateForTheGuestBehind(resync: false, out _, out _);
            else
            {
                late = ConnectLateJoiner(hashCommands: true);
                int joinTick = FindJoinTick(Host.Engine);
                while (Host.Engine.CurrentTick < joinTick + 1) Run(1);
                CorrectiveReset();
                Run(3);
            }

            late.Transport.LinkLatencyFrames = 12;
            SendInputsThatDiffer(late);
            WatchDesyncs();
            int rollbacksOnG1 = 0;
            G1.Engine.OnRollbackExecuted += (from, to) => rollbacksOnG1++;
            int resyncsBefore = G2.Engine.ResyncRequestTotalCount;
            Run(600);

            Assert.Greater(rollbacksOnG1, 0, "precondition: the joiner's inputs arrived after the ticks had run");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(0, _desyncs[peer], $"desyncs on player {peer.LocalPlayerId}");
            Assert.AreEqual(resyncsBefore, G2.Engine.ResyncRequestTotalCount, "G2 asked for no resync");
        }

        // The recovery anchor after the reset is the reset tick, so the first rollback of a desync goes there.
        [Test]
        public void RollbackToTheResetTick_KeepsTheRebuiltRoster()
        {
            Start(hashCommands: true);
            JoinThenFullStateForTheGuestBehind(resync: false, out _, out int resetTick);
            Assert.AreEqual(resetTick, (int)MatchedSyncTickField.GetValue(G2.Engine), "precondition: G2's recovery anchor is the reset tick");
            Assert.Greater(G2.Engine.CurrentTick, resetTick, "precondition: G2 has run past the reset tick");

            int rolledBackTo = -1;
            G2.Engine.OnRollbackExecuted += (from, to) => rolledBackTo = to;
            ExecuteRollbackMethod.Invoke(G2.Engine, new object[] { resetTick });

            Assert.AreEqual(resetTick, rolledBackTo, "precondition: the rollback went to the reset tick");
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(G2), "G2's roster after the rollback");
        }

        #endregion

        #region A reset at or before a join some guests have run

        // The host is held back just before the join tick J while the guests run past it, then resets at T <= J.
        TestPeer ResetAtOrBeforeAJoinTheGuestsRan(out int joinTick, out int resetTick)
        {
            Start(hashCommands: true);
            var late = ConnectLateJoiner(hashCommands: true);
            joinTick = FindJoinTick(Host.Engine);
            while (Host.Engine.CurrentTick < joinTick - 1) Run(1);
            RunExcept(Host, 5);

            Assert.Greater(G1.Engine.CurrentTick, joinTick, "precondition: G1 has run the join tick");
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(G1), "precondition: G1's roster holds the joiner");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(Host), "precondition: the host's roster is without the joiner");

            resetTick = CorrectiveReset();
            Assert.LessOrEqual(resetTick, joinTick, "precondition: the reset tick is at or before the join tick");
            return late;
        }

        [Test]
        public void ResetAtOrBeforeAJoinTheGuestsRan_TakesTheJoinerOutUntilTheJoinRunsAgain()
        {
            ResetAtOrBeforeAJoinTheGuestsRan(out int joinTick, out _);

            Run(1);
            Assert.LessOrEqual(Host.Engine.CurrentTick, joinTick, "precondition: the host has not run the join tick yet");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(Host), "the host's roster right after the reset");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(G1), "G1's roster right after the reset");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(G2), "G2's roster right after the reset");

            while (Host.Engine.CurrentTick < joinTick + 3) Run(1);
            AssertEveryRoster(new[] { 0, 1, 2, 3 }, "after the join tick ran again");
        }

        [Test]
        public void ALateJoinerResetBeforeItsJoinTick_IsOutOfItsOwnRosterUntilItsJoinRuns()
        {
            var late = ResetAtOrBeforeAJoinTheGuestsRan(out int joinTick, out _);

            Run(1);
            Assert.LessOrEqual(late.Engine.CurrentTick, joinTick, "precondition: the late joiner is back before its join tick");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(late), "the late joiner's own roster right after the reset");

            for (int i = 0; i < 400 && _h.AllPeers.Any(p => p.Engine.CurrentTick < joinTick + 3); i++)
                Run(1);
            AssertEveryRoster(new[] { 0, 1, 2, 3 }, "after the join tick ran again");
            int hostVerified = Host.Engine.LastVerifiedTick;
            Run(300);
            Assert.Greater(Host.Engine.LastVerifiedTick, hostVerified + 150, "the host keeps verifying");
            Assert.GreaterOrEqual(late.Engine.LastVerifiedTick, Host.Engine.LastVerifiedTick - 6, "the late joiner keeps verifying");
        }

        #endregion

        #region In-session reconnect

        [Test]
        public void InSessionReconnectAcrossAJoin_PutsTheJoinerInTheRoster()
        {
            Start(hashCommands: false);
            _h.DisconnectPeer(G2);
            Run(5);
            ConnectLateJoiner(hashCommands: false);
            int joinTick = FindJoinTick(Host.Engine);
            while (Host.Engine.CurrentTick < joinTick + 5) Run(1);
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(Host), "precondition: the host ran the join");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(G2), "precondition: the disconnected guest did not");

            ReconnectInSession(G2);

            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Players(G2), "precondition: the reconnect brought the player list");
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, Roster(G2), "G2's roster after the reconnect");
        }

        [Test]
        public void InSessionReconnectAcrossALeave_TakesTheLeaverOutAndKeepsVerifying()
        {
            Start(hashCommands: false);
            _h.DisconnectPeer(G2);
            Run(5);
            LeaveForGood(G1);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Roster(G2), "precondition: the disconnected guest did not hear of the leave");

            ReconnectInSession(G2);

            CollectionAssert.AreEqual(new[] { 0, 2 }, Players(G2), "precondition: the reconnect brought the player list");
            CollectionAssert.AreEqual(new[] { 0, 2 }, Roster(G2), "G2's roster after the reconnect");
            int verifiedAtReconnect = G2.Engine.LastVerifiedTick;
            Run(300);
            Assert.Greater(G2.Engine.LastVerifiedTick, verifiedAtReconnect + 200, "G2 keeps verifying after the reconnect");
        }

        #endregion

        #region What the rebuild leaves alone

        // A player that left stays a participant in the state.
        [Test]
        public void CorrectiveResetAfterALeave_KeepsTheLeaverOutOfEveryRoster()
        {
            Start(hashCommands: false);
            LeaveForGood(G1);
            CollectionAssert.AreEqual(new[] { 0, 2 }, Roster(G2), "precondition: G2 heard of the leave");
            CollectionAssert.Contains(Host.Simulation.Participants.ToArray(), 1, "precondition: the state still holds the leaver as a participant");

            CorrectiveReset();
            Run(3);

            CollectionAssert.AreEqual(new[] { 0, 2 }, Roster(Host), "the host's roster after the reset");
            CollectionAssert.AreEqual(new[] { 0, 2 }, Roster(G2), "G2's roster after the reset");
        }

        [Test]
        public void AStateWithoutParticipants_LeavesTheRosterAsItIs()
        {
            Start(hashCommands: true);
            foreach (var peer in _h.AllPeers)
                peer.Simulation.SeedParticipants(Array.Empty<int>());

            int resets = 0;
            G1.Engine.OnMatchReset += r => resets++;
            CorrectiveReset();
            Run(3);

            Assert.AreEqual(1, resets, "precondition: G1 applied the corrective reset");
            AssertEveryRoster(new[] { 0, 1, 2 }, "after the reset");
        }

        #endregion
    }
}
