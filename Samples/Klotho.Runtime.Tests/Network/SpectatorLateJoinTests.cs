using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A spectator of a match a player joins while it runs. The spectator runs the player's join as the players do: the
    /// player gets its participant slot, and the game seeds its world from the data the join carries. The spectator's state
    /// is the host's from then on, whether it was watching already or came soon after. Peer-to-peer and server-driven.
    ///
    /// Every peer is a KlothoSession with an EcsSimulation; the harness's simulation makes no participant slots.
    /// </summary>
    [TestFixture]
    public class SpectatorLateJoinTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int WatchingAlready = -60;
        const float FrameTime = 0.025f;

        // One body a player, which its commands move. A player that joins the running match gets its body at its join, with
        // the data verified for it.
        sealed class Game : ISimulationCallbacks, IViewCallbacks, ICommandSystem
        {
            public readonly List<(int PlayerId, byte[] Entitlement)> Joined = new List<(int, byte[])>();
            public int WorldsInitialized, Polls, StatesApplied, ViewCalls;
            public int Seq;

            public void RegisterSystems(EcsSimulation simulation) => simulation.AddSystem(this, SystemPhase.PreUpdate);

            public void OnInitializeWorld(IKlothoEngine engine)
            {
                WorldsInitialized++;
                AddBody(engine.InitFrame, 0, null);
                AddBody(engine.InitFrame, 1, null);
            }

            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId)
            {
                var entitlement = engine.GetPlayerEntitlement(playerId);
                Joined.Add((playerId, entitlement));
                AddBody(frame, playerId, entitlement);
            }

            static void AddBody(Frame frame, int playerId, byte[] entitlement)
            {
                var body = frame.CreateEntity();
                frame.Add(body, new OwnerComponent { OwnerId = playerId });
                frame.Add(body, new TransformComponent { Position = new FPVector3(FP64.Zero, FP64.Zero, FP64.FromInt(entitlement == null ? 0 : entitlement[0])) });
            }

            public void OnCommand(ref Frame frame, ICommand command)
            {
                if (!(command is ColdReconnectContinuousCommand move))
                    return;
                var filter = frame.Filter<OwnerComponent, TransformComponent>();
                while (filter.Next(out var body))
                {
                    if (frame.GetReadOnly<OwnerComponent>(body).OwnerId != move.PlayerId)
                        continue;
                    ref var transform = ref frame.Get<TransformComponent>(body);
                    transform.Position.x = transform.Position.x + FP64.FromInt(move.Seq % 7 + 1);
                }
            }

            public void OnPollInput(int playerId, int tick, ICommandSender sender)
            {
                Polls++;
                var move = CommandPool.Get<ColdReconnectContinuousCommand>();
                move.PlayerId = playerId;
                move.Tick = tick;
                move.Seq = Seq++;
                sender.Send(move);
            }

            public void OnFullStateApplied(IKlothoEngine engine, Frame frame) => StatesApplied++;
            public void OnGameStart(IKlothoEngine engine) => ViewCalls++;
            public void OnTickExecuted(int tick) => ViewCalls++;
            public void OnLateJoinActivated(IKlothoEngine engine) => ViewCalls++;
        }

        // Accepts every ticket and gives the player the one byte it holds.
        sealed class Lobby : IPlayerIdentityValidator, IPropagatedTicketVerifier, IPlayerConfigEntitlementGuard
        {
            sealed class Done : IIdentityValidation
            {
                public bool IsComplete => true;
                public IdentityValidationOutcome Outcome { get; set; }
                public void Dispose() { }
            }

            static IdentityValidationOutcome Accept(string ticket)
                => IdentityValidationOutcome.Accept(ticket, ticket, string.IsNullOrEmpty(ticket) ? null : new[] { byte.Parse(ticket) });

            public IIdentityValidation BeginValidate(in IdentityValidationRequest request) => new Done { Outcome = Accept(request.Ticket) };
            public IdentityValidationOutcome ReverifyPropagatedTicket(string ticket) => Accept(ticket);
            public PlayerConfigVerdict Check(int playerId, byte[] entitlement, PlayerConfigBase selection) => PlayerConfigVerdict.Pass();
        }

        sealed class Ticket : IPlayerIdentityProvider
        {
            public string Of;
            public string GetTicket() => Of;
        }

        sealed class Peer
        {
            public readonly Game Game = new Game();
            public readonly TestTransport Transport = new TestTransport();
            public KlothoSession Session;
            public KlothoEngine Engine => Session.Engine;
            public EcsSimulation Simulation => Session.Simulation;
        }

        static readonly FieldInfo GameStartTime = typeof(KlothoNetworkService).GetField("_gameStartTime", Priv);

        readonly LogCapture _log = new LogCapture();
        readonly Lobby _lobby = new Lobby();
        readonly List<Peer> _peers = new List<Peer>();
        readonly Dictionary<int, long> _hostStates = new Dictionary<int, long>();
        Game _hostGame;
        KlothoEngine _host;
        EcsSimulation _hostSimulation;
        Action _updateHost;
        IKlothoNetworkService _hostService;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _peers.Clear();
            _hostStates.Clear();
            _log.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var peer in _peers)
                peer.Session?.Stop(saveReplay: false);
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── A match ──

        static SimulationConfig SimulationConfig(NetworkMode mode, bool predicts = true) => new SimulationConfig
        {
            Mode = mode, TickIntervalMs = 25, MaxRollbackTicks = 50, InputDelayTicks = 4, UsePrediction = predicts, HardToleranceMs = 0,
        };

        static SessionConfig SessionConfig() => new SessionConfig
        {
            CountdownDurationMs = 0, MinPlayers = 2, MaxPlayers = 4, AllowLateJoin = true, LateJoinDelayTicks = 10, MaxSpectators = 4, RandomSeed = 77,
        };

        // Two players, playing.
        void Start(NetworkMode mode)
        {
            _hostGame = new Game();
            var transport = new TestTransport();
            if (mode == NetworkMode.P2P)
            {
                var session = KlothoSession.Create(new KlothoSessionSetup
                {
                    Logger = _log, Transport = transport, SimulationCallbacks = _hostGame, SimulationConfig = SimulationConfig(mode), SessionConfig = SessionConfig(),
                    IdentityValidator = _lobby, LocalIdentityTicket = "9", PlayerConfigEntitlementGuard = _lobby,
                });
                session.HostGame("match", 4);
                transport.Listen("localhost", 7777, 8);
                _host = session.Engine;
                _hostSimulation = session.Simulation;
                _hostService = session.NetworkService;
                _updateHost = () => session.Update(FrameTime);
                Join("1");
                session.SetReady(true);
            }
            else
            {
                var config = SimulationConfig(mode, predicts: false);
                var service = new ServerNetworkService { MaxSpectatorsPerRoom = 4 };
                var factory = new CommandFactory();
                service.Initialize(transport, factory, _log);
                service.SetIdentityValidator(_lobby);
                _hostSimulation = new EcsSimulation(config.MaxEntities, config.GetSnapshotCapacity(), config.TickIntervalMs, _log);
                _hostGame.RegisterSystems(_hostSimulation);
                _hostSimulation.LockAssetRegistry();
                _host = new KlothoEngine(config, SessionConfig());
                _host.Initialize(_hostSimulation, service, _log, _hostGame);
                _host.SetCommandFactory(factory);
                _hostService = service;
                service.SubscribeEngine(_host);
                service.CreateRoom("match", 4);
                service.Listen("localhost", 7777, 8);
                _host.OnTickExecuted += tick => _hostStates[tick + 1] = _hostSimulation.GetStateHash();
                _updateHost = () =>
                {
                    transport.PollEvents();
                    service.Update();
                    if (service.Phase == SessionPhase.Playing)
                        _host.Update(FrameTime);
                };
                Join("1");
                Join("2");
            }
            for (int i = 0; i < 400 && _host.CurrentTick < 40; i++)
            {
                if (_host.State != KlothoState.Running && _hostService is KlothoNetworkService)
                    GameStartTime.SetValue(_hostService, 0L);
                Frame();
            }
            Assert.GreaterOrEqual(_host.CurrentTick, 40, "precondition: the match runs");
        }

        // A player joins with a ticket. Before the match starts it declares itself ready.
        Peer Join(string ticket, int link = 1)
        {
            var peer = new Peer();
            peer.Game.Seq = 100000 * (_peers.Count + 1);
            ConnectionResult connected = null;
            var connection = KlothoConnection.Connect(peer.Transport, "localhost", 7777, result => connected = result, e => Assert.Fail(e.Message), _log,
                identityProvider: new Ticket { Of = ticket });
            Frames(100, until: () => { connection.Update(); return connected != null; });
            Assert.IsNotNull(connected, "precondition: the player connected");
            peer.Session = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Connection = connected, SimulationCallbacks = peer.Game, SessionConfig = SessionConfig(),
                IdentityValidator = _lobby, PlayerConfigEntitlementGuard = _lobby,
            });
            peer.Transport.LinkLatencyFrames = link;
            _peers.Add(peer);
            if (connected.Kind == JoinKind.Normal)
            {
                Frames(6);
                peer.Session.SetReady(true);
                Frames(6);
            }
            return peer;
        }

        Peer Watch()
        {
            var peer = new Peer();
            peer.Session = KlothoSession.CreateSpectator(new SpectatorSessionSetup
            {
                Logger = _log, Transport = peer.Transport, HostAddress = "localhost", Port = 7777,
                CallbacksFactory = (simulationConfig, sessionConfig) => new SpectatorCallbacks(peer.Game, peer.Game),
            });
            _peers.Add(peer);
            return peer;
        }

        void Frame()
        {
            TestTransport.AdvanceFrame();
            _updateHost();
            for (int i = 0; i < _peers.Count; i++)
                _peers[i].Session.Update(FrameTime);
            for (int tick = Math.Max(0, _host.LastVerifiedTick - 10); tick <= _host.LastVerifiedTick; tick++)
            {
                if (_hostSimulation.HasSnapshot(tick) && _hostSimulation.TrySerializeFullStateAt(tick, out _, out long hash))
                    _hostStates[tick] = hash;
            }
        }

        void Frames(int count, Func<bool> until = null)
        {
            for (int i = 0; i < count && (until == null || !until()); i++)
                Frame();
        }

        // Runs on, comparing the state before each tick the spectator verifies last with the host's.
        void AssertFollowsTheHost(Peer spectator, int frames = 150)
        {
            int compared = 0, last = -1;
            Frames(frames, until: () =>
            {
                if (spectator.Session.Engine == null || spectator.Engine.LastVerifiedTick == last)
                    return false;
                last = spectator.Engine.LastVerifiedTick;
                if (spectator.Simulation.HasSnapshot(last) && spectator.Simulation.TrySerializeFullStateAt(last, out _, out long hash) && _hostStates.TryGetValue(last, out long expected))
                {
                    compared++;
                    Assert.AreEqual(expected, hash, $"the spectator's state before tick {last}; it has {Slots(spectator.Simulation)} participants, the host {Slots(_hostSimulation)}");
                }
                return false;
            });
            Assert.Greater(compared, frames / 3, "precondition: states were compared");
            Assert.GreaterOrEqual(last, _host.LastVerifiedTick - 5, "the spectator stopped verifying");
            Assert.AreEqual(Slots(_hostSimulation), Slots(spectator.Simulation), "participants");
        }

        static int Slots(EcsSimulation simulation) => simulation.Frame.GetStorage<SessionParticipantComponent>().Count;

        // ── The spectator ──

        Peer WatchAMatchAPlayerJoins(NetworkMode mode, int after, bool aPlayerLeftBefore = false)
        {
            Start(mode);
            if (aPlayerLeftBefore)
            {
                var third = Join("3");
                Frames(40);
                _peers.Remove(third);
                third.Session.LeaveRoom();
                third.Transport.Disconnect();
                Frames(80);
            }
            Peer spectator = null;
            if (after == WatchingAlready)
            {
                spectator = Watch();
                Frames(-WatchingAlready);
            }
            Join("5", link: 4);
            if (spectator == null)
            {
                Frames(after);
                spectator = Watch();
            }
            return spectator;
        }

        [Test]
        public void ASpectatorOfAMatchAPlayerJoined_EndsInTheHostsState([Values(WatchingAlready, 0, 10, 45, 90)] int after, [Values] bool aPlayerLeftBefore)
            => AssertFollowsTheHost(WatchAMatchAPlayerJoins(NetworkMode.P2P, after, aPlayerLeftBefore));

        [Test]
        public void AServerDrivenSpectatorOfAMatchAPlayerJoined_EndsInTheServersState([Values(WatchingAlready, 0, 5, 30)] int after)
            => AssertFollowsTheHost(WatchAMatchAPlayerJoins(NetworkMode.ServerDriven, after));

        // The spectator has no network service to ask: the game reads what the join carries.
        [Test]
        public void TheGameSeedsTheJoinedPlayersWorld_OnTheSpectator_FromTheDataVerifiedForIt([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode)
        {
            var spectator = WatchAMatchAPlayerJoins(mode, WatchingAlready);
            Frames(60);

            Assert.AreEqual(1, _hostGame.Joined.Count, "precondition: the host's game was given the player");
            Assert.AreEqual(1, spectator.Game.Joined.Count, "the players the spectator's game was given");
            Assert.AreEqual(_hostGame.Joined[0].PlayerId, spectator.Game.Joined[0].PlayerId);
            CollectionAssert.AreEqual(new byte[] { 5 }, spectator.Game.Joined[0].Entitlement, "what the game read for the player");
        }

        // The game's other callbacks stay off a spectator, which starts no world and sends no input. It takes one full
        // state, the one it starts from.
        [Test]
        public void NothingElseIsCalledOnTheSpectatorsGame([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode)
        {
            var spectator = WatchAMatchAPlayerJoins(mode, WatchingAlready);
            Frames(60);

            Assert.AreEqual((0, 0, 1, 0), (spectator.Game.WorldsInitialized, spectator.Game.Polls, spectator.Game.StatesApplied, spectator.Game.ViewCalls),
                "OnInitializeWorld, OnPollInput, OnFullStateApplied, the view callbacks");
        }

        // A command the host had stood in for comes, for a tick before the join: the spectator runs the join again.
        [Test]
        public void ARerunOverTheJoin_MakesThePlayerOnce()
        {
            var spectator = WatchAMatchAPlayerJoins(NetworkMode.P2P, WatchingAlready, aPlayerLeftBefore: true);
            Frames(60, until: () => spectator.Game.Joined.Count == 1);
            int slots = Slots(spectator.Simulation), bodies = spectator.Simulation.Frame.GetStorage<OwnerComponent>().Count;
            Frames(4);
            var late = CommandPool.Get<ColdReconnectContinuousCommand>();
            late.PlayerId = 2;
            late.Tick = spectator.Engine.LastVerifiedTick - 20;
            spectator.Engine.ReceiveConfirmedCommand(late);
            Frames(10);

            Assert.AreEqual(2, spectator.Game.Joined.Count, "precondition: the join was run again");
            Assert.AreEqual(slots, Slots(spectator.Simulation), "participants");
            Assert.AreEqual(bodies, spectator.Simulation.Frame.GetStorage<OwnerComponent>().Count, "bodies");
        }
    }
}
