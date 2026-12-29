using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using xpTURN.Klotho.Logging;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;

namespace xpTURN.Klotho.Helper.Tests
{
    internal class TestPeer
    {
        public TestTransport Transport;
        public KlothoNetworkService NetworkService;
        public KlothoEngine Engine;
        public TestSimulation Simulation;

        public int LocalPlayerId => NetworkService.LocalPlayerId;
        public SessionPhase Phase => NetworkService.Phase;
        public int CurrentTick => Engine.CurrentTick;
        public bool IsHost => NetworkService.IsHost;
    }

    internal class KlothoTestHarness
    {
        private TestPeer _host;
        private List<TestPeer> _guests = new List<TestPeer>();
        private CommandFactory _commandFactory;
        private IKLogger _logger;
        private SimulationConfig _simulationConfig = new SimulationConfig();
        private bool _trackParticipants;
        private bool _hashParticipants;
        private bool _trackReliableCommands;
        // Factory, not a value: CreatePeer serves host AND guests, and SessionConfig has no Clone
        // (SimulationConfig does), so a single instance would be shared across peers — a guest's
        // GameStart write-back would then land on the host's config. Default stays authored-0 so
        // existing tests see the same behaviour as before.
        private Func<SessionConfig> _sessionConfigFactory = () => new SessionConfig { MaxSpectators = 4 };

