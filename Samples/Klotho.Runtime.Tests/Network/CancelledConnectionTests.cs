using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.LiteNetLib;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A game that cancels a connection before it is done, or whose connection times out. The link closes with it, so neither
    /// a host nor a server goes on counting a player that nobody plays. A connection that is done leaves its link to the
    /// session.
    /// </summary>
    [TestFixture]
    public class CancelledConnectionTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const float FrameTime = 0.025f;
        const int Link = 3;

        public enum Room { HostWaits, HostPlays, ServerWaits, ServerPlays }

        sealed class Game : ISimulationCallbacks
        {
            public void RegisterSystems(EcsSimulation simulation) { }
            public void OnInitializeWorld(IKlothoEngine engine) { }
            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }
            public void OnPollInput(int playerId, int tick, ICommandSender sender) { }
        }

        sealed class Loggers : IKLoggerFactory
        {
            public IKLogger Logger;
            public IKLogger CreateLogger(string category) => Logger;
            public void Dispose() { }
        }

        readonly LogCapture _log = new LogCapture();
        KlothoSession _host, _player;
        IKlothoNetworkService _service;
        Action _update;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log.Clear();
            _host = _player = null;
            _service = null;
        }

        [TearDown]
        public void TearDown()
        {
            _player?.Stop(saveReplay: false);
            _host?.Stop(saveReplay: false);
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                TestTransport.AdvanceFrame();
                _update();
                _player?.Update(FrameTime);
            }
        }

        static SessionConfig Session() => new SessionConfig { CountdownDurationMs = 0, MinPlayers = 1, MaxPlayers = 8, RandomSeed = 77, AllowLateJoin = true };

        void Open(Room room)
        {
            if (room == Room.HostWaits || room == Room.HostPlays)
            {
                var transport = new TestTransport { DeferPeerDisconnected = true };
                _host = KlothoSession.Create(new KlothoSessionSetup
                {
                    Logger = _log, Transport = transport, SimulationCallbacks = new Game(), SessionConfig = Session(),
                    SimulationConfig = new SimulationConfig { Mode = NetworkMode.P2P, TickIntervalMs = 25, MaxRollbackTicks = 50, InputDelayTicks = 4, HardToleranceMs = 0 },
                });
                _host.HostGame("match", 8);
                transport.Listen("localhost", 7777, 32);
                _service = _host.NetworkService;
                _update = () => _host.Update(FrameTime);
                if (room == Room.HostPlays)
                    _host.SetReady(true);
            }
            else
            {
                var transport = new TestTransport { DeferPeerDisconnected = true };
                transport.Listen("localhost", 7777, 32);
                var rooms = new RoomManager(transport, new RoomRouter(transport, _log), new Loggers { Logger = _log }, new RoomManagerConfig
                {
                    MaxRooms = 1, MaxPlayersPerRoom = 8, AssetRegistry = new DataAssetRegistry(), CallbacksFactory = _ => new Game(), SessionConfigFactory = Session,
                    SimulationConfigFactory = () => new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 25, MaxEntities = 16, MaxRollbackTicks = 50, UsePrediction = false, InputDelayTicks = 4 },
                });
                _update = () => { transport.PollEvents(); rooms.GetRoom(0)?.Update(FrameTime); };
                _player = Join(new TestTransport());
                _service = rooms.GetRoom(0).NetworkService;
                Frames(10);
                if (room == Room.ServerPlays)
                    _player.SetReady(true);
            }
            Frames(80);
            Assert.AreEqual(room == Room.HostPlays || room == Room.ServerPlays, _service.Phase == SessionPhase.Playing, $"precondition: {_service.Phase}");
        }

        KlothoConnection Ask(TestTransport transport, Action<ConnectionResult> done, Action<Exception> failed)
            => KlothoConnection.Connect(transport, "localhost", 7777, done, failed, _log, _service is KlothoNetworkService ? null : new RoomHandshakeMessage { RoomId = 0 });

        KlothoSession Join(TestTransport transport)
        {
            ConnectionResult joined = null;
            var connection = Ask(transport, result => joined = result, null);
            for (int i = 0; i < 100 && joined == null; i++) { Frames(1); connection.Update(); }
            Assert.IsNotNull(joined, "precondition: the player is in");
            return KlothoSession.Create(new KlothoSessionSetup { Logger = _log, Connection = joined, RoomId = _service is KlothoNetworkService ? -1 : 0, SimulationCallbacks = new Game(), SessionConfig = Session(), EnableReplayRecording = false });
        }

        // The players the host or the server counts, once the time of those that are gone is over.
        int PlayersInTheEnd()
        {
            var gone = _service.GetType().GetField(_service is KlothoNetworkService ? "_disconnectedPlayerInfoPool" : "_disconnectedPlayerPool", Priv);
            foreach (var info in (Array)gone.GetValue(_service))
                info.GetType().GetField("DisconnectTimeMs").SetValue(info, 0L);
            Frames(10);
            return _service.PlayerCount;
        }

        // At every frame of the handshake.
        [Test]
        public void AConnectionThatEndsBeforeItIsDone_ClosesItsLink_AndLeavesNoPlayer([Values] Room room, [Values] bool timesOut)
        {
            Open(room);
            int players = _service.PlayerCount, ended = 0;
            for (bool done = false; !done; ended++)
            {
                Assert.Less(ended, 200, "it is never done");
                var transport = new TestTransport { LinkLatencyFrames = Link };
                int failed = 0;
                bool heardAsItRan = true;
                var connection = Ask(transport, _ => done = true, _ => failed++);
                transport.OnDisconnected += _ => heardAsItRan &= !connection.IsCompleted;
                for (int i = 0; i < ended && !done; i++) { Frames(1); connection.Update(); }
                if (!done && timesOut)
                {
                    typeof(KlothoConnection).GetField("_connectStartMs", Priv).SetValue(connection, 0L);
                    connection.Update();
                }
                connection.Dispose();
                Assert.IsTrue(connection.IsCompleted);
                Assert.AreEqual((done, !done && timesOut ? 1 : 0), (transport.IsConnected, failed), $"after {ended} frames: the link, and how often it failed");
                Assert.IsTrue(heardAsItRan, "a driver takes a disconnect for the connection's while it runs");
                Frames(2 * Link + 4);
                if (!done)
                    Assert.AreEqual(players, PlayersInTheEnd(), $"players, after {ended} frames");
            }
            Assert.Greater(ended, 4 * Link, "precondition: frames the handshake takes");
        }

        // A player in the match loses its link, and its game stops the session at every frame until it is back. A session
        // that plays leaves its link to the driver.
        [Test]
        public void ASessionThatStopsWhileItReconnects_ClosesItsLink_AndLeavesNoPlayer([Values(Room.HostPlays, Room.ServerPlays)] Room room)
        {
            int stopped = 0;
            for (bool back = false; !back; stopped++)
            {
                Assert.Less(stopped, 200, "it is never back");
                TearDown();
                SetUp();
                Open(room);
                int players = _service.PlayerCount;
                var transport = new TestTransport();
                var session = Join(transport);
                for (int i = 0; i < 60; i++) { Frames(1); session.Update(FrameTime); }
                Assert.AreEqual(players + 1, _service.PlayerCount, "precondition: it plays");
                transport.LinkLatencyFrames = Link;
                transport.LoseLink(DisconnectReason.NetworkFailure);
                var state = session.NetworkService.GetType().GetField("_reconnectState", Priv);
                for (int i = 0; i < stopped; i++) { Frames(1); session.Update(FrameTime); }
                back = stopped > 0 && Convert.ToInt32(state.GetValue(session.NetworkService)) == 0;
                session.Stop(saveReplay: false);
                Assert.AreEqual(back, transport.IsConnected, $"the link, stopped after {stopped} frames");
                if (back)
                    break;
                Frames(2 * Link + 4);
                Assert.AreEqual(players, PlayersInTheEnd(), $"players, stopped after {stopped} frames");
            }
            Assert.Greater(stopped, Link, "precondition: frames the reconnect takes");
        }

        // A player joins and hosts a room of its own before the join is done, on the same transport. The transport is the
        // room's by the time the join is cancelled or its time runs out.
        [Test]
        public void ARoomHostedOverAJoin_StaysOpen([Values] bool joinWasLinked, [Values] bool throughTheFlow)
        {
            const string address = "127.0.0.1";
            LiteNetLibTransport own = new LiteNetLibTransport(null), silent = new LiteNetLibTransport(null), others = new LiteNetLibTransport(null);
            KlothoConnection join = null, guest = null;
            void Until(Func<bool> done)
            {
                for (var clock = Stopwatch.StartNew(); !done() && clock.ElapsedMilliseconds < 5000; Thread.Sleep(5))
                {
                    if (_host != null) _host.Update(0.005f); else own.PollEvents();
                    silent.PollEvents();
                    guest?.Update();
                }
                Assert.IsTrue(done(), "nothing came of it in 5 s");
            }
            try
            {
                int silentPort = 42800, port = 42850, ended = 0;
                while (joinWasLinked && !silent.Listen(address, silentPort, 4) && silentPort < 42849) silentPort++;
                var flow = new KlothoSessionFlow(new KlothoFlowSetup { Logger = _log, Transport = own, CallbacksFactory = (a, b) => new SessionCallbacks(new Game(), null) });
                var token = throughTheFlow ? flow.BeginConnectAttempt(CancellationToken.None).Token : CancellationToken.None;
                join = KlothoConnection.Connect(own, address, silentPort, _ => { }, _ => ended++, _log);
                token.Register(join.Dispose);
                Until(() => own.IsConnected == joinWasLinked);

                var simulationConfig = new SimulationConfig { Mode = NetworkMode.P2P, TickIntervalMs = 25, MaxRollbackTicks = 50, InputDelayTicks = 4, HardToleranceMs = 0 };
                if (throughTheFlow)
                {
                    while ((_host = flow.StartHostAndListen(simulationConfig, Session(), "match", address, port)) == null && port < 42899) port++;
                    flow.CancelConnect();
                }
                else
                {
                    _host = flow.StartHost(simulationConfig, Session());
                    _host.HostGame("match", 8);
                    while (!own.Listen(address, port, 8) && port < 42899) port++;
                }
                typeof(KlothoConnection).GetField("_connectStartMs", Priv).SetValue(join, 0L);
                join.Update();
                Assert.IsTrue(join.IsCompleted, "precondition: the join is over");
                Assert.AreEqual(throughTheFlow ? 0 : 1, ended, "how often the join failed");

                string answer = null;
                guest = KlothoConnection.Connect(others, address, port, _ => answer = "in", e => answer = e.Message, _log);
                Until(() => answer != null);
                Assert.AreEqual(("in", 2), (answer, _host.NetworkService.PlayerCount), "another player's join, and the players");
            }
            finally
            {
                others.Disconnect();
                silent.Disconnect();
                own.Disconnect();
            }
        }
    }
}
