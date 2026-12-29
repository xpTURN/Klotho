using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A game that uses a spectator's transport again once the spectator's session is over, to watch or to play. The session
    /// that is over answers nothing on it, so the host and the server take the peer for what it asks to be now.
    /// </summary>
    [TestFixture]
    public class SpectatorTransportReuseTests
    {
        const float FrameTime = 0.025f;

        sealed class Game : ISimulationCallbacks, IViewCallbacks
        {
            public int Calls;

            public void RegisterSystems(EcsSimulation simulation) { }
            public void OnInitializeWorld(IKlothoEngine engine) { }
            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }

            public void OnPollInput(int playerId, int tick, ICommandSender sender)
            {
                var move = CommandPool.Get<ColdReconnectContinuousCommand>();
                move.PlayerId = playerId;
                move.Tick = tick;
                move.Seq = tick;
                sender.Send(move);
            }

            public void OnFullStateApplied(IKlothoEngine engine, Frame frame) => Calls++;
            public void OnGameStart(IKlothoEngine engine) => Calls++;
            public void OnTickExecuted(int tick) => Calls++;
            public void OnLateJoinActivated(IKlothoEngine engine) => Calls++;
        }

        sealed class Loggers : IKLoggerFactory
        {
            public IKLogger Logger;
            public IKLogger CreateLogger(string category) => Logger;
            public void Dispose() { }
        }

        sealed class Watcher
        {
            public readonly Game Game = new Game();
            public KlothoSession Session;
            public Exception Failure;
            public bool In;
            public bool Answered => In || Failure != null;
            public JoinFailReason? Reason => (Failure as JoinFailedException)?.Reason;
        }

        readonly LogCapture _log = new LogCapture();
        readonly List<Watcher> _watchers = new List<Watcher>();
        readonly List<TestTransport> _players = new List<TestTransport>();
        KlothoSession _host;
        RoomManager _rooms;
        Action _update, _alsoUpdate;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _watchers.Clear();
            _players.Clear();
            _log.Clear();
            _rooms = null;
            _alsoUpdate = null;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var watcher in _watchers)
                watcher.Session?.Stop(saveReplay: false);
            _host?.Stop(saveReplay: false);
            _host = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void Frames(int count, Func<bool> until = null)
        {
            for (int i = 0; i < count && (until == null || !until()); i++)
            {
                TestTransport.AdvanceFrame();
                _update();
                _alsoUpdate?.Invoke();
                for (int w = 0; w < _watchers.Count; w++)
                    _watchers[w].Session?.Update(FrameTime);
            }
        }

        // A peer-to-peer host in its room. With `plays` its match runs.
        void Host(int maxSpectators, bool plays = false)
        {
            var transport = new TestTransport();
            _host = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Transport = transport, SimulationCallbacks = new Game(),
                SimulationConfig = new SimulationConfig { Mode = NetworkMode.P2P, TickIntervalMs = 25, MaxRollbackTicks = 50, InputDelayTicks = 4, HardToleranceMs = 0 },
                SessionConfig = new SessionConfig { CountdownDurationMs = 0, MinPlayers = 1, MaxPlayers = 4, MaxSpectators = maxSpectators, RandomSeed = 77 },
            });
            _host.HostGame("match", 4);
            transport.Listen("localhost", 7777, 8);
            _update = () => _host.Update(FrameTime);
            if (!plays)
                return;
            _host.SetReady(true);
            Frames(60);
            Assert.Greater(_host.Engine.LastVerifiedTick, 20, "precondition: the match runs");
        }

        // A server of two rooms with a player in each. A room takes one spectator, and room 1 has it.
        void Server()
        {
            var transport = new TestTransport();
            transport.Listen("localhost", 7777, 32);
            var router = new RoomRouter(transport, _log);
            _rooms = new RoomManager(transport, router, new Loggers { Logger = _log }, new RoomManagerConfig
            {
                MaxRooms = 3, MaxPlayersPerRoom = 2, MaxSpectatorsPerRoom = 1, AssetRegistry = new DataAssetRegistry(), CallbacksFactory = _ => new Game(), SessionConfigFactory = () => new SessionConfig(),
                SimulationConfigFactory = () => new SimulationConfig { Mode = NetworkMode.ServerDriven, MaxEntities = 16, MaxRollbackTicks = 1, SyncCheckInterval = 1, UsePrediction = false, InputDelayTicks = 1 },
            });
            var ready = new List<Room>();
            _update = () =>
            {
                transport.PollEvents();
                ready.Clear();
                _rooms.GetReadyRooms(ready);
                foreach (var room in ready)
                    room.Update(FrameTime);
            };
            Assert.AreEqual("in", Play(new TestTransport(), room: 1));
            Assert.AreEqual("in", Play(new TestTransport(), room: 2));
            Assert.IsTrue(Watch(new TestTransport(), room: 1).In, "precondition: room 1 has its spectator");
        }

        int Spectators(int room) => _rooms.GetRoom(room).NetworkService.SpectatorCount;
        int Players(int room) => _rooms.GetRoom(room).NetworkService.PlayerCount;

        Watcher Watch(TestTransport transport, int room = -1)
        {
            var watcher = new Watcher();
            _watchers.Add(watcher);
            watcher.Session = KlothoSession.CreateSpectator(new SpectatorSessionSetup
            {
                Logger = _log, Transport = transport, HostAddress = "localhost", Port = 7777, RoomId = room, CallbacksFactory = (simulationConfig, sessionConfig) => new SpectatorCallbacks(watcher.Game, watcher.Game),
            }, onReady: _ => watcher.In = true, onFailed: e => watcher.Failure = e);
            Frames(40, until: () => watcher.Answered);
            Frames(8);
            return watcher;
        }

        // "in", or why not.
        string Play(TestTransport transport, int room = -1)
        {
            string answer = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, _ => answer = "in", e => answer = $"{(e as JoinFailedException)?.Reason}", _log, room >= 0 ? new RoomHandshakeMessage { RoomId = room } : null);
            _players.Add(transport);
            var others = _alsoUpdate;
            _alsoUpdate = () => { others?.Invoke(); if (!connection.IsCompleted) connection.Update(); };
            Frames(60, until: () => answer != null);
            return answer;
        }

        // ── To watch ──

        [Test]
        public void ASpectatorAFullRoomRefused_WatchesAnotherRoom()
        {
            Server();
            var transport = new TestTransport();
            Assert.AreEqual(JoinFailReason.RoomFull, Watch(transport, room: 1).Reason, "precondition: room 1 refuses it");
            var second = Watch(transport, room: 2);

            Assert.IsTrue(second.In, $"room 2: {second.Reason}");
            Assert.AreEqual((1, 1), (Spectators(1), Spectators(2)));
        }

        [Test]
        public void ASpectatorThatWatchesAgain_LeavesItsFirstSessionStopped([Values] bool linkLost)
        {
            Host(4, plays: true);
            var transport = new TestTransport();
            var first = Watch(transport);
            Assert.IsTrue(first.In, "precondition: it watches");
            Frames(40);
            if (linkLost)
                transport.LoseLink(DisconnectReason.NetworkFailure);
            first.Session.Stop(saveReplay: false);
            int tick = first.Session.Engine.CurrentTick, calls = first.Game.Calls;
            var second = Watch(transport);
            Frames(100);

            Assert.AreEqual((KlothoState.Finished, tick, calls), (first.Session.Engine.State, first.Session.Engine.CurrentTick, first.Game.Calls), "the first session's engine and game");
            Assert.IsTrue(second.In);
            Assert.GreaterOrEqual(second.Session.Engine.LastVerifiedTick, _host.Engine.LastVerifiedTick - 5, "the second watches the match");
            Assert.AreEqual(1, _host.NetworkService.SpectatorCount);
        }

        // ── To play ──

        [Test]
        public void ASpectatorThatWasRefusedOrLeft_Plays([Values] bool refused, [Values] bool server)
        {
            var transport = new TestTransport();
            if (server)
                Server();
            else
                Host(refused ? 0 : 1);
            var watcher = Watch(transport, server ? (refused ? 1 : 2) : -1);
            Assert.AreEqual(!refused, watcher.In, "precondition");
            watcher.Session.Stop(saveReplay: false);
            Frames(8);
            string answer = Play(transport, server ? 2 : -1);

            Assert.AreEqual("in", answer);
            Frames(8);
            Assert.AreEqual((2, 0), server ? (Players(2), Spectators(2)) : (_host.NetworkService.PlayerCount, _host.NetworkService.SpectatorCount), "players and spectators");
        }

        // ── The service without a session ──

        [Test]
        public void AServiceThatConnectsAgain_WatchesAgain_AndHearsEverythingOnce()
        {
            Host(4, plays: true);
            var transport = new TestTransport();
            var service = new SpectatorService();
            int accepted = 0, stopped = 0;
            var confirmed = new List<int>();
            service.Initialize(transport, new CommandFactory(), null, _log);
            service.OnSessionConfigReceived += _ => accepted++;
            service.OnSpectatorStopped += _ => stopped++;
            service.OnTickConfirmed += confirmed.Add;
            _alsoUpdate = service.Update;
            for (int i = 1; i <= 3; i++)
            {
                confirmed.Clear();
                service.Connect("localhost", 7777);
                Frames(40);
                Assert.AreEqual((i, SpectatorState.Watching, 1), (accepted, service.State, _host.NetworkService.SpectatorCount), $"connected {i} times");
                Assert.Greater(confirmed.Count, 20, "ticks it heard of");
                CollectionAssert.AreEqual(confirmed.Distinct(), confirmed, "each once");
                service.Disconnect();
                Frames(8);
                Assert.AreEqual((SpectatorState.Disconnected, i, 0), (service.State, stopped, _host.NetworkService.SpectatorCount), $"disconnected {i} times");
            }
        }

        // The game connects it for the next match as it hears that this one is over.
        [Test]
        public void AServiceConnectedAgainAsItStops_WatchesAgain()
        {
            Host(4, plays: true);
            var service = new SpectatorService();
            int accepted = 0, stopped = 0;
            service.Initialize(new TestTransport(), new CommandFactory(), null, _log);
            service.OnSessionConfigReceived += _ => accepted++;
            service.OnSpectatorStopped += _ =>
            {
                if (++stopped == 1)
                    service.Connect("localhost", 7777);
            };
            _alsoUpdate = service.Update;
            service.Connect("localhost", 7777);
            Frames(40);
            service.Disconnect();
            Frames(40);
            Assert.AreEqual((2, 1, SpectatorState.Watching, 1), (accepted, stopped, service.State, _host.NetworkService.SpectatorCount), "accepted, stopped, state and the host's spectators");
            service.Disconnect();
            Frames(8);

            Assert.AreEqual((2, SpectatorState.Disconnected, 0), (stopped, service.State, _host.NetworkService.SpectatorCount), "stopped, state and the host's spectators");
        }

        // The transport does not start again. The game then plays on it.
        [Test]
        public void AServiceThatCannotConnect_LeavesItsTransportToAPlayer([Values] bool asItStops)
        {
            Host(4);
            var transport = new TestTransport { RefuseConnect = !asItStops };
            var service = new SpectatorService();
            int stopped = 0;
            service.Initialize(transport, new CommandFactory(), null, _log);
            service.OnSpectatorStopped += _ =>
            {
                if (++stopped == 1 && asItStops)
                {
                    transport.RefuseConnect = true;
                    service.Connect("localhost", 7777);
                }
            };
            service.Connect("localhost", 7777);
            if (asItStops)
            {
                Frames(10);
                Assert.AreEqual(1, _host.NetworkService.SpectatorCount, "precondition: it watches");
                service.Disconnect();
            }
            Assert.AreEqual((asItStops ? 2 : 1, JoinFailReason.TransportStartFailed), (stopped, service.StopReason), "precondition: it could not connect");
            transport.RefuseConnect = false;
            Frames(8);

            Assert.AreEqual("in", Play(transport));
            Assert.AreEqual((2, 0), (_host.NetworkService.PlayerCount, _host.NetworkService.SpectatorCount), "players and spectators");
        }
    }
}