        private static readonly FieldInfo _gameStartTimeField = typeof(KlothoNetworkService)
            .GetField("_gameStartTime", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _isCatchingUpField = typeof(KlothoEngine)
            .GetField("_isCatchingUp", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _disconnectedPlayerCountField = typeof(KlothoNetworkService)
            .GetField("_disconnectedPlayerCount", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _lateJoinCatchupsField = typeof(KlothoNetworkService)
            .GetField("_lateJoinCatchups", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _peerSyncStatesField = typeof(KlothoNetworkService)
            .GetField("_peerSyncStates", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _lateJoinStateField = typeof(KlothoNetworkService)
            .GetField("_lateJoinState", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _activePlayerIdsField = typeof(KlothoEngine)
            .GetField("_activePlayerIds", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _sessionMagicField = typeof(KlothoNetworkService)
            .GetField("_sessionMagic", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _reconnectTokenField = typeof(KlothoNetworkService)
            .GetField("_reconnectToken", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _lastPingTimeField = typeof(KlothoNetworkService)
            .GetField("_lastPingTime", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo _sentPingTimesField = typeof(KlothoNetworkService)
            .GetField("_sentPingTimes", BindingFlags.NonPublic | BindingFlags.Instance);
        private double _guestPingAgedMs;

        /// <summary>
        /// With this set, each frame moves every guest's ping stamps — when its last ping went out and when each ping it
        /// holds a record of went out — back by the frame's time, as the wall clock a harness frame hardly moves: a guest
        /// pings the host once a second of frames, and its round trip to the host is the frames its link holds the ping
        /// and the answer.
        /// </summary>
        public bool AgeGuestPingClocks { get; set; }

        // Whether the host's messages are polled ahead of its Update, as Godot does. Unity polls them inside it.
        public bool PollsHostFirst { get; set; }

        public TestPeer Host => _host;
        public IReadOnlyList<TestPeer> Guests => _guests;

        public IEnumerable<TestPeer> AllPeers
        {
            get
            {
                if (_host != null) yield return _host;
                foreach (var g in _guests) yield return g;
            }
        }

        public KlothoTestHarness(IKLogger logger)
        {
            _logger = logger;
            _commandFactory = new CommandFactory();
        }

        public KlothoTestHarness WithSimulationConfig(SimulationConfig config)
        {
            _simulationConfig = config;
            return this;
        }

        /// <summary>
        /// Every peer's simulation holds the participants in its state (TestSimulation.TrackParticipants), seeded
        /// from the host's player list when the game starts. With hashParticipants, they are also each peer's state
        /// hash (TestSimulation.HashParticipants). With trackReliableCommands, every reliable command that runs joins
        /// them too (TestSimulation.TrackReliableCommands). Call before creating the host.
        /// </summary>
        public KlothoTestHarness WithParticipantTracking(bool hashParticipants = false, bool trackReliableCommands = false)
        {
            _trackParticipants = true;
            _hashParticipants = hashParticipants;
            _trackReliableCommands = trackReliableCommands;
            return this;
        }

        /// <summary>Authors the SessionConfig each peer is built with. Called once per peer.</summary>
        public KlothoTestHarness WithSessionConfig(Func<SessionConfig> factory)
        {
            _sessionConfigFactory = factory;
            return this;
        }

        // ── Initialization ──

        public TestPeer CreateHost(int maxPlayers = 4)
        {
            var peer = CreatePeer();

            peer.Transport.Listen("localhost", 7777, maxPlayers);
            peer.NetworkService.CreateRoom("test", maxPlayers);

            _host = peer;
            return peer;
        }

        public TestPeer AddGuest()
        {
            var peer = CreatePeer();

            peer.NetworkService.JoinRoom("test");
            peer.Transport.Connect("localhost", 7777);

            // Add guest first so PumpMessages also calls guest.Update()
            _guests.Add(peer);
            PumpMessages();

            return peer;
        }

        public void StartPlaying()
        {
            foreach (var guest in _guests)
                guest.NetworkService.SetReady(true);
            PumpMessages();

            _host.NetworkService.SetReady(true);
            PumpMessages();

            Assert.AreEqual(SessionPhase.Countdown, _host.Phase, "Host should be in Countdown");

            ForceGameStartTime(0L);
            Tick();

            Assert.AreEqual(SessionPhase.Playing, _host.Phase, "Host should be Playing");

            if (_trackParticipants)
            {
                var playerIds = new List<int>();
                foreach (var player in _host.NetworkService.Players)
                    playerIds.Add(player.PlayerId);
                foreach (var peer in AllPeers)
                    peer.Simulation.SeedParticipants(playerIds);
            }
        }

        // ── Late Join ──

        public TestPeer AddLateJoinGuest()
        {
            Assert.AreEqual(SessionPhase.Playing, _host.Phase, "Host must be Playing for late join");

            var peer = CreatePeer();

            peer.NetworkService.JoinRoom("test");
            peer.Transport.Connect("localhost", 7777);

            _guests.Add(peer);
            return peer;
        }

        // ── Message pumping ──

        /// <summary>With <see cref="AgeGuestPingClocks"/>, moves every guest's ping stamps back by a frame of
        /// <paramref name="deltaTime"/>; a test that runs its own frames calls it once a frame.</summary>
        public void AgeGuestPings(float deltaTime)
        {
            if (!AgeGuestPingClocks)
                return;
            double before = _guestPingAgedMs;
            _guestPingAgedMs += deltaTime * 1000.0;
            long step = (long)Math.Floor(_guestPingAgedMs) - (long)Math.Floor(before);
            if (step <= 0)
                return;
            foreach (var guest in _guests)
            {
                var times = (long[])_sentPingTimesField.GetValue(guest.NetworkService);
                for (int i = 0; i < times.Length; i++)
                    times[i] -= step;
                long last = (long)_lastPingTimeField.GetValue(guest.NetworkService);
                if (last > 0)
                    _lastPingTimeField.SetValue(guest.NetworkService, last - step);
            }
        }

        public void UpdateHost()
        {
            if (PollsHostFirst)
                _host.Transport.PollEvents();
            _host.NetworkService.Update();
        }

        public void Tick(float deltaTime = 0.025f)
        {
            AgeGuestPings(deltaTime);
            TestTransport.AdvanceFrame();
            // CatchingUp peers: Engine.Update internally calls NetworkService.Update — skip
            // Disconnected peers: auto-reconnect triggers on Update — skip
            if (!IsCatchingUp(_host))
                UpdateHost();
            foreach (var guest in _guests)
            {
                if (!guest.Transport.IsConnected) continue;
                if (!IsCatchingUp(guest))
                    guest.NetworkService.Update();
            }

            if (_host.Phase == SessionPhase.Playing)
                _host.Engine.Update(deltaTime);
            foreach (var guest in _guests)
            {
                if (!guest.Transport.IsConnected) continue;
                if (guest.Phase == SessionPhase.Playing)
                    guest.Engine.Update(deltaTime);
            }
        }

        // One frame in which `paused` neither pumps its network service nor runs its engine, as a peer whose loop stops
        // (a scene load); its messages wait in its transport.
        public void TickExcept(TestPeer paused, float deltaTime = 0.025f)
        {
            AgeGuestPings(deltaTime);
            TestTransport.AdvanceFrame();
            if (_host != paused && !IsCatchingUp(_host))
                UpdateHost();
            foreach (var guest in _guests)
            {
                if (guest == paused || !guest.Transport.IsConnected) continue;
                if (!IsCatchingUp(guest))
                    guest.NetworkService.Update();
            }

            if (_host != paused && _host.Phase == SessionPhase.Playing)
                _host.Engine.Update(deltaTime);
            foreach (var guest in _guests)
            {
                if (guest == paused || !guest.Transport.IsConnected) continue;
                if (guest.Phase == SessionPhase.Playing)
                    guest.Engine.Update(deltaTime);
            }
        }

        // Single inject+tick step for tests that drive custom loop conditions (e.g. "until
        // the engine aborts") where AdvanceAllToTick's host-tick target cannot terminate.
        public void StepOnce(float deltaTime = 0.05f)
        {
            InjectEmptyInputsForAllPeers();
            Tick(deltaTime);
        }

        public void PumpMessages(int rounds = 12)
        {
            for (int i = 0; i < rounds; i++)
            {
                UpdateHost();
                foreach (var guest in _guests)
                {
                    if (!guest.Transport.IsConnected) continue;
                    guest.NetworkService.Update();
                }
            }
        }

        public void AdvanceAllToTick(int targetTick)
        {
            int safetyLimit = targetTick * 10;
            int iterations = 0;
            while (_host.CurrentTick < targetTick)
            {
                InjectEmptyInputsForAllPeers();
                Tick();
                if (++iterations > safetyLimit)
                {
                    Assert.Fail($"AdvanceAllToTick safety limit reached. Host tick: {_host.CurrentTick}, target: {targetTick}");
                }
            }
        }

        public void AdvanceWithStalledPeer(int targetTick, int stallPlayerId, float deltaTime = 0.025f)
        {
            int safetyLimit = targetTick * 10;
            int iterations = 0;
            while (_host.CurrentTick < targetTick)
            {
                InjectEmptyInputsForAllPeersExcept(stallPlayerId);
                TickWithStalledPeer(stallPlayerId, deltaTime);
                if (++iterations > safetyLimit)
                {
                    Assert.Fail($"AdvanceWithStalledPeer safety limit reached. Host tick: {_host.CurrentTick}, target: {targetTick}, stallPlayerId: {stallPlayerId}");
                }
            }
        }

        // Drives all peers' Update except the stalled peer, without injecting empty inputs
        // for missing players. Used to freeze _lastVerifiedTick while CurrentTick advances
        // via prediction — exercises EventBuffer ring wrap past SnapshotCapacity.
        //
        // Caller MUST:
        //   - set simConfig.QuorumMissDropTicks = int.MaxValue via WithSimulationConfig
        //     before CreateHost (disables CheckQuorumMissPresumedDrop watchdog)
        //   - NOT call DisconnectPeer on the stalled peer (transport disconnect triggers
        //     engine.NotifyPlayerDisconnected → CanAdvanceTick fires OnDisconnectedInputNeeded
        //     which auto-fills empty inputs and advances the chain)
        //   - call Host.Engine.DisableTimeSync() after StartPlaying (the throttle
        //     slows the host to 1 tick / 10 tick-times against the frozen remote until the
        //     staleness gate expires it at ~MaxRollbackTicks — overruns the target*10
        //     safety limit)
        //
        // Stall mechanism: stallPlayerId's Update is skipped, so it produces no input. Host's
        // CanAdvanceTick fails (missing pid input), _disconnectedPlayerIds stays empty (no
        // disconnect), QuorumMissDrop watchdog gated by int.MaxValue threshold, so chain
        // truly stalls and ExecuteTickWithPrediction advances CurrentTick via prediction.
        public void AdvanceWithFrozenVerifiedTick(int targetCurrentTick, int stallPlayerId,
                                                  float deltaTime = 0.025f)
        {
            int safetyLimit = targetCurrentTick * 10;
            int iterations = 0;
            while (_host.CurrentTick < targetCurrentTick)
            {
                TickWithStalledPeer(stallPlayerId, deltaTime);
                if (++iterations > safetyLimit)
                {
                    Assert.Fail($"AdvanceWithFrozenVerifiedTick safety limit reached. Host tick: {_host.CurrentTick}, target: {targetCurrentTick}, stallPlayerId: {stallPlayerId}");
                }
            }
        }

        private void TickWithStalledPeer(int stallPlayerId, float deltaTime = 0.025f)
        {
            if (!IsCatchingUp(_host))
                UpdateHost();
            foreach (var guest in _guests)
            {
                if (!guest.Transport.IsConnected) continue;
                if (guest.LocalPlayerId == stallPlayerId) continue;
                if (!IsCatchingUp(guest))
                    guest.NetworkService.Update();
            }

            if (_host.Phase == SessionPhase.Playing)
                _host.Engine.Update(deltaTime);
            foreach (var guest in _guests)
            {
                if (!guest.Transport.IsConnected) continue;
                if (guest.LocalPlayerId == stallPlayerId) continue;
                if (guest.Phase == SessionPhase.Playing)
                    guest.Engine.Update(deltaTime);
            }
        }

        // ── Fault injection ──

        public void DisconnectPeer(TestPeer peer)
        {
            _host.Transport.DisconnectPeer(peer.Transport.LocalPeerId);
        }

        public void ReconnectPeer(TestPeer peer)
        {
            // Message-based reconnect handshake — preserved verbatim. Host-side state
            // (peer<->player mapping via HandleReconnectRequest) and guest-side NetworkService
            // state (Phase=Playing, _lateJoinState=Active via HandleFullStateResponse) sync here.
            //
            // Stop before re-Initialize: the old bare re-Initialize left the first
            // subscription on the SAME NetworkService instance alive, so every received command
            // dispatched into AddCommand twice — the harness was the actual source of the
            // "double-dispatched OnCommandReceived on reconnect re-subscribe" worked
            // around (found via Sweep_DisconnectReconnectRecovery). The engine now throws on
            // re-Initialize without Stop; Stop unsubscribes the stale handlers, and the session
            // state this peer needs back is restored by SeedReconnectFullState below.
            peer.Transport = new TestTransport();
            peer.NetworkService.Initialize(peer.Transport, _commandFactory, _logger);
            peer.Engine.Stop();
            peer.Engine.Initialize(peer.Simulation, peer.NetworkService, _logger);
            peer.Engine.SetCommandFactory(_commandFactory);
            peer.NetworkService.SubscribeEngine(peer.Engine);

            peer.NetworkService.JoinRoom("test");
            peer.Transport.Connect("localhost", 7777);

            // Drive the handshake to completion — RR -> RA -> FullStateResponse round-trip.
            // rounds=24: safety margin for the 4-6 round handshake (default 12 * 2).
            PumpMessages(rounds: 24);

            // Replicate production's catchup entry path (KlothoSession.cs:198-203). The message
            // handshake above only routes the FullState through HandleFullStateReceived's Resync
            // branch, which does NOT call StartCatchingUp — leaving State at WaitingForPlayers.
            // ApplyP2PLateJoinFullState (invoked by SeedReconnectFullState) resets the chain
            // marker and calls StartCatchingUp to transition State -> Running.
            var payload = BuildReconnectPayload();
            peer.Engine.SeedReconnectFullState(payload);
        }

        private ReconnectPayload BuildReconnectPayload()
        {
            // Capture host's current full state — semantic equivalent of KlothoConnection's
            // FullStateResponse -> ReconnectPayload synthesis. AcceptMessage is unused by
            // ApplyP2PLateJoinFullState (only FullStateTick/Data/Hash are read), so a default
            // instance suffices.
            var (fullStateData, fullStateHash) = _host.Simulation.SerializeFullStateWithHash();
            return new ReconnectPayload
            {
                AcceptMessage = new ReconnectAcceptMessage(),
                FullStateTick = _host.Engine.CurrentTick,
                FullStateData = fullStateData,
                FullStateHash = fullStateHash,
            };
        }

        // Test support: drive the production late-join SEED path
        // (KlothoSession -> SeedLateJoinFullState -> ApplyP2PLateJoinFullState) that
        // AddLateJoinGuest's message handshake does NOT exercise — the message FullState
        // routes through HandleFullStateReceived's Resync branch, never reaching
        // ApplyP2PLateJoinFullState. Mirrors BuildReconnectPayload (only FullStateTick/Data/Hash
        // are read by the seed). Test-local on purpose: kept out of AddLateJoinGuest so existing
        // late-join tests' catchup shape is unchanged.
        public void SeedLateJoinFullStateFromHost(TestPeer peer)
        {
            var (fullStateData, fullStateHash) = _host.Simulation.SerializeFullStateWithHash();
            peer.Engine.SeedLateJoinFullState(new LateJoinPayload
            {
                FullStateTick = _host.Engine.CurrentTick,
                FullStateData = fullStateData,
                FullStateHash = fullStateHash,
            });
        }

        // Called with the late joiner's payload and simulation before the peer seeds from them, so a test can alter
        // what the joiner starts from.
        public Action<LateJoinPayload, TestSimulation> OnLateJoinBuild;

        /// <summary>
        /// Runs between the connection's completion and the session's build, when the session is not built inside the
        /// completion callback; a test runs frames here that poll the new transport.
        /// </summary>
        public Action<TestTransport> BeforeBuild { get; set; }

        /// <summary>
        /// With this set, a session not built inside the completion callback does not get what reached its connection
        /// after it completed.
        /// </summary>
        public bool DropMessagesBeforeBuild { get; set; }

        // A late joiner built the way KlothoSession builds one from a KlothoConnection: the connection completes on
        // the host's full state, and the peer then subscribes its transport and seeds its roster, engine and full
        // state in one step. insideConnectionCallback builds it inside the connection's completion callback, while
        // the transport is still delivering that poll's messages, instead of after the poll returns. The caller
        // owns the transport, so it can listen to everything the peer receives.
        public TestPeer ConnectLateJoinGuest(TestTransport transport, bool insideConnectionCallback, bool deterministicHash)
        {
            Assert.AreEqual(SessionPhase.Playing, _host.Phase, "Host must be Playing for late join");

            TestPeer peer = null;
            ConnectionResult completed = null;
            string failure = null;

            void Build(ConnectionResult result)
            {
                var built = new TestPeer
                {
                    Transport = transport,
                    NetworkService = new KlothoNetworkService(),
                    Engine = new KlothoEngine(_simulationConfig, _sessionConfigFactory()),
                    Simulation = new TestSimulation { UseDeterministicHash = deterministicHash, TrackParticipants = _trackParticipants, HashParticipants = _hashParticipants, TrackReliableCommands = _trackReliableCommands },
                };
                OnLateJoinBuild?.Invoke(result.LateJoinPayload, built.Simulation);
                built.NetworkService.InitializeFromConnection(result, _commandFactory, _logger);
                built.NetworkService.SeedLateJoinPlayers(result.LateJoinPayload);
                built.Engine.Initialize(built.Simulation, built.NetworkService, _logger);
                built.Engine.SetCommandFactory(_commandFactory);
                built.NetworkService.SubscribeEngine(built.Engine);
                built.Engine.SeedLateJoinFullState(result.LateJoinPayload);
                built.Simulation.AlignTick(built.Engine.CurrentTick);
                peer = built;
            }

            var connection = KlothoConnection.Connect(transport, "localhost", 7777,
                onCompleted: result =>
                {
                    if (insideConnectionCallback)
                        Build(result);
                    else
                        completed = result;
                },
                onFailed: ex => failure = ex.Message,
                logger: _logger);
            for (int i = 0; i < 60 && peer == null && completed == null && failure == null; i++)
            {
                UpdateHost();
                foreach (var guest in _guests)
                {
                    if (guest.Transport.IsConnected)
                        guest.NetworkService.Update();
                }
                connection.Update();
            }
            Assert.IsNull(failure, "the late-join connection failed");
            if (completed != null)
            {
                BeforeBuild?.Invoke(transport);
                if (DropMessagesBeforeBuild)
                    completed.TakeHeld();
                Build(completed);
            }
            Assert.IsNotNull(peer, "the late-join connection did not complete");

            _guests.Add(peer);
            return peer;
        }

        // A disconnected guest that comes back the way KlothoSession rebuilds one from a KlothoConnection: a new
        // connection presents the guest's reconnect credentials and completes on the host's accept and full state,
        // and a new peer then subscribes its transport and seeds its roster, engine and full state in one step.
        // insideConnectionCallback has the same meaning as in ConnectLateJoinGuest. The new peer takes the old
        // one's place in Guests.
        public TestPeer ColdReconnectGuest(TestPeer disconnected, TestTransport transport, bool insideConnectionCallback, bool deterministicHash)
        {
            Assert.IsFalse(disconnected.Transport.IsConnected, "the guest must be disconnected to reconnect");

            var credentials = new PersistedReconnectCredentials
            {
                RemoteAddress = "localhost",
                RemotePort = 7777,
                SessionMagic = (long)_sessionMagicField.GetValue(disconnected.NetworkService),
                ReconnectToken = (long)_reconnectTokenField.GetValue(disconnected.NetworkService),
                LocalPlayerId = disconnected.LocalPlayerId,
                ReconnectTimeoutMs = _sessionConfigFactory().ReconnectTimeoutMs,
            };

            TestPeer peer = null;
            ConnectionResult completed = null;
            string failure = null;

            void Build(ConnectionResult result)
            {
                var built = new TestPeer
                {
                    Transport = transport,
                    NetworkService = new KlothoNetworkService(),
                    Engine = new KlothoEngine(_simulationConfig, _sessionConfigFactory()),
                    Simulation = new TestSimulation { UseDeterministicHash = deterministicHash, TrackParticipants = _trackParticipants, HashParticipants = _hashParticipants, TrackReliableCommands = _trackReliableCommands },
                };
                built.NetworkService.InitializeFromConnection(result, _commandFactory, _logger);
                built.NetworkService.SeedReconnectPlayers(result.ReconnectPayload);
                built.Engine.Initialize(built.Simulation, built.NetworkService, _logger);
                built.Engine.SetCommandFactory(_commandFactory);
                built.NetworkService.SubscribeEngine(built.Engine);
                built.Engine.SeedReconnectFullState(result.ReconnectPayload);
                built.Simulation.AlignTick(built.Engine.CurrentTick);
                peer = built;
            }

            var connection = KlothoConnection.Reconnect(transport, credentials,
                onCompleted: result =>
                {
                    if (insideConnectionCallback)
                        Build(result);
                    else
                        completed = result;
                },
                onFailed: ex => failure = ex.Message,
                logger: _logger);
            for (int i = 0; i < 60 && peer == null && completed == null && failure == null; i++)
            {
                UpdateHost();
                foreach (var guest in _guests)
                {
                    if (guest.Transport.IsConnected)
                        guest.NetworkService.Update();
                }
                connection.Update();
            }
            Assert.IsNull(failure, "the reconnect failed");
            if (completed != null)
            {
                BeforeBuild?.Invoke(transport);
                if (DropMessagesBeforeBuild)
                    completed.TakeHeld();
                Build(completed);
            }
            Assert.IsNotNull(peer, "the reconnect did not complete");

            _guests[_guests.IndexOf(disconnected)] = peer;
            return peer;
        }

        // ── Assertion helpers ──

        public void AssertPlayerCountConsistent(int expected)
        {
            // Host's NetworkService._players is the authoritative source
            // Guest _players are not directly updated for late-join players — validate host only
            Assert.AreEqual(expected, _host.NetworkService.PlayerCount,
                $"Host PlayerCount mismatch");
        }

        public void AssertActivePlayerIdsConsistent()
        {
            // Host's _activePlayerIds is the authoritative source
            // Late-join guest: networkService.Players is empty at Engine.Initialize time and
            // HandleGameStart is not called, so original player IDs may be missing — validate host only
            var hostIds = GetActivePlayerIds(_host);
            Assert.IsTrue(hostIds.Count > 0, "Host _activePlayerIds should not be empty");
        }

        public void AssertActivePlayerIdsContains(params int[] expectedIds)
        {
            var hostIds = GetActivePlayerIds(_host);
            foreach (int id in expectedIds)
            {
                Assert.IsTrue(hostIds.Contains(id),
                    $"Host _activePlayerIds should contain playerId={id}, actual: {string.Join(", ", hostIds)}");
            }
        }

        public long CaptureStateHash() => _host.Simulation.GetStateHash();

        public void AssertPostReconnectHashUnchanged(long preDisconnectHash)
        {
            Assert.AreEqual(preDisconnectHash, _host.Simulation.GetStateHash(),
                "Host state hash changed after reconnect (possible silent corruption)");
            AssertStateHashConsistent();
        }

        public void AssertStateHashConsistent()
        {
            long hostHash = _host.Simulation.GetStateHash();
            foreach (var guest in _guests)
            {
                if (guest.Phase != SessionPhase.Playing) continue;
                if (IsCatchingUp(guest)) continue;
                Assert.AreEqual(hostHash, guest.Simulation.GetStateHash(),
                    $"StateHash mismatch for Guest PlayerId={guest.LocalPlayerId}");
            }
        }

        // ── State accessors ──

        public bool IsCatchingUp(TestPeer peer)
        {
            return (bool)_isCatchingUpField.GetValue(peer.Engine);
        }

        public int GetDisconnectedPlayerCount()
        {
            return (int)_disconnectedPlayerCountField.GetValue(_host.NetworkService);
        }

        public int GetLateJoinCatchupsCount()
        {
            var catchups = _lateJoinCatchupsField.GetValue(_host.NetworkService);
            return ((System.Collections.IDictionary)catchups).Count;
        }

        public bool HasPeerSyncState(int peerId)
        {
            var syncStates = _peerSyncStatesField.GetValue(_host.NetworkService);
            return ((System.Collections.IDictionary)syncStates).Contains(peerId);
        }

        public object GetLateJoinState(TestPeer peer)
        {
            return _lateJoinStateField.GetValue(peer.NetworkService);
        }

        // ── Teardown ──

        public void Reset()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _host = null;
            _guests.Clear();
        }

        // ── Private ──

        private TestPeer CreatePeer()
        {
            var peer = new TestPeer
            {
                Transport = new TestTransport(),
                NetworkService = new KlothoNetworkService(),
                Engine = new KlothoEngine(_simulationConfig, _sessionConfigFactory()),
                Simulation = new TestSimulation { TrackParticipants = _trackParticipants, HashParticipants = _hashParticipants, TrackReliableCommands = _trackReliableCommands },
            };

            peer.NetworkService.Initialize(peer.Transport, _commandFactory, _logger);
            peer.Engine.Initialize(peer.Simulation, peer.NetworkService, _logger);
            peer.Engine.SetCommandFactory(_commandFactory);
            peer.NetworkService.SubscribeEngine(peer.Engine);

            // Inject InitialStateSnapshot at record time — same role as Brawler's InjectReplayGameCustomData hook
            var capturedPeer = peer;
            peer.Engine.OnGameStart += () =>
            {
                if (capturedPeer.Engine.IsReplayMode) return;
                if (!capturedPeer.Engine.ReplaySystem.IsRecording) return;
                var (data, hash) = capturedPeer.Simulation.SerializeFullStateWithHash();
                capturedPeer.Engine.ReplaySystem.SetInitialStateSnapshot(data, hash, capturedPeer.Engine.CurrentTick);
            };

            return peer;
        }

        private void ForceGameStartTime(long value)
        {
            _gameStartTimeField.SetValue(_host.NetworkService, value);
            foreach (var guest in _guests)
                _gameStartTimeField.SetValue(guest.NetworkService, value);
        }

        private void InjectEmptyInputsForAllPeers()
        {
            var peers = GetActivePeers();
            foreach (var peer in peers)
            {
                if (peer.Phase == SessionPhase.Playing && !IsCatchingUp(peer))
                {
                    int tick = peer.CurrentTick + peer.Engine.InputDelay;
                    var cmd = new EmptyCommand(peer.LocalPlayerId, tick);
                    peer.NetworkService.SendCommand(cmd);
                }
            }
        }

        private void InjectEmptyInputsForAllPeersExcept(int stallPlayerId)
        {
            var peers = GetActivePeers();
            foreach (var peer in peers)
            {
                if (peer.LocalPlayerId == stallPlayerId) continue;
                if (peer.Phase == SessionPhase.Playing && !IsCatchingUp(peer))
                {
                    int tick = peer.CurrentTick + peer.Engine.InputDelay;
                    var cmd = new EmptyCommand(peer.LocalPlayerId, tick);
                    peer.NetworkService.SendCommand(cmd);
                }
            }
        }

        private List<TestPeer> GetActivePeers()
        {
            var result = new List<TestPeer>();
            if (_host != null) result.Add(_host);
            result.AddRange(_guests);
            return result;
        }

        private HashSet<int> GetActivePlayerIds(TestPeer peer)
        {
            var ids = _activePlayerIdsField.GetValue(peer.Engine);
            if (ids is List<int> list)
                return new HashSet<int>(list);
            if (ids is HashSet<int> hashSet)
                return hashSet;
            // fallback: collect from Players list
            var set = new HashSet<int>();
            foreach (var player in peer.NetworkService.Players)
                set.Add(player.PlayerId);
            return set;
        }
    }
}
