using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.LiteNetLib;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// The places of a match's spectators. A peer-to-peer host takes SessionConfig.MaxSpectators of them, as a server takes
    /// its MaxSpectatorsPerRoom, and they take none of the players' places. A spectator that is refused learns why, and the
    /// host goes on as if it had not come.
    /// </summary>
    [TestFixture]
    public class SpectatorSeatTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const float FrameTime = 0.025f;

        sealed class Game : ISimulationCallbacks, IViewCallbacks
        {
            public void RegisterSystems(EcsSimulation simulation) { }
            public void OnInitializeWorld(IKlothoEngine engine) { }
            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }
            public void OnPollInput(int playerId, int tick, ICommandSender sender) { }
            public void OnGameStart(IKlothoEngine engine) { }
            public void OnTickExecuted(int tick) { }
            public void OnLateJoinActivated(IKlothoEngine engine) { }
        }

        // One that asked to watch: in the match, or refused.
        sealed class Watcher
        {
            public INetworkTransport Transport;
            public KlothoSession Session;
            public Exception Failure;
            public bool In;
            public Action Told;
            public JoinFailReason? Reason => (Failure as JoinFailedException)?.Reason;
        }

        readonly LogCapture _log = new LogCapture();
        readonly List<Watcher> _watchers = new List<Watcher>();
        readonly List<LiteNetLibTransport> _sockets = new List<LiteNetLibTransport>();
        KlothoSession _host;
        TestTransport _hostTransport;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _watchers.Clear();
            _log.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var watcher in _watchers)
                watcher.Session?.Stop(saveReplay: false);
            _host?.Stop(saveReplay: false);
            _host = null;
            foreach (var socket in _sockets)
                socket.Disconnect();
            _sockets.Clear();
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static SimulationConfig SimulationConfig() => new SimulationConfig { Mode = NetworkMode.P2P, TickIntervalMs = 25, MaxRollbackTicks = 50, InputDelayTicks = 4, HardToleranceMs = 0 };

        static SessionConfig SessionConfig(int maxSpectators, int minPlayers = 1, int maxPlayers = 4) => new SessionConfig
        {
            CountdownDurationMs = 0, MinPlayers = minPlayers, MaxPlayers = maxPlayers, MaxSpectators = maxSpectators, RandomSeed = 77,
        };

        SessionPhase Phase => _host.NetworkService.Phase;
        int Spectators => _host.NetworkService.SpectatorCount;

        // ── In memory ──

        // A host alone in its room.
        void Host(int maxSpectators)
        {
            var transport = _hostTransport = new TestTransport();
            _host = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Transport = transport, SimulationCallbacks = new Game(), SimulationConfig = SimulationConfig(), SessionConfig = SessionConfig(maxSpectators),
            });
            _host.HostGame("match", 4);
            transport.Listen("localhost", 7777, 8);
            Assert.AreEqual(SessionPhase.Synchronized, Phase, "precondition: the host can get ready");
        }

        Watcher Watch(INetworkTransport transport = null, string address = "localhost", int port = 7777)
        {
            var watcher = new Watcher { Transport = transport ?? new TestTransport() };
            _watchers.Add(watcher);
            watcher.Session = KlothoSession.CreateSpectator(new SpectatorSessionSetup
            {
                Logger = _log, Transport = watcher.Transport, HostAddress = address, Port = port,
                CallbacksFactory = (simulationConfig, sessionConfig) => new SpectatorCallbacks(new Game(), null),
            }, onReady: _ => watcher.In = true, onFailed: e =>
            {
                watcher.Failure = e;
                watcher.Told?.Invoke();
            });
            return watcher;
        }

        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                TestTransport.AdvanceFrame();
                _host.Update(FrameTime);
                for (int w = 0; w < _watchers.Count; w++)
                    _watchers[w].Session?.Update(FrameTime);
            }
        }

        void Leave(Watcher watcher)
        {
            watcher.Session.Stop(saveReplay: false);
            _watchers.Remove(watcher);
        }

        void StartAlone()
        {
            _host.SetReady(true);
            Frames(20);
            Assert.AreEqual(SessionPhase.Playing, Phase, "the host's match");
        }

        [Test]
        public void AHost_TakesAsManySpectatorsAsItsConfigSays([Values(0, 1, 3)] int max, [Values] bool playing)
        {
            Host(max);
            if (playing)
                StartAlone();
            for (int i = 0; i < max + 2; i++)
            {
                Watch();
                Frames(5);
            }

            CollectionAssert.AreEqual(Enumerable.Range(0, max + 2).Select(i => i < max), _watchers.Select(w => w.In), "the spectators that are in");
            Assert.AreEqual(max, Spectators);
        }

        [Test]
        public void ASpectatorThatLeaves_GivesItsPlaceToTheNext()
        {
            Host(1);
            var first = Watch();
            Frames(5);
            Leave(first);
            Frames(5);
            var second = Watch();
            Frames(5);

            Assert.IsTrue(first.In && second.In);
            Assert.AreEqual(1, Spectators);
        }

        [Test]
        public void ARefusedSpectator_LearnsThatTheRoomIsFull_AndItsSessionIsOver()
        {
            Host(0);
            var watcher = Watch();
            Frames(5);

            Assert.AreEqual(JoinFailReason.RoomFull, watcher.Reason, $"{watcher.Failure}");
            Assert.IsTrue(watcher.Session.IsStopped);
        }

        [Test]
        public void ARefusedSpectator_CanAskAgainWithItsTransport_AsSoonAsItIsTold()
        {
            Host(0);
            Watcher again = null;
            var watcher = Watch();
            watcher.Told = () => again = Watch(watcher.Transport);
            Frames(10);

            Assert.IsNotNull(again, "precondition: it asked again");
            Assert.AreEqual(JoinFailReason.RoomFull, again.Reason, $"the second answer: {again.Failure}");
            Assert.AreEqual(2, _hostTransport.DisconnectPeerCallCount, "answers of the host");
        }

        [Test]
        public void ASpectatorOfAFullServerRoom_LearnsThatTheRoomIsFull()
        {
            var transport = new TestTransport();
            var server = new ServerNetworkService { MaxSpectatorsPerRoom = 0 };
            server.Initialize(transport, new CommandFactory(), _log);
            server.CreateRoom("match", 4);
            server.Listen("localhost", 7777, 8);
            var watcher = Watch();
            for (int i = 0; i < 5; i++)
            {
                transport.PollEvents();
                server.Update();
                watcher.Session.Update(FrameTime);
            }

            Assert.AreEqual(JoinFailReason.RoomFull, watcher.Reason, $"{watcher.Failure}");
        }

        // Not refused: the link was lost, or the transport did not start.
        [Test]
        public void ASpectatorThatIsNotRefused_LearnsAnotherReason([Values] bool transportStarts)
        {
            Host(1);
            var watcher = Watch(new TestTransport { RefuseConnect = !transportStarts });
            if (transportStarts)
                ((TestTransport)watcher.Transport).LoseLink(DisconnectReason.NetworkFailure);

            Assert.AreEqual(transportStarts ? JoinFailReason.ConnectionLost : JoinFailReason.TransportStartFailed, watcher.Reason, $"{watcher.Failure}");
        }

        public enum Visit { None, Refused, Left, NeverJoined }

        // Nobody else is there: the host gets ready and its match starts.
        [Test]
        public void AHostAlone_CanStillStart_After([Values] Visit visit)
        {
            Host(visit == Visit.Refused ? 0 : 1);
            if (visit == Visit.NeverJoined)
            {
                var stranger = new TestTransport();
                stranger.Connect("localhost", 7777);
                Frames(3);
                stranger.LoseLink(DisconnectReason.NetworkFailure);
            }
            else if (visit != Visit.None)
            {
                var watcher = Watch();
                Frames(5);
                Assert.AreEqual(visit == Visit.Left, watcher.In, "precondition");
                if (visit == Visit.Left)
                    Leave(watcher);
            }
            Frames(5);

            Assert.AreEqual(SessionPhase.Synchronized, Phase);
            StartAlone();
        }

        // A room that was closed stays closed when the last spectator goes.
        [Test]
        public void AHostThatLeftItsRoom_DoesNotGetReadyAgain()
        {
            Host(1);
            Watch();
            Frames(5);
            _host.NetworkService.LeaveRoom();
            _watchers.Clear();
            typeof(KlothoNetworkService).GetMethod("HandlePeerDisconnected", Priv).Invoke(_host.NetworkService, new object[] { 1 });

            Assert.AreNotEqual(SessionPhase.Synchronized, Phase);
        }

        [Test]
        public void ARefusalDuringTheMatch_LeavesTheMatchAlone()
        {
            Host(0);
            StartAlone();
            int tick = _host.Engine.LastVerifiedTick;
            Watch();
            Frames(40);

            Assert.AreEqual(SessionPhase.Playing, Phase);
            Assert.GreaterOrEqual(_host.Engine.LastVerifiedTick, tick + 38, "the host's verified ticks");
        }

        // ── Over LiteNetLib ──

        static int _port = 42610;

        LiteNetLibTransport Socket()
        {
            var socket = new LiteNetLibTransport(null);
            _sockets.Add(socket);
            return socket;
        }

        void Until(Func<bool> done, Action each = null)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && clock.ElapsedMilliseconds < 5000)
            {
                _host.Update(0.005f);
                _sockets[0].PollEvents();
                foreach (var watcher in _watchers)
                    watcher.Session?.Update(0.005f);
                each?.Invoke();
                Thread.Sleep(5);
            }
            Assert.IsTrue(done(), "nothing came of it in 5 s");
        }

        // The spectators come first and take every place there is for them.
        [Test]
        public void AFullHouseOfSpectators_LeavesThePlayersTheirPlaces([Values(0, 2)] int maxSpectators)
        {
            const string address = "127.0.0.1";
            var flow = new KlothoSessionFlow(new KlothoFlowSetup { Logger = _log, Transport = Socket(), CallbacksFactory = (a, b) => new SessionCallbacks(new Game(), new Game()) });
            do
                _host = flow.StartHostAndListen(SimulationConfig(), SessionConfig(maxSpectators, minPlayers: 2, maxPlayers: 2), "match", address, ++_port);
            while (_host == null && _port < 42700);
            for (int i = 0; i <= maxSpectators; i++)
            {
                var watcher = Watch(Socket(), address, _port);
                Until(() => watcher.In || watcher.Failure != null);
            }
            string guest = null;
            var connection = KlothoConnection.Connect(Socket(), address, _port, _ => guest = "in", e => guest = e.Message, _log);
            Until(() => guest != null, () => connection.Update());

            Assert.AreEqual("in", guest, "the guest");
            Assert.AreEqual(maxSpectators, _watchers.Count(w => w.In), "spectators that are in");
            Assert.AreEqual(JoinFailReason.RoomFull, _watchers[maxSpectators].Reason, "the one too many");
            Assert.AreEqual(2, _host.NetworkService.PlayerCount);
        }
    }
}
