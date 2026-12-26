using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// How a server-driven client's reconnect goes from one state to the next, and what a client whose session is made some
    /// time after its connection completed gets. A failure is reported once, a client that leaves stops reconnecting, a link
    /// that comes up after the failure adds no player, a link lost while the client waits for the state is connected again,
    /// and a session made later runs every verified tick the server sent meanwhile without asking for another full state.
    /// </summary>
    [TestFixture]
    public class SdReconnectTransitionTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const long FrameMs = 50;

        sealed class Peer
        {
            public TestTransport Transport;
            public IKlothoNetworkService Service;
            public KlothoEngine Engine;
            public TestSimulation Simulation;
        }

        static FieldInfo ClientField(string name) => typeof(ServerDrivenClientService).GetField(name, Priv);
        static readonly FieldInfo ReconnectStateField = ClientField("_reconnectState");
        static readonly FieldInfo StartTimeField = ClientField("_reconnectStartTimeMs");
        static readonly FieldInfo RequestSentField = ClientField("_reconnectRequestSentTime");
        static readonly FieldInfo TransportTryField = ClientField("_lastTransportReconnectTime");
        static readonly MethodInfo HandleRejectMethod = typeof(ServerDrivenClientService).GetMethod("HandleReconnectReject", Priv);

        LogCapture _log;
        CommandFactory _factory;
        Peer _server, _client;
        readonly List<Peer> _clients = new List<Peer>();
        readonly List<ReconnectRejectReason> _failures = new List<ReconnectRejectReason>();
        int _returns;
        bool _hash;

        [TearDown]
        public void TearDown()
        {
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static SimulationConfig Config(bool server) => new SimulationConfig
        {
            Mode = NetworkMode.ServerDriven,
            TickIntervalMs = 50,
            MaxRollbackTicks = 50,
            UsePrediction = !server,
            InputDelayTicks = 1,
            HardToleranceMs = server ? 200 : 0,
        };

        Peer NewClient(TestTransport transport)
        {
            var peer = new Peer { Transport = transport, Simulation = new TestSimulation { UseDeterministicHash = _hash }, Service = new ServerDrivenClientService() };
            peer.Engine = new KlothoEngine(Config(server: false), new SessionConfig { CountdownDurationMs = 0 });
            return peer;
        }

        void Wire(Peer peer)
        {
            peer.Engine.Initialize(peer.Simulation, peer.Service, _log);
            peer.Engine.SetCommandFactory(_factory);
            if (peer.Service is ServerNetworkService server)
                server.SubscribeEngine(peer.Engine);
            else
                ((ServerDrivenClientService)peer.Service).SubscribeEngine(peer.Engine);
        }

        void AddClient()
        {
            var client = NewClient(new TestTransport());
            client.Service.Initialize(client.Transport, _factory, _log);
            Wire(client);
            client.Service.JoinRoom("test");
            ((ServerDrivenClientService)client.Service).Connect("localhost", 7777);
            _clients.Add(client);
            Pump(12);
        }

        void Start(bool hash = false, bool playing = true)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _factory = new CommandFactory();
            _clients.Clear();
            _failures.Clear();
            _returns = 0;
            _hash = hash;

            _server = new Peer { Transport = new TestTransport(), Simulation = new TestSimulation { UseDeterministicHash = hash }, Service = new ServerNetworkService() };
            _server.Service.Initialize(_server.Transport, _factory, _log);
            _server.Engine = new KlothoEngine(Config(server: true), new SessionConfig { CountdownDurationMs = 0, MinPlayers = 2 });
            Wire(_server);
            _server.Service.CreateRoom("test", 6);
            ((ServerNetworkService)_server.Service).Listen("localhost", 7777, 6);
            AddClient();
            AddClient();
            if (!playing)
                return;
            foreach (var client in _clients)
                client.Service.SetReady(true);
            Pump(24);
            _client = _clients[0];
            Assert.AreEqual(SessionPhase.Playing, _client.Service.Phase, "precondition: the match plays");
            _client.Service.OnReconnected += () => _returns++;
            _client.Service.OnReconnectFailed += r => _failures.Add(r);
            Frames(20);
        }

        void Pump(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                _server.Transport.PollEvents();
                _server.Service.Update();
                foreach (var client in _clients)
                {
                    if (client.Transport.IsConnected)
                        client.Service.Update();
                }
            }
        }

        // One frame of 50 ms; the first client's reconnect clocks move with the frames, and it runs while its link is down too.
        void Frame()
        {
            foreach (var field in new[] { StartTimeField, RequestSentField, TransportTryField })
            {
                long at = (long)field.GetValue(_client.Service);
                if (at > 0)
                    field.SetValue(_client.Service, at - FrameMs);
            }
            TestTransport.AdvanceFrame();
            _server.Transport.PollEvents();
            foreach (var peer in new[] { _server }.Concat(_clients))
            {
                peer.Service.Update();
                if (peer.Service.Phase == SessionPhase.Playing)
                    peer.Engine.Update(FrameMs / 1000f);
            }
        }

        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
                Frame();
        }

        void FramesUntil(Func<bool> done, int atMost, string what)
        {
            for (int i = 0; i < atMost && !done(); i++)
                Frame();
            Assert.IsTrue(done(), $"{what} — {Outcome()}");
        }

        string State() => ReconnectStateField.GetValue(_client.Service).ToString();
        static object Message(byte[] data) => new MessageSerializer().Deserialize(data, data.Length);
        string Outcome() => $"state {State()}, phase {_client.Service.Phase}, returns {_returns}, failures [{string.Join(",", _failures)}], server at {_server.Engine.CurrentTick}, client at {_client.Engine.CurrentTick}/{_client.Engine.LastVerifiedTick}";

        void Cut(DisconnectReason reason) => _client.Transport.LoseLink(reason);

        void ReconnectUpTo(string state)
        {
            // A server that has not read the request leaves the client with the request on its way; a state that is lost, waiting.
            _server.Transport.DropIncoming = (peerId, data) => state == "SendingRequest" && Message(data) is ReconnectRequestMessage;
            _client.Transport.DropIncoming = (peerId, data) => state == "WaitingForFullState" && Message(data) is FullStateResponseMessage;
            Cut(DisconnectReason.NetworkFailure);
            TransportTryField.SetValue(_client.Service, state == "WaitingForTransport" ? long.MaxValue / 4 : 0L);
            FramesUntil(() => State() == state, 60, $"precondition: the client reaches {state}");
        }

        [Test]
        public void ALinkLostBeforeTheState_IsConnectedAgain(
            [Values(DisconnectReason.NetworkFailure, DisconnectReason.RemoteDisconnect, DisconnectReason.LocalDisconnect, DisconnectReason.Unknown)] DisconnectReason reason)
        {
            Start();
            ReconnectUpTo("WaitingForFullState");
            Frames(10);
            _client.Transport.DropIncoming = null;
            Cut(reason);
            FramesUntil(() => _returns > 0, 80, "the client is back within four seconds");
            Frames(100);

            Assert.IsEmpty(_failures, Outcome());
            Assert.AreEqual(SessionPhase.Playing, _client.Service.Phase, Outcome());
            Assert.Less(_server.Engine.CurrentTick - _client.Engine.LastVerifiedTick, 20, $"the client verifies with the server — {Outcome()}");
        }

        [Test]
        public void AConnectionThatIsRefused_IsTriedAgain([Values(1, 2, 5)] int times)
        {
            Start();
            int reconnecting = 0;
            _client.Service.OnReconnecting += () => reconnecting++;
            Cut(DisconnectReason.NetworkFailure);
            for (int i = 0; i < times; i++)
            {
                TransportTryField.SetValue(_client.Service, long.MaxValue / 4);
                Frames(20);
                Assert.AreEqual("WaitingForTransport", State(), $"precondition: the client waits for the connection — {Outcome()}");
                _client.Transport.SimulateDisconnect(DisconnectReason.ConnectionRejected);
                Assert.AreEqual(SessionPhase.Playing, _client.Service.Phase, $"refused {i + 1} times — {Outcome()}");
            }
            TransportTryField.SetValue(_client.Service, 0L);
            FramesUntil(() => _returns > 0, 80, "the client is back within four seconds");
            Frames(100);

            Assert.IsEmpty(_failures, Outcome());
            Assert.AreEqual(1, reconnecting, Outcome());
            Assert.Less(_server.Engine.CurrentTick - _client.Engine.LastVerifiedTick, 20, $"the client verifies with the server — {Outcome()}");
        }

        [Test]
        public void ALinkClosedDuringTheReconnect_LeavesTheMatchPlaying([Values("SendingRequest", "WaitingForFullState")] string at,
            [Values(DisconnectReason.RemoteDisconnect, DisconnectReason.LocalDisconnect, DisconnectReason.Unknown)] DisconnectReason reason, [Values(1, 5)] int times)
        {
            Start();
            int reconnecting = 0;
            _client.Service.OnReconnecting += () => reconnecting++;
            _server.Transport.DropIncoming = (peerId, data) => at == "SendingRequest" && Message(data) is ReconnectRequestMessage;
            _client.Transport.DropIncoming = (peerId, data) => at == "WaitingForFullState" && Message(data) is FullStateResponseMessage;
            Cut(DisconnectReason.NetworkFailure);
            for (int i = 0; i < times; i++)
            {
                FramesUntil(() => State() == at && _client.Transport.IsConnected, 60, $"precondition: the client reaches {at}");
                Frames(2);
                Cut(reason);
                Assert.AreEqual(SessionPhase.Playing, _client.Service.Phase, $"closed {i + 1} times — {Outcome()}");
            }
            _server.Transport.DropIncoming = null;
            _client.Transport.DropIncoming = null;
            FramesUntil(() => _returns > 0, 80, "the client is back within four seconds");
            Frames(100);

            Assert.IsEmpty(_failures, Outcome());
            Assert.AreEqual(1, reconnecting, Outcome());
            Assert.Less(_server.Engine.CurrentTick - _client.Engine.LastVerifiedTick, 20, $"the client verifies with the server — {Outcome()}");
        }

        [Test]
        public void AServerThatClosesEveryLink_FailsTheReconnectAtTheTimeLimit()
        {
            Start();
            int reconnecting = 0, closed = 0;
            bool asked = false;
            _client.Service.OnReconnecting += () => reconnecting++;
            _server.Transport.DropIncoming = (peerId, data) => Message(data) is ReconnectRequestMessage && (asked = true);
            Cut(DisconnectReason.NetworkFailure);
            for (int i = 0; i < 1300; i++)
            {
                Frame();
                if (!asked)
                    continue;
                asked = false;
                closed++;
                Cut(DisconnectReason.RemoteDisconnect);
            }

            Assert.Greater(closed, 5, $"precondition: the server closed the links — {Outcome()}");
            Assert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, _failures, Outcome());
            Assert.AreEqual(1, reconnecting, Outcome());
            Assert.AreEqual(SessionPhase.Disconnected, _client.Service.Phase, Outcome());
        }

        void Fail(ReconnectRejectReason reason)
        {
            Cut(DisconnectReason.NetworkFailure);
            TransportTryField.SetValue(_client.Service, long.MaxValue / 4);
            Frame();
            if (reason == ReconnectRejectReason.TimedOut)
                StartTimeField.SetValue(_client.Service, 0L);
            else
                HandleRejectMethod.Invoke(_client.Service, new object[] { new ReconnectRejectMessage { Reason = (byte)reason } });
            FramesUntil(() => _failures.Count > 0, 10, "precondition: the reconnect fails");
        }

        [Test]
        public void AFailure_IsReportedOnce([Values(ReconnectRejectReason.TimedOut, ReconnectRejectReason.InvalidPlayer)] ReconnectRejectReason reason)
        {
            Start();
            Fail(reason);
            StartTimeField.SetValue(_client.Service, 0L);
            Frames(100);

            Assert.AreEqual(new[] { reason }, _failures, Outcome());
        }

        [Test]
        public void ARejectionThatComesAfterTheFailure_IsNotReported()
        {
            Start();
            ClientField("_reconnectToken").SetValue(_client.Service, -1L);
            _client.Transport.LinkLatencyFrames = 4;
            ReconnectUpTo("SendingRequest");
            int rejected = 0;
            _server.Transport.DropIncoming = null;
            _client.Transport.DropIncoming = (peerId, data) =>
            {
                if (Message(data) is ReconnectRejectMessage)
                    rejected++;
                return false;
            };
            RequestSentField.SetValue(_client.Service, 1L);
            Frame();
            StartTimeField.SetValue(_client.Service, 0L);
            Frames(50);

            Assert.AreEqual(1, rejected, $"precondition: the server rejects the request — {Outcome()}");
            Assert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, _failures, Outcome());
        }

        [Test]
        public void AClientThatLeaves_StopsReconnecting([Values("WaitingForTransport", "SendingRequest", "WaitingForFullState")] string state)
        {
            Start();
            ReconnectUpTo(state);
            _client.Service.LeaveRoom();
            if (_client.Transport.IsConnected)
                _client.Transport.Disconnect();
            int sent = _client.Transport.SendCallCount;
            TransportTryField.SetValue(_client.Service, 0L);
            Frames(150);

            Assert.IsFalse(_client.Transport.IsConnected, $"the client does not connect to the room it left — {Outcome()}");
            Assert.AreEqual(sent, _client.Transport.SendCallCount, Outcome());
            Assert.AreEqual("None", State(), Outcome());
        }

        [Test]
        public void ALinkThatComesUpAfterTheFailure_AddsNoPlayer(
            [Values(ReconnectRejectReason.TimedOut, ReconnectRejectReason.InvalidPlayer)] ReconnectRejectReason reason, [Values(false, true)] bool joinsAgain)
        {
            Start();
            Fail(reason);
            int players = _server.Service.PlayerCount;
            if (joinsAgain)
                _client.Service.JoinRoom("test");
            _client.Transport.Connect("localhost", 7777);
            Frames(100);

            Assert.AreEqual(players + (joinsAgain ? 1 : 0), _server.Service.PlayerCount, Outcome());
        }

        [Test]
        public void AClientThatJoinsAgainAfterTheFailure_JoinsOverANewLinkToo([Values(ReconnectRejectReason.TimedOut, ReconnectRejectReason.InvalidPlayer)] ReconnectRejectReason reason)
        {
            Start();
            Fail(reason);
            int joins = 0;
            _server.Transport.DropIncoming = (peerId, data) =>
            {
                if (Message(data) is PlayerJoinMessage)
                    joins++;
                return false;
            };
            _client.Service.JoinRoom("test");
            _client.Transport.Connect("localhost", 7777);
            Frames(20);
            Assert.AreEqual(1, joins, $"precondition: the client joins — {Outcome()}");

            Cut(DisconnectReason.RemoteDisconnect);
            _client.Transport.Connect("localhost", 7777);
            Frames(20);

            Assert.AreEqual(2, joins, $"the client joins over the new link — {Outcome()}");
        }

        [Test]
        public void ASessionMadeLater_RunsTheTicksThatCameMeanwhile([Values(false, true)] bool cold, [Values(1, 20, 60)] int gap, [Values(false, true)] bool driverPollsFirst)
        {
            Start(hash: true);
            var transport = new TestTransport();
            ConnectionResult completed = null;
            KlothoConnection connection;
            if (cold)
            {
                var credentials = new PersistedReconnectCredentials
                {
                    RemoteAddress = "localhost",
                    RemotePort = 7777,
                    SessionMagic = (long)ClientField("_sessionMagic").GetValue(_client.Service),
                    ReconnectToken = (long)ClientField("_reconnectToken").GetValue(_client.Service),
                    LocalPlayerId = _client.Service.LocalPlayerId,
                    ReconnectTimeoutMs = 60000,
                    RoomId = -1,
                };
                _clients.Remove(_client);
                _server.Transport.DisconnectPeer(_client.Transport.LocalPeerId);
                Frames(5);
                connection = KlothoConnection.Reconnect(transport, credentials, r => completed = r, e => Assert.Fail(e.Message), _log);
            }
            else
                connection = KlothoConnection.Connect(transport, "localhost", 7777, r => completed = r, e => Assert.Fail(e.Message), _log);
            for (int i = 0; i < 100 && completed == null; i++)
            {
                Frame();
                connection.Update();
            }
            Assert.IsNotNull(completed, "precondition: the connection completed");
            int early = 0;
            void Count(int peerId, byte[] data, int length) => early++;
            transport.OnDataReceived += Count;
            for (int i = 0; i < gap; i++)
            {
                Frame();
                transport.PollEvents();
            }
            transport.OnDataReceived -= Count;
            Assert.Greater(early, 0, "precondition: messages came before the session was made");

            var peer = NewClient(transport);
            var service = (ServerDrivenClientService)peer.Service;
            service.InitializeFromConnection(completed, _factory, _log);
            if (cold)
                service.SeedReconnectPlayers(completed.ReconnectPayload);
            else
                service.SeedLateJoinPlayers(completed.LateJoinPayload);
            Wire(peer);
            if (cold)
                peer.Engine.SeedReconnectFullState(completed.ReconnectPayload);
            else
                peer.Engine.SeedLateJoinFullState(completed.LateJoinPayload);
            peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            int resyncs = 0, requests = 0;
            peer.Engine.OnResyncCompleted += t => resyncs++;
            ((ServerNetworkService)_server.Service).OnFullStateRequested += (p, t) => requests++;
            if (driverPollsFirst)
            {
                Frame();
                transport.PollEvents();
            }
            _clients.Add(peer);
            Frames(200);

            string outcome = $"server at {_server.Engine.CurrentTick}, client at {peer.Engine.CurrentTick}/{peer.Engine.LastVerifiedTick}, resyncs {resyncs}, requests {requests}, before the session {early}";
            Assert.AreEqual(0, requests, outcome);
            Assert.AreEqual(0, resyncs, outcome);
            Assert.IsFalse(_log.Entries.Any(e => e.Message.Contains("Command lookup mismatch") || e.Message.Contains("Determinism failure")), outcome);
            Assert.Less(_server.Engine.CurrentTick - peer.Engine.LastVerifiedTick, 20, outcome);
        }

        // The match has not started: a player's connection completes, and two more clients join before its session is made.
        ServerDrivenClientService AServiceWhoseRoomGrewMeanwhile(out TestTransport transport)
        {
            Start(playing: false);
            transport = new TestTransport();
            ConnectionResult completed = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, r => completed = r, e => Assert.Fail(e.Message), _log);
            for (int i = 0; i < 60 && completed == null; i++)
            {
                Pump(1);
                connection.Update();
            }
            Assert.IsNotNull(completed, "precondition: the connection completed");
            Assert.AreEqual(JoinKind.Normal, completed.Kind, "precondition: the match has not started");
            AddClient();
            AddClient();
            transport.PollEvents();
            var service = new ServerDrivenClientService();
            service.InitializeFromConnection(completed, _factory, _log);
            return service;
        }

        [Test]
        public void ARoomThatGrewBeforeTheSession_IsTheSameToTheNewPlayer([Values(false, true)] bool oneLeavesBeforeTheFirstUpdate)
        {
            var service = AServiceWhoseRoomGrewMeanwhile(out var transport);
            if (oneLeavesBeforeTheFirstUpdate)
            {
                var last = _clients[_clients.Count - 1];
                last.Transport.Disconnect();
                _clients.Remove(last);
                Pump(2);
                transport.PollEvents();
            }
            for (int i = 0; i < 12; i++)
            {
                Pump(1);
                service.Update();
            }

            CollectionAssert.AreEquivalent(_server.Service.Players.Select(p => p.PlayerId), service.Players.Select(p => p.PlayerId));
        }

        [Test]
        public void ASessionThatLeavesOnAKeptMessage_GetsNoMore([Values(false, true)] bool aNewMessageComesFirst)
        {
            var service = AServiceWhoseRoomGrewMeanwhile(out var transport);
            int heard = 0;
            service.OnPlayerCountChanged += count =>
            {
                if (heard++ == 0)
                    service.LeaveRoom();
            };
            int newer = 0;
            transport.OnDataReceived += (peerId, data, length) => newer++;
            if (aNewMessageComesFirst)
            {
                AddClient();
                transport.PollEvents();
                Assert.Greater(newer, 0, "precondition: a new message came first");
            }
            service.Update();

            Assert.Greater(heard, 0, "precondition: the session heard of a player");
            Assert.AreEqual(0, service.Players.Count, "the players of a session that left");
        }
    }
}
