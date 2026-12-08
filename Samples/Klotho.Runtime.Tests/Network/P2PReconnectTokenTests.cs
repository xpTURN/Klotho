using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// Peer-to-peer reconnect is taken only from the guest it names: a hostile request from a new connection that
    /// knows the session magic, which every guest has, is refused as an invalid player and leaves the named guest's
    /// slot and connection as they were.
    /// </summary>
    [TestFixture]
    public class P2PReconnectTokenTests
    {
        private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        private LogCapture _log;
        private KlothoTestHarness _harness;

        private TestPeer Host => _harness.Host;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _harness = new KlothoTestHarness(_log);
        }

        [TearDown]
        public void TearDown()
        {
            _harness?.Reset();
            TestTransport.Reset();
        }

        private void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
                _harness.Tick();
        }

        private static long GuestMagic(TestPeer guest)
            => (long)typeof(KlothoNetworkService).GetField("_sessionMagic", Priv).GetValue(guest.NetworkService);

        // The token a guest was given when it joined.
        private static long GuestToken(TestPeer guest)
            => (long)typeof(KlothoNetworkService).GetField("_reconnectToken", Priv).GetValue(guest.NetworkService);

        // Every message the transport delivers from now on.
        private static List<byte[]> Record(TestTransport transport)
        {
            var received = new List<byte[]>();
            transport.OnDataReceived += (peerId, data, length) =>
            {
                var copy = new byte[length];
                Array.Copy(data, copy, length);
                received.Add(copy);
            };
            return received;
        }

        private static bool AnyContains(List<byte[]> received, long token)
        {
            var needle = BitConverter.GetBytes(token);
            foreach (var data in received)
                for (int i = 0; i + needle.Length <= data.Length; i++)
                {
                    int j = 0;
                    while (j < needle.Length && data[i + j] == needle[j])
                        j++;
                    if (j == needle.Length)
                        return true;
                }
            return false;
        }

        private DisconnectedPlayerInfo Slot(int playerId)
        {
            var pool = (DisconnectedPlayerInfo[])typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool", Priv).GetValue(Host.NetworkService);
            foreach (var info in pool)
                if (info.IsActive && info.PlayerId == playerId)
                    return info;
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

        // A new connection presents a reconnect request to the host.
        private List<INetworkMessage> Request(ReconnectRequestMessage request)
        {
            var transport = new TestTransport();
            transport.Connect("localhost", 7777);
            transport.Send(0, new MessageSerializer().Serialize(request), DeliveryMethod.ReliableOrdered);
            Host.NetworkService.Update();
            return Drain(transport);
        }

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

        // ── T3: the issue, peer-to-peer ──

        [Test]
        public void AnotherGuestWithTheMagic_CannotTakeADisconnectedGuestsSlot()
        {
            _harness.CreateHost(4);
            var g1 = _harness.AddGuest();
            var g2 = _harness.AddGuest();
            _harness.StartPlaying();
            Run(20);
            int g2Id = g2.LocalPlayerId;
            _harness.DisconnectPeer(g2);
            Run(3);
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "precondition: the host holds g2's slot");

            var replies = Request(new ReconnectRequestMessage { SessionMagic = GuestMagic(g1), PlayerId = g2Id, DeviceId = "" });

            AssertRefusedAsInvalidPlayer(replies, "a request for g2 without g2's token");
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "g2's slot is still waiting for g2");
            Assert.IsNotNull(Slot(g2Id));

            _harness.ReconnectPeer(g2);

            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount(), "g2 itself reconnects");
        }

        // ── T3b: a guest the quorum-miss watchdog presumed dropped is still connected ──

        [Test]
        public void AGuestPresumedDropped_IsNotTakenOver_AndKeepsItsConnection()
        {
            _harness.WithSimulationConfig(new SimulationConfig { TickIntervalMs = 50, QuorumMissDropTicks = 10 });
            _harness.CreateHost(4);
            var g1 = _harness.AddGuest();
            var g2 = _harness.AddGuest();
            _harness.StartPlaying();
            Host.Engine.DisableTimeSync();
            foreach (var guest in _harness.Guests)
                guest.Engine.DisableTimeSync();
            _harness.AdvanceAllToTick(50);
            int g2Id = g2.LocalPlayerId;
            _harness.AdvanceWithStalledPeer(100, g2Id);
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "precondition: the watchdog presumed g2 dropped");
            Assert.IsTrue(Slot(g2Id).IsPresumedDrop, "precondition: g2's slot is a presumed drop");
            Assert.IsTrue(g2.Transport.IsConnected, "precondition: g2's connection is alive");

            var replies = Request(new ReconnectRequestMessage { SessionMagic = GuestMagic(g1), PlayerId = g2Id, DeviceId = "" });

            AssertRefusedAsInvalidPlayer(replies, "a request for presumed-dropped g2 without g2's token");
            Assert.IsTrue(g2.Transport.IsConnected, "the host keeps g2's connection");
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount());
        }

        // ── T10: a token goes only to its guest's connection ──

        [Test]
        public void NoOtherGuest_EverReceivesAGuestsToken()
        {
            _harness.CreateHost(4);
            var g1 = _harness.AddGuest();
            var g1Received = Record(g1.Transport);
            var g2 = _harness.AddGuest();
            var g2Received = Record(g2.Transport);
            _harness.StartPlaying();
            Run(20);
            var g3 = _harness.AddLateJoinGuest();
            var g3Received = Record(g3.Transport);
            Run(40);
            _harness.DisconnectPeer(g2);
            Run(3);
            _harness.ReconnectPeer(g2);
            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount(), "precondition: g2 reconnected");
            Run(20);

            long t1 = GuestToken(g1), t2 = GuestToken(g2), t3 = GuestToken(g3);
            Assert.AreNotEqual(0L, t1, "precondition: g1 was given a token");
            Assert.AreNotEqual(0L, t2, "precondition: g2 was given a token");
            Assert.AreNotEqual(0L, t3, "precondition: the late joiner was given a token");
            Assert.IsTrue(AnyContains(g3Received, t3), "the late joiner received its own token");

            Assert.IsFalse(AnyContains(g1Received, t2), "g1 received g2's token");
            Assert.IsFalse(AnyContains(g1Received, t3), "g1 received the late joiner's token");
            Assert.IsFalse(AnyContains(g2Received, t1), "g2 received g1's token");
            Assert.IsFalse(AnyContains(g2Received, t3), "g2 received the late joiner's token");
            Assert.IsFalse(AnyContains(g3Received, t1), "the late joiner received g1's token");
            Assert.IsFalse(AnyContains(g3Received, t2), "the late joiner received g2's token");
        }

        // ── T6: a player id given again before the match ──

        [Test]
        public void TheTokenOfAGuestWhoLeftBeforeTheMatch_DoesNotReconnectTheNextGuestGivenItsId()
        {
            _harness.CreateHost(4);
            var x = _harness.AddGuest();
            int xId = x.LocalPlayerId;
            long xToken = GuestToken(x);
            x.Transport.Disconnect();
            ((List<TestPeer>)typeof(KlothoTestHarness).GetField("_guests", Priv).GetValue(_harness)).Remove(x);
            _harness.PumpMessages();
            var y = _harness.AddGuest();
            _harness.AddGuest();
            Assert.AreEqual(xId, y.LocalPlayerId, "precondition: the next guest is given the id x had");
            Assert.AreNotEqual(xToken, GuestToken(y), "precondition: the next guest is given its own token");
            _harness.StartPlaying();
            Run(20);
            _harness.DisconnectPeer(y);
            Run(3);

            var replies = Request(new ReconnectRequestMessage { SessionMagic = GuestMagic(y), PlayerId = y.LocalPlayerId, DeviceId = "", ReconnectToken = xToken });

            AssertRefusedAsInvalidPlayer(replies, "a request with the token x was given");
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "y's slot is still waiting for y");

            _harness.ReconnectPeer(y);

            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount(), "y itself reconnects");
        }

        // ── a guest built from a KlothoConnection result ──

        [Test]
        public void ALateJoinerThroughKlothoConnection_HoldsItsToken_AndReconnectsWithIt()
        {
            _harness.CreateHost(4);
            _harness.AddGuest();
            _harness.StartPlaying();
            Run(20);
            var joiner = _harness.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            Run(40);
            long token = GuestToken(joiner);
            Assert.AreNotEqual(0L, token, "the late joiner holds a token");
            var hostTokens = (Dictionary<int, long>)typeof(KlothoNetworkService).GetField("_reconnectTokens", Priv).GetValue(Host.NetworkService);
            Assert.AreEqual(hostTokens[joiner.LocalPlayerId], token, "the late joiner holds the token the host takes for it");
            _harness.DisconnectPeer(joiner);
            Run(3);
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "precondition: the host holds the late joiner's slot");

            _harness.ReconnectPeer(joiner);

            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount(), "the late joiner reconnects with its token");
        }

        // ── T17: the accepted connection drops before the guest reads the accept ──

        [Test]
        public void AReconnectWhoseConnectionDropsUnread_IsTakenAgainWithTheSameToken()
        {
            _harness.CreateHost(4);
            _harness.AddGuest();
            var g2 = _harness.AddGuest();
            _harness.StartPlaying();
            Run(20);
            int g2Id = g2.LocalPlayerId;
            long token = GuestToken(g2);
            Assert.AreNotEqual(0L, token, "precondition: g2 was given a token");
            _harness.DisconnectPeer(g2);
            Run(3);
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "precondition: the host holds g2's slot");

            var first = new TestTransport();
            first.Connect("localhost", 7777);
            first.Send(0, new MessageSerializer().Serialize(new ReconnectRequestMessage { SessionMagic = GuestMagic(g2), PlayerId = g2Id, DeviceId = "", ReconnectToken = token }), DeliveryMethod.ReliableOrdered);
            Host.NetworkService.Update();
            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount(), "precondition: the host took the first request");
            first.Disconnect();
            Host.NetworkService.Update();
            Run(2);
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "precondition: the host holds g2's slot again");

            var replies = Request(new ReconnectRequestMessage { SessionMagic = GuestMagic(g2), PlayerId = g2Id, DeviceId = "", ReconnectToken = token });

            AssertAccepted(replies, g2Id, "g2's second request with the same token");
            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount());
        }

        // ── a guest past its reconnect window ──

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

        private static IPlayerInfo PlayerOf(TestPeer peer, int playerId)
        {
            foreach (var player in peer.NetworkService.Players)
                if (player.PlayerId == playerId)
                    return player;
            return null;
        }

        private static PlayerConnectionState? StateOf(TestPeer peer, int playerId)
            => PlayerOf(peer, playerId)?.ConnectionState;

        // The guest's own request, with its token, reaches the host in the frame its window ran out, ahead of that
        // frame's timeout check. It is refused as timed out, and the guest leaves in that frame as it does when no
        // request comes: the host stops waiting for its input, verification goes on, and the quorum-miss watchdog
        // (off at 0) has nobody to put back.
        [TestCase(0, true)]
        [TestCase(20, true)]
        [TestCase(0, false)]
        [TestCase(20, false)]
        public void AGuestPastItsWindow_LeavesInThatFrame_AndVerificationGoesOn(int quorumMissDropTicks, bool ownRequest)
        {
            _harness.WithSimulationConfig(new SimulationConfig { QuorumMissDropTicks = quorumMissDropTicks });
            _harness.CreateHost(4);
            var g1 = _harness.AddGuest();
            var g2 = _harness.AddGuest();
            _harness.StartPlaying();
            _harness.AdvanceAllToTick(30);
            int g2Id = g2.LocalPlayerId;
            long token = GuestToken(g2);
            _harness.DisconnectPeer(g2);
            _harness.AdvanceWithStalledPeer(45, g2Id);
            Assert.IsNotNull(Slot(g2Id), "precondition: the host holds g2's slot");
            Slot(g2Id).DisconnectTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 120_000;
            int left = 0;
            Host.NetworkService.OnPlayerLeft += player => { if (player.PlayerId == g2Id) left++; };

            if (ownRequest)
                AssertRefusedAsTimedOut(
                    Request(new ReconnectRequestMessage { SessionMagic = GuestMagic(g2), PlayerId = g2Id, DeviceId = "", ReconnectToken = token }),
                    "g2's own request past its window");
            else
                Host.NetworkService.Update();

            Assert.AreEqual(1, left, "g2 leaves the room in that frame");
            Assert.IsNull(PlayerOf(Host, g2Id), "the host no longer lists g2");
            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount());

            int target = Host.CurrentTick + 100;
            _harness.AdvanceWithStalledPeer(target, g2Id);

            Assert.GreaterOrEqual(Host.Engine.LastVerifiedTick, target - 5, "the host keeps verifying");
            Assert.GreaterOrEqual(g1.Engine.LastVerifiedTick, target - 5, "g1 keeps verifying");
            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount(), "no watchdog puts g2 back");
            Assert.AreEqual(1, left);
            Assert.IsNull(PlayerOf(g1, g2Id), "g1 no longer lists g2");
        }

        // ── the roster a reconnected guest is given ──

        // The host's player id is 0, the same as an empty slot of the disconnected-player pool; the host is
        // connected in the roster a reconnected guest is given.
        [Test]
        public void AGuestReconnectedInSession_SeesTheHostConnected()
        {
            _harness.CreateHost(4);
            var g1 = _harness.AddGuest();
            _harness.AddGuest();
            _harness.StartPlaying();
            _harness.AdvanceAllToTick(30);
            _harness.DisconnectPeer(g1);
            _harness.AdvanceWithStalledPeer(50, g1.LocalPlayerId);

            _harness.ReconnectPeer(g1);
            _harness.PumpMessages(20);
            Assert.AreEqual(0, _harness.GetDisconnectedPlayerCount(), "precondition: g1 reconnected");

            Assert.AreEqual(PlayerConnectionState.Connected, StateOf(g1, Host.LocalPlayerId), "g1 sees the host connected");

            _harness.AdvanceAllToTick(Host.CurrentTick + 100);

            Assert.AreEqual(PlayerConnectionState.Connected, StateOf(g1, Host.LocalPlayerId), "and still does 100 ticks later");
        }

        [Test]
        public void AGuestReconnectedFromSavedCredentials_SeesTheHostConnected()
        {
            _harness.CreateHost(4);
            var g1 = _harness.AddGuest();
            _harness.AddGuest();
            _harness.StartPlaying();
            _harness.AdvanceAllToTick(30);
            _harness.DisconnectPeer(g1);
            _harness.AdvanceWithStalledPeer(50, g1.LocalPlayerId);

            var restarted = _harness.ColdReconnectGuest(g1, new TestTransport(), insideConnectionCallback: false, deterministicHash: false);

            Assert.AreEqual(PlayerConnectionState.Connected, StateOf(restarted, Host.LocalPlayerId), "the restarted guest sees the host connected");
            Assert.AreEqual(PlayerConnectionState.Connected, StateOf(restarted, restarted.LocalPlayerId), "and itself connected");
        }

        // A guest still disconnected stays disconnected in the roster another reconnecting guest is given.
        [Test]
        public void AGuestReconnectedWhileAnotherIsDisconnected_SeesThatGuestDisconnected()
        {
            _harness.CreateHost(4);
            var g1 = _harness.AddGuest();
            var g2 = _harness.AddGuest();
            _harness.AddGuest();
            _harness.StartPlaying();
            _harness.AdvanceAllToTick(30);
            _harness.DisconnectPeer(g2);
            _harness.AdvanceWithStalledPeer(45, g2.LocalPlayerId);
            _harness.DisconnectPeer(g1);
            _harness.AdvanceWithStalledPeer(60, g1.LocalPlayerId);
            Assert.AreEqual(2, _harness.GetDisconnectedPlayerCount(), "precondition: the host holds both slots");

            _harness.ReconnectPeer(g1);
            _harness.PumpMessages(20);
            Assert.AreEqual(1, _harness.GetDisconnectedPlayerCount(), "precondition: g1 reconnected and g2 did not");

            Assert.AreEqual(PlayerConnectionState.Disconnected, StateOf(g1, g2.LocalPlayerId), "g1 sees g2 disconnected");
            Assert.AreEqual(PlayerConnectionState.Connected, StateOf(g1, g1.LocalPlayerId), "g1 sees itself connected");
        }
    }
}
