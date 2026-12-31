using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Tests.Network;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// Server-driven reconnect is taken only from the player it names: a reconnect request carries the reconnect
    /// token the server gave that player's connection, and a request without it is refused as an invalid player
    /// whatever state the named slot is in — connected, disconnected, timed out, bound to a device, or absent.
    /// A server and real clients over TestTransport; a hostile request comes from a new connection that knows the
    /// session magic, which every player in the room has.
    /// </summary>
    [TestFixture]
    public class SdReconnectTokenTests
    {
        private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        private sealed class Client
        {
            public TestTransport Transport;
            public ServerDrivenClientService Service;
            public KlothoEngine Engine;
            public InMemoryReconnectCredentialsStore Store;
            // Every message this client's transport delivered, from before it connected.
            public readonly List<byte[]> Received = new List<byte[]>();
            public int PlayerId => Service.LocalPlayerId;
        }

        private sealed class FixedDeviceId : IDeviceIdProvider
        {
            private readonly string _id;
            public FixedDeviceId(string id) { _id = id; }
            public string GetDeviceId() => _id;
        }

        private LogCapture _log;
        private CommandFactory _commandFactory;
        private TestTransport _serverTransport;
        private ServerNetworkService _server;
        private KlothoEngine _serverEngine;
        private readonly List<Client> _clients = new List<Client>();

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _commandFactory = new CommandFactory();
            _clients.Clear();
        }

        [TearDown]
        public void TearDown() => TestTransport.Reset();

        // ── fixture ──

        private void CreateServer(int maxPlayers = 4)
        {
            _serverTransport = new TestTransport();
            _server = new ServerNetworkService();
            _server.Initialize(_serverTransport, _commandFactory, _log);
            _serverEngine = new KlothoEngine(
                new SimulationConfig
                {
                    Mode = NetworkMode.ServerDriven,
                    TickIntervalMs = 50,
                    MaxRollbackTicks = 50,
                    UsePrediction = false,
                    InputDelayTicks = 1,
                    HardToleranceMs = 200,
                },
                new SessionConfig { CountdownDurationMs = 0, MinPlayers = 2 });
            _serverEngine.Initialize(new TestSimulation(), _server, _log);
            _serverEngine.SetCommandFactory(_commandFactory);
            _server.SubscribeEngine(_serverEngine);
            _server.CreateRoom("test", maxPlayers);
            _server.Listen("localhost", 7777, maxPlayers);
        }

        private Client AddClient(string deviceId = null)
        {
            var client = new Client
            {
                Transport = new TestTransport(),
                Service = new ServerDrivenClientService(),
                Store = new InMemoryReconnectCredentialsStore(),
            };
            client.Transport.OnDataReceived += (peerId, data, length) =>
            {
                var copy = new byte[length];
                Array.Copy(data, copy, length);
                client.Received.Add(copy);
            };
            client.Service.Initialize(client.Transport, _commandFactory, _log);
            client.Service.SetReconnectCredentialsStore(client.Store, "1.0",
                deviceId == null ? null : new FixedDeviceId(deviceId));
            client.Engine = new KlothoEngine(
                new SimulationConfig
                {
                    Mode = NetworkMode.ServerDriven,
                    TickIntervalMs = 50,
                    MaxRollbackTicks = 50,
                    UsePrediction = true,
                    InputDelayTicks = 1,
                    HardToleranceMs = 0,
                },
                new SessionConfig { CountdownDurationMs = 0 });
            client.Engine.Initialize(new TestSimulation(), client.Service, _log);
            client.Engine.SetCommandFactory(_commandFactory);
            client.Service.SubscribeEngine(client.Engine);
            client.Service.JoinRoom("test");
            client.Service.Connect("localhost", 7777);
            _clients.Add(client);
            Pump();
            return client;
        }

        private void ServerUpdate()
        {
            _serverTransport.PollEvents();
            _server.Update();
        }

        private void Pump(int rounds = 12)
        {
            for (int i = 0; i < rounds; i++)
            {
                ServerUpdate();
                foreach (var client in _clients)
                    if (client.Transport.IsConnected)
                        client.Service.Update();
            }
        }

        private void Tick(int count = 1)
        {
            for (int n = 0; n < count; n++)
            {
                ServerUpdate();
                if (_server.Phase == SessionPhase.Playing)
                    _serverEngine.Update(0.05f);
                foreach (var client in _clients)
                {
                    if (!client.Transport.IsConnected) continue;
                    client.Service.Update();
                    if (client.Service.Phase == SessionPhase.Playing)
                        client.Engine.Update(0.05f);
                }
            }
        }

        private void StartPlaying()
        {
            foreach (var client in _clients)
                client.Service.SetReady(true);
            Pump();
            Pump();
            Assert.AreEqual(SessionPhase.Playing, _server.Phase, "precondition: the server is Playing");
            foreach (var client in _clients)
                Assert.AreEqual(SessionPhase.Playing, client.Service.Phase, "precondition: every client is Playing");
            Tick(5);
        }

        // The server loses the client's connection; the client arms its in-session reconnect and is not updated
        // again until the test resumes it.
        private void Drop(Client client)
        {
            int before = _server.DisconnectedPlayerCount;
            _serverTransport.DisconnectPeer(client.Transport.LocalPeerId);
            ServerUpdate();
            Assert.AreEqual(before + 1, _server.DisconnectedPlayerCount, "precondition: the server holds the dropped player's slot");
        }

        // Resumes a dropped client's in-session reconnect and runs the session until it has had time to finish.
        // The client's interval between transport reconnect attempts is taken as already passed.
        private void ResumeReconnect(Client client)
        {
            typeof(ServerDrivenClientService).GetField("_lastTransportReconnectTime", Priv).SetValue(client.Service, 0L);
            client.Service.Update();
            Tick(12);
        }

        private long Magic => (long)typeof(ServerNetworkService).GetField("_sessionMagic", Priv).GetValue(_server);

        // The token a client was given when it joined.
        private static long Token(Client client)
            => (long)typeof(ServerDrivenClientService).GetField("_reconnectToken", Priv).GetValue(client.Service);

        // The token the server takes for a player; 0 when it holds none.
        private long ServerToken(int playerId)
        {
            var tokens = (Dictionary<int, long>)typeof(ServerNetworkService).GetField("_reconnectTokens", Priv).GetValue(_server);
            return tokens.TryGetValue(playerId, out long token) ? token : 0;
        }

        private Dictionary<int, int> PeerToPlayer
            => (Dictionary<int, int>)typeof(ServerNetworkService).GetField("_peerToPlayer", Priv).GetValue(_server);

        private DisconnectedPlayerInfo Slot(int playerId)
        {
            var pool = (DisconnectedPlayerInfo[])typeof(ServerNetworkService).GetField("_disconnectedPlayerPool", Priv).GetValue(_server);
            foreach (var info in pool)
                if (info.IsActive && info.PlayerId == playerId)
                    return info;
            return null;
        }

        // The slot was disconnected longer ago than the reconnect window.
        private void ExpireSlot(int playerId)
        {
            Slot(playerId).DisconnectTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 120_000;
        }

        private IPlayerInfo ServerPlayer(int playerId)
        {
            foreach (var player in _server.Players)
                if (player.PlayerId == playerId)
                    return player;
            return null;
        }

        private static List<INetworkMessage> Drain(TestTransport transport)
        {
            var received = new List<INetworkMessage>();
            // A serializer per message: a serializer hands back one cached instance per message type.
            Action<int, byte[], int> handler = (peer, data, length) =>
            {
                var message = new MessageSerializer().Deserialize(data, length);
                if (message != null)
                    received.Add(message);
            };
            transport.OnDataReceived += handler;
            transport.PollEvents();
            transport.OnDataReceived -= handler;
            return received;
        }

        // A new connection presents a reconnect request. processOnly polls the server's transport without running
        // its update, so the request is handled before the server's periodic timeout check of that frame.
        private (TestTransport Transport, List<INetworkMessage> Replies) Request(ReconnectRequestMessage request, bool processOnly = false)
        {
            var transport = new TestTransport();
            transport.Connect("localhost", 7777);
            transport.Send(0, new MessageSerializer().Serialize(request), DeliveryMethod.ReliableOrdered);
            if (processOnly)
                _serverTransport.PollEvents();
            else
                ServerUpdate();
            return (transport, Drain(transport));
        }

        private (TestTransport Transport, List<INetworkMessage> Replies) RequestWithoutToken(int playerId, string deviceId = "", bool processOnly = false)
            => Request(new ReconnectRequestMessage { SessionMagic = Magic, PlayerId = playerId, DeviceId = deviceId }, processOnly);

        private (TestTransport Transport, List<INetworkMessage> Replies) RequestWithToken(int playerId, long token)
            => Request(new ReconnectRequestMessage { SessionMagic = Magic, PlayerId = playerId, DeviceId = "", ReconnectToken = token });

        private static void AssertAccepted(List<INetworkMessage> replies, int playerId, string what)
        {
            ReconnectAcceptMessage accept = null;
            foreach (var message in replies)
            {
                if (message is ReconnectRejectMessage reject)
                    Assert.Fail($"{what}: refused as {(ReconnectRejectReason)reject.Reason}");
                if (message is ReconnectAcceptMessage a)
                    accept = a;
            }
            Assert.IsNotNull(accept, $"{what}: no accept came back");
            Assert.AreEqual(playerId, accept.PlayerId, $"{what}: accepted as another player");
        }

        private static Queue<(int peerId, byte[] data)> Incoming(TestTransport transport)
            => (Queue<(int peerId, byte[] data)>)typeof(TestTransport).GetField("_incomingMessages", Priv).GetValue(transport);

        // Removes the queued messages of one type from what the transport has not delivered yet; returns how many.
        private static int LoseIncoming<T>(TestTransport transport)
        {
            var queue = Incoming(transport);
            var kept = new Queue<(int peerId, byte[] data)>();
            int lost = 0;
            while (queue.Count > 0)
            {
                var item = queue.Dequeue();
                if (new MessageSerializer().Deserialize(item.data, item.data.Length) is T)
                    lost++;
                else
                    kept.Enqueue(item);
            }
            while (kept.Count > 0)
                queue.Enqueue(kept.Dequeue());
            return lost;
        }

        private static bool Contains(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= haystack.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j])
                    j++;
                if (j == needle.Length)
                    return true;
            }
            return false;
        }

        private static bool AnyContains(List<byte[]> received, long token)
        {
            var bytes = BitConverter.GetBytes(token);
            foreach (var data in received)
                if (Contains(data, bytes))
                    return true;
            return false;
        }

        private static void AssertRefusedAsInvalidPlayer(List<INetworkMessage> replies, string what)
        {
            ReconnectRejectMessage reject = null;
            foreach (var message in replies)
            {
                Assert.IsFalse(message is ReconnectAcceptMessage, $"{what}: the request was accepted");
                if (message is ReconnectRejectMessage r)
                    reject = r;
            }
            Assert.IsNotNull(reject, $"{what}: no reject came back");
            Assert.AreEqual((byte)ReconnectRejectReason.InvalidPlayer, reject.Reason,
                $"{what}: refused as {(ReconnectRejectReason)reject.Reason}, not as an invalid player");
        }

        // ── T1: the issue ──

        [Test]
        public void AnotherConnectionWithTheMagic_CannotTakeADisconnectedPlayersSlot()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            int bId = b.PlayerId;
            Drop(b);

            var hostile = RequestWithoutToken(bId);

            AssertRefusedAsInvalidPlayer(hostile.Replies, "a request for B without B's token");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "B's slot is still waiting for B");
            Assert.IsFalse(PeerToPlayer.ContainsKey(hostile.Transport.LocalPeerId), "the hostile connection is bound to no player");
            Assert.AreEqual(PlayerConnectionState.Disconnected, ServerPlayer(bId).ConnectionState);

            ResumeReconnect(b);

            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "B itself reconnects");
            Assert.AreEqual(PlayerConnectionState.Connected, ServerPlayer(bId).ConnectionState);
            Assert.AreEqual(SessionPhase.Playing, b.Service.Phase);
        }

        // ── T5: a request without the player's token gets the same answer whatever the slot's state ──

        private (Client A, Client B, Client C, Client D) FourPlaying()
        {
            CreateServer(maxPlayers: 4);
            var a = AddClient();
            var b = AddClient();
            var c = AddClient();
            var d = AddClient(deviceId: "device-D");
            StartPlaying();
            return (a, b, c, d);
        }

        [Test]
        public void WithoutTheToken_AConnectedPlayer_IsRefusedAsInvalidPlayer()
        {
            var (a, _, _, _) = FourPlaying();

            var reply = RequestWithoutToken(a.PlayerId);

            AssertRefusedAsInvalidPlayer(reply.Replies, "connected A");
            Assert.AreEqual(PlayerConnectionState.Connected, ServerPlayer(a.PlayerId).ConnectionState);
        }

        [Test]
        public void WithoutTheToken_ADisconnectedPlayer_IsRefusedAsInvalidPlayer()
        {
            var (_, b, _, _) = FourPlaying();
            Drop(b);

            var reply = RequestWithoutToken(b.PlayerId);

            AssertRefusedAsInvalidPlayer(reply.Replies, "disconnected B");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount);
            Assert.IsNotNull(Slot(b.PlayerId), "B's slot is untouched");
        }

        [Test]
        public void WithoutTheToken_ATimedOutPlayer_IsRefusedAsInvalidPlayer_AndTheTimeoutStillRemovesIt()
        {
            var (_, _, c, _) = FourPlaying();
            int cId = c.PlayerId;
            Drop(c);
            ExpireSlot(cId);

            var reply = RequestWithoutToken(cId, processOnly: true);

            AssertRefusedAsInvalidPlayer(reply.Replies, "timed-out C");
            Assert.IsNotNull(Slot(cId), "the request does not run the timeout on C's slot");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount);

            ServerUpdate();

            Assert.IsNull(ServerPlayer(cId), "the server's timeout check removes C");
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);
        }

        [Test]
        public void WithoutTheToken_ADeviceBoundPlayer_IsRefusedAsInvalidPlayer()
        {
            var (_, _, _, d) = FourPlaying();
            Drop(d);
            Assert.AreEqual("device-D", Slot(d.PlayerId).DeviceId, "precondition: D's slot is bound to its device");

            var reply = RequestWithoutToken(d.PlayerId);

            AssertRefusedAsInvalidPlayer(reply.Replies, "device-bound D");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount);
        }

        [Test]
        public void WithoutTheToken_APlayerThatIsNotInTheRoom_IsRefusedAsInvalidPlayer()
        {
            FourPlaying();

            var reply = RequestWithoutToken(99);

            AssertRefusedAsInvalidPlayer(reply.Replies, "player 99");
        }

        // An empty slot of the disconnected-player pool has player id 0, which no server-driven player has.
        [Test]
        public void PlayerZero_WithNobodyDisconnected_IsRefusedAsInvalidPlayer_AndCountsNothing()
        {
            FourPlaying();

            var reply = RequestWithoutToken(0);

            AssertRefusedAsInvalidPlayer(reply.Replies, "player 0");
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);
        }

        [Test]
        public void PlayerZero_DoesNotKeepADisconnectedPlayerInTheRoomPastItsTimeout()
        {
            var (_, b, _, _) = FourPlaying();
            int bId = b.PlayerId;
            Drop(b);

            var reply = RequestWithoutToken(0);

            AssertRefusedAsInvalidPlayer(reply.Replies, "player 0");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "B's slot is still counted");

            ExpireSlot(bId);
            ServerUpdate();

            Assert.IsNull(ServerPlayer(bId), "the server's timeout check removes B");
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);
        }

        // ── a player past its reconnect window ──

        private static void AssertRefusedAsTimedOut(List<INetworkMessage> replies, string what)
        {
            ReconnectRejectMessage reject = null;
            foreach (var message in replies)
            {
                Assert.IsFalse(message is ReconnectAcceptMessage, $"{what}: the request was accepted");
                if (message is ReconnectRejectMessage r)
                    reject = r;
            }
            Assert.IsNotNull(reject, $"{what}: no reject came back");
            Assert.AreEqual((byte)ReconnectRejectReason.TimedOut, reject.Reason,
                $"{what}: refused as {(ReconnectRejectReason)reject.Reason}, not as timed out");
        }

        // The player's own request, with its token, reaches the server in the frame its window ran out, ahead of
        // that frame's timeout check. It is refused as timed out, and the player leaves the room in that frame as
        // it does when no request comes.
        [TestCase(true)]
        [TestCase(false)]
        public void APlayerPastItsWindow_LeavesTheRoomInThatFrame_WhetherOrNotItsOwnRequestComesFirst(bool ownRequest)
        {
            var (a, _, c, _) = FourPlaying();
            int cId = c.PlayerId;
            long token = Token(c);
            Drop(c);
            ExpireSlot(cId);
            int left = 0;
            _server.OnPlayerLeft += player => { if (player.PlayerId == cId) left++; };

            if (ownRequest)
                AssertRefusedAsTimedOut(RequestWithToken(cId, token).Replies, "C's own request past its window");
            else
                ServerUpdate();

            Assert.IsNull(ServerPlayer(cId), "C leaves the room in that frame");
            Assert.AreEqual(1, left, "the server reports C's leave once");
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);
            Assert.AreEqual(3, _server.PlayerCount);

            Tick(5);

            foreach (var player in a.Service.Players)
                Assert.AreNotEqual(cId, player.PlayerId, "A no longer lists C");
            Assert.AreEqual(1, left);
        }

        // An empty slot of the disconnected-player pool has player id 0; looking a player up never returns one.
        [Test]
        public void LookingUpADisconnectedPlayer_NeverReturnsAnEmptySlot()
        {
            var (_, b, _, _) = FourPlaying();
            var find = typeof(ServerNetworkService).GetMethod("FindDisconnectedInfo", Priv);
            Assert.IsNotNull(find, "ServerNetworkService.FindDisconnectedInfo not found");

            Assert.IsNull(find.Invoke(_server, new object[] { 0 }), "player 0 with nobody disconnected");

            Drop(b);

            Assert.IsNull(find.Invoke(_server, new object[] { 0 }), "player 0 with B disconnected");
            Assert.AreSame(Slot(b.PlayerId), find.Invoke(_server, new object[] { b.PlayerId }), "B's own slot");
        }

        // ── T2: another player's token ──

        [Test]
        public void AnotherPlayersToken_DoesNotReconnectADisconnectedPlayer()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            var c = AddClient();
            StartPlaying();
            int bId = b.PlayerId;
            Assert.AreNotEqual(0L, Token(c), "precondition: C was given a token at join");
            Assert.AreNotEqual(Token(b), Token(c), "precondition: each player has its own token");
            Drop(b);

            var hostile = RequestWithToken(bId, Token(c));

            AssertRefusedAsInvalidPlayer(hostile.Replies, "a request for B with C's token");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "B's slot is still waiting for B");
            Assert.IsFalse(PeerToPlayer.ContainsKey(hostile.Transport.LocalPeerId), "the hostile connection is bound to no player");

            ResumeReconnect(b);

            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "B itself reconnects");
            Assert.AreEqual(PlayerConnectionState.Connected, ServerPlayer(bId).ConnectionState);
        }

        // ── T4: the token stays the same for the whole match ──

        [Test]
        public void AfterAnHonestReconnect_TheTokenGivenAtJoinReconnectsAgain()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            int bId = b.PlayerId;
            long token = Token(b);
            Assert.AreNotEqual(0L, token, "precondition: B was given a token at join");

            Drop(b);
            ResumeReconnect(b);
            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "precondition: B's first reconnect is taken");

            Drop(b);
            ResumeReconnect(b);

            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "B's second reconnect is taken");
            Assert.AreEqual(PlayerConnectionState.Connected, ServerPlayer(bId).ConnectionState);
            Assert.AreEqual(SessionPhase.Playing, b.Service.Phase);
            Assert.AreEqual(token, Token(b), "B still holds the token it was given at join");
            Assert.AreEqual(token, ServerToken(bId), "the server still takes the token B was given at join");
        }

        // ── T5 ⑥: a request with the right token for a player that is connected ──

        [Test]
        public void WithItsOwnToken_AConnectedPlayer_IsRefusedAsInvalidPlayer()
        {
            var (a, _, _, _) = FourPlaying();
            int aPeer = -1;
            foreach (var kvp in PeerToPlayer)
                if (kvp.Value == a.PlayerId)
                    aPeer = kvp.Key;

            var reply = RequestWithToken(a.PlayerId, Token(a));

            AssertRefusedAsInvalidPlayer(reply.Replies, "connected A with A's token");
            Assert.AreEqual(PlayerConnectionState.Connected, ServerPlayer(a.PlayerId).ConnectionState);
            Assert.IsFalse(PeerToPlayer.ContainsKey(reply.Transport.LocalPeerId), "the new connection is bound to no player");
            Assert.AreEqual(a.PlayerId, PeerToPlayer[aPeer], "A's own connection is still A");
            Assert.IsTrue(a.Transport.IsConnected);
        }

        // ── T6: a player id given again before the match ──

        [Test]
        public void TheTokenOfAPlayerWhoLeftBeforeTheMatch_DoesNotReconnectTheNextPlayerGivenItsId()
        {
            CreateServer();
            var x = AddClient();
            int xId = x.PlayerId;
            long xToken = Token(x);
            x.Transport.Disconnect();
            _clients.Remove(x);
            Pump();
            var y = AddClient();
            AddClient();
            Assert.AreEqual(xId, y.PlayerId, "precondition: the next player is given the id X had");
            Assert.AreNotEqual(xToken, Token(y), "precondition: the next player is given its own token");
            StartPlaying();
            Drop(y);

            var stale = RequestWithToken(y.PlayerId, xToken);

            AssertRefusedAsInvalidPlayer(stale.Replies, "a request with the token X was given");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "Y's slot is still waiting for Y");

            ResumeReconnect(y);

            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "Y itself reconnects");
            Assert.AreEqual(PlayerConnectionState.Connected, ServerPlayer(y.PlayerId).ConnectionState);
        }

        // ── T7: an in-session reconnect ──

        [Test]
        public void AnInSessionReconnect_KeepsTheTokenAndTheSavedCredentials()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            int bId = b.PlayerId;
            long token = Token(b);
            Assert.AreNotEqual(0L, token, "precondition: B was given a token at join");
            Assert.IsNotNull(b.Store.Load(), "precondition: B saved its credentials when the match started");
            Assert.AreEqual(token, b.Store.Load().ReconnectToken, "the saved credentials carry B's token");
            ReconnectRejectReason? failed = null;
            b.Service.OnReconnectFailed += reason => failed = reason;

            Drop(b);
            ResumeReconnect(b);

            Assert.IsNull(failed, "B's reconnect did not fail");
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);
            Assert.AreEqual(SessionPhase.Playing, b.Service.Phase);
            Assert.AreEqual(token, Token(b));
            Assert.AreEqual(token, b.Store.Load().ReconnectToken, "the saved credentials still carry B's token");
            Assert.AreEqual(token, ServerToken(bId));
        }

        // ── Code of the game that throws ──

        private sealed class ADeviceIdThatThrows : IDeviceIdProvider
        {
            public string GetDeviceId() => throw new InvalidOperationException("the device id");
        }

        [Test]
        public void AGameThatThrowsInOnReconnected_StillGetsTheState()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            StartPlaying();
            int states = 0;
            b.Service.OnServerFullStateReceived += (tick, data, hash) => states++;
            b.Service.OnReconnected += () => throw new InvalidOperationException("the game");
            Drop(b);
            ResumeReconnect(b);

            Assert.AreEqual((SessionPhase.Playing, 1), (b.Service.Phase, states), "the phase, and the states its engine got");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "An OnReconnected subscriber threw"), "the log tells of it");
        }

        [Test]
        public void AStoreThatThrowsInSave_DoesNotKeepAPlayerOutOfTheMatch([Values] bool afterACountdown)
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            b.Store.Throws = true;
            int starts = 0;
            b.Service.OnGameStart += () => starts++;
            if (afterACountdown)
            {
                typeof(ServerDrivenClientService).GetField("_sharedClock", Priv).SetValue(b.Service, new SharedTimeClock(1, 0));
                typeof(ServerDrivenClientService).GetField("_gameStartTime", Priv).SetValue(b.Service, 0L);
                typeof(ServerDrivenClientService).GetProperty("Phase").SetValue(b.Service, SessionPhase.Countdown);
                b.Service.Update();
                Assert.AreEqual(SessionPhase.Playing, b.Service.Phase);
            }
            else
                StartPlaying();

            Assert.AreEqual(1, starts, "times the match started for it");
            Assert.IsNull(b.Store.Load(), "precondition: the store holds nothing");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "credentials were not saved"), "the log tells of it");
        }

        [Test]
        public void AStoreThatThrowsInSave_DoesNotKeepAPlayerFromComingBack([Values] bool inItsDeviceId)
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            StartPlaying();
            var saved = b.Store.Load();
            Drop(b);
            var restarted = ColdReconnect(saved, new TestTransport());
            Assert.IsNotNull(restarted.Result, "precondition: the server takes the player back");
            var service = new ServerDrivenClientService();
            service.SetReconnectCredentialsStore(new InMemoryReconnectCredentialsStore { Throws = !inItsDeviceId }, "1.0", inItsDeviceId ? new ADeviceIdThatThrows() : null);
            service.InitializeFromConnection(restarted.Result, _commandFactory, _log);
            service.SeedReconnectPlayers(restarted.Result.ReconnectPayload);

            Assert.AreEqual((SessionPhase.Playing, 2), (service.Phase, service.PlayerCount));
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "credentials were not saved"), "the log tells of it");
        }

        [Test]
        public void AStoreThatThrowsInClear_DoesNotKeepAPlayerIn([Values] bool leaves)
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            StartPlaying();
            var failures = new List<ReconnectRejectReason>();
            b.Service.OnReconnectFailed += failures.Add;
            b.Store.Throws = true;
            if (leaves)
                b.Service.LeaveRoom();
            else
            {
                Drop(b);
                ExpireSlot(b.PlayerId);
                ResumeReconnect(b);
            }

            Assert.AreEqual(SessionPhase.Disconnected, b.Service.Phase);
            CollectionAssert.AreEqual(leaves ? new ReconnectRejectReason[0] : new[] { ReconnectRejectReason.TimedOut }, failures, "what its game was told");
            if (leaves)
                Assert.AreEqual(0, b.Service.PlayerCount);
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "credentials were not cleared"), "the log tells of it");
        }

        // ── T8: a cold-start reconnect from saved credentials ──

        private (ConnectionResult Result, Exception Failure) ColdReconnect(PersistedReconnectCredentials credentials, TestTransport transport)
        {
            ConnectionResult result = null;
            Exception failure = null;
            var connection = KlothoConnection.Reconnect(transport, credentials, r => result = r, e => failure = e, _log);
            for (int i = 0; i < 20 && result == null && failure == null; i++)
            {
                ServerUpdate();
                connection.Update();
            }
            return (result, failure);
        }

        private static PersistedReconnectCredentials WithToken(PersistedReconnectCredentials credentials, long token)
            => new PersistedReconnectCredentials
            {
                RemoteAddress = credentials.RemoteAddress,
                RemotePort = credentials.RemotePort,
                SessionMagic = credentials.SessionMagic,
                ReconnectToken = token,
                LocalPlayerId = credentials.LocalPlayerId,
                SavedAtUnixMs = credentials.SavedAtUnixMs,
                ReconnectTimeoutMs = credentials.ReconnectTimeoutMs,
                RoomName = credentials.RoomName,
                RoomId = credentials.RoomId,
                AppVersion = credentials.AppVersion,
                DeviceId = credentials.DeviceId,
            };

        [Test]
        public void AColdStartReconnect_CarriesTheSavedToken_AndWithoutItIsRefusedAsInvalidPlayer()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            int bId = b.PlayerId;
            var saved = b.Store.Load();
            Assert.IsNotNull(saved, "precondition: B saved its credentials when the match started");
            Assert.AreNotEqual(0L, saved.ReconnectToken, "precondition: the saved credentials carry a token");
            Drop(b);

            var withoutToken = ColdReconnect(WithToken(saved, 0), new TestTransport());

            Assert.IsNull(withoutToken.Result, "credentials without a token do not reconnect");
            Assert.IsInstanceOf<ReconnectFailedException>(withoutToken.Failure);
            Assert.AreEqual(ReconnectRejectReason.InvalidPlayer, ((ReconnectFailedException)withoutToken.Failure).Reason);
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "B's slot is still waiting for B");

            var withToken = ColdReconnect(saved, new TestTransport());

            Assert.IsNull(withToken.Failure, "the saved credentials reconnect");
            Assert.IsNotNull(withToken.Result);
            Assert.AreEqual(JoinKind.Reconnect, withToken.Result.Kind);
            Assert.AreEqual(bId, withToken.Result.LocalPlayerId);
            Assert.AreEqual(saved.ReconnectToken, withToken.Result.ReconnectToken, "the result carries the saved token");
            Assert.AreEqual(saved.ReconnectToken, ServerToken(bId));
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);

            // The service built from the result saves credentials that carry the same token, for the next cold start.
            var store = new InMemoryReconnectCredentialsStore();
            var service = new ServerDrivenClientService();
            service.SetReconnectCredentialsStore(store, "1.0");
            service.InitializeFromConnection(withToken.Result, _commandFactory, _log);
            service.SeedReconnectPlayers(withToken.Result.ReconnectPayload);

            Assert.IsNotNull(store.Load(), "the service saved its credentials");
            Assert.AreEqual(saved.ReconnectToken, store.Load().ReconnectToken);
        }

        // ── T9: a late joiner ──

        [Test]
        public void ALateJoiner_IsGivenItsToken_AndReconnectsWithIt()
        {
            CreateServer();
            AddClient();
            AddClient();
            StartPlaying();
            var d = AddClient();
            int dId = d.PlayerId;
            Assert.AreNotEqual(0L, Token(d), "the late joiner was given a token");
            Assert.AreEqual(ServerToken(dId), Token(d), "the late joiner holds the token the server takes for it");
            Drop(d);

            AssertAccepted(RequestWithToken(dId, Token(d)).Replies, dId, "the late joiner with its token");
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);
        }

        [Test]
        public void APlayerJoiningThroughKlothoConnection_IsGivenItsToken_AndTheServiceBuiltFromItHoldsIt()
        {
            CreateServer();
            AddClient();
            var transport = new TestTransport();
            ConnectionResult result = null;
            Exception failure = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, r => result = r, e => failure = e, _log);
            for (int i = 0; i < 20 && result == null && failure == null; i++)
            {
                ServerUpdate();
                connection.Update();
            }
            Assert.IsNull(failure);
            Assert.IsNotNull(result);
            Assert.AreEqual(JoinKind.Normal, result.Kind);
            Assert.AreNotEqual(0L, result.ReconnectToken, "the join result carries a token");
            Assert.AreEqual(ServerToken(result.LocalPlayerId), result.ReconnectToken, "the result carries the token the server takes for the player");

            var service = new ServerDrivenClientService();
            service.InitializeFromConnection(result, _commandFactory, _log);

            Assert.AreEqual(result.ReconnectToken,
                (long)typeof(ServerDrivenClientService).GetField("_reconnectToken", Priv).GetValue(service),
                "the service built from the result presents the same token");
        }

        [Test]
        public void ALateJoinerThroughKlothoConnection_IsGivenItsToken_AndReconnectsWithIt()
        {
            CreateServer();
            AddClient();
            AddClient();
            StartPlaying();
            var transport = new TestTransport();
            ConnectionResult result = null;
            Exception failure = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, r => result = r, e => failure = e, _log);
            for (int i = 0; i < 20 && result == null && failure == null; i++)
            {
                ServerUpdate();
                connection.Update();
            }
            Assert.IsNull(failure);
            Assert.IsNotNull(result);
            Assert.AreEqual(JoinKind.LateJoin, result.Kind);
            int dId = result.LocalPlayerId;
            Assert.AreNotEqual(0L, result.ReconnectToken, "the late join result carries a token");
            Assert.AreEqual(ServerToken(dId), result.ReconnectToken, "the result carries the token the server takes for the late joiner");

            int before = _server.DisconnectedPlayerCount;
            _serverTransport.DisconnectPeer(transport.LocalPeerId);
            ServerUpdate();
            Assert.AreEqual(before + 1, _server.DisconnectedPlayerCount, "precondition: the server holds the late joiner's slot");

            AssertAccepted(RequestWithToken(dId, result.ReconnectToken).Replies, dId, "the late joiner with its token");
            Assert.AreEqual(before, _server.DisconnectedPlayerCount);
        }

        // ── T10: a token goes only to its player's connection ──

        [Test]
        public void NoOtherPeer_EverReceivesAPlayersToken()
        {
            CreateServer();
            _server.MaxSpectatorsPerRoom = 1;
            var a = AddClient();
            var b = AddClient();
            var c = AddClient();
            var spectator = new TestTransport();
            var spectatorReceived = new List<byte[]>();
            spectator.OnDataReceived += (peerId, data, length) =>
            {
                var copy = new byte[length];
                Array.Copy(data, copy, length);
                spectatorReceived.Add(copy);
            };
            spectator.Connect("localhost", 7777);
            spectator.Send(0, new MessageSerializer().Serialize(new SpectatorJoinMessage { SpectatorName = "watcher" }), DeliveryMethod.ReliableOrdered);
            StartPlaying();
            AddClient();
            Drop(b);
            ResumeReconnect(b);
            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "precondition: B reconnected");
            spectator.PollEvents();
            Assert.Greater(spectatorReceived.Count, 0, "precondition: the spectator received the match");

            foreach (var owner in _clients)
            {
                long token = Token(owner);
                Assert.AreNotEqual(0L, token, $"precondition: player {owner.PlayerId} was given a token");
                Assert.IsTrue(AnyContains(owner.Received, token), $"player {owner.PlayerId} received its own token");
                foreach (var other in _clients)
                    if (other != owner)
                        Assert.IsFalse(AnyContains(other.Received, token), $"player {other.PlayerId} received player {owner.PlayerId}'s token");
                Assert.IsFalse(AnyContains(spectatorReceived, token), $"the spectator received player {owner.PlayerId}'s token");
            }
        }

        // ── T13: logs ──

        [Test]
        public void AWrongToken_IsLoggedOnce_AndNoLogCarriesAToken()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            Drop(b);
            ResumeReconnect(b);
            Drop(b);
            int before = _log.Entries.Count;

            RequestWithToken(b.PlayerId, Token(b) ^ 0x5A5A);

            int mismatches = 0;
            for (int i = before; i < _log.Entries.Count; i++)
                if (_log.Entries[i].Message.Contains("token mismatch"))
                {
                    mismatches++;
                    Assert.AreEqual(KLogLevel.Warning, _log.Entries[i].Level);
                }
            Assert.AreEqual(1, mismatches, "one line for the refused request");

            var tokens = new List<long>();
            foreach (var client in _clients)
                tokens.Add(Token(client));
            tokens.Add(Token(b) ^ 0x5A5A);
            foreach (var entry in _log.Entries)
                foreach (long token in tokens)
                {
                    Assert.IsFalse(entry.Message.Contains(token.ToString()), $"a log line carries a token: {entry.Message}");
                    Assert.IsFalse(entry.Message.Contains(token.ToString("X")), $"a log line carries a token: {entry.Message}");
                    Assert.IsFalse(entry.Message.Contains(token.ToString("x")), $"a log line carries a token: {entry.Message}");
                }
        }

        // ── T15: a server and a client of different builds ──

        [Test]
        public void AReconnectRequestWithoutTheTokenField_IsNotTaken()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            Drop(b);
            var current = new MessageSerializer().Serialize(new ReconnectRequestMessage
            {
                SessionMagic = Magic, PlayerId = b.PlayerId, DeviceId = "", ReconnectToken = Token(b),
            });
            var previous = new byte[current.Length - 8];
            Array.Copy(current, previous, previous.Length);

            var transport = new TestTransport();
            transport.Connect("localhost", 7777);
            transport.Send(0, previous, DeliveryMethod.ReliableOrdered);
            ServerUpdate();
            var replies = Drain(transport);

            foreach (var message in replies)
            {
                Assert.IsFalse(message is ReconnectAcceptMessage, "a request of the previous build is not accepted");
                Assert.IsFalse(message is ReconnectRejectMessage, "a request of the previous build gets no reject code");
            }
            Assert.IsFalse(transport.IsConnected, "the server drops the connection");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "B's slot is still waiting for B");
        }

        [Test]
        public void ASyncCompleteWithoutTheTokenField_IsNotRead()
        {
            var current = new MessageSerializer().Serialize(new SyncCompleteMessage { Magic = 5, PlayerId = 2, ReconnectToken = 77 });

            Assert.IsNotNull(new MessageSerializer().Deserialize(current, current.Length), "precondition: the current layout is read");
            Assert.IsNull(new MessageSerializer().Deserialize(current, current.Length - 8));
        }

        // ── T16 · T17: the accept is lost; the same token is taken again ──

        [Test]
        public void AnInSessionReconnectWhoseAcceptIsLost_IsTakenAgainWithTheSameToken()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            int bId = b.PlayerId;
            ReconnectRejectReason? failed = null;
            b.Service.OnReconnectFailed += reason => failed = reason;
            Drop(b);

            typeof(ServerDrivenClientService).GetField("_lastTransportReconnectTime", Priv).SetValue(b.Service, 0L);
            b.Service.Update();
            ServerUpdate();
            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "precondition: the server took B's request");
            Incoming(b.Transport).Clear();
            _serverTransport.DisconnectPeer(b.Transport.LocalPeerId);
            ServerUpdate();
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "precondition: the server holds B's slot again");

            ResumeReconnect(b);

            Assert.IsNull(failed, "B's reconnect did not fail");
            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "B's second request is taken");
            Assert.AreEqual(PlayerConnectionState.Connected, ServerPlayer(bId).ConnectionState);
            Assert.AreEqual(SessionPhase.Playing, b.Service.Phase);
            Assert.IsNotNull(b.Store.Load(), "B keeps its credentials");
        }

        [Test]
        public void AColdStartReconnectWhoseFullStateIsLost_IsTakenAgainWithTheSameCredentials()
        {
            CreateServer();
            AddClient();
            var b = AddClient();
            AddClient();
            StartPlaying();
            int bId = b.PlayerId;
            var saved = b.Store.Load();
            Drop(b);

            var first = new TestTransport();
            ConnectionResult firstResult = null;
            var firstConnection = KlothoConnection.Reconnect(first, saved, r => firstResult = r, e => { }, _log);
            ServerUpdate();
            Assert.AreEqual(0, _server.DisconnectedPlayerCount, "precondition: the server took the first request");
            Assert.Greater(LoseIncoming<FullStateResponseMessage>(first), 0, "precondition: the full state is lost");
            firstConnection.Update();
            _serverTransport.DisconnectPeer(first.LocalPeerId);
            ServerUpdate();
            Assert.IsNull(firstResult, "precondition: the first attempt did not complete");
            Assert.AreEqual(1, _server.DisconnectedPlayerCount, "precondition: the server holds B's slot again");

            var second = ColdReconnect(saved, new TestTransport());

            Assert.IsNull(second.Failure, "the same credentials reconnect");
            Assert.IsNotNull(second.Result);
            Assert.AreEqual(bId, second.Result.LocalPlayerId);
            Assert.AreEqual(saved.ReconnectToken, second.Result.ReconnectToken);
            Assert.AreEqual(0, _server.DisconnectedPlayerCount);
        }
    }
}
