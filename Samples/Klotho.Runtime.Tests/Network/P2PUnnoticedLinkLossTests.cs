using System;
using System.Collections.Generic;
using System.Linq;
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
    /// A peer-to-peer guest that asks to reconnect while the host still counts it as connected: its link failed without a
    /// word, or its app started again, and only the guest knows. The host keeps the request until it counts the old link as
    /// lost, and accepts it then. It refuses one for a player whose commands go on arriving: another instance, with the same
    /// credentials.
    ///
    /// Every peer is a KlothoSession with an EcsSimulation, and each player's commands move its body. The host's messages are
    /// polled inside its Update, as Unity does, or ahead of it, as Godot does.
    /// </summary>
    [TestFixture(false)]
    [TestFixture(true)]
    public class P2PUnnoticedLinkLossTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        sealed class Game : ISimulationCallbacks, ICommandSystem
        {
            public int Seq;

            public void RegisterSystems(EcsSimulation simulation) => simulation.AddSystem(this, SystemPhase.PreUpdate);

            public void OnInitializeWorld(IKlothoEngine engine)
            {
                for (int player = 0; player < 4; player++)
                {
                    var body = engine.InitFrame.CreateEntity();
                    engine.InitFrame.Add(body, new OwnerComponent { OwnerId = player });
                    engine.InitFrame.Add(body, new TransformComponent());
                    engine.InitFrame.Add(body, new ErrorCorrectionTargetComponent());
                }
            }

            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }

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
        }

        // A guest, or a second instance with a guest's credentials.
        sealed class Peer
        {
            public TestTransport Transport = new TestTransport();
            public KlothoConnection Connection;
            public KlothoSession Session;
            public ReconnectRejectReason? Refused;
            public int Answers, Seq;
            public KlothoEngine Engine => Session.Engine;
            public KlothoNetworkService Service => (KlothoNetworkService)Session.NetworkService;
            public bool Plays => Session != null && Transport.IsConnected && Service.Phase == SessionPhase.Playing && !Service.IsReconnecting;
        }

        readonly LogCapture _log = new LogCapture();
        readonly List<Peer> _guests = new List<Peer>();
        readonly Dictionary<int, long> _hostStates = new Dictionary<int, long>();
        readonly List<string> _differences = new List<string>();
        readonly List<int> _asked = new List<int>();
        KlothoSession _host;
        TestTransport _hostTransport;
        int _tickMs, _quorumMissTicks, _rollbackTicks, _delayTicks;
        bool _errorCorrection, _lateJoin;
        readonly bool _pollsFirst;

        public P2PUnnoticedLinkLossTests(bool pollsFirst) => _pollsFirst = pollsFirst;

        KlothoNetworkService HostService => (KlothoNetworkService)_host.NetworkService;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _guests.Clear();
            _hostStates.Clear();
            _differences.Clear();
            _asked.Clear();
            _log.Clear();
            _tickMs = 25;
            _quorumMissTicks = 20;
            _rollbackTicks = 50;
            _delayTicks = 4;
            _errorCorrection = false;
            _lateJoin = false;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var guest in _guests)
                guest.Session?.Stop(saveReplay: false);
            _host?.Stop(saveReplay: false);
            _host = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── A match ──

        SessionConfig SessionConfig() => new SessionConfig
        {
            CountdownDurationMs = 0, MinPlayers = 2, MaxPlayers = 4, MaxSpectators = 4, RandomSeed = 77, AllowLateJoin = _lateJoin,
        };

        void Start(int guests, int link = 1)
        {
            Gather(guests, link);
            _host.SetReady(true);
            typeof(KlothoNetworkService).GetField("_gameStartTime", Priv).SetValue(HostService, 0L);
            Frames(600, until: () => _host.Engine.LastVerifiedTick >= 40 && _guests.All(g => g.Engine.LastVerifiedTick >= 40));
            Assert.GreaterOrEqual(_host.Engine.LastVerifiedTick, 40, "precondition: the match runs");
        }

        // The host's room with its guests, before the match.
        void Gather(int guests, int link = 1)
        {
            _hostTransport = new TestTransport { DeferPeerDisconnected = true };
            _host = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Transport = _hostTransport, SimulationCallbacks = new Game(), SessionConfig = SessionConfig(), EnableReplayRecording = false,
                SimulationConfig = new SimulationConfig
                {
                    Mode = NetworkMode.P2P, TickIntervalMs = _tickMs, MaxRollbackTicks = _rollbackTicks, InputDelayTicks = _delayTicks, HardToleranceMs = 0, QuorumMissDropTicks = _quorumMissTicks, EnableErrorCorrection = _errorCorrection,
                },
            });
            _host.HostGame("match", 4);
            _hostTransport.Listen("localhost", 7777, 16);
            _hostTransport.DropIncoming = (peerId, data) =>
            {
                if (data[0] == (byte)NetworkMessageType.ReconnectRequest)
                    _asked.Add(peerId);
                return false;
            };
            for (int i = 0; i < guests; i++)
            {
                var guest = new Peer { Seq = 100000 * (i + 1) };
                _guests.Add(guest);
                guest.Connection = KlothoConnection.Connect(guest.Transport, "localhost", 7777, result => Build(guest, result), e => Assert.Fail(e.Message), _log);
                Frames(100, until: () => guest.Session != null);
                guest.Transport.LinkLatencyFrames = link;
                Frames(2 * link + 4);
                guest.Session.SetReady(true);
                Frames(2 * link + 4);
            }
        }

        void Build(Peer peer, ConnectionResult result)
        {
            peer.Session = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Connection = result, SimulationCallbacks = new Game { Seq = peer.Seq }, SessionConfig = SessionConfig(), EnableReplayRecording = false,
            });
            peer.Service.OnReconnectFailed += reason => peer.Refused = reason;
        }

        void Frame()
        {
            TestTransport.AdvanceFrame();
            if (_pollsFirst)
                _hostTransport.PollEvents();
            float time = _tickMs / 1000f;
            _host.Update(time);
            for (int tick = Math.Max(0, _host.Engine.LastVerifiedTick - 10); tick <= _host.Engine.LastVerifiedTick; tick++)
            {
                if (_host.Simulation.HasSnapshot(tick) && _host.Simulation.TrySerializeFullStateAt(tick, out _, out long hash))
                    _hostStates[tick] = hash;
            }
            for (int i = 0; i < _guests.Count; i++)
            {
                var guest = _guests[i];
                if (guest.Session == null)
                {
                    guest.Connection?.Update();
                    continue;
                }
                guest.Session.Update(time);
                int verified = guest.Engine.LastVerifiedTick;
                if (guest.Plays && _hostStates.TryGetValue(verified, out long host) && guest.Session.Simulation.TrySerializeFullStateAt(verified, out _, out long state) && state != host)
                    _differences.Add($"guest {i} at {verified}");
            }
        }

        void Frames(int count, Func<bool> until = null)
        {
            for (int i = 0; i < count && (until == null || !until()); i++)
                Frame();
        }

        // Frames until `done`, at most `atMost`.
        int FramesUntil(Func<bool> done, int atMost)
        {
            int frames = 0;
            for (; frames < atMost && !done(); frames++)
                Frame();
            return frames;
        }

        // ── A link that fails, and a request ──

        static PersistedReconnectCredentials Credentials(Peer peer) => peer.Session == null ? (PersistedReconnectCredentials)typeof(KlothoConnection).GetField("_reconnectCreds", Priv).GetValue(peer.Connection) : new PersistedReconnectCredentials
        {
            RemoteAddress = "localhost", RemotePort = 7777, LocalPlayerId = peer.Service.LocalPlayerId, ReconnectTimeoutMs = 60000,
            SessionMagic = (long)typeof(KlothoNetworkService).GetField("_sessionMagic", Priv).GetValue(peer.Service),
            ReconnectToken = (long)typeof(KlothoNetworkService).GetField("_reconnectToken", Priv).GetValue(peer.Service),
        };

        // Another instance asks with these credentials.
        Peer Ask(PersistedReconnectCredentials credentials, int link = 1)
        {
            var peer = new Peer { Seq = 700000 };
            peer.Transport.LinkLatencyFrames = link;
            peer.Connection = KlothoConnection.Reconnect(peer.Transport, credentials, result => { peer.Answers++; Build(peer, result); }, e =>
            {
                peer.Answers++;
                peer.Refused = (e as ReconnectFailedException)?.Reason;
            }, _log);
            return peer;
        }

        // The guest's link fails and only the guest knows. With `restart` its app starts again and asks.
        void LoseLinkUnnoticed(int guest, bool restart, int newLink = 1)
        {
            var peer = _guests[guest];
            peer.Transport.LoseLinkUnnoticed();
            if (restart)
                _guests[guest] = Ask(Credentials(peer), newLink);
            else
                peer.Transport.LinkLatencyFrames = newLink;
        }

        int[] HeldRequests()
        {
            int count = (int)typeof(KlothoNetworkService).GetField("_heldReconnectCount", Priv).GetValue(HostService);
            return ((int[])typeof(KlothoNetworkService).GetField("_heldReconnectPeerIds", Priv).GetValue(HostService)).Take(count).ToArray();
        }

        int PlayersGone() => (int)typeof(KlothoNetworkService).GetField("_disconnectedPlayerCount", Priv).GetValue(HostService);

        // The time the players that are gone have to come back is over.
        void EndTheReconnectTime()
        {
            foreach (var info in (Array)typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool", Priv).GetValue(HostService))
                info.GetType().GetField("DisconnectTimeMs").SetValue(info, 0L);
            Frames(5);
        }

        int HostLag() => _host.Engine.CurrentTick - _host.Engine.LastVerifiedTick;

        bool CorrectiveReset() => (bool)typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv).Invoke(_host.Engine, new object[] { _host.Engine.LastVerifiedTick });

        void AssertEveryonePlaysOn(int guests)
        {
            Frames(150);
            for (int i = 0; i < guests; i++)
            {
                Assert.IsTrue(_guests[i].Plays, $"guest {i} plays: refused {_guests[i].Refused}");
                Assert.GreaterOrEqual(_guests[i].Engine.LastVerifiedTick, _host.Engine.LastVerifiedTick - 25, $"guest {i} verifies with the host");
            }
            Assert.IsTrue(HostService.Players.All(p => p.ConnectionState == PlayerConnectionState.Connected), "the host counts them all as connected");
            CollectionAssert.IsEmpty(_differences, "states that differ from the host's");
        }

        // ── Accepted once the host counts the link as lost ──

        [Test]
        public void AGuestThatAsksBeforeTheHostNoticed_IsBack_OnceTheHostHearsNothing([Values(1, 2)] int guests, [Values] bool restart, [Values(1, 6)] int link)
        {
            Start(guests, link);
            LoseLinkUnnoticed(0, restart, link);
            int frames = FramesUntil(() => _guests[0].Plays || _guests[0].Refused != null, 400);

            Assert.IsNull(_guests[0].Refused);
            Assert.Less(frames, 100, "frames until it was back");
            AssertEveryonePlaysOn(guests);
        }

        // Without the watchdog the host learns of it from the transport.
        [Test]
        public void WithTheWatchdogOff_TheGuestIsBack_OnceTheTransportNotices([Values] bool restart)
        {
            _quorumMissTicks = 0;
            Start(2);
            int old = _guests[0].Transport.LocalPeerId;
            LoseLinkUnnoticed(0, restart);
            Frames(200);
            Assert.IsNull(_guests[0].Refused);
            Assert.IsFalse(_guests[0].Plays, "precondition: the host does not know yet");
            _hostTransport.DisconnectPeer(old);
            int frames = FramesUntil(() => _guests[0].Plays, 200);

            Assert.Less(frames, 10, "frames until it was back");
            AssertEveryonePlaysOn(2);
        }

        // The host answers each on its own link. One of them being back does not close the link the other waits on.
        [Test]
        public void GuestsThatLoseTheirLinksTogether_AreAllBack_OnTheLinksTheyAskedOn([Values(2, 3)] int lost, [Values] bool restart)
        {
            Start(3);
            for (int i = 0; i < lost; i++)
                LoseLinkUnnoticed(i, restart);
            Frames(8);
            Assert.AreEqual(lost, HeldRequests().Length, "precondition: the host keeps every request");
            FramesUntil(() => _guests.Take(lost).All(g => g.Plays || g.Refused != null), 400);

            Assert.AreEqual(lost, _asked.Count, "requests");
            AssertEveryonePlaysOn(3);
        }

        // The second goes on playing for longer than the host waits for a command that was on its way.
        [Test]
        public void GuestsThatLoseTheirLinksOneAfterTheOther_AreAllBack([Values] bool restart)
        {
            _quorumMissTicks = 0;
            Start(3);
            var old = new[] { _guests[0].Transport.LocalPeerId, _guests[1].Transport.LocalPeerId };
            LoseLinkUnnoticed(0, restart);
            Frames(60);
            LoseLinkUnnoticed(1, restart);
            Frames(20);
            Assert.AreEqual(2, HeldRequests().Length, "precondition: the host keeps both requests");
            foreach (int peer in old)
                _hostTransport.DisconnectPeer(peer);

            AssertEveryonePlaysOn(3);
        }

        // The transport tells the host late, and the host accepts once it has filled the ticks the guest sent nothing for.
        [Test]
        public void HoweverLateTheTransportNotices_TheHostVerifiesAsCloseAsBefore([Values(0, 4, 8, 12, 16)] int notice)
        {
            Start(2);
            Frames(60);
            int lag = HostLag(), old = _guests[0].Transport.LocalPeerId;
            LoseLinkUnnoticed(0, restart: true);
            Frames(notice);
            _hostTransport.DisconnectPeer(old);

            AssertEveryonePlaysOn(2);
            Assert.LessOrEqual(HostLag(), lag + 1, $"ticks the host's verified tick is behind: {lag} before");
        }

        // The old link was slow: what the guest sent on it arrives for 0.6 s after the request.
        [Test]
        public void CommandsStillOnTheirWay_AreNotTakenForALinkThatWorks([Values] bool restart)
        {
            _tickMs = 10;
            _rollbackTicks = 100;
            _delayTicks = 10;
            Start(2);
            _guests[0].Transport.LinkLatencyFrames = 60;
            Frames(200);
            LoseLinkUnnoticed(0, restart);
            FramesUntil(() => _guests[0].Plays || _guests[0].Refused != null, 600);

            Assert.IsNull(_guests[0].Refused);
            AssertEveryonePlaysOn(2);
        }

        // ── Refused ──

        [Test]
        public void AnotherInstance_IsRefusedWithinTwoSeconds_AndThePlayerPlaysOn([Values(1, 6)] int link, [Values] bool watchdog)
        {
            if (!watchdog)
                _quorumMissTicks = 0;
            Start(2, link);
            var other = Ask(Credentials(_guests[0]), link);
            _guests.Add(other);
            int frames = FramesUntil(() => other.Answers > 0, 200);

            Assert.AreEqual(ReconnectRejectReason.InvalidPlayer, other.Refused);
            Assert.LessOrEqual(frames, 80, "frames until the answer");
            Assert.IsEmpty(HeldRequests());
            Assert.LessOrEqual(_log.Entries.Count(e => e.Message.Contains("Reconnect request held")), 1, "a line for the request, not for each frame");
            _guests.Remove(other);
            AssertEveryonePlaysOn(2);
            Assert.AreEqual(0, _hostTransport.DisconnectPeerCallCount, "links the host closed");
        }

        void End(KlothoState over)
        {
            if (over == KlothoState.Aborted)
                _host.Engine.AbortMatch(AbortReason.Unknown);
            else
                typeof(KlothoEngine).GetProperty("State").SetValue(_host.Engine, over);
        }

        // Nobody's commands arrive once the match is over.
        [Test]
        public void OnceTheMatchIsOver_TheAnswerComesAtOnce([Values] bool askedBefore, [Values(KlothoState.Aborted, KlothoState.Finished)] KlothoState over)
        {
            Start(2);
            var credentials = Credentials(_guests[0]);
            if (!askedBefore)
                End(over);
            var other = Ask(credentials);
            _guests.Add(other);
            Frames(5);
            if (askedBefore)
            {
                Assert.AreEqual(1, HeldRequests().Length, "precondition: the request waits");
                End(over);
                Frames(5);
            }

            Assert.AreEqual(ReconnectRejectReason.InvalidPlayer, other.Refused);
        }

        [Test]
        public void BeforeTheMatch_TheAnswerComesAtOnce()
        {
            Gather(2);
            var other = Ask(Credentials(_guests[0]));
            _guests.Add(other);
            Frames(5);

            Assert.AreEqual(ReconnectRejectReason.InvalidPlayer, other.Refused);
        }

        // Its time to come back is over, and the host has removed it.
        [Test]
        public void APlayerThatLeft_IsRefusedAtOnce()
        {
            Start(2);
            var credentials = Credentials(_guests[0]);
            _guests[0].Transport.LoseLink(DisconnectReason.NetworkFailure);
            _guests.RemoveAt(0);
            Frames(5);
            EndTheReconnectTime();
            Assert.AreEqual(2, HostService.PlayerCount, "precondition: the host removed it");
            var other = Ask(credentials);
            _guests.Add(other);
            Frames(5);

            Assert.AreEqual(ReconnectRejectReason.InvalidPlayer, other.Refused);
        }

        [Test]
        public void ARequestWithoutThePlayersToken_IsRefusedAtOnce()
        {
            Start(2);
            var credentials = Credentials(_guests[0]);
            credentials.ReconnectToken++;
            var other = Ask(credentials);
            _guests.Add(other);
            Frames(5);

            Assert.AreEqual(ReconnectRejectReason.InvalidPlayer, other.Refused);
        }

        // ── A request that waits ──

        [Test]
        public void AWaitingRequestWhoseLinkFails_IsForgotten_AndTheNextIsAccepted()
        {
            Start(2);
            LoseLinkUnnoticed(0, restart: true);
            var first = _guests[0];
            Frames(8);
            Assert.AreEqual(new[] { first.Transport.LocalPeerId }, HeldRequests(), "precondition: the request waits");
            first.Transport.LoseLink(DisconnectReason.NetworkFailure);
            Frames(2);
            Assert.IsEmpty(HeldRequests());
            _guests[0] = Ask(Credentials(first));
            FramesUntil(() => _guests[0].Plays || _guests[0].Refused != null, 400);

            Assert.IsNull(first.Session, "the first instance was not let in");
            AssertEveryonePlaysOn(2);
        }

        // The guest asks again on the same link, as it does after five seconds without an answer.
        [Test]
        public void AGuestThatAsksAgainWhileItWaits_IsBackAllTheSame([Values(1, 6)] int link)
        {
            Start(2, link);
            LoseLinkUnnoticed(0, restart: false, link);
            var ask = typeof(KlothoNetworkService).GetMethod("SendReconnectRequest", Priv);
            for (int i = 0; i < 200 && !_guests[0].Plays; i++)
            {
                if (_guests[0].Transport.IsConnected && _guests[0].Service.IsReconnecting)
                    ask.Invoke(_guests[0].Service, null);
                Frame();
            }
            Assert.Greater(_asked.Count, 20, "precondition: it asked again and again");

            AssertEveryonePlaysOn(2);
        }

        // The app starts again a second time, and the host does not know that the link of the first request is gone.
        [Test]
        public void AnAppThatStartsAgainTwice_IsBack_OnceTheHostHearsNothing([Values(1, 6)] int link)
        {
            Start(2, link);
            LoseLinkUnnoticed(0, restart: true, link);
            Frames(2 * link + 6);
            Assert.AreEqual(1, HeldRequests().Length, "precondition: the first request waits");
            LoseLinkUnnoticed(0, restart: true, link);
            int frames = FramesUntil(() => _guests[0].Plays || _guests[0].Refused != null, 400);

            Assert.IsNull(_guests[0].Refused);
            Assert.Less(frames, 100, "frames until it was back");
            AssertEveryonePlaysOn(2);
        }

        [Test]
        public void OfTwoAppsThatAskForAPlayer_TheLaterPlays_AndTheEarlierIsRefused([Values] bool restart)
        {
            Start(2);
            LoseLinkUnnoticed(0, restart);
            Frames(8);
            Assert.AreEqual(1, HeldRequests().Length, "precondition: the first request waits");
            var first = _guests[0];
            _guests[0] = Ask(Credentials(first));
            _guests.Add(first);
            Frames(8);

            Assert.AreEqual(ReconnectRejectReason.AlreadyConnected, first.Refused);
            CollectionAssert.AreEqual(new[] { _guests[0].Transport.LocalPeerId }, HeldRequests(), "the request that waits");
            _guests.Remove(first);
            AssertEveryonePlaysOn(2);
        }

        // Every request here has its player's token. The host keeps one for each player.
        [Test]
        public void AGuestsManyRequests_LeaveRoomForAnothers([Values] bool hostKnows)
        {
            Start(2);
            int old = _guests[0].Transport.LocalPeerId;
            var credentials = Credentials(_guests[0]);
            _guests[0].Transport.LoseLinkUnnoticed();
            Frames(12);
            for (int i = 0; i < 6; i++)
                Ask(Credentials(_guests[1]));
            Frames(2);
            if (hostKnows)
                _hostTransport.DisconnectPeer(old);
            _guests[0] = Ask(credentials);
            FramesUntil(() => _guests[0].Plays || _guests[0].Refused != null, 200);

            Assert.IsNull(_guests[0].Refused);
            AssertEveryonePlaysOn(2);
            Assert.LessOrEqual(HostLag(), 3, "ticks the host's verified tick is behind");
        }

        [Test]
        public void CommandsAGuestSendsWhileItWaits_DoNotCloseItsLink([Values(1, 6)] int link)
        {
            Start(2, link);
            LoseLinkUnnoticed(0, restart: false, link);
            FramesUntil(() => HeldRequests().Length == 1, 40);
            int closed = _hostTransport.DisconnectPeerCallCount;
            while (HeldRequests().Length == 1)
            {
                // As an older guest's InputCommand does.
                var command = CommandPool.Get<ColdReconnectContinuousCommand>();
                command.PlayerId = _guests[0].Service.LocalPlayerId;
                command.Tick = _guests[0].Engine.CurrentTick + _guests[0].Engine.InputDelay + _guests[0].Engine.RecommendedExtraDelay;
                _guests[0].Service.SendCommand(command);
                Frame();
            }
            FramesUntil(() => _guests[0].Plays, 40);

            Assert.AreEqual(1, _asked.Count, "requests");
            Assert.AreEqual(1, _hostTransport.DisconnectPeerCallCount - closed, "links the host closed: the one that failed");
            AssertEveryonePlaysOn(2);
        }

        // The player cancels while its new app waits, or leaves while its running app does.
        [Test]
        public void APlayerThatGivesUpWhileItWaits_IsGone_AndLeavesOnceItsTimeIsOver([Values] bool restart, [Values(1, 6)] int link)
        {
            Start(2, link);
            LoseLinkUnnoticed(0, restart, link);
            FramesUntil(() => HeldRequests().Length == 1, 40);
            Assert.AreEqual(1, HeldRequests().Length, "precondition: the request waits");
            var gone = _guests[0];
            _guests.RemoveAt(0);
            if (restart)
                gone.Connection.Dispose();
            else
                gone.Session.Stop(saveReplay: false);
            Frames(100);
            Assert.AreEqual((0, 1), (HeldRequests().Length, PlayersGone()), "requests that wait, and players that are gone");
            EndTheReconnectTime();

            Assert.AreEqual(2, HostService.PlayerCount);
            Assert.AreEqual(0, gone.Answers, "it hears nothing of what it cancelled");
        }

        // A corrective reset goes out to every peer, and reaches the new app ahead of the state that is for it.
        [Test]
        public void AnAppThatStartedAgain_StartsFromItsOwnState_WhenAResetGoesOutMeanwhile([Values(1, 6)] int link)
        {
            Start(2, link);
            LoseLinkUnnoticed(0, restart: true, link);
            Frames(20);
            Assert.AreEqual(1, HeldRequests().Length, "precondition: the request waits");
            Assert.IsTrue(CorrectiveReset(), "precondition: the reset goes out");
            FramesUntil(() => _guests[0].Plays, 200);

            AssertEveryonePlaysOn(2);
        }

        [Test]
        public void ALateJoiner_StartsFromItsOwnState_WhenAResetGoesOutMeanwhile([Values(20, 40, 56)] int frames)
        {
            _lateJoin = true;
            Start(2);
            var joiner = new Peer { Seq = 900000 };
            joiner.Transport.LinkLatencyFrames = 6;
            _guests.Add(joiner);
            joiner.Connection = KlothoConnection.Connect(joiner.Transport, "localhost", 7777, result => Build(joiner, result), e => Assert.Fail(e.Message), _log);
            Frames(frames);
            Assert.IsNull(joiner.Session, "precondition: it is not in yet");
            Assert.IsTrue(CorrectiveReset(), "precondition: the reset goes out");
            FramesUntil(() => joiner.Session != null, 200);

            AssertEveryonePlaysOn(3);
        }

        // The host runs the guest's ticks on predictions and corrects them, and its views follow each frame.
        [Test]
        public void WhileARequestWaits_TheHostsViewsAreCorrectedEachFrame()
        {
            _errorCorrection = true;
            _quorumMissTicks = 0;
            _delayTicks = 1;
            Start(2, link: 5);
            LoseLinkUnnoticed(0, restart: true, 5);
            Frames(12);
            Assert.AreEqual(1, HeldRequests().Length, "precondition: the request waits");
            int corrected = 0;
            for (int i = 0; i < 40; i++)
            {
                Frame();
                if (Enumerable.Range(0, 8).Any(entity => _host.Engine.GetPositionDelta(entity) != (0f, 0f, 0f)))
                    corrected++;
            }

            Assert.Greater(corrected, 35, "frames of 40 with a correction");
        }
    }
}
