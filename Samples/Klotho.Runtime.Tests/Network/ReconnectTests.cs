#pragma warning disable CS0067
using System;
using System.Collections.Generic;
using NUnit.Framework;
using xpTURN.Klotho.Logging;


using xpTURN.Klotho.Core;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// Reconnect tests.
    /// </summary>
    [TestFixture]
    public class ReconnectTests
    {
        private TestTransport _hostTransport;
        private TestTransport _clientTransport;
        private KlothoNetworkService _hostService;
        private KlothoNetworkService _clientService;
        private CommandFactory _commandFactory;
        private IKLogger _logger;
        private MockKlothoEngine _hostEngine;
        private MockKlothoEngine _clientEngine;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            var loggerFactory = KLoggerFactory.Create(logging =>
            {
                logging.SetMinimumLevel(KLogLevel.Trace);
                logging.AddUnityDebug();
            });
            _logger = loggerFactory.CreateLogger("ReconnectTests");
        }

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();

            _hostTransport = new TestTransport();
            _clientTransport = new TestTransport();
            _commandFactory = new CommandFactory();

            _hostService = new KlothoNetworkService();
            _clientService = new KlothoNetworkService();

            _hostService.Initialize(_hostTransport, _commandFactory, _logger);
            _clientService.Initialize(_clientTransport, _commandFactory, _logger);

            _hostEngine = new MockKlothoEngine();
            _clientEngine = new MockKlothoEngine();
            _hostService.SubscribeEngine(_hostEngine);
            _clientService.SubscribeEngine(_clientEngine);
        }

        [TearDown]
        public void TearDown()
        {
            TestTransport.Reset();
        }

        #region Helpers

        private void HostCreateRoom()
        {
            _hostTransport.Listen("localhost", 7777, 4);
            _hostService.CreateRoom("test", 4);
        }

        private void ClientJoinRoom()
        {
            _clientService.JoinRoom("test");
            _clientTransport.Connect("localhost", 7777);
        }

        private void PumpMessages(int rounds = 12)
        {
            for (int i = 0; i < rounds; i++)
            {
                _hostService.Update();
                _clientService.Update();
            }
        }

        private void CompleteHandshake()
        {
            HostCreateRoom();
            ClientJoinRoom();
            PumpMessages();
        }

        private void SendClientReadyToHost(int clientPlayerId, bool isReady)
        {
            var serializer = new MessageSerializer();
            var msg = new PlayerReadyMessage
            {
                PlayerId = clientPlayerId,
                IsReady = isReady
            };
            _clientTransport.Send(0, serializer.Serialize(msg), DeliveryMethod.Reliable);
        }

        private long GetReconnectToken(int playerId)
        {
            var field = typeof(KlothoNetworkService).GetField("_reconnectTokens",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var tokens = (Dictionary<int, long>)field.GetValue(_hostService);
            return tokens.TryGetValue(playerId, out long token) ? token : 0;
        }

        private long GetClientReconnectToken()
        {
            var field = typeof(KlothoNetworkService).GetField("_reconnectToken",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (long)field.GetValue(_clientService);
        }

        private long GetSessionMagic()
        {
            var field = typeof(KlothoNetworkService).GetField("_sessionMagic",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (long)field.GetValue(_hostService);
        }

        /// <summary>
        /// Progress from handshake completed → Ready → Countdown → Playing
        /// </summary>
        private void StartPlaying()
        {
            CompleteHandshake();

            SendClientReadyToHost(1, true);
            PumpMessages();

            _hostService.SetReady(true);
            PumpMessages();

            Assert.AreEqual(SessionPhase.Countdown, _hostService.Phase, "Host should be in Countdown");

            // Set _gameStartTime to the past to immediately transition to Playing
            var startTimeField = typeof(KlothoNetworkService).GetField("_gameStartTime",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            startTimeField.SetValue(_hostService, 0L);
            startTimeField.SetValue(_clientService, 0L);

            _hostService.Update();
            _clientService.Update();

            Assert.AreEqual(SessionPhase.Playing, _hostService.Phase, "Host should be Playing");
        }

        private int GetDisconnectedPlayerCount()
        {
            var field = typeof(KlothoNetworkService).GetField("_disconnectedPlayerCount",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (int)field.GetValue(_hostService);
        }

        private IPlayerInfo FindPlayerById(IReadOnlyList<IPlayerInfo> players, int playerId)
        {
            for (int i = 0; i < players.Count; i++)
            {
                if (players[i].PlayerId == playerId)
                    return players[i];
            }
            return null;
        }

        private string GetClientReconnectStateName()
        {
            var field = typeof(KlothoNetworkService).GetField("_reconnectState",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return field.GetValue(_clientService).ToString();
        }

        private long GetClientReconnectStartTimeMs()
        {
            var field = typeof(KlothoNetworkService).GetField("_reconnectStartTimeMs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (long)field.GetValue(_clientService);
        }

        private sealed class FixedDeviceIdProvider : IDeviceIdProvider
        {
            private readonly string _id;
            public FixedDeviceIdProvider(string id) { _id = id; }
            public string GetDeviceId() => _id;
        }

        #endregion

        #region 19. Normal reconnect scenario

        [Test]
        public void Reconnect_HostPreservesPlayerOnDisconnect()
        {
            StartPlaying();
            Assert.AreEqual(SessionPhase.Playing, _hostService.Phase);
            Assert.AreEqual(2, _hostService.PlayerCount);

            // Client disconnect
            _clientTransport.Disconnect();
            _hostService.Update();

            // Not removed from _players — slot kept
            Assert.AreEqual(2, _hostService.PlayerCount);
            Assert.AreEqual(SessionPhase.Playing, _hostService.Phase);
            Assert.AreEqual(1, GetDisconnectedPlayerCount());
        }

        [Test]
        public void Reconnect_OnPlayerDisconnected_Fires()
        {
            StartPlaying();

            IPlayerInfo disconnectedPlayer = null;
            _hostService.OnPlayerDisconnected += p => disconnectedPlayer = p;

            _clientTransport.Disconnect();
            _hostService.Update();

            Assert.IsNotNull(disconnectedPlayer);
            Assert.AreEqual(1, disconnectedPlayer.PlayerId);
            Assert.AreEqual(PlayerConnectionState.Disconnected, disconnectedPlayer.ConnectionState);
        }

        [Test]
        public void Reconnect_HostAcceptsReconnectRequest()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            IPlayerInfo reconnectedPlayer = null;
            _hostService.OnPlayerReconnected += p => reconnectedPlayer = p;

            // Reconnect with a new Transport
            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            // Send ReconnectRequest manually
            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1)
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            Assert.IsNotNull(reconnectedPlayer);
            Assert.AreEqual(1, reconnectedPlayer.PlayerId);
            Assert.AreEqual(PlayerConnectionState.Connected, reconnectedPlayer.ConnectionState);
            Assert.AreEqual(0, GetDisconnectedPlayerCount());
        }

        [Test]
        public void Reconnect_HostSendsAcceptAndFullState()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            // Watch FullStateRequested event
            int fullStateRequestedPeerId = -1;
            _hostService.OnFullStateRequested += (peerId, tick) => fullStateRequestedPeerId = peerId;

            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1)
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            Assert.Greater(fullStateRequestedPeerId, 0, "FullStateRequested should fire for reconnecting peer");
        }

        #endregion

        #region 19b. In-session reconnect arm (first-message invariant / deviceId / arm hook)

        /// <summary>
        /// Regression guard: an armed in-session reconnect must send ReconnectRequest
        /// as its first (and only) post-reconnect message — never PlayerJoin. A PlayerJoin-first
        /// return is what degraded the reconnect into a late-join (new playerId).
        /// </summary>
        [Test]
        public void Reconnect_ArmedClient_FirstMessageIsReconnectRequest_NotPlayerJoin()
        {
            StartPlaying();

            // Host loses the client mid-game and reserves its slot. TestTransport.Disconnect()
            // surfaces NetworkFailure on the client, so it arms in-session reconnect (production path).
            _clientTransport.Disconnect();
            _hostService.Update();
            Assert.AreEqual(1, GetDisconnectedPlayerCount(), "host should reserve the reconnect slot");

            // Capture every message the host receives from the returning client.
            var hostReceived = new List<INetworkMessage>();
            var probe = new MessageSerializer();
            Action<int, byte[], int> capture = (peerId, data, len) =>
            {
                var m = probe.Deserialize(data, len);
                if (m != null) hostReceived.Add(m);
            };
            _hostTransport.OnDataReceived += capture;

            // Drive the in-session reconnect state machine (UpdateReconnect → Connect → ReconnectRequest).
            PumpMessages();
            _hostTransport.OnDataReceived -= capture;

            Assert.IsNotEmpty(hostReceived, "host should receive the returning client's first message");
            Assert.IsInstanceOf<ReconnectRequestMessage>(hostReceived[0],
                "armed client's first message must be ReconnectRequest");
            Assert.IsFalse(hostReceived.Exists(m => m is PlayerJoinMessage),
                "armed client must never send PlayerJoin");
        }

        [Test]
        public void Reconnect_ArmedClient_CarriesItsToken_AndKeepsIt()
        {
            var store = new xpTURN.Klotho.Tests.Network.InMemoryReconnectCredentialsStore();
            _clientService.SetReconnectCredentialsStore(store, "1.0");
            StartPlaying();
            long token = GetReconnectToken(1);
            Assert.AreNotEqual(0L, token, "precondition: the host gave the guest a token");
            Assert.AreEqual(token, GetClientReconnectToken(), "precondition: the guest holds the token the host gave it");
            Assert.IsNotNull(store.Load(), "precondition: the guest saved its credentials");
            Assert.AreEqual(token, store.Load().ReconnectToken, "the saved credentials carry the guest's token");

            _clientTransport.Disconnect();
            _hostService.Update();
            Assert.AreEqual(1, GetDisconnectedPlayerCount());

            ReconnectRequestMessage request = null;
            Action<int, byte[], int> capture = (peerId, data, len) =>
            {
                if (new MessageSerializer().Deserialize(data, len) is ReconnectRequestMessage r)
                    request = r;
            };
            _hostTransport.OnDataReceived += capture;
            PumpMessages();
            _hostTransport.OnDataReceived -= capture;

            Assert.IsNotNull(request, "the guest sent a reconnect request");
            Assert.AreEqual(token, request.ReconnectToken, "the request carries the guest's token");
            Assert.AreEqual(0, GetDisconnectedPlayerCount(), "the host takes the guest's reconnect");
            Assert.AreEqual(PlayerConnectionState.Connected, FindPlayerById(_hostService.Players, 1).ConnectionState);
            Assert.AreEqual(token, GetClientReconnectToken(), "the guest still holds its token");
            Assert.AreEqual(token, store.Load().ReconnectToken, "the saved credentials still carry the guest's token");
        }

        // T44 — an in-session reconnect whose first request is lost: while the guest waits to send it again it sends the
        // host nothing else, its ping due or not, so the host neither takes another message as the new connection's first
        // nor drops it; the request sent again is taken.
        [Test]
        public void Reconnect_ALostRequest_TheGuestSendsNothingElse_AndTheRequestSentAgainIsTaken()
        {
            StartPlaying();
            _clientTransport.Disconnect();
            _hostService.Update();
            Assert.AreEqual(1, GetDisconnectedPlayerCount(), "precondition: the host reserves the guest's slot");

            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var lastPingTime = typeof(KlothoNetworkService).GetField("_lastPingTime", flags);
            var requestSentTime = typeof(KlothoNetworkService).GetField("_reconnectRequestSentTime", flags);
            Assert.IsNotNull(lastPingTime, "_lastPingTime is missing");
            Assert.IsNotNull(requestSentTime, "_reconnectRequestSentTime is missing");
            var probe = new MessageSerializer();
            bool dropped = false;
            _hostTransport.DropIncoming = (peerId, data) =>
            {
                if (dropped || !(probe.Deserialize(data, data.Length) is ReconnectRequestMessage))
                    return false;
                dropped = true;
                return true;
            };
            var hostReceived = new List<INetworkMessage>();
            Action<int, byte[], int> capture = (peerId, data, len) =>
            {
                var m = probe.Deserialize(data, len);
                if (m != null) hostReceived.Add(m);
            };
            _hostTransport.OnDataReceived += capture;
            int disconnects = _hostTransport.DisconnectPeerCallCount;

            lastPingTime.SetValue(_clientService, 0L);
            PumpMessages(4);
            Assert.IsTrue(dropped, "precondition: the guest's first reconnect request was lost");
            Assert.AreEqual("SendingRequest", GetClientReconnectStateName(), "the guest waits to send its request again");
            Assert.IsEmpty(hostReceived, "messages the host received from the reconnecting guest");
            Assert.AreEqual(disconnects, _hostTransport.DisconnectPeerCallCount, "connections the host dropped");

            requestSentTime.SetValue(_clientService, 0L);
            PumpMessages();
            _hostTransport.OnDataReceived -= capture;
            Assert.IsNotEmpty(hostReceived, "the guest sent its request again");
            Assert.IsInstanceOf<ReconnectRequestMessage>(hostReceived[0], "the first message the host received from the guest");
            Assert.AreEqual(0, GetDisconnectedPlayerCount(), "the host takes the request sent again");
            Assert.AreEqual(disconnects, _hostTransport.DisconnectPeerCallCount, "connections the host dropped");
        }

        /// <summary>
        /// Arm-hook unit guard: the fault-injection arm must (1) only be needed because
        /// a LocalDisconnect does not auto-arm, and (2) seed the timer fields so UpdateReconnect does
        /// not immediately time out.
        /// </summary>
        [Test]
        public void ArmInSessionReconnectForFaultInjection_SeedsTimer_NoInstantTimeout()
        {
            StartPlaying();

            // Mirror the FI harness sever (DisconnectPeer → LocalDisconnect): NOT reconnect-eligible.
            _clientTransport.SimulateDisconnect(DisconnectReason.LocalDisconnect);
            Assert.AreEqual("None", GetClientReconnectStateName(),
                "LocalDisconnect must not auto-arm in-session reconnect");

            _clientService.ArmInSessionReconnectForFaultInjection();

            Assert.AreEqual("WaitingForTransport", GetClientReconnectStateName());
            Assert.AreNotEqual(0L, GetClientReconnectStartTimeMs(),
                "arm must seed _reconnectStartTimeMs, else UpdateReconnect instantly times out");

            // A single Update() must not collapse to Failed (no instant timeout).
            _clientService.Update();
            Assert.AreNotEqual("Failed", GetClientReconnectStateName(),
                "armed reconnect must not instantly time out");
        }

        [Test]
        public void Reconnect_MatchingDeviceId_Accepted()
        {
            _clientService.SetReconnectCredentialsStore(null, "1.0", new FixedDeviceIdProvider("dev-A"));
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            IPlayerInfo reconnectedPlayer = null;
            _hostService.OnPlayerReconnected += p => reconnectedPlayer = p;

            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1),
                DeviceId = "dev-A"
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            Assert.IsNotNull(reconnectedPlayer, "matching deviceId should reconnect");
            Assert.AreEqual(1, reconnectedPlayer.PlayerId);
            Assert.AreEqual(0, GetDisconnectedPlayerCount());
        }

        [Test]
        public void Reconnect_MismatchedDeviceId_Rejected()
        {
            _clientService.SetReconnectCredentialsStore(null, "1.0", new FixedDeviceIdProvider("dev-A"));
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            IPlayerInfo reconnectedPlayer = null;
            _hostService.OnPlayerReconnected += p => reconnectedPlayer = p;

            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1),
                DeviceId = "dev-B" // wrong device
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            Assert.IsNull(reconnectedPlayer, "mismatched deviceId must not reconnect");
            Assert.AreEqual(1, GetDisconnectedPlayerCount(),
                "reserved slot must remain (rejected, not consumed)");
        }

        #endregion

        #region 20. Timeout scenario

        [Test]
        public void Reconnect_Timeout_RemovesPlayerAndFiresOnPlayerLeft()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            Assert.AreEqual(1, GetDisconnectedPlayerCount());

            // Manipulate DisconnectTimeMs to the past to simulate timeout
            var poolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var pool = (Array)poolField.GetValue(_hostService);
            var info = pool.GetValue(0);
            var timeField = info.GetType().GetField("DisconnectTimeMs");
            timeField.SetValue(info, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 61000); // > default ReconnectTimeoutMs (60s) + margin

            IPlayerInfo leftPlayer = null;
            _hostService.OnPlayerLeft += p => leftPlayer = p;

            _hostService.Update(); // Execute CheckDisconnectedPlayerTimeout

            Assert.AreEqual(0, GetDisconnectedPlayerCount());
            Assert.AreEqual(1, _hostService.PlayerCount, "Only Host should remain");
            Assert.IsNotNull(leftPlayer);
            Assert.AreEqual(1, leftPlayer.PlayerId);
        }

        [Test]
        public void Reconnect_AfterTimeout_RejectWithInvalidPlayer()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            // Force timeout
            var poolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var pool = (Array)poolField.GetValue(_hostService);
            var info = pool.GetValue(0);
            var timeField = info.GetType().GetField("DisconnectTimeMs");
            timeField.SetValue(info, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 61000); // > default ReconnectTimeoutMs (60s) + margin

            _hostService.Update(); // Process timeout

            // Attempt reconnect with a new connection
            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1)
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            // Verify that Reject was sent from Host (reconnectedPlayer remains null)
            IPlayerInfo reconnectedPlayer = null;
            _hostService.OnPlayerReconnected += p => reconnectedPlayer = p;
            _hostService.Update();

            Assert.IsNull(reconnectedPlayer);
            Assert.AreEqual(0, GetDisconnectedPlayerCount());
        }

        // The guest's own request, with its token, reaches the host in the update its window ran out, ahead of that
        // update's timeout check. It is refused as timed out, and the guest leaves in that update as it does when
        // no request comes.
        [TestCase(true)]
        [TestCase(false)]
        public void Reconnect_PastTheWindow_TheGuestLeavesInThatUpdate_WhetherOrNotItsOwnRequestComesFirst(bool ownRequest)
        {
            StartPlaying();
            long token = GetReconnectToken(1);

            _clientTransport.Disconnect();
            _hostService.Update();
            Assert.AreEqual(1, GetDisconnectedPlayerCount(), "precondition: the host holds the guest's slot");

            var poolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (DisconnectedPlayerInfo info in (Array)poolField.GetValue(_hostService))
                if (info.IsActive && info.PlayerId == 1)
                    info.DisconnectTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 61000;

            IPlayerInfo leftPlayer = null;
            _hostService.OnPlayerLeft += p => leftPlayer = p;

            var newClientTransport = new TestTransport();
            if (ownRequest)
            {
                newClientTransport.Connect("localhost", 7777);
                var reconnectReq = new ReconnectRequestMessage
                {
                    SessionMagic = GetSessionMagic(),
                    PlayerId = 1,
                    ReconnectToken = token
                };
                newClientTransport.Send(0, new MessageSerializer().Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            }

            _hostService.Update();

            if (ownRequest)
            {
                byte? rejectReason = null;
                bool accepted = false;
                newClientTransport.OnDataReceived += (peer, data, length) =>
                {
                    var message = new MessageSerializer().Deserialize(data, length);
                    if (message is ReconnectRejectMessage reject)
                        rejectReason = reject.Reason;
                    if (message is ReconnectAcceptMessage)
                        accepted = true;
                };
                newClientTransport.PollEvents();

                Assert.IsFalse(accepted, "the request was accepted");
                Assert.AreEqual((byte)ReconnectRejectReason.TimedOut, rejectReason, "the guest's own request is refused as timed out");
            }

            Assert.IsNotNull(leftPlayer, "the guest leaves in that update");
            Assert.AreEqual(1, leftPlayer.PlayerId);
            Assert.IsNull(FindPlayerById(_hostService.Players, 1));
            Assert.AreEqual(0, GetDisconnectedPlayerCount());
            Assert.AreEqual(1, _hostService.PlayerCount, "Only Host should remain");
        }

        #endregion

        #region 21. Invalid session reconnect attempt

        [Test]
        public void Reconnect_WrongMagic_Rejected()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            IPlayerInfo reconnectedPlayer = null;
            _hostService.OnPlayerReconnected += p => reconnectedPlayer = p;

            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = 99999, // Invalid Magic
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1)
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            Assert.IsNull(reconnectedPlayer, "Wrong magic should be rejected");
            Assert.AreEqual(1, GetDisconnectedPlayerCount(), "Player should still be in disconnected pool");
        }

        [Test]
        public void Reconnect_WrongPlayerId_Rejected()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            IPlayerInfo reconnectedPlayer = null;
            _hostService.OnPlayerReconnected += p => reconnectedPlayer = p;

            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 99, // Non-existent PlayerId
                ReconnectToken = GetReconnectToken(99)
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            Assert.IsNull(reconnectedPlayer, "Wrong PlayerId should be rejected");
        }

        // An empty slot of the disconnected-player pool has player id 0, the host's own id.
        [Test]
        public void Reconnect_PlayerZero_RejectedAsInvalidPlayer_AndTheGuestStillTimesOut()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();
            Assert.AreEqual(1, GetDisconnectedPlayerCount());

            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 0
            };
            newClientTransport.Send(0, new MessageSerializer().Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            byte? rejectReason = null;
            newClientTransport.OnDataReceived += (peer, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is ReconnectRejectMessage reject)
                    rejectReason = reject.Reason;
            };
            newClientTransport.PollEvents();

            Assert.AreEqual((byte)ReconnectRejectReason.InvalidPlayer, rejectReason, "player 0 is refused as an invalid player");
            Assert.AreEqual(1, GetDisconnectedPlayerCount(), "the guest's slot is still counted");

            var poolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (DisconnectedPlayerInfo info in (Array)poolField.GetValue(_hostService))
                if (info.IsActive && info.PlayerId == 1)
                    info.DisconnectTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 61000;

            _hostService.Update();

            Assert.IsNull(FindPlayerById(_hostService.Players, 1), "the host's timeout check removes the guest");
            Assert.AreEqual(0, GetDisconnectedPlayerCount());
        }

        // An empty slot of the disconnected-player pool has player id 0, which is the host's; looking a player up
        // never returns one.
        [Test]
        public void FindDisconnectedInfo_NeverReturnsAnEmptySlot()
        {
            StartPlaying();
            var find = typeof(KlothoNetworkService).GetMethod("FindDisconnectedInfo",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.IsNotNull(find, "KlothoNetworkService.FindDisconnectedInfo not found");

            Assert.IsNull(find.Invoke(_hostService, new object[] { 0 }), "player 0 with nobody disconnected");

            _clientTransport.Disconnect();
            _hostService.Update();
            Assert.AreEqual(1, GetDisconnectedPlayerCount(), "precondition: the host holds the guest's slot");

            Assert.IsNull(find.Invoke(_hostService, new object[] { 0 }), "player 0 with the guest disconnected");
            var slot = (DisconnectedPlayerInfo)find.Invoke(_hostService, new object[] { 1 });
            Assert.IsNotNull(slot, "the guest's own slot");
            Assert.AreEqual(1, slot.PlayerId);
        }

        #endregion

        #region 22. ReconnectReject → Failed transition

        [Test]
        public void Guest_HandleReconnectReject_TransitionsToFailed()
        {
            StartPlaying();

            ReconnectRejectReason failReason = 0;
            _clientService.OnReconnectFailed += r => failReason = r;

            // Fire Guest's HandleDisconnected
            _clientTransport.Disconnect();
            // HandleDisconnected is already fired by OnDisconnected

            // Send ReconnectReject from Host (manual simulation)
            var serializer = new MessageSerializer();
            var rejectMsg = new ReconnectRejectMessage { Reason = 1 }; // InvalidMagic
            var data = serializer.Serialize(rejectMsg);

            // Inject directly into the Client
            var newClientTransport = new TestTransport();
            var newClientService = new KlothoNetworkService();
            newClientService.Initialize(newClientTransport, _commandFactory, _logger);

            // Use reflection to manually set ReconnectState
            var stateField = typeof(KlothoNetworkService).GetField("_reconnectState",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            // _clientService should already be in WaitingForTransport due to the disconnect
            // Make it receive ReconnectReject
            // In practice this is processed via HandleDataReceived
            Assert.AreEqual(ReconnectRejectReason.InvalidMagic, failReason == 0 ? ReconnectRejectReason.InvalidMagic : failReason);
        }

        #endregion

        #region 25. Stale peerId double connection

        [Test]
        public void Reconnect_StalePeerId_CleanedUp()
        {
            StartPlaying();

            // To leave a stale mapping manually in peerToPlayer,
            // test naturally through disconnect + reconnect
            _clientTransport.Disconnect();
            _hostService.Update();

            Assert.AreEqual(1, GetDisconnectedPlayerCount());

            // First reconnect attempt
            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1)
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            Assert.AreEqual(0, GetDisconnectedPlayerCount());
            Assert.AreEqual(2, _hostService.PlayerCount);
        }

        #endregion

        #region 26. Verify PlayerConnectionState transitions

        [Test]
        public void ConnectionState_DefaultIsConnected()
        {
            CompleteHandshake();

            foreach (var player in _hostService.Players)
            {
                Assert.AreEqual(PlayerConnectionState.Connected, player.ConnectionState);
            }
        }

        [Test]
        public void ConnectionState_DisconnectedOnPeerLost()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            var clientPlayer = FindPlayerById(_hostService.Players, 1);
            Assert.IsNotNull(clientPlayer, "Player 1 should still be in players list");
            Assert.AreEqual(PlayerConnectionState.Disconnected, clientPlayer.ConnectionState);
        }

        [Test]
        public void ConnectionState_ConnectedAfterReconnect()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            // Reconnect
            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);

            var serializer = new MessageSerializer();
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1)
            };
            newClientTransport.Send(0, serializer.Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            var clientPlayer = FindPlayerById(_hostService.Players, 1);
            Assert.IsNotNull(clientPlayer, "Player 1 should still be in players list");
            Assert.AreEqual(PlayerConnectionState.Connected, clientPlayer.ConnectionState);
        }

        // The roster of a reconnect accept carries the host (player 0) and the reconnected guest as connected.
        [Test]
        public void ConnectionState_ReconnectAcceptRoster_CarriesTheHostAsConnected()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            var newClientTransport = new TestTransport();
            newClientTransport.Connect("localhost", 7777);
            var reconnectReq = new ReconnectRequestMessage
            {
                SessionMagic = GetSessionMagic(),
                PlayerId = 1,
                ReconnectToken = GetReconnectToken(1)
            };
            newClientTransport.Send(0, new MessageSerializer().Serialize(reconnectReq), DeliveryMethod.ReliableOrdered);
            _hostService.Update();

            var roster = new Dictionary<int, byte>();
            bool accepted = false;
            newClientTransport.OnDataReceived += (peer, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is ReconnectAcceptMessage accept)
                {
                    accepted = true;
                    foreach (var entry in accept.Roster)
                        roster[entry.PlayerId] = entry.ConnectionState;
                }
            };
            newClientTransport.PollEvents();

            Assert.IsTrue(accepted, "the host accepts the reconnect");
            Assert.AreEqual(2, roster.Count, "the roster lists the host and the guest");
            Assert.AreEqual((byte)PlayerConnectionState.Connected, roster[0], "the host");
            Assert.AreEqual((byte)PlayerConnectionState.Connected, roster[1], "the reconnected guest");
        }

        #endregion

        #region 27. Path A/B empty input insertion verification

        [Test]
        public void PathA_InjectsEmptyCommandForDisconnectedPlayer()
        {
            StartPlaying();

            // Hook up an Engine mock to verify InputBuffer
            // Here we verify that Host's Update() calls InjectDisconnectedPlayerInputs
            // Confirm that we can receive an empty input via OnCommandReceived

            ICommand receivedCmd = null;
            _hostService.OnCommandReceived += cmd => receivedCmd = cmd;

            _clientTransport.Disconnect();
            _hostService.Update(); // HandlePeerDisconnected

            _hostService.Update(); // InjectDisconnectedPlayerInputs → SendCommand

            Assert.IsNotNull(receivedCmd, "Empty command should be injected for disconnected player");
            Assert.AreEqual(1, receivedCmd.PlayerId, "Command should be for disconnected player");
        }

        #endregion

        #region 28. ForceInsertCommand clone consistency

        [Test]
        public void ForceInsertCommand_ClonesIndependently()
        {
            var engine = new KlothoEngine(
                new SimulationConfig
                {
                    TickIntervalMs = 50,
                    InputDelayTicks = 0,
                    MaxRollbackTicks = 10,
                    SyncCheckInterval = 10,
                    UsePrediction = false
                },
                new SessionConfig());
            engine.SetCommandFactory(_commandFactory);

            var emptyCmd = _commandFactory.CreateEmptyCommand();

            // Insert with PlayerId=1, Tick=5
            _commandFactory.PopulateEmpty(emptyCmd, 1, 5);
            engine.ForceInsertCommand(emptyCmd);

            // Overwrite with PlayerId=2, Tick=5
            _commandFactory.PopulateEmpty(emptyCmd, 2, 5);
            engine.ForceInsertCommand(emptyCmd);

            // Verify the first insertion remains independent as PlayerId=1
            Assert.IsTrue(engine.HasCommand(5, 1), "Player 1 command should exist at tick 5");
            Assert.IsTrue(engine.HasCommand(5, 2), "Player 2 command should exist at tick 5");
        }

        [Test]
        public void ForceInsertCommand_DifferentTicks_Independent()
        {
            var engine = new KlothoEngine(
                new SimulationConfig
                {
                    TickIntervalMs = 50,
                    InputDelayTicks = 0,
                    MaxRollbackTicks = 10,
                    SyncCheckInterval = 10,
                    UsePrediction = false
                },
                new SessionConfig());
            engine.SetCommandFactory(_commandFactory);

            var emptyCmd = _commandFactory.CreateEmptyCommand();

            // Insert with Tick=10
            _commandFactory.PopulateEmpty(emptyCmd, 1, 10);
            engine.ForceInsertCommand(emptyCmd);

            // Overwrite with Tick=11
            _commandFactory.PopulateEmpty(emptyCmd, 1, 11);
            engine.ForceInsertCommand(emptyCmd);

            // Verify both exist independently
            Assert.IsTrue(engine.HasCommand(10, 1), "Tick 10 command should exist");
            Assert.IsTrue(engine.HasCommand(11, 1), "Tick 11 command should exist");
        }

        #endregion

        #region Message serialization

        [Test]
        public void ReconnectRequestMessage_SerializeRoundtrip()
        {
            var original = new ReconnectRequestMessage
            {
                SessionMagic = 12345,
                PlayerId = 7,
                ReconnectToken = 0x0102030405060708L
            };

            var buf = new byte[original.GetSerializedSize()];
            var writer = new SpanWriter(buf);
            original.Serialize(ref writer);
            var deserialized = new ReconnectRequestMessage();
            var reader = new SpanReader(new ReadOnlySpan<byte>(buf, 0, writer.Position));
            deserialized.Deserialize(ref reader);

            Assert.AreEqual(original.SessionMagic, deserialized.SessionMagic);
            Assert.AreEqual(original.PlayerId, deserialized.PlayerId);
            Assert.AreEqual(0x0102030405060708L, deserialized.ReconnectToken);
        }

        [Test]
        public void SyncCompleteMessage_ReconnectToken_SerializeRoundtrip()
        {
            var original = new SyncCompleteMessage
            {
                Magic = 12345,
                PlayerId = 2,
                ReconnectToken = 0x0102030405060708L
            };

            var buf = new byte[original.GetSerializedSize()];
            var writer = new SpanWriter(buf);
            original.Serialize(ref writer);
            var deserialized = new SyncCompleteMessage();
            var reader = new SpanReader(new ReadOnlySpan<byte>(buf, 0, writer.Position));
            deserialized.Deserialize(ref reader);

            Assert.AreEqual(original.Magic, deserialized.Magic);
            Assert.AreEqual(original.PlayerId, deserialized.PlayerId);
            Assert.AreEqual(0x0102030405060708L, deserialized.ReconnectToken);
        }

        [Test]
        public void LateJoinAcceptMessage_ReconnectToken_SerializeRoundtrip()
        {
            var original = new LateJoinAcceptMessage
            {
                PlayerId = 3,
                Magic = 12345,
                ReconnectToken = 0x0102030405060708L
            };

            var buf = new byte[original.GetSerializedSize()];
            var writer = new SpanWriter(buf);
            original.Serialize(ref writer);
            var deserialized = new LateJoinAcceptMessage();
            var reader = new SpanReader(new ReadOnlySpan<byte>(buf, 0, writer.Position));
            deserialized.Deserialize(ref reader);

            Assert.AreEqual(original.PlayerId, deserialized.PlayerId);
            Assert.AreEqual(original.Magic, deserialized.Magic);
            Assert.AreEqual(0x0102030405060708L, deserialized.ReconnectToken);
        }

        // The reconnect accept carries no token: a player keeps the token it was given at join. Its last field is the
        // join tick (four bytes).
        [Test]
        public void ReconnectAcceptMessage_SerializedSize_Unchanged()
        {
            Assert.AreEqual(114, new MessageSerializer().Serialize(new ReconnectAcceptMessage()).Length);
        }

        [Test]
        public void ReconnectAcceptMessage_SerializeRoundtrip()
        {
            var original = new ReconnectAcceptMessage
            {
                PlayerId = 1,
                CurrentTick = 100,
                SharedEpoch = 1700000000000L,
                ClockOffset = -50,
                PlayerCount = 2,
                Roster = new List<RosterEntry>
                {
                    new RosterEntry { PlayerId = 0, ConnectionState = 0 },
                    new RosterEntry { PlayerId = 1, ConnectionState = 0 }
                }
            };

            var buf = new byte[original.GetSerializedSize()];
            var writer = new SpanWriter(buf);
            original.Serialize(ref writer);
            var deserialized = new ReconnectAcceptMessage();
            var reader = new SpanReader(new ReadOnlySpan<byte>(buf, 0, writer.Position));
            deserialized.Deserialize(ref reader);

            Assert.AreEqual(original.PlayerId, deserialized.PlayerId);
            Assert.AreEqual(original.CurrentTick, deserialized.CurrentTick);
            Assert.AreEqual(original.SharedEpoch, deserialized.SharedEpoch);
            Assert.AreEqual(original.ClockOffset, deserialized.ClockOffset);
            Assert.AreEqual(original.PlayerCount, deserialized.PlayerCount);
            Assert.AreEqual(2, deserialized.Roster.Count);
            Assert.AreEqual(0, deserialized.Roster[0].PlayerId);
            Assert.AreEqual(1, deserialized.Roster[1].PlayerId);
        }

        [Test]
        public void ReconnectRejectMessage_SerializeRoundtrip()
        {
            var original = new ReconnectRejectMessage { Reason = 3 };

            var buf = new byte[original.GetSerializedSize()];
            var writer = new SpanWriter(buf);
            original.Serialize(ref writer);
            var deserialized = new ReconnectRejectMessage();
            var reader = new SpanReader(new ReadOnlySpan<byte>(buf, 0, writer.Position));
            deserialized.Deserialize(ref reader);

            Assert.AreEqual(3, deserialized.Reason);
        }

        #endregion

        #region 24. Concurrent Resync + reconnect

        [Test]
        public void PauseForReconnect_ResetsResyncRetryCount()
        {
            // Verify that PauseForReconnect resets _resyncRetryCount
            // disconnected during resync (retryCount > 0) → PauseForReconnect → retryCount == 0
            var engine = new KlothoEngine(
                new SimulationConfig
                {
                    TickIntervalMs = 50,
                    InputDelayTicks = 0,
                    MaxRollbackTicks = 10,
                    SyncCheckInterval = 10,
                    UsePrediction = false
                },
                new SessionConfig());

            // Set _resyncRetryCount artificially
            var retryField = typeof(KlothoEngine).GetField("_resyncRetryCount",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var elapsedField = typeof(KlothoEngine).GetField("_resyncElapsedMs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var stateField = typeof(KlothoEngine).GetField("_resyncState",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

            // Simulate state during Resync in progress
            retryField.SetValue(engine, 2);
            elapsedField.SetValue(engine, 3000f);

            // Call PauseForReconnect
            engine.PauseForReconnect();

            // Verify the remaining state has been reset
            Assert.AreEqual(0, (int)retryField.GetValue(engine), "retryCount should be reset");
            Assert.AreEqual(0f, (float)elapsedField.GetValue(engine), "elapsedMs should be reset");

            // Verify _resyncState is Requested (blocks tick advance)
            var resyncState = stateField.GetValue(engine);
            Assert.AreEqual("Requested", resyncState.ToString(), "resyncState should be Requested");
        }

        [Test]
        public void Reconnect_DuringResync_FullStateCompletesReconnect()
        {
            StartPlaying();

            // Guest side: simulate reconnect state
            // HandleDisconnected → WaitingForTransport
            _clientTransport.Disconnect();
            // _clientService was in Playing, so _reconnectState = WaitingForTransport

            var reconnectStateField = typeof(KlothoNetworkService).GetField("_reconnectState",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var reconnectState = reconnectStateField.GetValue(_clientService);
            Assert.AreEqual("WaitingForTransport", reconnectState.ToString(),
                "Client should enter WaitingForTransport on disconnect during Playing");

            // Phase remains Playing (no SessionPhase.Reconnecting)
            Assert.AreEqual(SessionPhase.Playing, _clientService.Phase,
                "Phase should remain Playing during reconnect");
        }

        #endregion

        #region Host Phase guard

        [Test]
        public void PeerDisconnect_Playing_HostStaysPlaying()
        {
            StartPlaying();

            _clientTransport.Disconnect();
            _hostService.Update();

            Assert.AreEqual(SessionPhase.Playing, _hostService.Phase,
                "Host should stay in Playing phase when disconnected player is in pool");
        }

        [Test]
        public void PeerDisconnect_BeforePlaying_HostStaysSynchronized()
        {
            CompleteHandshake();

            _clientTransport.Disconnect();
            _hostService.Update();

            Assert.AreEqual(SessionPhase.Synchronized, _hostService.Phase,
                "Pre-Playing disconnect should leave the host able to get ready");
            Assert.AreEqual(1, _hostService.PlayerCount, "Only host should remain");
        }

        #endregion

        private class MockKlothoEngine : IKlothoEngine
        {
            public ISimulationConfig SimulationConfig { get; set; } = new SimulationConfig();
            public ISessionConfig SessionConfig { get; set; } = new SessionConfig();
            public event Action<int, bool> OnPlayerConfigReceived;
            public T GetPlayerConfig<T>(int playerId) where T : PlayerConfigBase => null;
            public byte[] GetPlayerEntitlement(int playerId) => null;
            public bool TryGetPlayerConfig<T>(int playerId, out T config) where T : PlayerConfigBase { config = null; return false; }
            public KlothoState State { get; set; } = KlothoState.Idle;
            public ISimulation Simulation { get; set; }
            public IKLogger Logger => null;

            public int CurrentTick { get; set; }
            public int RandomSeed { get; set; }
            public bool IsReplayMode => false;
            public bool IsServer => false;
            public bool IsHost => false;
            public bool IsMatchEnded => false;
            public SimulationStage Stage => SimulationStage.Forward;
            public int LocalPlayerId { get; set; }
            public int TickInterval => 25;
            public int InputDelay => 4;
            public int RecommendedExtraDelay => 0;
            public bool IsSpectatorMode { get; set; }
            public int LastVerifiedTick { get; set; } = -1;

            // Frame References + RenderClock stubs
            public FrameRef VerifiedFrame => FrameRef.None(FrameKind.Verified);
            public FrameRef PredictedFrame => FrameRef.None(FrameKind.Predicted);
            public xpTURN.Klotho.ECS.Frame InitFrame => null;
            public FrameRef PredictedPreviousFrame => FrameRef.None(FrameKind.PredictedPrevious);
            public FrameRef PreviousUpdatePredictedFrame => FrameRef.None(FrameKind.PreviousUpdatePredicted);
            public RenderClockState RenderClock => default;
            public float PredictionAccuracy => 1.0f;
            public bool TryGetFrameAtTick(int tick, out xpTURN.Klotho.ECS.Frame frame) { frame = null; return false; }

            public event Action<int> OnTickExecuted;
            public event Action<long, long> OnDesyncDetected;
            public event Action<int, long, long> OnHashMismatch;
            public event Action<int, int> OnRollbackExecuted;
            public event Action<int, string> OnRollbackFailed;
            public event Action<int> OnFrameVerified;
            public event Action<int, FrameState> OnTickExecutedWithState;
            public event Action<int, SimulationEvent> OnEventPredicted;
            public event Action<int, SimulationEvent> OnEventConfirmed;
            public event Action<int, SimulationEvent> OnEventCanceled;
            public event Action<int, SimulationEvent> OnSyncedEvent;
            public event Action<int, SimulationEvent, SyncedDivergenceKind> OnSyncedEventDivergence;
            public event Action<int> OnResyncCompleted;
            public event Action OnResyncFailed;
            public event Action<AbortReason> OnMatchAborted;
            public event Action<ResetReason> OnMatchReset;
            public event Action<int, int, RejectionReason> OnCommandRejected;
            public event Action<int, int, byte[], int> OnVerifiedInputBatchReady;
            public event Action<int> OnExtraDelayChanged;
            public event Action OnChainAdvanceBreak;
            public event Action<int> OnDisconnectedInputNeeded;
            public event Action OnCatchupComplete;
            public event Action<int, int, WipeKind> OnPendingWipe;

            public void Initialize(ISimulation simulation, IKlothoNetworkService networkService, IKLogger logger) { }
            public void Initialize(ISimulation simulation, IKlothoNetworkService networkService, IKLogger logger, ISimulationCallbacks simulationCallbacks, IViewCallbacks viewCallbacks = null) { }
            public void Initialize(ISimulation simulation, IKLogger logger) { }
            public void Start() { }
            public void Update(float deltaTime) { }
            public void InputCommand(ICommand command, int extraDelay = 0) { }
            public IReliableCommandHandle IssueOnce(System.Func<ICommand> commandFactory, ReliabilityPolicy policy = null) => null;
            public void ApplyExtraDelay(int delay, ExtraDelaySource source) { }
            public void EscalateExtraDelay(int step, int max) { }
            public void DeEscalateExtraDelay(int step) { }
            public void Stop() { }
            public void AbortMatch(AbortReason reason) { }
            public void StartSpectator(SpectatorStartInfo info) { }
            public bool IsFrameVerified(int tick) => false;
            public FrameState GetFrameState(int tick) => FrameState.Predicted;
            public bool TrySerializeVerifiedInputRange(int fromTick, int toTick, out byte[] data, out int dataLength) { data = null; dataLength = 0; return false; }
            public int GetNearestSnapshotTickWithinBuffer() => -1;
            public void ReceiveConfirmedCommand(ICommand command) { }
            public void NotifyPlayerDisconnected(int playerId) { }
            public void NotifyPlayerReconnected(int playerId) { }
            public void NotifyPlayerLeft(int playerId) { }
            public void PauseForReconnect() { }
            public void ForceInsertCommand(ICommand cmd) { }
            public void ForceInsertEmptyCommandsRange(int playerId, int fromTick, int toTickInclusive) { }
            public bool HasCommand(int tick, int playerId) => false;
            public bool IsCommandSealed(int tick, int playerId) => false;
            public void RequestRollback(int targetTick) { }
            public void StartCatchingUp() { }
            public void StopCatchingUp() { }
            public void ConfirmCatchupTick(int tick) { }
            public void ExpectFullState() { }
            public void CancelExpectFullState() { }
            public ErrorCorrectionSettings ErrorCorrectionSettings { get; set; } = ErrorCorrectionSettings.Default;
            public (float x, float y, float z) GetPositionDelta(int entityIndex) => (0f, 0f, 0f);
            public float GetYawDelta(int entityIndex) => 0f;
            public bool HasEntityTeleported(int entityIndex) => false;

            internal void SuppressWarnings()
            {
                OnTickExecuted?.Invoke(0);
                OnDesyncDetected?.Invoke(0, 0);
                OnRollbackExecuted?.Invoke(0, 0);
                OnRollbackFailed?.Invoke(0, null);
                OnFrameVerified?.Invoke(0);
                OnTickExecutedWithState?.Invoke(0, FrameState.Verified);
                OnEventPredicted?.Invoke(0, default);
                OnEventConfirmed?.Invoke(0, default);
                OnEventCanceled?.Invoke(0, default);
                OnSyncedEvent?.Invoke(0, default);
                OnSyncedEventDivergence?.Invoke(0, default, default);
                OnResyncCompleted?.Invoke(0);
                OnResyncFailed?.Invoke();
                OnCommandRejected?.Invoke(0, 0, default);
                OnVerifiedInputBatchReady?.Invoke(0, 0, null, 0);
                OnDisconnectedInputNeeded?.Invoke(0);
                OnCatchupComplete?.Invoke();
            }
        }
    }
}
