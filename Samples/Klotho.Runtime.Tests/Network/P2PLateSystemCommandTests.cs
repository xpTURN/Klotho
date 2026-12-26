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
    // A system command of a game's own — neither reliable nor a join.
    [KlothoSerializable(9411)]
    public partial class GameSystemProbeCommand : CommandBase, ISystemCommand
    {
        public int OrderKey => 0;
    }

    /// <summary>
    /// Peer-to-peer system commands — a join and a reliable command — that reach a peer after it ran their tick. The
    /// peer rolls back to that tick, so every peer runs the command: a late joiner built after its connection's poll
    /// with a link delay, a guest that reconnects while a join is pending, a second late joiner that gets the first
    /// one's join late, a late joiner whose join the host verifies late, and a reliable command a late joiner issues
    /// right after its catch-up. A system command that arrives again, or arrives below the tick of the last full state
    /// a peer took — below the end of its catch-up for a late joiner — is not run again, nor is one that reaches a late
    /// joiner while it catches up or reaches a peer past its rollback window. A spectator runs a reliable command the
    /// host stored after it sent the spectator its tick. The host neither stores nor relays a reliable command a guest
    /// sends below a tick it already sent. A reliable command a late joiner issues as its delay drops right after its
    /// catch-up runs on every peer, and a late joiner whose delay rises before its first command keeps verifying. A
    /// spectator that cannot roll back to a late system command's tick still runs its predicted ticks again, and runs
    /// a system command of the game's own that the host resends it once.
    /// </summary>
    [TestFixture]
    public class P2PLateSystemCommandTests
    {
        /// <summary>
        /// Plain: the state hash never changes. ParticipantsHashed: the participants are the state hash, as in a game
        /// whose state a join changes. ParticipantsUnhashed: the participants are tracked but not hashed.
        /// CommandsHashed: every command run goes into the state hash. ReliableCommandsHashed: the participants and every
        /// reliable command run are the state hash, as in a game whose state a reliable command changes.
        /// </summary>
        public enum Sim { Plain, ParticipantsHashed, ParticipantsUnhashed, CommandsHashed, ReliableCommandsHashed }

        /// <summary>Where a test puts a reliable command, against the receiving peer's full state tick and floor.</summary>
        public enum Placement
        {
            BelowTheLateJoinersFullState,
            InTheLateJoinersCatchUp,
            AboveTheLateJoinersCatchUpEnd,
            BelowTheResyncedGuestsFullState,
            AboveTheResyncedGuestsFullState,
        }

        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 6;
        const int Frames = 400;
        const int InjectedSequenceNumber = 1000;
        const int PausedFramesAfterTheFullState = 9;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo StateSnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo HandleCommandReceivedMethod = typeof(KlothoEngine).GetMethod("HandleCommandReceived", Priv);
        static readonly MethodInfo HostHandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly FieldInfo SpectatorsField = typeof(KlothoNetworkService).GetField("_spectators", Priv);
        static readonly FieldInfo SpectatorBootstrappedField = typeof(KlothoEngine).GetField("_spectatorBootstrapped", Priv);
        static readonly FieldInfo MatchedSyncTickField = typeof(KlothoEngine).GetField("_lastMatchedSyncTick", Priv);
        static readonly FieldInfo LastSentCommandTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly PropertyInfo DroppedPastReliableCountProperty = typeof(KlothoNetworkService).GetProperty("DroppedPastReliableCount", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        readonly Dictionary<TestPeer, PeerWatch> _watches = new Dictionary<TestPeer, PeerWatch>();
        Spectator _spectator;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, LastTransportReconnectField, StateSnapshotsField,
                         SpectatorsField, SpectatorBootstrappedField, MatchedSyncTickField, LastSentCommandTickField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(RequestResyncMethod, "RequestFullStateResync is missing");
            Assert.IsNotNull(HandleCommandReceivedMethod, "HandleCommandReceived is missing");
            Assert.IsNotNull(HostHandleCommandMessageMethod, "HandleCommandMessage is missing");
            Assert.IsNotNull(CorrectiveResetMethod, "TryCorrectiveReset is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
            _watches.Clear();
            _spectator = null;
        }

        // What one peer saw: its desyncs, rollback targets and join notifications, and per tick the system commands of
        // the tick's last run.
        sealed class PeerWatch
        {
            public readonly string Name;
            public int Desyncs;
            public int JoinNotifications;
            public readonly List<int> RollbackTargets = new List<int>();
            public readonly Dictionary<int, List<string>> LastRun = new Dictionary<int, List<string>>();

            public PeerWatch(string name) => Name = name;

            public bool Ran(int tick, string command) => LastRun.TryGetValue(tick, out var run) && run.Contains(command);
        }

        // When a peer first holds a system command, with its current and verified tick right after the receipt that
        // brought it, before its engine runs on. HeldAtStart: the peer held it when the watch began.
        sealed class Arrival
        {
            public readonly bool HeldAtStart;
            public int CurrentTick = -1;
            public int VerifiedTick = -1;

            public Arrival(TestPeer peer, Func<bool> holds)
            {
                if (holds())
                {
                    HeldAtStart = true;
                    return;
                }
                peer.Transport.OnDataReceived += (from, data, length) =>
                {
                    if (CurrentTick < 0 && holds())
                    {
                        CurrentTick = peer.Engine.CurrentTick;
                        VerifiedTick = peer.Engine.LastVerifiedTick;
                    }
                };
            }

            public void AssertBeforeItsTick(int tick, string what)
            {
                Assert.IsTrue(HeldAtStart || CurrentTick >= 0, $"precondition: {what} arrived");
                Assert.IsTrue(HeldAtStart || CurrentTick <= tick, $"precondition: {what} arrived before its tick {tick} ran (current tick {CurrentTick})");
            }

            public void AssertAfterItsTick(int tick, string what)
            {
                Assert.IsFalse(HeldAtStart, $"precondition: {what} was held before the test watched for it");
                Assert.GreaterOrEqual(CurrentTick, 0, $"precondition: {what} arrived");
                Assert.Greater(CurrentTick, tick, $"precondition: {what} arrived after its tick {tick} ran (current tick {CurrentTick})");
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

        void Start(Sim sim, int g1LinkLatencyFrames = 0, int maxPlayers = 4, SimulationConfig config = null)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            if (config != null)
                _h.WithSimulationConfig(config);
            if (sim == Sim.ParticipantsHashed || sim == Sim.ParticipantsUnhashed)
                _h.WithParticipantTracking(hashParticipants: sim == Sim.ParticipantsHashed);
            if (sim == Sim.ReliableCommandsHashed)
                _h.WithParticipantTracking(hashParticipants: true, trackReliableCommands: true);
            _h.CreateHost(maxPlayers);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = sim == Sim.CommandsHashed;
            _h.StartPlaying();
            G1.Transport.LinkLatencyFrames = g1LinkLatencyFrames;
            Watch(Host, "host");
            Watch(G1, "first guest");
            Watch(G2, "second guest");
            Run(20);
            _log.Clear();
        }

        PeerWatch Watch(TestPeer peer, string name)
        {
            var watch = new PeerWatch(name);
            _watches[peer] = watch;
            peer.Engine.OnDesyncDetected += (local, remote) => watch.Desyncs++;
            peer.Engine.OnRollbackExecuted += (from, to) => watch.RollbackTargets.Add(to);
            peer.Engine.OnResyncCompleted += t => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnMatchReset += r => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Simulation.OnPlayerJoinedNotification += id => watch.JoinNotifications++;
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

        TestPeer ConnectLateJoiner(string name, bool insideConnectionCallback, int linkLatencyFrames, bool hashCommands = false)
        {
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback, hashCommands);
            late.Transport.LinkLatencyFrames = linkLatencyFrames;
            Watch(late, name);
            return late;
        }

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                _h.Tick();
                _spectator?.Update();
            }
        }

        // The host kept verifying over `frames` frames, and every watched peer keeps up with it — within its own link
        // delay.
        void AssertEveryPeerFollowsTheHost(int hostVerifiedBefore, int frames)
        {
            int hostVerified = Host.Engine.LastVerifiedTick;
            Assert.GreaterOrEqual(hostVerified, hostVerifiedBefore + frames / 2, "precondition: the host kept verifying");
            foreach (var kv in _watches)
            {
                Assert.GreaterOrEqual(kv.Key.Engine.LastVerifiedTick, hostVerified - FollowSlackTicks - kv.Key.Transport.LinkLatencyFrames,
                    $"the {kv.Value.Name} stopped verifying at {kv.Key.Engine.LastVerifiedTick}, the host verified {hostVerified}");
            }
        }

        void AssertNoErrors()
        {
            var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), "errors: " + string.Join(" | ", errors));
        }

        void AssertNoDesyncs()
        {
            foreach (var watch in _watches.Values)
                Assert.AreEqual(0, watch.Desyncs, $"the {watch.Name} saw a desync");
        }

        void AssertRanTheJoin(TestPeer peer, int joinTick, int joinedPlayerId, Sim sim)
        {
            var watch = _watches[peer];
            Assert.IsTrue(watch.Ran(joinTick, JoinOf(joinedPlayerId)),
                $"the {watch.Name} did not run the join of player {joinedPlayerId} at tick {joinTick}");
            if (sim == Sim.ParticipantsHashed || sim == Sim.ParticipantsUnhashed)
            {
                Assert.Contains(joinedPlayerId, peer.Simulation.Participants.ToList(),
                    $"the {watch.Name}'s participants miss player {joinedPlayerId}");
            }
        }

        // ── T1: a late joiner built after its connection's poll, with a link delay ──

        [Test]
        public void ALateJoinerBuiltAfterThePoll_WithALinkDelay_RunsItsOwnJoinThatArrivesAfterItsTick(
            [Values(2, 3, 6, 10)] int linkLatencyFrames,
            [Values(Sim.Plain, Sim.ParticipantsHashed, Sim.ParticipantsUnhashed)] Sim sim)
        {
            Start(sim);
            _h.DropMessagesBeforeBuild = true;
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            var arrival = new Arrival(late, () => HoldsJoin(late, joinTick, late.LocalPlayerId));

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(Frames);

            arrival.AssertAfterItsTick(joinTick, "the late joiner's own join");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(late, joinTick, late.LocalPlayerId, sim);
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T2: a cold reconnect while a join is pending ──

        // By then the host's own slots go past the join tick, so the guest gets the join in a catch-up batch only.
        [Test]
        public void AGuestColdReconnectingWhileAJoinIsPending_RunsTheJoinThatArrivesAfterItsTick(
            [Values(false, true)] bool insideConnectionCallback,
            [Values(2, 3)] int linkLatencyFrames,
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            Start(sim);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            var disconnected = G1;
            _h.DisconnectPeer(disconnected);
            _watches.Remove(disconnected);
            Run(8);
            var reconnected = _h.ColdReconnectGuest(disconnected, new TestTransport(), insideConnectionCallback, deterministicHash: false);
            reconnected.Transport.LinkLatencyFrames = linkLatencyFrames;
            Watch(reconnected, "reconnected guest");
            Assert.Less(reconnected.Engine.CurrentTick, joinTick, "precondition: the reconnected guest's full state is before the join tick");
            var arrival = new Arrival(reconnected, () => HoldsJoin(reconnected, joinTick, late.LocalPlayerId));

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(Frames);

            arrival.AssertAfterItsTick(joinTick, "the pending join");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(reconnected, joinTick, late.LocalPlayerId, sim);
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T3: an in-session reconnect while a join is pending ──

        // A guest whose link fails while its app runs on: its engine keeps going and its service drives the reconnect
        // in the session.
        void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        [Test]
        public void AGuestReconnectingInSessionWhileAJoinIsPending_AndTheLateJoiner_RunTheJoinThatArrivesAfterItsTick(
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            const int holdFrames = 3;
            Start(sim, g1LinkLatencyFrames: 3);
            _h.DropMessagesBeforeBuild = true;
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            int reconnectTick = -1;
            G1.NetworkService.OnReconnected += () => reconnectTick = G1.Engine.CurrentTick;
            var guestArrival = new Arrival(G1, () => reconnectTick >= 0 && HoldsJoin(G1, joinTick, late.LocalPlayerId));
            var lateArrival = new Arrival(late, () => HoldsJoin(late, joinTick, late.LocalPlayerId));
            // Without the copy the host sends behind the full state, the guest gets the join in the catch-up batch only.
            int dropped = 0;
            var serializer = new MessageSerializer();
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (!(serializer.Deserialize(data, data.Length) is CommandMessage message)
                    || message.TimingFlags == 0 || message.PlayerId != Host.LocalPlayerId || message.Tick != joinTick)
                    return false;
                dropped++;
                return true;
            };
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;

            for (int frame = 1; frame <= Frames; frame++)
            {
                if (frame == 1)
                {
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                }
                if (frame == 1 + holdFrames)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                _h.Tick();
                RunWhileDisconnected(G1);
            }

            Assert.AreEqual(1, dropped, "precondition: the copy sent behind the full state was dropped");
            Assert.GreaterOrEqual(reconnectTick, 0, "precondition: the guest reconnected");
            Assert.Less(reconnectTick, joinTick, "precondition: the guest reconnected before the join tick");
            guestArrival.AssertAfterItsTick(joinTick, "the pending join at the reconnected guest");
            lateArrival.AssertAfterItsTick(joinTick, "the late joiner's own join");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(G1, joinTick, late.LocalPlayerId, sim);
            AssertRanTheJoin(late, joinTick, late.LocalPlayerId, sim);
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T4: a second late joiner that joins while the first one's join is pending ──

        // After the gap the host's own slots go past the first one's join tick, so the second gets that join in a catch-up
        // batch only.
        [Test]
        public void ASecondLateJoiner_RunsTheFirstOnesJoinThatArrivesAfterItsTick(
            [Values(8, 9)] int gapFrames,
            [Values(false, true)] bool insideConnectionCallback,
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            Start(sim, maxPlayers: 5);
            var first = ConnectLateJoiner("first late joiner", insideConnectionCallback, linkLatencyFrames: 0);
            int firstJoinTick = FindJoinTick(Host.Engine, first.LocalPlayerId);
            Run(gapFrames);
            var second = ConnectLateJoiner("second late joiner", insideConnectionCallback, linkLatencyFrames: 3);
            int secondJoinTick = FindJoinTick(Host.Engine, second.LocalPlayerId);
            var arrival = new Arrival(second, () => HoldsJoin(second, firstJoinTick, first.LocalPlayerId));

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(Frames);

            arrival.AssertAfterItsTick(firstJoinTick, "the first late joiner's join at the second");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(second, firstJoinTick, first.LocalPlayerId, sim);
            AssertRanTheJoin(second, secondJoinTick, second.LocalPlayerId, sim);
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T5: a late joiner whose join the host verifies late, as a slow guest resyncs ──

        [Test]
        public void ALateJoinerWhoseJoinTheHostVerifiesLate_RunsItsOwnJoinThatArrivesAfterItsTick(
            [Values(1, 3)] int resyncAfterFrames,
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            Start(sim, g1LinkLatencyFrames: 3);
            Run(20);
            _h.DropMessagesBeforeBuild = true;
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            var arrival = new Arrival(late, () => HoldsJoin(late, joinTick, late.LocalPlayerId));
            Run(resyncAfterFrames);
            RequestResyncMethod.Invoke(G1.Engine, null);

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(Frames);

            arrival.AssertAfterItsTick(joinTick, "the late joiner's own join");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(late, joinTick, late.LocalPlayerId, sim);
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // With every peer hashing its commands, the late joiner that missed its own join saw a desync at its first sync
        // check. It runs the join instead, with one rollback to the join tick.
        [Test]
        public void ALateJoinerWhoseJoinTheHostVerifiesLate_WithEveryPeerHashingCommands_RollsBackToItsJoinTick_AndSeesNoDesync()
        {
            Start(Sim.CommandsHashed, g1LinkLatencyFrames: 3);
            Run(20);
            _log.Clear();
            _h.DropMessagesBeforeBuild = true;
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0, hashCommands: true);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            var arrival = new Arrival(late, () => HoldsJoin(late, joinTick, late.LocalPlayerId));
            Run(1);
            RequestResyncMethod.Invoke(G1.Engine, null);

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            arrival.AssertAfterItsTick(joinTick, "the late joiner's own join");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            AssertRanTheJoin(late, joinTick, late.LocalPlayerId, Sim.CommandsHashed);
            Assert.AreEqual(0, _watches[late].Desyncs, "the late joiner saw a desync");
            CollectionAssert.AreEqual(new[] { joinTick }, _watches[late].RollbackTargets, "the late joiner's rollbacks");
            AssertNoErrors();
        }

        // ── T6: controls — the join arrives before its tick runs ──

        [Test]
        public void ALateJoinerBuiltInTheConnectionCallback_WithAShortLink_RunsItsJoinWithoutARollback(
            [Values(0, 1)] int linkLatencyFrames,
            [Values(Sim.Plain, Sim.ParticipantsHashed, Sim.ParticipantsUnhashed)] Sim sim)
        {
            Start(sim);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: true, linkLatencyFrames);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            Assert.IsTrue(HoldsJoin(late, joinTick, late.LocalPlayerId), "precondition: the late joiner holds its join when it is built");

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(Frames);

            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(late, joinTick, late.LocalPlayerId, sim);
            CollectionAssert.IsEmpty(_watches[late].RollbackTargets, "the late joiner's rollbacks");
            AssertNoDesyncs();
            AssertNoErrors();
        }

        [Test]
        public void AGuestColdReconnectingWhileAJoinIsPending_WithNoLinkDelay_RunsTheJoin(
            [Values(Sim.Plain, Sim.ParticipantsHashed, Sim.ParticipantsUnhashed)] Sim sim)
        {
            Start(sim);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            var disconnected = G1;
            _h.DisconnectPeer(disconnected);
            _watches.Remove(disconnected);
            Run(1);
            var reconnected = _h.ColdReconnectGuest(disconnected, new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            Watch(reconnected, "reconnected guest");
            var arrival = new Arrival(reconnected, () => HoldsJoin(reconnected, joinTick, late.LocalPlayerId));

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(Frames);

            arrival.AssertBeforeItsTick(joinTick, "the pending join");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(reconnected, joinTick, late.LocalPlayerId, sim);
            CollectionAssert.IsEmpty(_watches[reconnected].RollbackTargets, "the reconnected guest's rollbacks");
            AssertNoDesyncs();
            AssertNoErrors();
        }

        [Test]
        public void AGuestReconnectingInSessionWhileAJoinIsPending_WithNoLinkDelay_RunsTheJoin(
            [Values(Sim.Plain, Sim.ParticipantsHashed, Sim.ParticipantsUnhashed)] Sim sim)
        {
            const int holdFrames = 3;
            Start(sim);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            int reconnectTick = -1;
            G1.NetworkService.OnReconnected += () => reconnectTick = G1.Engine.CurrentTick;
            var guestArrival = new Arrival(G1, () => reconnectTick >= 0 && HoldsJoin(G1, joinTick, late.LocalPlayerId));
            var lateArrival = new Arrival(late, () => HoldsJoin(late, joinTick, late.LocalPlayerId));
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;

            for (int frame = 1; frame <= Frames; frame++)
            {
                if (frame == 1)
                {
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                }
                if (frame == 1 + holdFrames)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                _h.Tick();
                RunWhileDisconnected(G1);
            }

            Assert.GreaterOrEqual(reconnectTick, 0, "precondition: the guest reconnected");
            guestArrival.AssertBeforeItsTick(joinTick, "the pending join at the reconnected guest");
            lateArrival.AssertBeforeItsTick(joinTick, "the late joiner's own join");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(G1, joinTick, late.LocalPlayerId, sim);
            AssertRanTheJoin(late, joinTick, late.LocalPlayerId, sim);
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T7: a reliable command that reaches a slow guest late ──

        [Test]
        public void AReliableCommandFromARunningPeer_RunsOnEveryPeer_WithTheSameState(
            [Values(0, 3, 6, 10)] int g1LinkLatencyFrames,
            [Values(false, true)] bool issuedByTheSlowGuest)
        {
            Start(Sim.CommandsHashed, g1LinkLatencyFrames);
            Run(20);
            var issuer = issuedByTheSlowGuest ? G1 : Host;
            var made = new List<ICommand>();
            issuer.Engine.IssueOnce(() =>
            {
                var command = CommandPool.Get<InboundProbeReliableCommand>();
                made.Add(command);
                return command;
            });
            Assert.AreEqual(1, made.Count, "precondition: the issuer made the reliable command");
            int tick = made[0].Tick;
            string reliable = ReliableOf(issuer.LocalPlayerId, ((InboundProbeReliableCommand)made[0]).SequenceNumber);

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            foreach (var watch in _watches.Values)
                Assert.IsTrue(watch.Ran(tick, reliable), $"the {watch.Name} did not run the reliable command at tick {tick}");
            int commonTick = _watches.Keys.Min(p => p.Engine.LastVerifiedTick);
            var hashes = _watches.Keys.Select(p => ((Dictionary<int, long>)StateSnapshotsField.GetValue(p.Simulation)).TryGetValue(commonTick, out long h) ? h : (long?)null).ToList();
            Assert.IsTrue(hashes.All(h => h.HasValue), $"precondition: every peer has its state at tick {commonTick}");
            Assert.AreEqual(1, hashes.Distinct().Count(), $"the peers' states at tick {commonTick} differ");
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T8: the same join arrives twice ──

        [Test]
        public void ALateJoinerBuiltInTheConnectionCallback_DoesNotRollBackForTheJoinItAlreadyHolds(
            [Values(2, 6)] int linkLatencyFrames,
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            Start(sim);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: true, linkLatencyFrames);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            Assert.IsTrue(HoldsJoin(late, joinTick, late.LocalPlayerId), "precondition: the late joiner holds its join when it is built");
            var serializer = new MessageSerializer();
            var currentTicksAtBatchesWithTheJoinTick = new List<int>();
            late.Transport.OnDataReceived += (from, data, length) =>
            {
                if (serializer.Deserialize(data, length) is SpectatorInputMessage batch
                    && batch.StartTick <= joinTick && joinTick < batch.StartTick + batch.TickCount)
                    currentTicksAtBatchesWithTheJoinTick.Add(late.Engine.CurrentTick);
            };

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(Frames);

            Assert.IsTrue(currentTicksAtBatchesWithTheJoinTick.Any(t => t > joinTick),
                $"precondition: a catch-up batch brought the join tick {joinTick} again after it ran (current ticks [{string.Join(",", currentTicksAtBatchesWithTheJoinTick)}])");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, Frames);
            AssertRanTheJoin(late, joinTick, late.LocalPlayerId, sim);
            CollectionAssert.IsEmpty(_watches[late].RollbackTargets, "the late joiner's rollbacks");
            Assert.AreEqual(1, _watches[late].JoinNotifications, "the late joiner's join notifications");
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T9: the floor ──

        [Test]
        public void AReliableCommandPutBelowAPeersFloor_DoesNotRollItBack_AndOneAboveDoes(
            [Values] Placement placement,
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            Start(sim);
            bool onTheLateJoiner = placement == Placement.BelowTheLateJoinersFullState
                || placement == Placement.InTheLateJoinersCatchUp
                || placement == Placement.AboveTheLateJoinersCatchUpEnd;
            TestPeer target;
            int fullStateTick = -1;
            int catchUpEndTick = -1;
            if (onTheLateJoiner)
            {
                target = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0);
                fullStateTick = target.Engine.CurrentTick;
                var late = target;
                late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
                for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                    Run(1);
                Assert.Greater(catchUpEndTick, fullStateTick, "precondition: the late joiner ran ticks in catch-up mode");
            }
            else
            {
                Run(30);
                target = G1;
                G1.Engine.OnResyncCompleted += t =>
                {
                    if (fullStateTick < 0)
                        fullStateTick = G1.Engine.CurrentTick;
                };
                RequestResyncMethod.Invoke(G1.Engine, null);
                for (int i = 0; i < 40 && fullStateTick < 0; i++)
                    Run(1);
                Assert.GreaterOrEqual(fullStateTick, 0, "precondition: the guest took a full state");
            }
            Run(8);
            int currentTick = target.Engine.CurrentTick;
            int floor = onTheLateJoiner ? catchUpEndTick : fullStateTick;
            int tick;
            switch (placement)
            {
                case Placement.BelowTheLateJoinersFullState:
                case Placement.BelowTheResyncedGuestsFullState:
                    tick = fullStateTick - 2;
                    break;
                case Placement.InTheLateJoinersCatchUp:
                    tick = fullStateTick;
                    Assert.Less(tick, catchUpEndTick, "precondition: the tick is in the catch-up");
                    break;
                default:
                    tick = currentTick - 2;
                    Assert.GreaterOrEqual(tick, floor, "precondition: the tick is at or above the floor");
                    break;
            }
            Assert.Less(tick, currentTick, "precondition: the peer ran the tick");
            bool above = placement == Placement.AboveTheLateJoinersCatchUpEnd || placement == Placement.AboveTheResyncedGuestsFullState;
            var command = CommandPool.Get<InboundProbeReliableCommand>();
            command.PlayerId = Host.LocalPlayerId;
            command.Tick = tick;
            command.SequenceNumber = InjectedSequenceNumber;
            var watch = _watches[target];
            int rollbacksBefore = watch.RollbackTargets.Count;

            HandleCommandReceivedMethod.Invoke(target.Engine, new object[] { command });
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            var rollbacks = watch.RollbackTargets.Skip(rollbacksBefore).ToList();
            if (above)
            {
                Assert.IsNotEmpty(rollbacks, $"the {watch.Name} did not roll back for the command at tick {tick}");
                Assert.AreEqual(tick, rollbacks[0], $"the {watch.Name}'s rollback target");
                Assert.IsTrue(watch.Ran(tick, ReliableOf(Host.LocalPlayerId, InjectedSequenceNumber)), $"the {watch.Name} did not run the command");
            }
            else
            {
                CollectionAssert.IsEmpty(rollbacks, $"the {watch.Name}'s rollbacks after the command at tick {tick} (floor {floor})");
            }
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T12: a reliable command the late joiner issues right after its catch-up ──

        [Test]
        public void AReliableCommandALateJoinerIssuesRightAfterItsCatchUp_RunsOnEveryPeer(
            [Values(12, 14)] int linkLatencyFrames,
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            int framesAfterCatchUp = linkLatencyFrames == 14 ? 4 : 0;
            Start(sim);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
            Run(framesAfterCatchUp);
            var made = new List<ICommand>();
            late.Engine.IssueOnce(() =>
            {
                var command = CommandPool.Get<InboundProbeReliableCommand>();
                made.Add(command);
                return command;
            });
            Assert.AreEqual(1, made.Count, "precondition: the late joiner made the reliable command");
            int tick = made[0].Tick;
            string reliable = ReliableOf(late.LocalPlayerId, ((InboundProbeReliableCommand)made[0]).SequenceNumber);
            Assert.AreEqual(joinTick, tick, "precondition: the late joiner's command floor put the reliable command on its join tick");
            var others = new[] { Host, G1, G2 };
            var arrivals = others.ToDictionary(p => p, p => new Arrival(p, () => HoldsReliable(p, tick, late.LocalPlayerId)));

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            foreach (var kv in arrivals)
            {
                string who = _watches[kv.Key].Name;
                kv.Value.AssertAfterItsTick(tick, $"the reliable command at the {who}");
                Assert.GreaterOrEqual(kv.Value.VerifiedTick, tick, $"precondition: the {who} had verified tick {tick} when the reliable command arrived");
            }
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            foreach (var watch in _watches.Values)
                Assert.IsTrue(watch.Ran(tick, reliable), $"the {watch.Name} did not run the reliable command at tick {tick}");
            AssertNoDesyncs();
            AssertNoErrors();
        }

        static InboundProbeReliableCommand Reliable(int playerId, int tick, int sequenceNumber)
        {
            var command = CommandPool.Get<InboundProbeReliableCommand>();
            command.PlayerId = playerId;
            command.Tick = tick;
            command.SequenceNumber = sequenceNumber;
            return command;
        }

        // The tick and sequence number of each reliable command the peer issues in one frame.
        static List<(int tick, int sequenceNumber)> IssueReliables(TestPeer peer, int count)
        {
            var made = new List<InboundProbeReliableCommand>();
            for (int i = 0; i < count; i++)
            {
                peer.Engine.IssueOnce(() =>
                {
                    var command = CommandPool.Get<InboundProbeReliableCommand>();
                    made.Add(command);
                    return command;
                });
            }
            Assert.AreEqual(count, made.Count, "precondition: the peer made its reliable commands");
            return made.Select(c => (c.Tick, c.SequenceNumber)).ToList();
        }

        static CommandMessage Message(ICommand command)
        {
            var data = new byte[command.GetSerializedSize()];
            var writer = new SpanWriter(data);
            command.Serialize(ref writer);
            return new CommandMessage { Tick = command.Tick, PlayerId = command.PlayerId, SenderTick = command.Tick, CommandData = data, CommandDataLength = writer.Position };
        }

        static List<SpectatorInfo> Spectators(TestPeer host) => (List<SpectatorInfo>)SpectatorsField.GetValue(host.NetworkService);

        // The reliable commands the host dropped as below a tick their sender already sent; 0 where it keeps no count.
        static int DroppedPastReliables(TestPeer host)
            => DroppedPastReliableCountProperty == null ? 0 : (int)DroppedPastReliableCountProperty.GetValue(host.NetworkService);

        // ── T14: a system command that reaches a late joiner while it catches up ──

        // The late joiner's loop pauses after its full state, as for a scene load, so the confirmed ticks pile up and its
        // catch-up spans frames.
        [Test]
        public void ASystemCommandThatReachesALateJoinerWhileItCatchesUp_DoesNotRollItBack_AndItFollowsTheHost(
            [Values(1, 2)] int catchUpTicksPerFrame,
            [Values(false, true)] bool throughTheCatchUpEntry,
            [Values(false, true)] bool atTheFullStateTick,
            [Values(Sim.Plain, Sim.ParticipantsHashed)] Sim sim)
        {
            Start(sim, config: new SimulationConfig { CatchupMaxTicksPerFrame = catchUpTicksPerFrame });
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 0);
            int fullStateTick = late.Engine.CurrentTick;
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < PausedFramesAfterTheFullState; i++)
                _h.TickExcept(late);
            for (int i = 0; i < 80 && catchUpEndTick < 0 && !(_h.IsCatchingUp(late) && late.Engine.CurrentTick > fullStateTick + 1); i++)
                Run(1);
            int currentTick = late.Engine.CurrentTick;
            Assert.IsTrue(_h.IsCatchingUp(late), "precondition: the late joiner is still catching up");
            Assert.Greater(currentTick, fullStateTick + 1, "precondition: the late joiner ran ticks in catch-up mode");
            int tick = atTheFullStateTick ? fullStateTick : currentTick - 1;
            var watch = _watches[late];
            int rollbacksBefore = watch.RollbackTargets.Count;

            var command = Reliable(Host.LocalPlayerId, tick, InjectedSequenceNumber);
            if (throughTheCatchUpEntry)
                late.Engine.ReceiveConfirmedCommand(command);
            else
                HandleCommandReceivedMethod.Invoke(late.Engine, new object[] { command });
            Assert.IsTrue(HoldsReliable(late, tick, Host.LocalPlayerId), "precondition: the late joiner stored the command");
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            CollectionAssert.IsEmpty(watch.RollbackTargets.Skip(rollbacksBefore), $"the late joiner's rollbacks after the command at tick {tick}");
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // ── T15: a spectator ──

        // A peer-to-peer spectator, built as KlothoSession builds one, run once a frame after the peers.
        sealed class Spectator
        {
            public readonly TestTransport Transport = new TestTransport();
            public readonly SpectatorService Service = new SpectatorService();
            public readonly TestSimulation Simulation;
            public KlothoEngine Engine;
            // The tick of the last full state it took, and the highest tick its service confirmed since.
            public int FullStateTick = -1;
            public int ConfirmedTick = -1;
            // Called with each confirmed command before the engine gets it.
            public Action<ICommand> BeforeConfirmedCommand;

            public bool Bootstrapped => Engine != null && (bool)SpectatorBootstrappedField.GetValue(Engine);

            public Spectator(IKLogger logger, TestSimulation simulation)
            {
                Simulation = simulation;
                var factory = new CommandFactory();
                Service.Initialize(Transport, factory, null, logger);
                ISimulationConfig simulationConfig = null;
                Service.OnSimulationConfigReceived += config => simulationConfig = config;
                Service.OnSessionConfigReceived += sessionConfig =>
                {
                    var engine = new KlothoEngine(simulationConfig, sessionConfig);
                    engine.Initialize(Simulation, logger);
                    engine.SetCommandFactory(factory);
                    Engine = engine;
                    Service.SetEngine(engine);
                    Service.OnSpectatorStarted += info => engine.StartSpectator(info);
                    Service.OnConfirmedInputReceived += (tick, command) =>
                    {
                        BeforeConfirmedCommand?.Invoke(command);
                        engine.ReceiveConfirmedCommand(command);
                    };
                    Service.OnTickConfirmed += tick =>
                    {
                        ConfirmedTick = Math.Max(ConfirmedTick, tick);
                        engine.ConfirmSpectatorTick(tick);
                    };
                    Service.OnFullStateReceived += (tick, stateData, _, _) =>
                    {
                        Simulation.RestoreFromFullState(stateData);
                        engine.ResetToTick(tick);
                        FullStateTick = tick;
                        ConfirmedTick = tick - 1;
                    };
                };
                Service.Connect("localhost", 7777);
            }

            public void Update()
            {
                Service.Update();
                Engine?.Update(0.025f);
            }
        }

        // The late joiner's reliable command reaches the host after the host sent the spectator that tick.
        [Test]
        public void AReliableCommandTheHostStoresAfterItSentItsTickToASpectator_RunsOnTheSpectator_WithTheHostsState(
            [Values(12, 14)] int linkLatencyFrames,
            [Values(Sim.Plain, Sim.ReliableCommandsHashed)] Sim sim)
        {
            int framesAfterCatchUp = linkLatencyFrames == 14 ? 4 : 0;
            bool hashed = sim == Sim.ReliableCommandsHashed;
            Start(sim);
            _spectator = new Spectator(_log, new TestSimulation { TrackParticipants = hashed, HashParticipants = hashed, TrackReliableCommands = hashed });
            var spectatorWatch = new PeerWatch("spectator");
            _spectator.Simulation.OnTickCommands = (t, commands) =>
                spectatorWatch.LastRun[t] = commands.Where(c => c is ISystemCommand).Select(Describe).ToList();
            for (int i = 0; i < 200 && !_spectator.Bootstrapped; i++)
                Run(1);
            Assert.IsTrue(_spectator.Bootstrapped, "precondition: the spectator started");
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
            Run(framesAfterCatchUp);
            var (tick, sequenceNumber) = IssueReliables(late, 1)[0];
            string reliable = ReliableOf(late.LocalPlayerId, sequenceNumber);
            int sentToTheSpectatorAtTheHostsArrival = int.MinValue;
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                if (sentToTheSpectatorAtTheHostsArrival == int.MinValue && HoldsReliable(Host, tick, late.LocalPlayerId))
                    sentToTheSpectatorAtTheHostsArrival = Spectators(Host)[0].LastSentTick;
            };

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            Assert.GreaterOrEqual(sentToTheSpectatorAtTheHostsArrival, tick,
                "precondition: the host had sent the spectator the command's tick when it stored the command");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            Assert.Greater(_spectator.Engine.LastVerifiedTick, tick + 100, "the spectator stopped verifying");
            Assert.IsTrue(spectatorWatch.Ran(tick, reliable), $"the spectator did not run the reliable command at tick {tick}");
            if (hashed)
            {
                // Nothing changes the participants after the command, so the state the spectator holds now is the
                // one every peer and the spectator verified.
                Assert.Contains(TestSimulation.ReliableCommandParticipant(late.LocalPlayerId, sequenceNumber), _spectator.Simulation.Participants.ToList(),
                    "the spectator's state misses the reliable command");
                Assert.AreEqual(Host.Simulation.GetStateHash(), _spectator.Simulation.GetStateHash(), "the spectator's state differs from the host's");
            }
            Assert.AreEqual(0, _log.Entries.Count(e => e.Message.Contains("[Spectator] Rollback skipped")), "the spectator skipped a rollback");
            AssertNoErrors();
        }

        // ── T16: a guest's reliable command below a tick it already sent ──

        [Test]
        public void AReliableCommandAGuestSendsBelowATickItAlreadySent_IsNeitherStoredNorRelayed_AndTheGuestStays(
            [Values(1, 3)] int sends,
            [Values(10, 40)] int depth)
        {
            Start(Sim.Plain);
            Run(60);
            var rollbacksBefore = _watches.ToDictionary(kv => kv.Key, kv => kv.Value.RollbackTargets.Count);
            int droppedBefore = DroppedPastReliables(Host);
            var ticks = new List<int>();
            for (int i = 0; i < sends; i++)
            {
                int tick = Host.Engine.CurrentTick - depth;
                Assert.Less(tick, Host.Engine.LastVerifiedTick, "precondition: the host verified a later tick, so it holds a later command of the guest");
                ticks.Add(tick);
                var command = Reliable(G1.LocalPlayerId, tick, InjectedSequenceNumber + i);
                HostHandleCommandMessageMethod.Invoke(Host.NetworkService, new object[] { Message(command), G1.Transport.LocalPeerId });
                CommandPool.Return(command);
                Run(1);
            }
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(100);

            foreach (int tick in ticks)
            {
                foreach (var peer in new[] { Host, G2 })
                    Assert.IsFalse(HoldsReliable(peer, tick, G1.LocalPlayerId), $"the {_watches[peer].Name} stored the command at tick {tick}");
            }
            foreach (var peer in new[] { Host, G2 })
                Assert.AreEqual(rollbacksBefore[peer], _watches[peer].RollbackTargets.Count, $"the {_watches[peer].Name} rolled back");
            Assert.AreEqual(sends, DroppedPastReliables(Host) - droppedBefore, "the host's count of dropped commands");
            Assert.AreEqual(1, _log.Entries.Count(e => e.Level == KLogLevel.Warning && e.Message.Contains("Dropped (past reliable)")), "the host's warnings");
            Assert.IsTrue(G1.Transport.IsConnected, "the guest was disconnected");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 100);
            AssertNoErrors();
        }

        // ── T17: the honest paths do not trip the host's gate ──

        public enum HonestPath
        {
            ReliablesPastTheTickCapRightAfterACatchUp,
            RightAfterACorrectiveReset,
            AfterAnInSessionReconnect,
            AfterAColdReconnect,
            ARetry,
        }

        [Test]
        public void AReliableCommandOnAnHonestPath_IsNotDroppedAsBelowATickItsSenderSent_AndRunsOnEveryPeer([Values] HonestPath path)
        {
            bool slowFirstGuest = path == HonestPath.RightAfterACorrectiveReset || path == HonestPath.AfterAnInSessionReconnect;
            Start(Sim.Plain, g1LinkLatencyFrames: slowFirstGuest ? 3 : 0);
            TestPeer sender;
            List<(int tick, int sequenceNumber)> made;
            switch (path)
            {
                case HonestPath.ReliablesPastTheTickCapRightAfterACatchUp:
                {
                    var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames: 8);
                    foreach (var peer in _watches.Keys)
                        peer.NetworkService.MaxReliableCommandsPerTick = 2;
                    int catchUpEndTick = -1;
                    late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
                    for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                        Run(1);
                    Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
                    Run(4);
                    made = IssueReliables(late, 2);
                    Run(1);
                    made.AddRange(IssueReliables(late, 1));
                    Assert.AreEqual(made[0].tick, made[1].tick, "precondition: the first two commands share a tick");
                    Assert.Greater(made[2].tick, made[1].tick, "precondition: the third command went past the full tick");
                    sender = late;
                    break;
                }
                case HonestPath.RightAfterACorrectiveReset:
                {
                    int resets = 0;
                    G1.Engine.OnMatchReset += reason => resets++;
                    Assert.IsTrue((bool)CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.Engine.CurrentTick }),
                        "precondition: the host broadcast a corrective reset");
                    for (int i = 0; i < 40 && resets == 0; i++)
                        Run(1);
                    Assert.AreEqual(1, resets, "precondition: the guest reset its match");
                    made = IssueReliables(G1, 1);
                    sender = G1;
                    break;
                }
                case HonestPath.AfterAnInSessionReconnect:
                {
                    int reconnectTick = -1;
                    G1.NetworkService.OnReconnected += () => reconnectTick = G1.Engine.CurrentTick;
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    for (int i = 0; i < 3; i++)
                    {
                        _h.Tick();
                        RunWhileDisconnected(G1);
                    }
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                    for (int i = 0; i < 80 && reconnectTick < 0; i++)
                    {
                        _h.Tick();
                        RunWhileDisconnected(G1);
                    }
                    Assert.GreaterOrEqual(reconnectTick, 0, "precondition: the guest reconnected");
                    made = IssueReliables(G1, 1);
                    sender = G1;
                    break;
                }
                case HonestPath.AfterAColdReconnect:
                {
                    var disconnected = G1;
                    _h.DisconnectPeer(disconnected);
                    _watches.Remove(disconnected);
                    Run(1);
                    var reconnected = _h.ColdReconnectGuest(disconnected, new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
                    Watch(reconnected, "reconnected guest");
                    for (int i = 0; i < 80 && (reconnected.Phase != SessionPhase.Playing || _h.IsCatchingUp(reconnected)); i++)
                        Run(1);
                    Assert.IsTrue(reconnected.Phase == SessionPhase.Playing && !_h.IsCatchingUp(reconnected), "precondition: the reconnected guest caught up");
                    made = IssueReliables(reconnected, 1);
                    sender = reconnected;
                    break;
                }
                default:
                {
                    Host.Transport.ForwardGuestBroadcasts = false;
                    var attempts = new List<InboundProbeReliableCommand>();
                    G1.Engine.IssueOnce(() =>
                    {
                        var command = CommandPool.Get<InboundProbeReliableCommand>();
                        attempts.Add(command);
                        return command;
                    });
                    made = new List<(int tick, int sequenceNumber)> { (attempts[0].Tick, attempts[0].SequenceNumber) };
                    Run(25);
                    Assert.GreaterOrEqual(attempts.Count, 2, "precondition: the guest retried its command");
                    Host.Transport.ForwardGuestBroadcasts = true;
                    sender = G1;
                    break;
                }
            }

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            Assert.AreEqual(0, DroppedPastReliables(Host), "the host dropped an honest command as below a tick its sender sent");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            foreach (var (tick, sequenceNumber) in made)
            {
                foreach (var watch in _watches.Values)
                {
                    Assert.IsTrue(watch.Ran(tick, ReliableOf(sender.LocalPlayerId, sequenceNumber)),
                        $"the {watch.Name} did not run the reliable command {sequenceNumber} at tick {tick}");
                }
            }
            AssertNoErrors();
        }

        // ── T18: a system command past a peer's rollback window ──

        [Test]
        public void ASystemCommandPastARunningPeersRollbackWindow_DoesNotRollItBack()
        {
            Start(Sim.Plain);
            Run(80);
            int tick = G1.Engine.CurrentTick - G1.Engine.SimulationConfig.MaxRollbackTicks - 2;
            Assert.GreaterOrEqual(tick, 0, "precondition: the tick is one the game ran");
            var watch = _watches[G1];
            int rollbacksBefore = watch.RollbackTargets.Count;
            _log.Clear();

            HandleCommandReceivedMethod.Invoke(G1.Engine, new object[] { Reliable(Host.LocalPlayerId, tick, InjectedSequenceNumber) });
            Assert.IsTrue(HoldsReliable(G1, tick, Host.LocalPlayerId), "precondition: the guest stored the command");
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(100);

            CollectionAssert.IsEmpty(watch.RollbackTargets.Skip(rollbacksBefore), $"the guest's rollbacks after the command at tick {tick}");
            Assert.AreEqual(0, _log.Entries.Count(e => e.Message.Contains("clamped")), "a rollback was clamped to the window");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 100);
            AssertNoErrors();
        }

        // ── T19: a state-changing reliable command across a matched sync check ──

        // The late joiner's reliable command reaches the other peers after they ran its tick. With a sync check every
        // tick they have matched one at or after it, and the hashes they sent for it differ from the ones they send after
        // the rollback; the newer hashes replace the older ones before a mismatch is reported, so no peer sees a desync.
        [Test]
        public void AStateChangingReliableCommandThatArrivesAfterASyncCheck_RunsOnEveryPeer_WithoutAResync(
            [Values(1, 2, 5)] int syncCheckInterval,
            [Values(12, 14)] int linkLatencyFrames)
        {
            int framesAfterCatchUp = linkLatencyFrames == 14 ? 4 : 0;
            Start(Sim.ReliableCommandsHashed, config: new SimulationConfig { SyncCheckInterval = syncCheckInterval });
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
            Run(framesAfterCatchUp);
            var (tick, sequenceNumber) = IssueReliables(late, 1)[0];
            string reliable = ReliableOf(late.LocalPlayerId, sequenceNumber);
            var others = new[] { Host, G1, G2 };
            var matchedAtArrival = new Dictionary<TestPeer, int>();
            foreach (var other in others)
            {
                var peer = other;
                peer.Transport.OnDataReceived += (from, data, length) =>
                {
                    if (!matchedAtArrival.ContainsKey(peer) && HoldsReliable(peer, tick, late.LocalPlayerId))
                        matchedAtArrival[peer] = (int)MatchedSyncTickField.GetValue(peer.Engine);
                };
            }
            var resyncsBefore = _watches.Keys.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);

            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            Assert.AreEqual(others.Length, matchedAtArrival.Count, "precondition: the reliable command reached every other peer");
            if (syncCheckInterval == 1)
            {
                foreach (var kv in matchedAtArrival)
                {
                    Assert.GreaterOrEqual(kv.Value, tick,
                        $"precondition: the {_watches[kv.Key].Name} had matched a sync check at or after tick {tick} when the command arrived");
                }
            }
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            int participant = TestSimulation.ReliableCommandParticipant(late.LocalPlayerId, sequenceNumber);
            foreach (var kv in _watches)
            {
                Assert.IsTrue(kv.Value.Ran(tick, reliable), $"the {kv.Value.Name} did not run the reliable command at tick {tick}");
                Assert.Contains(participant, kv.Key.Simulation.Participants.ToList(), $"the {kv.Value.Name}'s state misses the reliable command");
                Assert.AreEqual(resyncsBefore[kv.Key], kv.Key.Engine.ResyncRequestTotalCount, $"the {kv.Value.Name} requested a resync");
            }
            AssertNoDesyncs();
            AssertNoErrors();
        }

        // Runs until the late joiner's catch-up ends, with its loop paused for the first `pausedFrames` frames. Returns
        // the last tick of the empty commands it sends when its catch-up ends. They start at its join tick at the
        // earliest: no peer takes a command of the late joiner before it. A catch-up that ends so far before the join
        // tick that they would all precede it sends none, and the join tick − 1 is returned.
        int RunUntilTheCatchUpEnds(TestPeer late, int pausedFrames)
        {
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            Assert.Greater(joinTick, 0, "precondition: the host holds the join command");
            int catchUpEndTick = -1, prefillStart = -1, prefillEnd = -1, delays = -1;
            late.Engine.OnCatchupComplete += () =>
            {
                catchUpEndTick = late.Engine.CurrentTick;
                delays = late.Engine.InputDelay + late.Engine.RecommendedExtraDelay;
                prefillStart = Math.Max(catchUpEndTick, joinTick);
                prefillEnd = prefillStart - 1;
                while (Buffer(late.Engine).HasCommandForTick(prefillEnd + 1, late.LocalPlayerId))
                    prefillEnd++;
            };
            for (int i = 0; i < pausedFrames; i++)
                _h.TickExcept(late);
            for (int i = 0; i < 200 && catchUpEndTick < 0; i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
            Assert.IsTrue(prefillEnd >= prefillStart || catchUpEndTick + delays <= joinTick,
                $"precondition: the late joiner sent empty commands when its catch-up ended, or they would all precede its join tick {joinTick} (catch-up end {catchUpEndTick}, delays {delays}, last {prefillEnd})");
            return prefillEnd;
        }

        // ── T21: a late joiner's delay drops right after its catch-up ──

        // The late joiner's loop pauses after its full state, so its join tick falls among the empty commands it sends
        // when its catch-up ends. The host's push then lowers its delay, and the reliable command it issues in that
        // frame aims below the last of those empty commands.
        [TestCase(0, 9, Sim.Plain)]
        [TestCase(0, 9, Sim.ReliableCommandsHashed)]
        [TestCase(0, 20, Sim.Plain)]
        [TestCase(0, 20, Sim.ReliableCommandsHashed)]
        [TestCase(4, 20, Sim.Plain)]
        [TestCase(4, 20, Sim.ReliableCommandsHashed)]
        [TestCase(8, 20, Sim.Plain)]
        [TestCase(8, 20, Sim.ReliableCommandsHashed)]
        public void AReliableCommandALateJoinerIssuesAsItsDelayDropsRightAfterItsCatchUp_IsNotDroppedByTheHost_AndRunsOnEveryPeer(
            int linkLatencyFrames, int pausedFrames, Sim sim)
        {
            Start(sim);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int joinTick = FindJoinTick(Host.Engine, late.LocalPlayerId);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host holds the late joiner's join");
            int prefillEnd = RunUntilTheCatchUpEnds(late, pausedFrames);
            Assert.LessOrEqual(joinTick, prefillEnd, "precondition: the join tick is among the empty commands the late joiner sent when its catch-up ended");
            late.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
            int target = int.MinValue;
            InboundProbeReliableCommand made = null;
            late.Engine.IssueOnce(() =>
            {
                target = late.Engine.CurrentTick + late.Engine.InputDelay + late.Engine.RecommendedExtraDelay;
                made = CommandPool.Get<InboundProbeReliableCommand>();
                return made;
            });
            Assert.IsNotNull(made, "precondition: the late joiner made its reliable command");
            Assert.Less(target, prefillEnd, "precondition: the late joiner aimed its command below the last of its empty commands");
            int tick = made.Tick;
            string reliable = ReliableOf(late.LocalPlayerId, made.SequenceNumber);
            int droppedBefore = DroppedPastReliables(Host);
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            Assert.AreEqual(0, DroppedPastReliables(Host) - droppedBefore, "the host dropped the late joiner's command as below a tick it sent");
            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            foreach (var watch in _watches.Values)
                Assert.IsTrue(watch.Ran(tick, reliable), $"the {watch.Name} did not run the reliable command at tick {tick}");
            AssertNoErrors();
        }

        // ── T22: a spectator that cannot roll back to a late system command's tick ──

        // As T15, with the spectator's snapshots at and below the command's tick gone once the host stores the
        // command and the spectator has verified that tick, so the spectator cannot roll back to that tick when the
        // command reaches it.
        [Test]
        public void ASystemCommandForATickASpectatorCannotRollBackTo_DoesNotStopItRunningItsPredictedTicksAgain(
            [Values(12, 14)] int linkLatencyFrames,
            [Values(0, 1)] int spectatorLinkLatencyFrames)
        {
            int framesAfterCatchUp = linkLatencyFrames == 14 ? 4 : 0;
            Start(Sim.Plain);
            _spectator = new Spectator(_log, new TestSimulation { UseDeterministicHash = true });
            _spectator.Transport.LinkLatencyFrames = spectatorLinkLatencyFrames;
            var runs = new Dictionary<int, int>();
            _spectator.Simulation.OnTickCommands = (ranTick, commands) => runs[ranTick] = runs.TryGetValue(ranTick, out int count) ? count + 1 : 1;
            for (int i = 0; i < 200 && !_spectator.Bootstrapped; i++)
                Run(1);
            Assert.IsTrue(_spectator.Bootstrapped, "precondition: the spectator started");
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
            Run(framesAfterCatchUp);
            var (tick, _) = IssueReliables(late, 1)[0];
            bool removed = false;
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                if (removed || !HoldsReliable(Host, tick, late.LocalPlayerId) || _spectator.Engine.LastVerifiedTick < tick)
                    return;
                removed = true;
                var snapshots = (Dictionary<int, long>)StateSnapshotsField.GetValue(_spectator.Simulation);
                foreach (int snapshotTick in snapshots.Keys.Where(key => key <= tick).ToList())
                    snapshots.Remove(snapshotTick);
            };
            int currentAtArrival = -1, verifiedAtArrival = -1, rollbackTickAtArrival = int.MinValue;
            _spectator.BeforeConfirmedCommand = command =>
            {
                if (currentAtArrival < 0 && command is InboundProbeReliableCommand && command.Tick == tick && command.PlayerId == late.LocalPlayerId)
                {
                    currentAtArrival = _spectator.Engine.CurrentTick;
                    verifiedAtArrival = _spectator.Engine.LastVerifiedTick;
                    rollbackTickAtArrival = _spectator.Simulation.GetNearestRollbackTick(tick);
                }
            };
            Run(300);

            Assert.IsTrue(removed, "precondition: the host stored the command");
            Assert.GreaterOrEqual(currentAtArrival, 0, "precondition: the command reached the spectator");
            Assert.Less(rollbackTickAtArrival, 0, "precondition: the spectator could not roll back to the command's tick when it arrived");
            Assert.GreaterOrEqual(tick, _spectator.FullStateTick, "precondition: the command's tick is not below the spectator's full state");
            Assert.Less(tick, currentAtArrival, "precondition: the spectator had run the command's tick when it arrived");
            Assert.Greater(currentAtArrival, verifiedAtArrival + 1, "precondition: the spectator had predicted ticks when the command arrived");
            Assert.AreEqual(0, _log.Entries.Count(e => e.Message.Contains("[Spectator] Rollback skipped")), "the spectator skipped a rollback");
            for (int predictedTick = verifiedAtArrival + 1; predictedTick < currentAtArrival; predictedTick++)
            {
                Assert.GreaterOrEqual(runs.TryGetValue(predictedTick, out int count) ? count : 0, 2,
                    $"the spectator did not run its predicted tick {predictedTick} again");
            }
        }

        // ── T23: a system command of the game's own that the host resends to a spectator ──

        // Per tick, how many of the game's own system commands the tick's last run carried.
        static Dictionary<int, int> CountGameSystemCommands(TestSimulation simulation)
        {
            var counts = new Dictionary<int, int>();
            var previous = simulation.OnTickCommands;
            simulation.OnTickCommands = (tick, commands) =>
            {
                previous?.Invoke(tick, commands);
                counts[tick] = commands.Count(c => c is GameSystemProbeCommand);
            };
            return counts;
        }

        // As T15, with the host issuing a system command of the game's own for the late joiner's command tick, so
        // the rollback the late command causes on the host resends that tick to the spectator. The late joiner is not
        // checked: a peer-to-peer peer can run such a command twice, apart from this.
        [TestCase(14, 1)]
        [TestCase(12, 5)]
        public void ASystemCommandOfTheGamesOwnThatTheHostResendsToASpectator_RunsOnceOnTheSpectator(
            int linkLatencyFrames, int framesAfterTheLateJoinersCommand)
        {
            int framesAfterCatchUp = linkLatencyFrames == 14 ? 4 : 0;
            Start(Sim.Plain);
            _spectator = new Spectator(_log, new TestSimulation());
            var counts = new Dictionary<string, Dictionary<int, int>>();
            foreach (var peer in new[] { Host, G1, G2 })
                counts[_watches[peer].Name] = CountGameSystemCommands(peer.Simulation);
            counts["spectator"] = CountGameSystemCommands(_spectator.Simulation);
            for (int i = 0; i < 200 && !_spectator.Bootstrapped; i++)
                Run(1);
            Assert.IsTrue(_spectator.Bootstrapped, "precondition: the spectator started");
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 80 && catchUpEndTick < 0; i++)
                Run(1);
            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the late joiner left catch-up mode");
            Run(framesAfterCatchUp);
            var (tick, _) = IssueReliables(late, 1)[0];
            int sentToTheSpectatorAtTheHostsArrival = int.MinValue;
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                if (sentToTheSpectatorAtTheHostsArrival == int.MinValue && HoldsReliable(Host, tick, late.LocalPlayerId))
                    sentToTheSpectatorAtTheHostsArrival = Spectators(Host)[0].LastSentTick;
            };
            Run(framesAfterTheLateJoinersCommand);
            var command = CommandPool.Get<GameSystemProbeCommand>();
            Host.Engine.InputCommand(command);
            int commandTick = command.Tick;
            int receipts = 0, confirmedAtTheSecondReceipt = int.MinValue;
            _spectator.BeforeConfirmedCommand = received =>
            {
                if (received is GameSystemProbeCommand && received.Tick == commandTick && ++receipts == 2)
                    confirmedAtTheSecondReceipt = _spectator.ConfirmedTick;
            };
            Run(300);

            Assert.GreaterOrEqual(commandTick, tick, "precondition: the host's command is in the range the late command makes the host resend");
            Assert.LessOrEqual(commandTick, sentToTheSpectatorAtTheHostsArrival,
                "precondition: the host had sent the spectator the command's tick when it stored the late command");
            Assert.GreaterOrEqual(receipts, 2, "precondition: the host's command reached the spectator again");
            Assert.GreaterOrEqual(confirmedAtTheSecondReceipt, commandTick, "precondition: the spectator had confirmed the command's tick when it came again");
            foreach (var kv in counts)
            {
                Assert.AreEqual(1, kv.Value.TryGetValue(commandTick, out int ran) ? ran : 0,
                    $"how many times the {kv.Key} ran the host's command at tick {commandTick}");
            }
        }

        // ── T24: a late joiner's delay rises before its first command ──

        // The host's push raises the late joiner's delay before it has sent a command of its own, so its next command
        // aims past the tick after the last of the empty commands it sent when its catch-up ended.
        [TestCase(0, 0, 0, 8)]
        [TestCase(0, 9, 0, 8)]
        [TestCase(8, 0, 0, 8)]
        [TestCase(8, 9, 0, 8)]
        [TestCase(0, 0, 2, 5)]
        [TestCase(8, 0, 2, 5)]
        public void ALateJoinerWhoseDelayRisesBeforeItsFirstCommand_KeepsVerifying(
            int linkLatencyFrames, int pausedFrames, int framesAfterCatchUp, int raisedDelay)
        {
            Start(Sim.Plain);
            var late = ConnectLateJoiner("late joiner", insideConnectionCallback: false, linkLatencyFrames);
            int prefillEnd = RunUntilTheCatchUpEnds(late, pausedFrames);
            Run(framesAfterCatchUp);
            Assert.Less(late.Engine.RecommendedExtraDelay, raisedDelay, "precondition: the push raises the late joiner's delay");
            late.Engine.ApplyExtraDelay(raisedDelay, ExtraDelaySource.DynamicPush);
            Assert.Less((int)LastSentCommandTickField.GetValue(late.Engine), 0, "precondition: the late joiner has sent no command of its own");
            Assert.Greater(late.Engine.CurrentTick + late.Engine.InputDelay + late.Engine.RecommendedExtraDelay, prefillEnd + 1,
                "precondition: the late joiner's next command aims past the tick after the last of its empty commands");
            int hostVerifiedBefore = Host.Engine.LastVerifiedTick;
            Run(300);

            AssertEveryPeerFollowsTheHost(hostVerifiedBefore, 300);
            AssertNoErrors();
        }
    }
}
