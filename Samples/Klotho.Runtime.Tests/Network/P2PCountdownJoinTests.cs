using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A player who joins a peer-to-peer room while its countdown runs. The player comes in once the match has started, as
    /// a late joiner: it takes the state every player started with, the game seeds its world at its join, and no other
    /// player counts it among those it started with, however late that player's clock runs.
    ///
    /// Every peer is a KlothoSession with an EcsSimulation. The countdown ends when a test ends it.
    /// </summary>
    [TestFixture]
    public class P2PCountdownJoinTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const float FrameTime = 0.025f;
        const int CountdownMs = 600000;

        // One body for each player, which its commands move: for the players of the start from the engine's participants.
        sealed class Game : ISimulationCallbacks, IViewCallbacks, ICommandSystem
        {
            public readonly List<(int PlayerId, byte[] Entitlement)> Joined = new List<(int, byte[])>();
            public Action Started;
            public Action<IKlothoEngine> StateApplied;
            public int Seq, Activated;
            public int Bodies = 2;

            public void RegisterSystems(EcsSimulation simulation) => simulation.AddSystem(this, SystemPhase.PreUpdate);

            public void OnFullStateApplied(IKlothoEngine engine, Frame frame) => StateApplied?.Invoke(engine);

            public void OnInitializeWorld(IKlothoEngine engine)
            {
                for (int player = 0; player < Bodies; player++)
                    AddBody(engine.InitFrame, player);
            }

            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId)
            {
                Joined.Add((playerId, engine.GetPlayerEntitlement(playerId)));
                AddBody(frame, playerId);
            }

            static void AddBody(Frame frame, int playerId)
            {
                var body = frame.CreateEntity();
                frame.Add(body, new OwnerComponent { OwnerId = playerId });
                frame.Add(body, new TransformComponent());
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
                var move = CommandPool.Get<ColdReconnectContinuousCommand>();
                move.PlayerId = playerId;
                move.Tick = tick;
                move.Seq = Seq++;
                sender.Send(move);
            }

            public void OnGameStart(IKlothoEngine engine) => Started?.Invoke();
            public void OnTickExecuted(int tick) { }
            public void OnLateJoinActivated(IKlothoEngine engine) => Activated++;
        }

        // Accepts every ticket and gives the player the one byte it holds.
        sealed class Lobby : IPlayerIdentityValidator, IPropagatedTicketVerifier, IPlayerConfigEntitlementGuard
        {
            sealed class Done : IIdentityValidation
            {
                public bool Throws;
                public bool IsComplete => Throws ? throw new InvalidOperationException("the validator's check") : true;
                public IdentityValidationOutcome Outcome { get; set; }
                public void Dispose() { }
            }

            static IdentityValidationOutcome Accept(string ticket)
                => IdentityValidationOutcome.Accept(ticket, ticket, string.IsNullOrEmpty(ticket) ? null : new[] { byte.Parse(ticket) });

            public string Refused, Throws, CheckThrows, VerifierThrowsAt;
            // What the host asked, in order.
            public readonly List<(string Ticket, bool IsLateJoin)> Asked = new List<(string, bool)>();

            public IIdentityValidation BeginValidate(in IdentityValidationRequest request)
            {
                Asked.Add((request.Ticket, request.IsLateJoin));
                if (request.Ticket == Throws)
                    throw new InvalidOperationException("the validator");
                return new Done { Throws = request.Ticket == CheckThrows, Outcome = request.Ticket == Refused ? IdentityValidationOutcome.Reject(JoinFailReason.IdentityInvalid.ToWireCode()) : Accept(request.Ticket) };
            }

            public IdentityValidationOutcome ReverifyPropagatedTicket(string ticket)
                => ticket == VerifierThrowsAt ? throw new InvalidOperationException("the verifier") : Accept(ticket);
            public PlayerConfigVerdict Check(int playerId, byte[] entitlement, PlayerConfigBase selection) => PlayerConfigVerdict.Pass();
        }

        sealed class AGuardThatThrows : IPlayerConfigEntitlementGuard
        {
            public int At;
            public PlayerConfigVerdict Check(int playerId, byte[] entitlement, PlayerConfigBase selection)
                => playerId == At ? throw new InvalidOperationException("the guard") : PlayerConfigVerdict.Pass();
        }

        // Takes nothing from the host, and from any other player what its ticket allows.
        sealed class StrictGuard : IPlayerConfigEntitlementGuard
        {
            public PlayerConfigVerdict Check(int playerId, byte[] entitlement, PlayerConfigBase selection)
                => playerId == 0 ? PlayerConfigVerdict.Reject(JoinFailReason.IdentityInvalid.ToWireCode()) : PlayerConfigVerdict.Clamp(new LimitBlobPlayerConfig { Blob = entitlement });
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
            public readonly Dictionary<int, long> States = new Dictionary<int, long>();
            public KlothoConnection Connection;
            public ConnectionResult Result;
            public JoinFailReason? Refused;
            public KlothoSession Session;
            public int Desyncs, Resyncs, Left, Recorded = -1;
            public bool SessionWaits;
            public Action SessionMade;
            public readonly List<ReconnectRejectReason> ReconnectsFailed = new List<ReconnectRejectReason>();
            public KlothoNetworkService Service => (KlothoNetworkService)Session.NetworkService;
        }

        static readonly FieldInfo GameStartTime = typeof(KlothoNetworkService).GetField("_gameStartTime", Priv);
        static readonly FieldInfo AllReadySince = typeof(KlothoNetworkService).GetField("_allReadySinceMs", Priv);
        static readonly FieldInfo SyncStates = typeof(KlothoNetworkService).GetField("_peerSyncStates", Priv);
        static readonly FieldInfo ConnectStart = typeof(KlothoConnection).GetField("_connectStartMs", Priv);

        readonly LogCapture _log = new LogCapture();
        readonly Lobby _lobby = new Lobby();
        Lobby _guestLobby;
        IPlayerConfigEntitlementGuard _hostGuard, _guestGuard;
        readonly List<Peer> _peers = new List<Peer>();
        Peer _host;
        bool _allowLateJoin;
        int _connectTimeoutMs;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _peers.Clear();
            _log.Clear();
            _allowLateJoin = true;
            _connectTimeoutMs = 15000;
            _lobby.Refused = _lobby.Throws = _lobby.CheckThrows = _lobby.VerifierThrowsAt = null;
            _lobby.Asked.Clear();
            _guestLobby = _lobby;
            _hostGuard = _guestGuard = _lobby;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var peer in _peers)
            {
                peer.Connection?.Dispose();
                peer.Session?.Stop(saveReplay: false);
            }
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── The room ──

        SessionConfig SessionConfig(int maxPlayers = 4) => new SessionConfig
        {
            CountdownDurationMs = CountdownMs, MinPlayers = 2, MaxPlayers = maxPlayers, AllowLateJoin = _allowLateJoin, LateJoinDelayTicks = 10, MaxSpectators = 4, RandomSeed = 77,
        };

        void Watch(Peer peer)
        {
            var engine = peer.Session.Engine;
            engine.OnDesyncDetected += (local, remote) => peer.Desyncs++;
            engine.OnResyncCompleted += tick => peer.Resyncs++;
            peer.Session.NetworkService.OnPlayerLeft += player => peer.Left++;
            peer.Service.OnReconnectFailed += reason => peer.ReconnectsFailed.Add(reason);
        }

        // The host and one guest, both ready, with the countdown running.
        Peer CountDown(int maxPlayers = 4, Action beforeReady = null, Action whenReady = null, Func<Peer> started = null)
        {
            _host = new Peer();
            _host.Session = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Transport = _host.Transport, SimulationCallbacks = _host.Game, ViewCallbacks = _host.Game,
                SimulationConfig = new SimulationConfig { Mode = NetworkMode.P2P, TickIntervalMs = 25, MaxRollbackTicks = 50, InputDelayTicks = 4, MaxEntities = 32 }, SessionConfig = SessionConfig(maxPlayers),
                IdentityValidator = _lobby, LocalIdentityTicket = "9", PlayerConfigEntitlementGuard = _hostGuard,
            });
            _peers.Add(_host);
            Watch(_host);
            _host.Session.HostGame("match", maxPlayers);
            _host.Transport.Listen("localhost", 7777, 8);

            var guest = Connect("1");
            Frames(100, until: () => guest.Session != null);
            Frames(4);
            beforeReady?.Invoke();
            _host.Session.SetReady(true);
            guest.Session.SetReady(true);
            if (whenReady != null)
            {
                Frames(3);
                whenReady();
            }
            if (started != null)
                guest = started();
            Frames(20, until: () => guest.Service.Phase == SessionPhase.Countdown);
            Assert.AreEqual((SessionPhase.Countdown, SessionPhase.Countdown), (_host.Service.Phase, guest.Service.Phase), "precondition: the countdown runs");
            return guest;
        }

        Peer Connect(string ticket)
        {
            var peer = new Peer();
            peer.Game.Seq = 100000 * (_peers.Count + 1);
            peer.Connection = KlothoConnection.Connect(peer.Transport, "localhost", 7777, result => peer.Result = result,
                e => peer.Refused = ((JoinFailedException)e).Reason, _log, identityProvider: new Ticket { Of = ticket }, connectTimeoutMs: _connectTimeoutMs);
            _peers.Add(peer);
            return peer;
        }

        void Frame()
        {
            TestTransport.AdvanceFrame();
            for (int i = 0; i < _peers.Count; i++)
            {
                var peer = _peers[i];
                if (peer.Session == null)
                {
                    peer.Connection.Update();
                    if (peer.Result == null || peer.SessionWaits)
                        continue;
                    peer.Session = KlothoSession.Create(new KlothoSessionSetup
                    {
                        Logger = _log, Connection = peer.Result, SimulationCallbacks = peer.Game, ViewCallbacks = peer.Game, SessionConfig = new SessionConfig(),
                        IdentityValidator = _guestLobby, PlayerConfigEntitlementGuard = _guestGuard,
                    });
                    Watch(peer);
                    peer.SessionMade?.Invoke();
                }
                if (peer.Session.IsStopped)
                    continue;
                peer.Session.Update(FrameTime);
                int verified = peer.Session.Engine.LastVerifiedTick;
                Record(peer, Math.Min(peer.Recorded, verified - 1) + 1);
                peer.Recorded = verified;
            }
        }

        // The peer's states from `from` to its verified tick, as far back as it holds them.
        static void Record(Peer peer, int from)
        {
            for (int tick = Math.Max(0, from); tick <= peer.Session.Engine.LastVerifiedTick; tick++)
            {
                if (peer.Session.Simulation.HasSnapshot(tick) && peer.Session.Simulation.TrySerializeFullStateAt(tick, out _, out long hash))
                    peer.States[tick] = hash;
            }
        }

        void Frames(int count, Func<bool> until = null)
        {
            for (int i = 0; i < count && (until == null || !until()); i++)
                Frame();
        }

        static void EndTheCountdownOf(Peer peer) => GameStartTime.SetValue(peer.Service, 0L);

        // For the host, whose countdown is over: how long it has waited for the guests to start.
        void TheMatchBegan(int msAgo) => GameStartTime.SetValue(_host.Service, _host.Service.SharedClock.SharedNow - msAgo);

        static int Slots(Peer peer) => peer.Session.Simulation.Frame.GetStorage<SessionParticipantComponent>().Count;

        // Runs on: no peer desyncs, and the ones in the match hold the host's state at every tick they both verified.
        void AssertAllInStep(int players, int frames = 200)
        {
            Frames(frames);
            // Once more: a tick a peer ran again after it had verified it has another state now.
            foreach (var peer in _peers.Where(p => p.Session != null && !p.Session.IsStopped))
                Record(peer, 0);
            foreach (var peer in _peers.Where(p => p.Session != null && !p.Session.IsStopped))
            {
                Assert.AreEqual((0, 0), (peer.Desyncs, peer.Resyncs), $"desyncs and resyncs of player {peer.Session.LocalPlayerId}");
                Assert.AreEqual((players, players), (peer.Session.PlayerCount, Slots(peer)), $"players and participants for player {peer.Session.LocalPlayerId}");
                Assert.Greater(peer.Session.Engine.LastVerifiedTick, frames / 2, $"player {peer.Session.LocalPlayerId} verifies");
                int compared = 0;
                foreach (var state in peer.States)
                {
                    if (!_host.States.TryGetValue(state.Key, out long expected))
                        continue;
                    compared++;
                    Assert.AreEqual(expected, state.Value, $"the state of player {peer.Session.LocalPlayerId} before tick {state.Key}");
                }
                Assert.Greater(compared, frames / 2, "precondition: states were compared");
            }
        }

        // ── A player comes in ──

        [Test]
        public void APlayerWhoComesInDuringTheCountdown_StartsInStep([Values(1, 2, 6)] int link, [Values(0, 20)] int framesBeforeTheStart)
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            newcomer.Transport.LinkLatencyFrames = link;
            Frames(14 * link + framesBeforeTheStart);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            AssertAllInStep(players: 3, frames: 300);

            Assert.AreEqual(2, newcomer.Session.LocalPlayerId);
            foreach (var peer in _peers)
            {
                Assert.AreEqual(1, peer.Game.Joined.Count(j => j.PlayerId == 2), $"the game of player {peer.Session.LocalPlayerId} seeds the newcomer's world");
                CollectionAssert.AreEqual(new byte[] { 5 }, peer.Game.Joined[0].Entitlement, "what the game reads for it");
            }
        }

        [Test]
        public void AGuestWhoseClockRunsLate_DoesNotStartWithThePlayerWhoCameIn([Values] bool afterTheStart)
        {
            var guest = CountDown();
            if (!afterTheStart)
            {
                Connect("5");
                Frames(30);
            }
            guest.Transport.LinkLatencyFrames = afterTheStart ? 10 : 1;
            EndTheCountdownOf(_host);
            if (afterTheStart)
                Connect("5");

            AssertAllInStep(players: 3, frames: 300);
            Assert.AreEqual(SessionPhase.Playing, guest.Service.Phase);
        }

        [Test]
        public void TwoPlayersComeIn_AndAThirdFindsTheRoomFull()
        {
            var guest = CountDown();
            var second = Connect("5");
            var third = Connect("6");
            Frames(30);
            var fourth = Connect("7");
            Frames(30);
            Assert.AreEqual(JoinFailReason.RoomFull, fourth.Refused, "a held join keeps its place");
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            AssertAllInStep(players: 4, frames: 300);

            CollectionAssert.AreEquivalent(new[] { 2, 3 }, new[] { second.Session.LocalPlayerId, third.Session.LocalPlayerId });
        }

        [Test]
        public void FourPlayersComeIn_InARoomOfSix()
        {
            var guest = CountDown(maxPlayers: 6);
            for (int i = 0; i < 4; i++)
                Connect((i + 5).ToString());
            Frames(60);
            EndTheCountdownOf(_host);

            AssertAllInStep(players: 6, frames: 300);
        }

        [Test]
        public void ThePlayerIsNotInTheRoom_UntilTheMatchStarts()
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            Frames(60);

            Assert.IsNull(newcomer.Result, "the join waits for the start");
            Assert.IsNull(newcomer.Refused);
            Assert.AreEqual((2, 2), (_host.Session.PlayerCount, guest.Session.PlayerCount));
        }

        [Test]
        public void TheHostHearsOfTheCount_BeforeThePlayerWhoCameIn()
        {
            var guest = CountDown();
            var told = new List<string>();
            _host.Service.OnPlayerCountChanged += count => told.Add($"{count} players");
            _host.Service.OnPlayerJoined += _ => told.Add("joined");
            Connect("5");
            Frames(30);
            CollectionAssert.IsEmpty(told, "while the join is held");
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);

            CollectionAssert.AreEqual(new[] { "3 players", "joined" }, told);
        }

        // A guest of an earlier version starts on its own clock, and takes every player it knows of by then for one of the
        // start. The host waits a second for it.
        [Test]
        public void ThePlayerComesIn_OnceTheGuestsHaveStarted_OrTheHostHasWaited([Values] bool theGuestStarts)
        {
            Peer other = null;
            var guest = CountDown(beforeReady: () =>
            {
                other = Connect("2");
                Frames(60, until: () => other.Session != null);
                other.Session.SetReady(true);
            });
            guest.Transport.DropIncoming = (peer, data) => new MessageSerializer().Deserialize(data, data.Length) is FullStateResponseMessage state && state.KindEnum == FullStateKind.InitialState;
            var newcomer = Connect("5");
            Frames(30);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(other);
            Frames(1);
            for (int i = 0; i < 10; i++)
            {
                TheMatchBegan(msAgo: 500);
                Frames(1);
            }
            Assert.AreEqual((SessionPhase.Countdown, 3), (guest.Service.Phase, _host.Service.PlayerCount), "the player waits for the last guest");
            if (theGuestStarts)
            {
                EndTheCountdownOf(guest);
                AssertAllInStep(players: 4, frames: 300);
                return;
            }
            TheMatchBegan(msAgo: 1001);
            Frames(20);
            Assert.IsNotNull(newcomer.Result);
        }

        [Test]
        public void APlayerWhoseGameStillLoads_DoesNotHoldUpTheNextOne()
        {
            var guest = CountDown();
            var loading = Connect("5");
            loading.SessionWaits = true;
            var next = Connect("6");
            next.Transport.LinkLatencyFrames = 3;
            Frames(60);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(1);
            for (int i = 0; i < 15; i++)
            {
                TheMatchBegan(msAgo: 500);
                Frames(1);
            }
            Assert.AreEqual((true, true), (loading.Result != null, next.Session != null));
            loading.SessionWaits = false;

            AssertAllInStep(players: 4, frames: 300);
        }

        // ── The wait ──

        // A connection gives up its limit after its start, or after the host has last told it that it holds the join.
        [Test]
        public void TheConnectionOutlastsALongCountdown([Values(3000, 15000)] int connectTimeoutMs)
        {
            _connectTimeoutMs = connectTimeoutMs;
            var guest = CountDown();
            var newcomer = Connect("5");
            Frames(40);
            for (int ms = 0; ms < 40000; ms += 500)
            {
                ConnectStart.SetValue(newcomer.Connection, (long)ConnectStart.GetValue(newcomer.Connection) - 500);
                foreach (var state in ((IDictionary)SyncStates.GetValue(_host.Service)).Values.Cast<PeerSyncState>().Where(s => !s.Completed))
                    state.LastSyncSentTime -= 500;
                Frames(2);
            }
            Assert.IsNull(newcomer.Refused, "40 seconds in");
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            AssertAllInStep(players: 3, frames: 300);
        }

        // The wait starts over as the host takes the last sample, however much of it the handshake has used up.
        [Test]
        public void TheConnectionsLimitCountsFromTheHold()
        {
            _connectTimeoutMs = 3000;
            CountDown();
            var newcomer = Connect("5");
            Age(newcomer, 2000);
            Frames(40);
            Age(newcomer, 2000);
            Frames(2);

            Assert.IsNull(newcomer.Refused);
        }

        // The host's requests for a sample, which it repeats while the replies are lost, do not say that it holds the join.
        [Test]
        public void AConnectionWhoseHandshakeStalls_GivesUp([Values(0, 4)] int atSample)
        {
            CountDown();
            _host.Transport.DropIncoming = (peer, data) => new MessageSerializer().Deserialize(data, data.Length) is SyncReplyMessage reply && reply.Sequence == atSample;
            var newcomer = Connect("5");
            Frames(40);
            for (int ms = 0; ms < 40000; ms += 500)
            {
                Age(newcomer, 500);
                foreach (var state in ((IDictionary)SyncStates.GetValue(_host.Service)).Values.Cast<PeerSyncState>().Where(s => !s.Completed))
                    state.LastSyncSentTime -= 500;
                Frames(2);
            }

            Assert.AreEqual(JoinFailReason.TimedOut, newcomer.Refused);
        }

        [Test]
        public void TheHostDoesNotSayInEveryFrame_ThatItHoldsTheJoin()
        {
            CountDown();
            var newcomer = Connect("5");
            int notices = 0;
            newcomer.Transport.DropIncoming = (peer, data) =>
            {
                if (new MessageSerializer().Deserialize(data, data.Length) is SyncRequestMessage request && request.Sequence == 6)
                    notices++;
                return false;
            };
            Frames(20);
            var state = ((IDictionary)SyncStates.GetValue(_host.Service)).Values.Cast<PeerSyncState>().Single(s => !s.Completed);
            Assert.AreEqual(1, notices, "precondition: the host holds the join and has said so");
            // Five seconds of the host's clock.
            for (int i = 0; i < 200; i++)
            {
                state.LastSyncSentTime -= 25;
                Frames(1);
            }

            Assert.That(notices, Is.InRange(3, 4));
        }

        [Test]
        public void APlayerWhoJoinsTheRunningMatch_IsAskedOncePerSample()
        {
            var guest = CountDown();
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            var newcomer = Connect("5");
            newcomer.Transport.LinkLatencyFrames = 2;
            int requests = 0;
            newcomer.Transport.DropIncoming = (peer, data) =>
            {
                if (new MessageSerializer().Deserialize(data, data.Length) is SyncRequestMessage)
                    requests++;
                return false;
            };
            Frames(100, until: () => newcomer.Session != null);

            Assert.IsNotNull(newcomer.Session);
            Assert.AreEqual(5, requests);
        }

        static void Age(Peer peer, int ms) => ConnectStart.SetValue(peer.Connection, (long)ConnectStart.GetValue(peer.Connection) - ms);

        // The host repeats a notice until its reply comes, so another reply may reach it once the join is complete.
        [Test]
        public void TheReplyToANotice_LogsNoWarning([Values(1, 6)] int link)
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            newcomer.Transport.LinkLatencyFrames = link;
            Frames(300, until: () => _log.Entries.Any(e => e.Message.Contains("seq=6")));
            Assert.IsTrue(_log.Entries.Any(e => e.Message.Contains("seq=6")), "precondition: the notice went out");
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            for (int i = 0; i < 60; i++)
            {
                foreach (var state in ((IDictionary)SyncStates.GetValue(_host.Service)).Values.Cast<PeerSyncState>().Where(s => !s.Completed))
                    state.LastSyncSentTime -= 5000;
                Frame();
            }

            Assert.IsNotNull(newcomer.Session);
            Assert.IsFalse(_log.Entries.Any(e => e.Message.Contains("Already completed")));
        }

        // A reply past the last sample, which the host asks for only to say that it holds the join.
        [Test]
        public void ReplysPastTheLastSample_ChangeNothing()
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            Frames(40);
            var state = ((IDictionary)SyncStates.GetValue(_host.Service)).Values.Cast<PeerSyncState>().Single(s => !s.Completed);
            var samples = state.RttSamples.ToArray();
            using (var reply = new MessageSerializer().SerializePooled(new SyncReplyMessage { Magic = Magic(), Sequence = state.SyncPacketsSent, Attempt = state.Attempt, ClientTime = 1 }))
                newcomer.Transport.Send(0, reply.Data, reply.Length, DeliveryMethod.Reliable);
            Frames(4);

            CollectionAssert.AreEqual(samples, state.RttSamples);
            Assert.AreEqual(5, state.SyncPacketsSent);
            Assert.IsFalse(state.Completed);
        }

        long Magic() => (long)typeof(KlothoNetworkService).GetField("_sessionMagic", Priv).GetValue(_host.Service);

        [Test]
        public void APlayerWhoLeavesWhileItsJoinIsHeld_LeavesNoTrace()
        {
            var guest = CountDown(maxPlayers: 3);
            var gone = Connect("5");
            Frames(30);
            _peers.Remove(gone);
            gone.Connection.Dispose();
            Frames(5);
            var next = Connect("6");
            Frames(30);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            AssertAllInStep(players: 3, frames: 300);

            Assert.AreEqual(2, next.Session.LocalPlayerId, "the place is free again");
            Assert.AreEqual((0, 0), (_host.Left, guest.Left), "OnPlayerLeft");
        }

        // Its app has died, or its link is silent, and the host hears of it once the match runs.
        [Test]
        public void APlayerWhoIsGoneAsTheMatchStarts_TakesNoPlaceInIt([Values] bool itsLastAnswerIsOnItsWay)
        {
            var guest = CountDown(maxPlayers: 3);
            var gone = Connect("5");
            Frames(30);
            int Answers() => _log.Entries.Count(e => e.Message.Contains("Sync reply received") && e.Message.Contains("seq=6"));
            if (itsLastAnswerIsOnItsWay)
            {
                gone.Transport.LinkLatencyFrames = 6;
                ((IDictionary)SyncStates.GetValue(_host.Service)).Values.Cast<PeerSyncState>().Single(s => !s.Completed).LastSyncSentTime -= 5000;
                Frames(9);
            }
            int answers = Answers();
            _peers.Remove(gone);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(100);
            Assert.AreEqual(itsLastAnswerIsOnItsWay ? answers + 1 : answers, Answers(), "precondition: its answer to a notice of the countdown");
            Assert.AreEqual((2, 2), (_host.Session.PlayerCount, guest.Session.PlayerCount));
            gone.Connection.Dispose();
            Frames(5);
            var next = Connect("5");

            AssertAllInStep(players: 3, frames: 300);
            Assert.AreEqual(2, next.Session.LocalPlayerId, "the player's own place");
        }

        [Test]
        public void APlayerWhoseAppStandsAsTheMatchStarts_ComesInWhenItRunsAgain()
        {
            var guest = CountDown(maxPlayers: 3);
            var newcomer = Connect("5");
            Frames(30);
            _peers.Remove(newcomer);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(100);
            Assert.AreEqual(2, _host.Session.PlayerCount, "precondition");
            _peers.Add(newcomer);

            AssertAllInStep(players: 3, frames: 300);
        }

        // The host's validator throws at the player's ticket. The commands of the guest arrive in the same poll.
        [Test]
        public void APlayerAtWhoseTicketTheValidatorThrows_IsRefused_AndTheOthersPlayOn([Values] bool duringTheCountdown, [Values] bool itsCheck)
        {
            var guest = CountDown();
            _host.Transport.ThrowLosesThePoll = true;
            void Start()
            {
                EndTheCountdownOf(_host);
                EndTheCountdownOf(guest);
                Frames(40);
            }
            if (!duringTheCountdown)
                Start();
            if (itsCheck)
                _lobby.CheckThrows = "5";
            else
                _lobby.Throws = "5";
            var newcomer = Connect("5");
            newcomer.Transport.LinkLatencyFrames = 5;
            // The transport tells of a disconnect in the next poll.
            _host.Transport.DeferPeerDisconnected = true;
            Frames(80, until: () => _log.Contains(KLogLevel.Error, "identity validator threw"));
            Assert.AreEqual(1, ((IDictionary)SyncStates.GetValue(_host.Service)).Count, "handshakes that count for the room, the guest's included");
            Frames(20);
            if (duringTheCountdown)
                Start();

            Assert.AreEqual(JoinFailReason.IdentityValidationFailed, newcomer.Refused);
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "identity validator threw"), "the log tells of it");
            AssertAllInStep(players: 2);
        }

        // A host of an earlier version goes on asking for a sample past the last one after the join has failed on it.
        [Test]
        public void AnEarlierHostsRequestsAfterAFailedJoin_DoNotRestartTheWait()
        {
            CountDown();
            // The host never gets the last sample, as if the join had failed on it.
            _host.Transport.DropIncoming = (peer, data) => new MessageSerializer().Deserialize(data, data.Length) is SyncReplyMessage reply && reply.Sequence >= 4;
            var newcomer = Connect("5");
            for (int ms = 0; ms < 40000; ms += 500)
            {
                Age(newcomer, 500);
                foreach (DictionaryEntry entry in (IDictionary)SyncStates.GetValue(_host.Service))
                {
                    var state = (PeerSyncState)entry.Value;
                    if (state.Completed || state.SyncPacketsSent < 4)
                        continue;
                    using (var request = new MessageSerializer().SerializePooled(new SyncRequestMessage { Magic = Magic(), Sequence = 5, Attempt = ++state.Attempt, HostTime = 1 }))
                        _host.Transport.Send((int)entry.Key, request.Data, request.Length, DeliveryMethod.Reliable);
                }
                Frame();
            }

            Assert.AreEqual(JoinFailReason.TimedOut, newcomer.Refused);
        }

        [Test]
        public void APlayerTheValidatorRefuses_HearsOfItDuringTheCountdown_AndTakesNoPlace()
        {
            _lobby.Refused = "5";
            var guest = CountDown(maxPlayers: 3);
            var refused = Connect("5");
            Frames(40);
            Assert.AreEqual(JoinFailReason.IdentityInvalid, refused.Refused);
            var next = Connect("6");
            Frames(40);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            AssertAllInStep(players: 3, frames: 300);

            Assert.AreEqual(2, next.Session.LocalPlayerId);
        }

        // A lobby may take a ticket only once.
        [Test]
        public void TheValidatorIsAskedOnce_AndItsAnswerIsThePlayersIdentity()
        {
            var guest = CountDown();
            Connect("5");
            Frames(40);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(40);

            CollectionAssert.AreEqual(new[] { ("5", true) }, _lobby.Asked.Where(a => a.Ticket == "5"));
            var player = _host.Service.Players.Single(p => p.PlayerId == 2);
            Assert.AreEqual(("5", "5"), (player.Account, player.DisplayName));
        }

        [Test]
        public void ALobbyPlayerWhoLeavesWhileAJoinIsHeld_LeavesTheOthersInStep([Values] bool anotherComesIn)
        {
            var guest = CountDown();
            Connect("5");
            Frames(30);
            _peers.Remove(guest);
            guest.Session.Stop(saveReplay: false);
            guest.Transport.Disconnect();
            Frames(5);
            if (anotherComesIn)
                Connect("7");
            Frames(30);
            EndTheCountdownOf(_host);

            AssertAllInStep(players: anotherComesIn ? 3 : 2, frames: 300);
        }

        // The code of the host's cut is no refusal of a join.
        [Test]
        public void APlayerWhoLosesItsPlaceBeforeItHearsOfIt_IsToldThatTheHostClosedTheLink()
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            Frames(30);
            newcomer.Transport.DropIncoming = (peer, data) => !(new MessageSerializer().Deserialize(data, data.Length) is SyncRequestMessage);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(10);
            Assert.AreEqual((3, true), (_host.Session.PlayerCount, newcomer.Result == null), "precondition: the player is in the match and does not know");
            typeof(KlothoNetworkService).GetMethod("DisconnectLosingPlace", Priv).Invoke(_host.Service, new object[] { _host.Transport.GetConnectedPeerIds().Max(), ReconnectRejectReason.TimedOut });
            Frames(5);

            Assert.AreEqual(JoinFailReason.HostClosed, newcomer.Refused);
        }

        // The link is lost between the end of the join and the session the game makes from it, as in an app that stood still
        // through both.
        [Test]
        public void ALinkLostBeforeTheSessionIsMade_IsHandledByTheSession([Values] bool thePlaceIsLost)
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            newcomer.SessionWaits = true;
            Frames(30);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(20, until: () => newcomer.Result != null);
            Assert.IsNotNull(newcomer.Result, "precondition: the join is complete");
            if (thePlaceIsLost)
                typeof(KlothoNetworkService).GetMethod("DisconnectLosingPlace", Priv).Invoke(_host.Service, new object[] { _host.Transport.GetConnectedPeerIds().Max(), ReconnectRejectReason.TimedOut });
            else
                _host.Transport.DisconnectPeer(_host.Transport.GetConnectedPeerIds().Max());
            Frames(5);

            newcomer.SessionWaits = false;
            Frames(200);

            if (thePlaceIsLost)
            {
                CollectionAssert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, newcomer.ReconnectsFailed);
                Assert.AreEqual(SessionPhase.Disconnected, newcomer.Service.Phase);
            }
            else
            {
                Assert.AreEqual(SessionPhase.Playing, newcomer.Service.Phase);
                Assert.Greater(newcomer.Session.Engine.LastVerifiedTick, _host.Session.Engine.LastVerifiedTick - 20, "the newcomer plays");
                Assert.AreEqual(0, newcomer.Desyncs);
            }
        }

        [Test]
        public void TheHostLeavesDuringTheCountdown_AndItsNextRoomTakesPlayersInTheLobby()
        {
            CountDown();
            var newcomer = Connect("5");
            Frames(30);
            var service = _host.Service;
            var peers = _host.Transport.GetConnectedPeerIds().ToArray();
            service.LeaveRoom();
            foreach (int peer in peers)
                _host.Transport.DisconnectPeer(peer);
            newcomer.Connection.Update();
            Assert.IsNotNull(newcomer.Refused, "the player hears of it");

            foreach (var peer in _peers.Where(p => p != _host))
            {
                peer.Connection.Dispose();
                peer.Session?.Stop(saveReplay: false);
            }
            _peers.RemoveAll(p => p != _host);
            service.Initialize(_host.Transport, new CommandFactory(), _log);
            service.CreateRoom("another", 4);
            var next = Connect("6");
            Frames(100, until: () => next.Session != null);

            Assert.AreEqual(JoinKind.Normal, next.Result.Kind);
            Assert.AreEqual(2, service.PlayerCount);
        }

        [Test]
        public void TheGameLeavesAsTheMatchStarts_AndNoHeldJoinIsCompleted([Values] bool theHost)
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            Frames(30);
            var leaver = theHost ? _host : guest;
            leaver.Game.Started = () => leaver.Session.Stop(saveReplay: false);
            EndTheCountdownOf(_host);
            Frames(1);
            if (!theHost)
                TheMatchBegan(msAgo: 1001);
            if (theHost)
            {
                Assert.DoesNotThrow(() => Frames(10));
                Assert.IsNull(newcomer.Result);
            }
            else
            {
                Assert.DoesNotThrow(() => Frames(100));
                Assert.IsNotNull(newcomer.Session);
            }
        }

        [Test]
        public void TheHostLeavesAsAPlayerComesIn_AndNothingOfTheRoomIsLeft([Values] bool held, [Values] bool asItIsCounted)
        {
            CountDown();
            if (held)
            {
                Connect("5");
                Connect("6");
                Frames(40);
            }
            int told = 0;
            void Leave()
            {
                told++;
                _host.Session.Stop(saveReplay: false);
            }
            if (asItIsCounted)
                _host.Service.OnPlayerCountChanged += count => { if (count == 3) Leave(); };
            else
                _host.Service.OnPlayerJoined += player => Leave();
            EndTheCountdownOf(_host);
            if (!held)
                Connect("5");

            Assert.DoesNotThrow(() => Frames(40));
            Assert.AreEqual(1, told);
            foreach (string map in new[] { "_peerToPlayer", "_lateJoinCatchups", "_peerSyncStates", "_reconnectTokens" })
                Assert.AreEqual(0, ((IDictionary)typeof(KlothoNetworkService).GetField(map, Priv).GetValue(_host.Service)).Count, map);
        }

        // The game's code fails once as the host, or the guest that was there first, tells it of the player. The commands of the
        // others arrive in the same poll.
        [Test]
        public void TheGameThrowsAsAPlayerComesIn_AndThePlayerIsInTheMatch([Values] bool held, [Values] bool asItIsCounted, [Values] bool onTheHost)
        {
            var guest = CountDown();
            var thrower = onTheHost ? _host : guest;
            thrower.Transport.ThrowLosesThePoll = true;
            if (held)
            {
                Connect("5");
                Frames(40);
            }
            int thrown = 0;
            void Throw() { if (thrown++ == 0) throw new InvalidOperationException("the game"); }
            int joined = 0;
            thrower.Service.OnPlayerJoined += player => joined++;
            if (asItIsCounted)
                thrower.Service.OnPlayerCountChanged += count => { if (count == 3) Throw(); };
            else
                thrower.Service.OnPlayerJoined += player => Throw();
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            if (!held)
                Connect("5").Transport.LinkLatencyFrames = 2;
            for (int i = 0; i < 100; i++)
            {
                try { Frame(); }
                catch (InvalidOperationException e) when (e.Message == "the game") { }
            }

            Assert.AreEqual(1, thrown, "precondition: the game was told");
            Assert.AreEqual(1, joined);
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "subscriber threw"), "the log tells of it");
            Assert.AreEqual((SessionPhase.Playing, 3, 3), (_peers[2].Session?.NetworkService.Phase, _host.Session.PlayerCount, guest.Session.PlayerCount));
            AssertAllInStep(players: 3);
        }

        [Test]
        public void TheGameThrowsAsTheMatchStarts_AndThePlayerStillComesIn([Values] bool theHost)
        {
            var guest = CountDown();
            var newcomer = Connect("5");
            Frames(30);
            (theHost ? _host : guest).Game.Started = () => throw new InvalidOperationException("the game");
            EndTheCountdownOf(_host);
            if (theHost)
                EndTheCountdownOf(guest);
            for (int i = 0; i < 100; i++)
            {
                try { Frame(); }
                catch (InvalidOperationException e) when (e.Message == "the game") { }
            }
            Assert.IsNotNull(newcomer.Session);
            Assert.AreEqual((3, 3), (_host.Session.PlayerCount, guest.Session.PlayerCount));
        }

        // The host's first commands arrive behind the state that starts the guest.
        [Test]
        public void TheGameThrowsAsTheHostsStateStartsTheGuest_AndTheGuestPlaysOn([Values(1, 3)] int framesTheGuestStands)
        {
            var guest = CountDown();
            guest.Transport.ThrowLosesThePoll = true;
            int thrown = 0;
            guest.Game.Started = () => { thrown++; throw new InvalidOperationException("the game"); };
            EndTheCountdownOf(_host);
            _peers.Remove(guest);
            Frames(framesTheGuestStands);
            _peers.Add(guest);

            Assert.DoesNotThrow(() => Frames(20));
            Assert.AreEqual(1, thrown, "precondition");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "subscriber threw"), "the log tells of it");
            AssertAllInStep(players: 2);
        }

        // The game's code runs long as the match starts, and the link goes meanwhile.
        [Test]
        public void TheLinkIsLostAsTheHostsStateStartsTheGuest_AndTheGuestComesBack()
        {
            var guest = CountDown();
            guest.Game.Started = () => guest.Transport.LoseLink(DisconnectReason.NetworkFailure);
            EndTheCountdownOf(_host);
            Frames(300);

            Assert.AreEqual((SessionPhase.Playing, 0), (guest.Service.Phase, guest.Desyncs));
            Assert.Greater(guest.Session.Engine.LastVerifiedTick, _host.Session.Engine.LastVerifiedTick - 20, "the guest plays");
        }

        [Test]
        public void AWorldOtherThanTheHosts_IsReported_WhereTheHostsStateStartsTheGuest()
        {
            var guest = CountDown();
            guest.Game.Bodies = 3;
            EndTheCountdownOf(_host);
            Frames(4);

            Assert.IsTrue(_log.Contains(KLogLevel.Error, "Bootstrap FullState disagrees"));
        }

        // ── What the players sent before ──

        public enum Sent { ByTheGuestInTheCountdown, ByTheHostInTheCountdown, ByTheHostAsTheMatchStarts, BeforeAJoinDuringTheMatch }

        [Test]
        public void APlayerWhoComesIn_HoldsTheConfigsSentBefore([Values] Sent sent)
        {
            var guest = CountDown();
            var from = sent == Sent.ByTheHostInTheCountdown || sent == Sent.ByTheHostAsTheMatchStarts ? _host : guest;
            void Send() => from.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7 } });
            Peer newcomer = null;
            if (sent != Sent.BeforeAJoinDuringTheMatch)
            {
                newcomer = Connect("5");
                Frames(30);
            }
            if (sent == Sent.ByTheHostAsTheMatchStarts)
                _host.Game.Started = Send;
            else
                Send();
            Frames(10);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            newcomer ??= Connect("5");

            AssertAllInStep(players: 3, frames: 300);

            Assert.IsTrue(newcomer.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(from.Session.LocalPlayerId, out var config));
            CollectionAssert.AreEqual(new byte[] { 7 }, config.Blob);
        }

        [Test]
        public void APlayerWhoComesIn_ReadsTheConfigsSentBefore_AsItsFirstStateIsApplied([Values] bool duringTheCountdown)
        {
            var guest = CountDown();
            guest.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7 } });
            Frames(10);
            var read = new List<int>();
            Peer newcomer = null;
            void Join()
            {
                newcomer = Connect("5");
                newcomer.Game.StateApplied = engine => read.Add(engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(1, out var config) ? config.Blob[0] : -1);
            }
            if (duringTheCountdown)
                Join();
            Frames(30);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            if (!duringTheCountdown)
                Join();
            Frames(60, until: () => newcomer.Session != null);

            CollectionAssert.AreEqual(new[] { 7 }, read, "the guest's config, as the newcomer's first state is applied");
            AssertAllInStep(players: 3);
        }

        [Test]
        public void EachPlayersConfig_IsItsOwn_OnEveryPeer([Values] bool duringTheCountdown)
        {
            var guest = CountDown();
            var newcomer = duringTheCountdown ? Connect("5") : null;
            Frames(30);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            foreach (var peer in new[] { _host, guest })
                peer.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new[] { (byte)(10 + peer.Session.LocalPlayerId) } });
            Frames(60);
            newcomer ??= Connect("5");
            Frames(60, until: () => newcomer.Session != null);
            newcomer.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 12 } });
            Frames(10);

            foreach (var peer in _peers)
            {
                CollectionAssert.AreEqual(new[] { 10, 11, 12 }, new[] { 0, 1, 2 }.Select(player => (int)peer.Session.Engine.GetPlayerConfig<LimitBlobPlayerConfig>(player).Blob[0]),
                    $"the configs of players 0, 1 and 2 for player {peer.Session.LocalPlayerId}");
            }
        }

        // Clamps every config and names none to use instead.
        sealed class GuardWithoutAReplacement : IPlayerConfigEntitlementGuard
        {
            public PlayerConfigVerdict Check(int playerId, byte[] entitlement, PlayerConfigBase selection) => PlayerConfigVerdict.Clamp(null);
        }

        [Test]
        public void AClampWithNoConfigToUseInstead_DropsTheConfigsSentBefore([Values] bool duringTheCountdown)
        {
            _guestGuard = new GuardWithoutAReplacement();
            var guest = CountDown();
            guest.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7 } });
            Frames(10);
            Peer newcomer = null;
            if (duringTheCountdown)
            {
                newcomer = Connect("5");
                Frames(30);
            }
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            newcomer ??= Connect("5");
            Frames(60, until: () => newcomer.Session != null);

            Assert.IsTrue(_host.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(guest.Session.LocalPlayerId, out _), "precondition: the host holds it");
            Assert.IsFalse(newcomer.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(guest.Session.LocalPlayerId, out _));
        }

        // The host's own guard lets everything through, as in a host that has been tampered with.
        [Test]
        public void TheGuardOfAPlayerWhoComesIn_ChecksTheConfigsSentBefore([Values] bool duringTheCountdown)
        {
            _guestGuard = new StrictGuard();
            var guest = CountDown();
            _host.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7, 7 } });
            guest.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7 } });
            Frames(10);
            Peer newcomer = null;
            if (duringTheCountdown)
            {
                newcomer = Connect("5");
                Frames(30);
            }
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            newcomer ??= Connect("5");
            Frames(60, until: () => newcomer.Session != null);

            foreach (var peer in new[] { guest, newcomer })
            {
                Assert.IsFalse(peer.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(0, out _), "a config of the host");
                Assert.IsTrue(peer.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(guest.Session.LocalPlayerId, out var config));
                CollectionAssert.AreEqual(new byte[] { 1 }, config.Blob);
            }
        }

        // Its game throws as its catch-up ends. The callback in which a game gives its first commands comes all the same.
        [Test]
        public void AGameThatThrowsInOnCatchupComplete_StillGetsOnLateJoinActivated([Values] bool duringTheCountdown)
        {
            var guest = CountDown();
            int threw = 0;
            Peer newcomer = null;
            void Join()
            {
                newcomer = Connect("5");
                newcomer.Game.StateApplied = engine => engine.OnCatchupComplete += () => { threw++; throw new InvalidOperationException("the game"); };
            }
            if (duringTheCountdown)
                Join();
            Frames(30);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            if (!duringTheCountdown)
                Join();
            Frames(120);

            Assert.AreEqual((1, 1), (threw, newcomer.Game.Activated), "times it threw, and times OnLateJoinActivated came");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "an OnCatchupComplete subscriber threw"), "the log tells of it");
            AssertAllInStep(players: 3);
        }

        // Its guard throws at the host's config. It lacks that one only.
        [Test]
        public void AGuardThatThrows_CostsThePlayerWhoComesInThatConfigOnly([Values] bool duringTheCountdown)
        {
            var guest = CountDown();
            _host.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7, 7 } });
            guest.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7 } });
            Frames(10);
            _guestGuard = new AGuardThatThrows();
            Peer newcomer = null;
            if (duringTheCountdown)
            {
                newcomer = Connect("5");
                Frames(30);
            }
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            newcomer ??= Connect("5");
            Frames(60, until: () => newcomer.Session != null);

            Assert.IsNotNull(newcomer.Session, "the newcomer's session");
            Assert.IsFalse(newcomer.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(0, out _), "the config the guard threw at");
            Assert.IsTrue(newcomer.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(guest.Session.LocalPlayerId, out _), "the other one");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "entitlement guard threw"), "the log tells of it");
            AssertAllInStep(players: 3);
        }

        public enum Where { TheHost, TheGuestThatWasThereFirst, TheNewcomer }

        // The guard of one peer, or its game as it hears of the config, throws at the config the newcomer sends as its session
        // is made. The commands of the others arrive in the same poll.
        [Test]
        public void ThrowingAtANewcomersConfig_CostsAtMostThatConfig([Values] bool duringTheCountdown, [Values] Where where, [Values] bool theGuard)
        {
            var throwsAtTheNewcomer = new AGuardThatThrows { At = 2 };
            if (theGuard && where == Where.TheHost)
                _hostGuard = throwsAtTheNewcomer;
            if (theGuard && where == Where.TheGuestThatWasThereFirst)
                _guestGuard = throwsAtTheNewcomer;
            var guest = CountDown();
            _guestGuard = theGuard && where == Where.TheNewcomer ? throwsAtTheNewcomer : _lobby;
            void ThrowsIn(Peer peer)
            {
                peer.Transport.ThrowLosesThePoll = true;
                if (!theGuard)
                    peer.Session.Engine.OnPlayerConfigReceived += (player, first) => { if (player == 2) throw new InvalidOperationException("the game"); };
            }
            Peer newcomer = null;
            void Join()
            {
                newcomer = Connect("5");
                newcomer.Transport.LinkLatencyFrames = 5;
                newcomer.SessionMade = () =>
                {
                    if (where == Where.TheNewcomer)
                        ThrowsIn(newcomer);
                    newcomer.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new byte[] { 7 } });
                };
            }
            if (where != Where.TheNewcomer)
                ThrowsIn(where == Where.TheHost ? _host : guest);
            if (duringTheCountdown)
                Join();
            Frames(80);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            if (!duringTheCountdown)
                Join();
            Frames(120);

            Assert.IsTrue(_log.Contains(KLogLevel.Error, theGuard ? "entitlement guard threw" : "an OnPlayerConfigReceived subscriber threw"), "the log tells of it");
            bool Lacks(Where peer) => theGuard && (where == Where.TheHost || where == peer);
            bool Has(Peer peer) => peer.Session.Engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(2, out _);
            Assert.AreEqual((!Lacks(Where.TheHost), !Lacks(Where.TheGuestThatWasThereFirst), !Lacks(Where.TheNewcomer)), (Has(_host), Has(guest), Has(newcomer)), "who has the config");
            AssertAllInStep(players: 3);
        }

        // The ticket verifier of the newcomer throws at the host's ticket, or that of the host or of the guest who was there
        // first at the newcomer's. That player has no entitlement there. The host has the one its validator gave.
        [Test]
        public void AVerifierThatThrows_CostsThatPlayersEntitlementOnly([Values] bool duringTheCountdown, [Values] Where where)
        {
            _guestLobby = new Lobby { VerifierThrowsAt = where == Where.TheGuestThatWasThereFirst ? "5" : null };
            var guest = CountDown();
            _guestLobby = new Lobby { VerifierThrowsAt = where == Where.TheNewcomer ? "9" : null };
            if (where == Where.TheHost)
                _lobby.VerifierThrowsAt = "5";
            _host.Transport.ThrowLosesThePoll = guest.Transport.ThrowLosesThePoll = true;
            Peer newcomer = null;
            void Join()
            {
                newcomer = Connect("5");
                newcomer.Transport.LinkLatencyFrames = 5;
            }
            if (duringTheCountdown)
                Join();
            Frames(80);
            _lobby.VerifierThrowsAt = null;
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            Frames(60);
            if (!duringTheCountdown)
            {
                if (where == Where.TheHost)
                    _lobby.VerifierThrowsAt = "5";
                Join();
            }
            Frames(120);

            Assert.IsTrue(_log.Contains(KLogLevel.Error, "ticket verifier threw"), "the log tells of it");
            var (peer, player) = where == Where.TheNewcomer ? (newcomer, 0) : (where == Where.TheHost ? _host : guest, 2);
            Assert.AreEqual(where == Where.TheHost ? new byte[] { 5 } : null, peer.Session.Engine.GetPlayerEntitlement(player), "the entitlement of the player whose ticket it threw at");
            Assert.AreEqual(where == Where.TheNewcomer ? "9" : "5", peer.Service.Players.Single(p => p.PlayerId == player).DisplayName, "the name the host gave");
            CollectionAssert.AreEqual(new byte[] { 1 }, newcomer.Session.Engine.GetPlayerEntitlement(1), "the entitlement of another player");
            AssertAllInStep(players: 3);
        }

        // The host's verifier throws at the host's own ticket, as the room is made. The host then has no entitlement for itself.
        [Test]
        public void AVerifierThatThrowsAtTheHostsOwnTicket_CostsTheHostItsEntitlementOnly()
        {
            _lobby.VerifierThrowsAt = "9";
            _guestLobby = new Lobby();
            var guest = CountDown();
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            Assert.IsTrue(_log.Contains(KLogLevel.Error, "ticket verifier threw"), "the log tells of it");
            Assert.AreEqual(((byte[])null, "9"), (_host.Session.Engine.GetPlayerEntitlement(0), _host.Service.Players.Single(p => p.PlayerId == 0).DisplayName), "the host's entitlement and name");
            AssertAllInStep(players: 2);
        }

        // ── A handshake that began in the lobby ──

        [Test]
        public void AHandshakeThatOutlastsTheStart_BecomesALateJoin([Values] bool allowed)
        {
            _allowLateJoin = allowed;
            Peer slow = null;
            var guest = CountDown(beforeReady: () =>
            {
                slow = Connect("5");
                slow.Transport.LinkLatencyFrames = 6;
                Frames(14);
            }, whenReady: () =>
            {
                Assert.AreEqual((SessionPhase.Syncing, true), (_host.Service.Phase, _host.Service.AllPlayersReady), "precondition: the start waits for the handshake");
                AllReadySince.SetValue(_host.Service, 1L);
            });
            Assert.IsNull(slow.Result);
            Assert.IsFalse(((IDictionary)SyncStates.GetValue(_host.Service)).Values.Cast<PeerSyncState>().Last().Completed, "precondition: the handshake still runs");
            Frames(30);
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            AssertAllInStep(players: allowed ? 3 : 2, frames: 300);

            Assert.AreEqual(allowed ? (JoinFailReason?)null : JoinFailReason.LateJoinDisabled, slow.Refused);
        }

        // Players 1 and 2 have left the lobby: it has two places, and the match one player id, the last.
        [Test]
        public void TwoHandshakesOutlastTheStart_WithOnePlayerIdLeft_AndOneIsRefusedAtOnce()
        {
            var guest = CountDown(beforeReady: () =>
            {
                Peer second = Connect("2"), third = Connect("3");
                Frames(40);
                Assert.AreEqual((2, 3), (second.Session?.LocalPlayerId, third.Session?.LocalPlayerId), "precondition");
                foreach (var leaver in new[] { _peers[1], second })
                {
                    _peers.Remove(leaver);
                    leaver.Session.Stop(saveReplay: false);
                    leaver.Transport.Disconnect();
                }
                Frames(6);
                foreach (string ticket in new[] { "5", "6" })
                    Connect(ticket).Transport.LinkLatencyFrames = 6;
                Frames(14);
                third.Session.SetReady(true);
            }, whenReady: () => AllReadySince.SetValue(_host.Service, 1L), started: () => _peers[1]);
            var slow = _peers.Skip(2).ToArray();
            Assert.IsTrue(slow.All(p => p.Result == null && p.Refused == null), "precondition: both handshakes run");
            Frames(60);
            CollectionAssert.AreEquivalent(new JoinFailReason?[] { null, JoinFailReason.RoomFull }, slow.Select(p => p.Refused), "in the countdown");
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);

            AssertAllInStep(players: 3, frames: 300);
            Assert.AreEqual(1, slow.Count(p => p.Session != null));
        }

        // ── Spectators ──

        [Test]
        public void SpectatorsFollowTheHost_AndListThePlayerWhoCameIn([Values] bool sinceTheLobby)
        {
            Peer spectator = null;
            var guest = CountDown(beforeReady: () => { if (sinceTheLobby) spectator = Spectate(); });
            Connect("5");
            Frames(20);
            spectator ??= Spectate();
            Frames(20, until: () => { spectator.Session.Update(FrameTime); return false; });
            EndTheCountdownOf(_host);
            EndTheCountdownOf(guest);
            int compared = 0;
            Frames(300, until: () =>
            {
                spectator.Session.Update(FrameTime);
                int tick = spectator.Session.Engine?.LastVerifiedTick ?? -1;
                if (tick > 0 && spectator.Session.Simulation.HasSnapshot(tick) && spectator.Session.Simulation.TrySerializeFullStateAt(tick, out _, out long hash) && _host.States.TryGetValue(tick, out long expected))
                {
                    compared++;
                    Assert.AreEqual(expected, hash, $"the spectator's state before tick {tick}");
                }
                return false;
            });

            Assert.Greater(compared, 150, "precondition: states were compared");
            Assert.AreEqual(3, Slots(spectator), "participants");
            var service = (SpectatorService)typeof(KlothoSession).GetField("_spectatorService", Priv).GetValue(spectator.Session);
            CollectionAssert.AreEquivalent(new[] { 0, 1, 2 }, service.Players.Select(p => p.PlayerId));
            spectator.Session.Stop(saveReplay: false);
        }

        Peer Spectate()
        {
            var peer = new Peer();
            peer.Session = KlothoSession.CreateSpectator(new SpectatorSessionSetup
            {
                Logger = _log, Transport = peer.Transport, HostAddress = "localhost", Port = 7777,
                CallbacksFactory = (simulationConfig, sessionConfig) => new SpectatorCallbacks(peer.Game, peer.Game),
            });
            for (int i = 0; i < 10; i++)
            {
                Frame();
                peer.Session.Update(FrameTime);
            }
            return peer;
        }
    }
}
