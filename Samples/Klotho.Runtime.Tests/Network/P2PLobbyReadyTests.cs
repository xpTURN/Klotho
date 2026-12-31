using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// The players of a peer-to-peer room get ready while peers come and go. A room whose guests have left takes the host's
    /// ready as a fresh one does, and a ready given while a peer's handshake runs counts at once. The match starts once every
    /// player is ready and nobody is coming in: a peer whose handshake runs holds the start until it is a player or gone,
    /// for ten seconds at most, and not when the room is full. Peers that come one after another hold it for ten seconds in
    /// all. A ready the service cannot take is logged, but not during a match.
    /// </summary>
    [TestFixture]
    public class P2PLobbyReadyTests
    {
        // How long peers that never finish their handshakes hold the start.
        const int LongestWaitMs = 10000;

        static readonly FieldInfo GameStartTimeField = typeof(KlothoNetworkService).GetField("_gameStartTime", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly FieldInfo PeerConnectedAtMsField = typeof(KlothoNetworkService).GetField("_peerConnectedAtMs", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly FieldInfo AllReadySinceMsField = typeof(KlothoNetworkService).GetField("_allReadySinceMs", BindingFlags.NonPublic | BindingFlags.Instance);

        sealed class Guest
        {
            public readonly TestTransport Transport = new TestTransport();
            public KlothoNetworkService Service;
        }

        readonly LogCapture _log = new LogCapture();
        readonly List<Guest> _guests = new List<Guest>();
        KlothoNetworkService _host;
        TestTransport _hostTransport;

        [SetUp]
        public void SetUp()
        {
            Assert.IsNotNull(PeerConnectedAtMsField, "a reflected field is missing");
            Assert.IsNotNull(AllReadySinceMsField, "a reflected field is missing");
            Assert.IsNotNull(GameStartTimeField, "a reflected field is missing");
            TestTransport.Reset();
            StreamPool.Clear();
            _log.Clear();
            _guests.Clear();
            _host = null;
        }

        [TearDown]
        public void TearDown() => TestTransport.Reset();

        // ── A room ──

        static KlothoNetworkService NewService(TestTransport transport, IKLogger logger, int minPlayers = 2, KlothoNetworkService service = null)
        {
            service ??= new KlothoNetworkService();
            // A simulation that is not an EcsSimulation has no component layout of its own to compare with a session's.
            var engine = new KlothoEngine(new SimulationConfig(), new SessionConfig { MaxSpectators = 1, MinPlayers = minPlayers }) { AllowLayoutMismatch = true };
            var commands = new CommandFactory();
            service.Initialize(transport, commands, logger);
            engine.Initialize(new TestSimulation(), service, logger);
            engine.SetCommandFactory(commands);
            service.SubscribeEngine(engine);
            return service;
        }

        void OpenRoom(int players = 4, int minPlayers = 2)
        {
            _hostTransport = new TestTransport();
            _host = NewService(_hostTransport, _log, minPlayers, _host);
            _hostTransport.Listen("localhost", 7777, 4);
            _host.CreateRoom("room", players);
        }

        void LeaveTheRoom()
        {
            _host.LeaveRoom();
            _hostTransport.Disconnect();
            _guests.Clear();
        }

        // A guest that has joined the room.
        Guest Join()
        {
            var guest = Connect();
            Frames();
            Assert.AreEqual(SessionPhase.Synchronized, guest.Service.Phase, "precondition: the guest is in the room");
            return guest;
        }

        // A guest whose handshake runs.
        Guest BeginToJoin()
        {
            var guest = Connect();
            Frames(2);
            AssertAHandshakeRuns();
            return guest;
        }

        Guest Connect()
        {
            var guest = new Guest();
            guest.Service = NewService(guest.Transport, null);
            guest.Service.JoinRoom("room");
            guest.Transport.Connect("localhost", 7777);
            _guests.Add(guest);
            return guest;
        }

        // A connection that never says anything.
        TestTransport ConnectASilentPeer()
        {
            var transport = new TestTransport();
            transport.Connect("localhost", 7777);
            Frames(2);
            AssertAHandshakeRuns();
            return transport;
        }

        void ConnectASpectator()
        {
            var transport = new TestTransport();
            transport.Connect("localhost", 7777);
            transport.Send(0, new MessageSerializer().Serialize(new SpectatorJoinMessage()), DeliveryMethod.Reliable);
            Frames(1);
            Assert.AreEqual(1, _host.SpectatorCount, "precondition: the spectator is in the room");
        }

        void AssertAHandshakeRuns() => Assert.AreEqual(SessionPhase.Syncing, _host.Phase, "precondition: a handshake runs");

        void Leave(Guest guest)
        {
            _guests.Remove(guest);
            guest.Transport.Disconnect();
            Frames(1);
        }

        // A handshake takes 5 round trips.
        void Frames(int count = 12)
        {
            for (int i = 0; i < count; i++)
            {
                _host.Update();
                foreach (var guest in _guests)
                    guest.Service.Update();
            }
        }

        void GetReady(Guest guest)
        {
            guest.Service.SetReady(true);
            Frames(2);
        }

        bool HostIsReady => _host.Players.Single(p => p.PlayerId == _host.LocalPlayerId).IsReady;

        bool Started => _host.Phase == SessionPhase.Countdown || _host.Phase == SessionPhase.Playing;

        // ── The host's ready ──

        [Test]
        public void AHostWhoseGuestHasLeft_GetsReady_AndTheNextGuestStartsTheMatch()
        {
            OpenRoom();
            var fresh = _host.Phase;
            Leave(Join());
            Assert.AreEqual(1, _host.PlayerCount, "precondition: the host is alone");

            Assert.AreEqual(fresh, _host.Phase, "the room is in the phase of a fresh one");
            _host.SetReady(true);

            Assert.IsTrue(HostIsReady, "the host is ready while it is alone");
            GetReady(Join());
            Assert.IsTrue(Started, $"the match starts once the next guest is ready: {_host.Phase}");
        }

        // A guest in the room hears of it at once, and the one coming in finds it in the roster it is let in with.
        [Test]
        public void AReadyDuringAHandshake_CountsAtOnce_ForEveryPlayer()
        {
            OpenRoom();
            bool heard = false, listed = false;
            Hear<PlayerReadyMessage>(Join(), m => heard |= m.PlayerId == _host.LocalPlayerId && m.IsReady);
            Hear<SyncCompleteMessage>(BeginToJoin(), m => listed |= m.Roster.Any(e => e.PlayerId == _host.LocalPlayerId && e.ReadyState != 0));

            _host.SetReady(true);

            Assert.IsTrue(HostIsReady, "the host is ready while the handshake runs");
            Assert.IsTrue(heard, "the guest in the room hears of it");
            AssertAHandshakeRuns();
            Frames();
            Assert.IsTrue(listed, "the one that comes in finds the host ready");
        }

        static void Hear<T>(Guest guest, Action<T> message) where T : NetworkMessageBase
        {
            var serializer = new MessageSerializer();
            guest.Transport.DropIncoming = (from, data) =>
            {
                if (serializer.Deserialize(data) is T heard)
                    message(heard);
                return false;
            };
        }

        // A guest gets ready before the handshake is over.
        [Test]
        public void AReadyTakenBackDuringAHandshake_CountsAtOnce()
        {
            OpenRoom();
            var first = Join();
            _host.SetReady(true);
            Assert.IsTrue(HostIsReady, "precondition: the host is ready");
            var second = BeginToJoin();

            _host.SetReady(false);

            Assert.IsFalse(HostIsReady);
            GetReady(first);
            Leave(second);
            Frames();
            Assert.AreEqual(2, _host.PlayerCount, "precondition: the handshake is over");
            Assert.IsFalse(Started, $"the match does not start against the host: {_host.Phase}");
        }

        // ── A start during a handshake ──

        public enum Last { TheHostGetsReady, AGuestGetsReady, AGuestThatWasNotReadyLeaves }

        // A player whose handshake ends after the start comes in as a late joiner, or not at all.
        [Test]
        public void APlayerInItsHandshake_ComesIn_BeforeTheMatchStarts([Values] Last last)
        {
            OpenRoom();
            var first = Join();
            var other = last == Last.AGuestThatWasNotReadyLeaves ? Join() : null;
            if (last != Last.TheHostGetsReady)
                _host.SetReady(true);
            if (last != Last.AGuestGetsReady)
                GetReady(first);
            var coming = BeginToJoin();

            if (last == Last.TheHostGetsReady)
                _host.SetReady(true);
            else if (last == Last.AGuestGetsReady)
                GetReady(first);
            else
                Leave(other);
            Frames();

            Assert.AreEqual(3, _host.PlayerCount, $"players: {_host.Phase}");
            Assert.AreEqual(SessionPhase.Synchronized, coming.Service.Phase, "the player is in the room");
            Assert.IsTrue(HostIsReady);
            Assert.IsFalse(Started, "the match waits for its ready");
            GetReady(coming);
            Assert.IsTrue(Started, $"the match starts once it is ready: {_host.Phase}");
        }

        // The spectator's join ends the host's Syncing phase, and the handshake of the player runs on.
        [Test]
        public void ASpectatorThatComesIn_DoesNotStartTheMatchWithoutThePlayerInItsHandshake()
        {
            OpenRoom();
            GetReady(Join());
            var coming = BeginToJoin();
            _host.SetReady(true);

            ConnectASpectator();
            Assert.AreEqual(2, _host.PlayerCount, "precondition: the player's handshake runs");
            Frames();

            Assert.AreEqual(3, _host.PlayerCount, $"players: {_host.Phase}");
            Assert.AreEqual(SessionPhase.Synchronized, coming.Service.Phase, "the player is in the room");
            Assert.IsTrue(HostIsReady);
        }

        // An app that kept the credentials of an earlier match asks for its place, is refused, and keeps its link.
        [Test]
        public void ARefusedReconnect_DoesNotHoldTheStart()
        {
            OpenRoom();
            var guest = Join();
            var refused = new TestTransport();
            refused.Connect("localhost", 7777);
            refused.Send(0, new MessageSerializer().Serialize(new ReconnectRequestMessage { SessionMagic = 1, PlayerId = 1, DeviceId = "x" }), DeliveryMethod.Reliable);
            Frames(1);
            _host.SetReady(true);

            GetReady(guest);

            Assert.IsTrue(refused.IsConnected, "precondition: the link is still up");
            Assert.IsTrue(Started, $"{_host.Phase}");
        }

        [Test]
        public void AHandshakeThatBreaksOff_StartsTheMatch()
        {
            OpenRoom();
            GetReady(Join());
            var coming = BeginToJoin();
            _host.SetReady(true);
            Frames(1);
            Assert.IsFalse(Started, "the start waits for the handshake");

            Leave(coming);

            Assert.IsTrue(Started, $"{_host.Phase}");
        }

        // Nobody gets ready any more.
        [Test]
        public void AGuestThatWasNotReady_AndLeaves_StartsTheMatchOfTheOthers()
        {
            OpenRoom();
            GetReady(Join());
            var last = Join();
            _host.SetReady(true);
            Frames(2);
            Assert.IsFalse(Started, "the start waits for the guest that is not ready");

            Leave(last);

            Assert.IsTrue(Started, $"{_host.Phase}");
        }

        [Test]
        public void APeerThatNeverFinishesItsHandshake_HoldsTheStartForTenSeconds()
        {
            OpenRoom();
            GetReady(Join());
            ConnectASilentPeer();
            _host.SetReady(true);

            Frames(3);
            Assert.IsFalse(Started, "at once");
            LetTimePass(LongestWaitMs - 2000);
            Frames(3);
            Assert.IsFalse(Started, "after eight seconds");
            LetTimePass(2000);
            Frames(1);

            Assert.IsTrue(Started, $"after ten seconds: {_host.Phase}");
        }

        // An app that breaks down as it comes in and starts again, say, whose lost link the host still has.
        [Test]
        public void PeersThatComeOneAfterAnother_HoldTheStartForTenSecondsInAll([Values(false, true)] bool theyBeginTheirHandshake)
        {
            OpenRoom();
            GetReady(Join());
            var last = Next();
            _host.SetReady(true);

            for (int waited = 2000; waited < LongestWaitMs; waited += 2000)
            {
                LetTimePass(2000);
                var next = Next();
                last.Disconnect();
                last = next;
                Assert.IsFalse(Started, $"after {waited} ms");
            }
            LetTimePass(2000);
            Frames(1);

            Assert.IsTrue(Started, $"after ten seconds: {_host.Phase}");

            TestTransport Next()
            {
                if (!theyBeginTheirHandshake)
                    return ConnectASilentPeer();
                var guest = BeginToJoin();
                _guests.Remove(guest);
                return guest.Transport;
            }
        }

        [Test]
        public void APeerThatHasBeenSilentForTenSeconds_DoesNotHoldTheStart()
        {
            OpenRoom();
            var guest = Join();
            ConnectASilentPeer();
            _host.SetReady(true);
            LetTimePass(LongestWaitMs);

            GetReady(guest);

            Assert.IsTrue(Started, $"{_host.Phase}");
        }

        // The peer the start waits for first is gone before the handshake of the player is over.
        [Test]
        public void APlayerThatConnectsWhileTheStartWaits_ComesIn()
        {
            OpenRoom();
            GetReady(Join());
            var silent = ConnectASilentPeer();
            _host.SetReady(true);
            LetTimePass(LongestWaitMs - 2000);
            Frames(1);
            Assert.IsFalse(Started, "precondition: the start waits");

            var coming = BeginToJoin();
            silent.Disconnect();
            Frames();

            Assert.AreEqual(3, _host.PlayerCount, $"players: {_host.Phase}");
            Assert.AreEqual(SessionPhase.Synchronized, coming.Service.Phase, "the player is in the room");
            Assert.IsFalse(Started, "the match waits for its ready");
        }

        public enum Unready { APlayerComesIn, AGuestTakesItsReadyBack }

        // The ten seconds are over by then, counted from when every player was ready first.
        [Test]
        public void OnceEveryPlayerIsReadyAgain_TheStartWaitsForTenSecondsAnew([Values] Unready unready)
        {
            OpenRoom();
            var guest = Join();
            GetReady(guest);
            ConnectASilentPeer();
            _host.SetReady(true);
            LetTimePass(LongestWaitMs - 2000);
            Frames(1);
            Assert.IsFalse(Started, "precondition: the start waits");
            var last = guest;
            if (unready == Unready.APlayerComesIn)
                last = Join();
            else
                guest.Service.SetReady(false);
            Frames(2);
            LetTimePass(LongestWaitMs);
            var coming = BeginToJoin();

            GetReady(last);
            Frames();

            Assert.IsFalse(Started, "the match waits for the player that comes in");
            Assert.AreEqual(SessionPhase.Synchronized, coming.Service.Phase, "the player is in the room");
        }

        // The guest is a session, which holds the room's players: a service alone does not get them.
        [Test]
        public void WhileTheStartWaits_AGuestSeesEveryoneReady_AndDoesNotStart()
        {
            OpenRoom();
            var transport = new TestTransport();
            KlothoSession session = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, result => session = KlothoSession.Create(new KlothoSessionSetup
            {
                Connection = result, SimulationCallbacks = new EmptyWorld(), SessionConfig = new SessionConfig(), EnableReplayRecording = false, AllowLayoutMismatch = true,
            }), e => Assert.Fail(e.Message), null);
            for (int i = 0; i < 30 && session == null; i++)
            {
                _host.Update();
                connection.Update();
            }
            Assert.IsNotNull(session, "precondition: the guest is in the room");
            session.SetReady(true);
            _host.Update();
            ConnectASilentPeer();
            _host.SetReady(true);
            for (int i = 0; i < 5; i++)
            {
                session.Update(0.025f);
                _host.Update();
            }

            Assert.AreEqual(2, session.NetworkService.PlayerCount, "precondition: the guest holds the room's players");
            Assert.IsTrue(session.NetworkService.AllPlayersReady, "everyone is ready for the guest");
            Assert.AreEqual(SessionPhase.Synchronized, session.NetworkService.Phase, "the guest waits for the host");
            Assert.IsFalse(Started, "the host waits for the handshake");
            LetTimePass(LongestWaitMs);
            _host.Update();
            session.Update(0.025f);
            Assert.AreEqual(SessionPhase.Countdown, session.NetworkService.Phase, "the guest starts with the host");
            session.Stop(saveReplay: false);
        }

        sealed class EmptyWorld : ISimulationCallbacks
        {
            public void RegisterSystems(EcsSimulation simulation) { }
            public void OnInitializeWorld(IKlothoEngine engine) { }
            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }
            public void OnPollInput(int playerId, int tick, ICommandSender sender) { }
        }

        // The connections, and the wait of the start, are that much older for the host.
        void LetTimePass(int ms)
        {
            var connectedAt = (Dictionary<int, long>)PeerConnectedAtMsField.GetValue(_host);
            foreach (int peer in connectedAt.Keys.ToList())
                connectedAt[peer] -= ms;
            long readySince = (long)AllReadySinceMsField.GetValue(_host);
            if (readySince != 0)
                AllReadySinceMsField.SetValue(_host, readySince - ms);
        }

        [Test]
        public void AFullRoom_StartsWithoutThePeerThatConnects()
        {
            OpenRoom(players: 2);
            var guest = Join();
            _host.SetReady(true);
            ConnectASilentPeer();

            GetReady(guest);

            Assert.IsTrue(Started, $"{_host.Phase}");
        }

        [Test]
        public void ASpectatorInTheRoom_DoesNotHoldTheStart()
        {
            OpenRoom();
            var guest = Join();
            ConnectASpectator();
            _host.SetReady(true);

            GetReady(guest);

            Assert.IsTrue(Started, $"{_host.Phase}");
        }

        // The same service opens the next room.
        [Test]
        public void APeerOfTheRoomBefore_DoesNotHoldTheStart()
        {
            OpenRoom();
            Join();
            ConnectASilentPeer();
            LeaveTheRoom();
            OpenRoom();
            _host.SetReady(true);

            GetReady(Join());

            Assert.IsTrue(Started, $"{_host.Phase}");
        }

        // The host gets ready before its first update in the next room.
        [Test]
        public void TheWaitOfTheRoomBefore_DoesNotCount()
        {
            OpenRoom(minPlayers: 1);
            ConnectASilentPeer();
            _host.SetReady(true);
            LetTimePass(LongestWaitMs / 2);
            Assert.IsFalse(Started, "precondition: the start waits");
            LeaveTheRoom();
            LetTimePass(LongestWaitMs / 2);
            OpenRoom(minPlayers: 1);
            Connect();
            AssertAHandshakeRuns();

            _host.SetReady(true);
            Frames();

            Assert.IsFalse(Started, "the match waits for the player that comes in");
            Assert.AreEqual(2, _host.PlayerCount, $"players: {_host.Phase}");
        }

        // The host is alone again after a match that was cut, and still ready.
        [Test]
        public void TheWaitBeforeAMatchThatWasCut_DoesNotCount()
        {
            OpenRoom(minPlayers: 1);
            var guest = Join();
            GetReady(guest);
            _host.SetReady(true);
            Assert.IsTrue(Started, "precondition: the match starts");
            GameStartTimeField.SetValue(_host, 0L);
            Frames(1);
            Assert.AreEqual(SessionPhase.Playing, _host.Phase, "precondition: the match runs");
            LetTimePass(LongestWaitMs);
            _host.Phase = SessionPhase.Disconnected;
            Leave(guest);
            Assert.AreEqual(SessionPhase.Lobby, _host.Phase, "precondition: the host is alone");
            Assert.IsTrue(HostIsReady, "precondition: the host is still ready");

            var next = Connect();
            Frames();

            Assert.IsFalse(Started, "the match waits for the player that comes in");
            Assert.AreEqual(SessionPhase.Synchronized, next.Service.Phase, "the player is in the room");
        }

        [Test]
        public void APeerOfTheRoomBefore_DoesNotCountAsAHandshake()
        {
            OpenRoom();
            Join();
            ConnectASilentPeer();
            LeaveTheRoom();
            OpenRoom();

            Leave(BeginToJoin());

            Assert.AreEqual(SessionPhase.Synchronized, _host.Phase);
        }

        // ── A ready the service cannot take ──

        int IgnoredReadies => _log.Entries.Count(e => e.Level == KLogLevel.Warning && e.Message.Contains("[SetReady]"));

        [Test]
        public void AnIgnoredReady_IsLogged_ButNotDuringAMatch()
        {
            _host = NewService(new TestTransport(), _log);
            _host.SetReady(true);
            Assert.AreEqual(1, IgnoredReadies, "before the room");

            OpenRoom();
            var guest = Join();
            _host.SetReady(true);
            GetReady(guest);
            Assert.IsTrue(Started, "precondition: the match starts");
            _host.SetReady(true);
            Assert.AreEqual(1, IgnoredReadies, "in the room, and in the countdown");
            GameStartTimeField.SetValue(_host, 0L);
            Frames(1);
            Assert.AreEqual(SessionPhase.Playing, _host.Phase, "precondition: the match runs");
            _host.SetReady(true);
            Assert.AreEqual(1, IgnoredReadies, "in the match");

            LeaveTheRoom();
            _host.SetReady(true);
            Assert.AreEqual(2, IgnoredReadies, "after the room");
        }

        // A guest that is not a player yet has no ready to give.
        [Test]
        public void AGuestsReady_BeforeItsHandshakeIsOver_IsIgnored_AndLogged()
        {
            OpenRoom();
            var guest = new Guest();
            guest.Service = NewService(guest.Transport, _log);
            guest.Service.JoinRoom("room");
            guest.Transport.Connect("localhost", 7777);
            _guests.Add(guest);
            int ignored = 0;
            for (int i = 0; i < 12 && guest.Service.Phase != SessionPhase.Synchronized; i++)
            {
                guest.Service.SetReady(true);
                Assert.AreEqual(++ignored, IgnoredReadies, $"in {guest.Service.Phase}");
                Frames(1);
            }

            Assert.Greater(ignored, 2, "precondition: the guest pressed during its handshake");
            Assert.AreEqual(SessionPhase.Synchronized, guest.Service.Phase, "precondition: the guest is in the room");
            Assert.IsTrue(_host.Players.All(p => !p.IsReady), "nobody is ready for the host");
            Assert.IsTrue(guest.Service.Players.All(p => !p.IsReady), "nobody is ready for the guest");
        }
    }
}
