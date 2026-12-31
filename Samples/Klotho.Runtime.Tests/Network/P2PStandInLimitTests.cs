using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Tests.Network;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest that the host has let in, a player that came back or a late joiner, and whose app then stops
    /// running while its link stays open. The host stands in for it for five seconds past its join tick and then counts it as
    /// presumed dropped: the others go on, a restarted app is let in, and the player leaves the match once its time to come
    /// back is over. This holds with the quorum-miss watchdog off and with a rollback window it cannot fire in. A command of
    /// the guest's own holds the drop off for as long. An app that runs again before that plays on; one that comes back in its
    /// session and stood past the lead a guest's first command may have asks once for a fresh state first.
    ///
    /// Every peer is a KlothoSession with an EcsSimulation, and each player's commands move its body. The peers' messages are
    /// polled inside their Update, as Unity does, or ahead of it, as Godot does.
    /// </summary>
    [TestFixture(false)]
    [TestFixture(true)]
    public class P2PStandInLimitTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const string SameApp = "same app", NewApp = "new app", LateJoiner = "late joiner", InPlay = "in play", InCountdown = "in the countdown";
        // The time the host stands in for a guest, and the time a dropped player has to come back unless a test sets more.
        const int StandInMs = 5000;
        const int ReconnectTimeoutMs = 5000;
        const double SlowHostFrameMs = 33.4;
        // Frames in a row in which the host's verified tick may stand.
        const int MostStandingFrames = 10;

        static readonly FieldInfo CatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo DisconnectedPoolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool", Priv);
        static readonly FieldInfo DisconnectedCountField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerCount", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo GameStartTimeField = typeof(KlothoNetworkService).GetField("_gameStartTime", Priv);
        static readonly FieldInfo SessionMagicField = typeof(KlothoNetworkService).GetField("_sessionMagic", Priv);
        static readonly FieldInfo ReconnectTokenField = typeof(KlothoNetworkService).GetField("_reconnectToken", Priv);

        sealed class Game : ISimulationCallbacks, ICommandSystem
        {
            // From this tick on the match has ended.
            public static int EndAt = -1;

            public int Seq;
            public Action<IKlothoEngine> StateApplied;

            public void OnFullStateApplied(IKlothoEngine engine, Frame frame) => StateApplied?.Invoke(engine);

            public void RegisterSystems(EcsSimulation simulation) => simulation.AddSystem(this, SystemPhase.PreUpdate);

            public void OnInitializeWorld(IKlothoEngine engine)
            {
                for (int player = 0; player < 4; player++)
                {
                    var body = engine.InitFrame.CreateEntity();
                    engine.InitFrame.Add(body, new OwnerComponent { OwnerId = player });
                    engine.InitFrame.Add(body, new TransformComponent());
                }
            }

            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }

            public void OnCommand(ref Frame frame, ICommand command)
            {
                if (EndAt >= 0 && frame.Tick >= EndAt && frame.TryGetSingleton<MatchEndStateComponent>(out var matchEnd))
                    frame.Get<MatchEndStateComponent>(matchEnd).Ended = true;
                var move = command as ColdReconnectContinuousCommand;
                if (move == null && !(command is ColdReconnectACommand) && !(command is InboundProbeReliableCommand))
                    return;
                var filter = frame.Filter<OwnerComponent, TransformComponent>();
                while (filter.Next(out var body))
                {
                    if (frame.GetReadOnly<OwnerComponent>(body).OwnerId != command.PlayerId)
                        continue;
                    ref var transform = ref frame.Get<TransformComponent>(body);
                    if (move != null)
                        transform.Position.x = transform.Position.x + FP64.FromInt(move.Seq % 7 + 1);
                    else if (command is InboundProbeReliableCommand reliable)
                    {
                        // The number of reliable commands of the player that ran, and a value their order changes.
                        transform.Position.y = transform.Position.y + FP64.One;
                        transform.Position.z = FP64.FromInt((transform.Position.z.ToInt() * 31 + reliable.SequenceNumber + 1) % 10007);
                    }
                    else
                        transform.Scale.x = transform.Scale.x + FP64.One;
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

        sealed class Peer
        {
            public TestTransport Transport = new TestTransport();
            public KlothoConnection Connection;
            public KlothoSession Session;
            public ReconnectRejectReason? Refused;
            public int Seq;
            public InMemoryReconnectCredentialsStore Store = new InMemoryReconnectCredentialsStore();
            // The reasons its game was told that it is out of the match for.
            public readonly List<ReconnectRejectReason> Failures = new List<ReconnectRejectReason>();
            // Its app does not run, and the time it did not run for: the first frame after that carries it.
            public bool Stands;
            public double MissedMs;
            // States of its verified ticks the host has not verified yet, and how many it had the host's to compare with.
            public readonly List<(int Tick, long State)> States = new List<(int, long)>();
            public int Compared;
            public KlothoEngine Engine => Session.Engine;
            public KlothoNetworkService Service => (KlothoNetworkService)Session.NetworkService;
            public bool Plays => Session != null && Transport.IsConnected && Service.Phase == SessionPhase.Playing && !Service.IsReconnecting;
        }

        readonly List<Peer> _guests = new List<Peer>();
        readonly Dictionary<int, long> _hostStates = new Dictionary<int, long>();
        readonly List<string> _differences = new List<string>();
        readonly bool _pollsFirst;
        // Runs before each update of a guest that has a session.
        Action<Peer> _beforeUpdate;
        // Runs as a guest has applied a full state, its session's first one included.
        Action<IKlothoEngine> _stateApplied;
        bool _guestsRecord;
        // The log of the sessions, for a test that reads it.
        LogCapture _log;
        // The credentials stores of the guests throw from the start.
        bool _storesThrow;
        IDeviceIdProvider _deviceId;

        sealed class ADeviceIdThatThrows : IDeviceIdProvider
        {
            public string GetDeviceId() => throw new InvalidOperationException("the device id");
        }
        KlothoSession _host;
        TestTransport _hostTransport;
        SimulationConfig _config;
        double _frameMs;
        // The host's app does not run, and the time it did not run for.
        bool _hostStands;
        double _hostMissedMs;
        int _link, _reconnectTimeoutMs, _countdownMs;
        // Frames in a row in which the host's verified tick has stood, and the most of them.
        int _verified, _standing, _mostStanding;
        // Times the host counted a player as dropped since it let the guest in.
        int _gone, _drops;

        public P2PStandInLimitTests(bool pollsFirst) => _pollsFirst = pollsFirst;

        KlothoNetworkService HostService => (KlothoNetworkService)_host.NetworkService;
        Peer Other => _guests[1];
        int StandInTicks => StandInMs / _config.TickIntervalMs;
        int ReconnectTicks => ReconnectTimeoutMs / _config.TickIntervalMs;

        [SetUp]
        public void SetUp()
        {
            foreach (var field in new[] { CatchupsField, DisconnectedPoolField, DisconnectedCountField, GameStartTimeField, SessionMagicField, ReconnectTokenField })
                Assert.IsNotNull(field, "a reflected field is missing");
            TestTransport.Reset();
            StreamPool.Clear();
            _guests.Clear();
            Game.EndAt = -1;
            _beforeUpdate = null;
            _stateApplied = null;
            _guestsRecord = _storesThrow = false;
            _deviceId = null;
            _log = null;
            _hostStates.Clear();
            _differences.Clear();
            _config = new SimulationConfig { Mode = NetworkMode.P2P, TickIntervalMs = 25, MaxRollbackTicks = 50, InputDelayTicks = 4, HardToleranceMs = 0, QuorumMissDropTicks = 20, TickDriftWarnMultiplier = 0, MaxEntities = 32 };
            _frameMs = _hostMissedMs = 0;
            _hostStands = false;
            _link = 3;
            _reconnectTimeoutMs = ReconnectTimeoutMs;
            _countdownMs = 0;
            _verified = _standing = _mostStanding = _gone = _drops = 0;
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
            CountdownDurationMs = _countdownMs, MinPlayers = 2, MaxPlayers = 4, RandomSeed = 77, AllowLateJoin = true, LateJoinDelayTicks = 10, ReconnectTimeoutMs = _reconnectTimeoutMs, MinStallAbortTicks = 0,
        };

        // A host and two guests that play, a frame a tick.
        void Start()
        {
            Gather();
            _host.SetReady(true);
            GameStartTimeField.SetValue(HostService, 0L);
            Frames(600, until: () => _host.Engine.LastVerifiedTick >= 100 && _guests.All(g => g.Engine.LastVerifiedTick >= 100));
            Assert.GreaterOrEqual(_host.Engine.LastVerifiedTick, 100, "precondition: the match runs");
        }

        void Gather()
        {
            _hostTransport = new TestTransport { DeferPeerDisconnected = true };
            _host = KlothoSession.Create(new KlothoSessionSetup
            {
                Transport = _hostTransport, SimulationCallbacks = new Game(), SessionConfig = SessionConfig(), SimulationConfig = _config, EnableReplayRecording = false,
            });
            _host.HostGame("match", 4);
            _hostTransport.Listen("localhost", 7777, 16);
            for (int i = 0; i < 2; i++)
            {
                var guest = Connect(100000 * (i + 1), 0);
                _guests.Add(guest);
                Frames(100, until: () => guest.Session != null);
                guest.Transport.LinkLatencyFrames = _link;
                Frames(2 * _link + 4);
                guest.Session.SetReady(true);
                Frames(2 * _link + 4);
            }
        }

        Peer Connect(int seq, int link)
        {
            var peer = new Peer { Seq = seq };
            peer.Transport.LinkLatencyFrames = link;
            peer.Connection = KlothoConnection.Connect(peer.Transport, "localhost", 7777, result => Build(peer, result), e => Assert.Fail(e.Message), null);
            return peer;
        }

        void Build(Peer peer, ConnectionResult result)
        {
            peer.Store.Throws = _storesThrow;
            peer.Session = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Connection = result, SimulationCallbacks = new Game { Seq = peer.Seq, StateApplied = engine => _stateApplied?.Invoke(engine) }, SessionConfig = SessionConfig(), EnableReplayRecording = _guestsRecord, CredentialsStore = peer.Store, DeviceIdProvider = _deviceId,
            });
            peer.Service.OnReconnectFailed += peer.Failures.Add;
        }

        void Frame()
        {
            double ms = _frameMs > 0 ? _frameMs : _config.TickIntervalMs;
            // The wall clock, which a frame of the test hardly moves.
            foreach (var info in (Array)DisconnectedPoolField.GetValue(HostService))
            {
                var time = info.GetType().GetField("DisconnectTimeMs");
                time.SetValue(info, (long)time.GetValue(info) - (long)Math.Round(ms));
            }
            var answered = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(HostService);
            foreach (int peer in answered.Keys.ToArray())
                answered[peer] -= (long)Math.Round(ms);
            TestTransport.AdvanceFrame();
            if (_hostStands)
                _hostMissedMs += ms;
            else
            {
                if (_pollsFirst)
                    _hostTransport.PollEvents();
                _host.Update((float)((ms + _hostMissedMs) / 1000));
                _hostMissedMs = 0;
            }
            int before = _verified;
            _verified = _host.Engine.LastVerifiedTick;
            _standing = _verified == before ? _standing + 1 : 0;
            _mostStanding = Math.Max(_mostStanding, _standing);
            _drops += Math.Max(0, PlayersGone - _gone);
            _gone = PlayersGone;
            for (int tick = before + 1; tick <= _verified; tick++)
            {
                if (_host.Simulation.HasSnapshot(tick) && _host.Simulation.TrySerializeFullStateAt(tick, out _, out long hash))
                    _hostStates[tick] = hash;
            }
            foreach (var guest in _guests.ToArray())
            {
                if (guest.Stands)
                {
                    guest.MissedMs += ms;
                    continue;
                }
                if (guest.Session == null)
                {
                    if (guest.Refused == null)
                        guest.Connection.Update();
                    continue;
                }
                _beforeUpdate?.Invoke(guest);
                if (_pollsFirst)
                    guest.Transport.PollEvents();
                guest.Session.Update((float)((ms + guest.MissedMs) / 1000));
                guest.MissedMs = 0;
                int verified = guest.Engine.LastVerifiedTick;
                if (guest.Plays && guest.Session.Simulation.TrySerializeFullStateAt(verified, out _, out long state))
                    guest.States.Add((verified, state));
                CompareWithTheHost(guest);
            }
        }

        // A guest runs ahead of the host when the frames of the test take long.
        void CompareWithTheHost(Peer guest)
        {
            for (int i = guest.States.Count - 1; i >= 0; i--)
            {
                var (tick, state) = guest.States[i];
                if (tick > _verified)
                    continue;
                guest.States.RemoveAt(i);
                if (!_hostStates.TryGetValue(tick, out long host))
                    continue;
                guest.Compared++;
                if (state != host)
                    _differences.Add($"guest {_guests.IndexOf(guest)} at {tick}");
            }
        }

        void Frames(int count, Func<bool> until = null)
        {
            for (int i = 0; i < count && (until == null || !until()); i++)
                Frame();
        }

        // Frames until the host's current tick is `tick`, or the match has ended. A frame carries a tick or more.
        void FramesUntilTick(int tick, Action afterEach = null)
        {
            int most = tick - _host.Engine.CurrentTick + 50;
            for (int i = 0; i < most && _host.Engine.CurrentTick < tick && !_host.Engine.State.IsEnded(); i++)
            {
                Frame();
                afterEach?.Invoke();
            }
        }

        // ── A guest whose app stops ──

        LateJoinCatchupInfo CatchupOf(int playerId)
            => ((Dictionary<int, LateJoinCatchupInfo>)CatchupsField.GetValue(HostService)).Values.SingleOrDefault(c => c.PlayerId == playerId);

        // The host lets the guest in, and its app stops before it runs with the state the host sent it.
        Peer LetInAGuestThatStops(string kind, out int playerId, out int joinTick)
        {
            Peer guest;
            if (kind == LateJoiner)
            {
                guest = Connect(900000, _link);
                _guests.Add(guest);
                Frames(400, until: () => guest.Session != null);
                playerId = guest.Service.LocalPlayerId;
            }
            else
            {
                guest = _guests[0];
                playerId = guest.Service.LocalPlayerId;
                guest.Transport.LoseLink(DisconnectReason.NetworkFailure);
                if (kind == NewApp)
                {
                    guest = _guests[0] = Ask(Credentials(guest));
                    Frames(400, until: () => guest.Session != null);
                }
                else
                {
                    int player = playerId;
                    Frames(400, until: () => CatchupOf(player) != null);
                }
            }
            var catchup = CatchupOf(playerId);
            Assert.IsNotNull(catchup, "precondition: the host let the guest in");
            Assert.AreEqual(0, PlayersGone, "precondition: the host counts nobody as dropped");
            joinTick = catchup.JoinTick;
            guest.Stands = true;
            _standing = _mostStanding = _drops = 0;
            return guest;
        }

        PersistedReconnectCredentials Credentials(Peer peer) => new PersistedReconnectCredentials
        {
            RemoteAddress = "localhost", RemotePort = 7777, LocalPlayerId = peer.Service.LocalPlayerId, ReconnectTimeoutMs = 60000,
            SessionMagic = (long)SessionMagicField.GetValue(peer.Service), ReconnectToken = (long)ReconnectTokenField.GetValue(peer.Service),
        };

        // Another app asks with these credentials.
        Peer Ask(PersistedReconnectCredentials credentials)
        {
            var peer = new Peer { Seq = 700000 };
            peer.Transport.LinkLatencyFrames = _link;
            peer.Connection = KlothoConnection.Reconnect(peer.Transport, credentials, result => Build(peer, result),
                e => peer.Refused = (e as ReconnectFailedException)?.Reason ?? ReconnectRejectReason.Unknown, null);
            return peer;
        }

        int PlayersGone => (int)DisconnectedCountField.GetValue(HostService);

        bool HostHas(int playerId) => HostService.Players.Any(p => p.PlayerId == playerId);

        void AssertStoppedInItsCatchUp(int playerId)
        {
            var catchup = CatchupOf(playerId);
            Assert.IsNotNull(catchup, "precondition: the catch-up runs");
            Assert.IsFalse(catchup.CompletionReceived, "precondition: the guest has not finished its catch-up");
        }

        void AssertTheMatchGoesOn(string during)
        {
            Assert.IsFalse(_host.Engine.State.IsEnded(), $"{during}: the match goes on: {_host.Engine.State} at tick {_host.Engine.CurrentTick}, verified {_host.Engine.LastVerifiedTick}");
            Assert.LessOrEqual(_mostStanding, MostStandingFrames, $"{during}: frames in a row in which the host's verified tick stood: tick {_host.Engine.CurrentTick}, verified {_host.Engine.LastVerifiedTick}");
        }

        void AssertTheyPlayOn(params Peer[] peers)
        {
            AssertTheyPlayWithTheHost(peers);
            foreach (var peer in peers)
                Assert.AreEqual(0, peer.Engine.ResyncRequestTotalCount, $"states guest {_guests.IndexOf(peer)} asked for");
        }

        void AssertTheyPlayWithTheHost(params Peer[] peers)
        {
            int tick = _host.Engine.CurrentTick;
            foreach (var peer in peers)
                peer.Compared = 0;
            FramesUntilTick(tick + 100);
            Assert.GreaterOrEqual(_host.Engine.CurrentTick, tick + 100, "the match goes on");
            foreach (var peer in peers)
            {
                Assert.IsTrue(peer.Plays, $"guest {_guests.IndexOf(peer)} plays: refused {peer.Refused}");
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, _host.Engine.LastVerifiedTick - 25, $"guest {_guests.IndexOf(peer)} verifies with the host");
                Assert.Greater(peer.Compared, 50, $"precondition: states of guest {_guests.IndexOf(peer)} compared with the host's");
            }
            CollectionAssert.IsEmpty(_differences, "states that differ from the host's");
        }

        public enum Match { Usual, SlowHost, WatchdogOff, ShortRollbackWindow }

        // The link stays open and the transport reports nothing. The slow host's frames take 33.4 ms, and it runs two ticks in
        // some.
        [Test]
        public void AGuestWhoseAppStopsInItsCatchUp_LeavesTheMatch_AndTheOthersPlayOn([Values(SameApp, NewApp, LateJoiner)] string kind, [Values] Match match)
        {
            if (match == Match.WatchdogOff)
                _config.QuorumMissDropTicks = 0;
            if (match == Match.ShortRollbackWindow)
                _config.MaxRollbackTicks = 8;
            Start();
            if (match == Match.SlowHost)
                _frameMs = SlowHostFrameMs;
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            int goneAt = -1;

            FramesUntilTick(joinTick + StandInTicks + 20, () =>
            {
                AssertStoppedInItsCatchUp(playerId);
                if (goneAt < 0 && PlayersGone > 0)
                    goneAt = _host.Engine.CurrentTick;
            });

            AssertTheMatchGoesOn("while the guest stands");
            Assert.AreEqual(1, PlayersGone, "players the host counts as dropped");
            Assert.That(goneAt - joinTick, Is.InRange(StandInTicks, StandInTicks + 4), "ticks past its join tick the host counts the guest as dropped at");
            Assert.IsTrue(HostHas(playerId), "its time to come back runs");
            Assert.IsTrue(guest.Transport.IsConnected, "its link is open");

            FramesUntilTick(goneAt + ReconnectTicks + 20);

            AssertTheMatchGoesOn("until the guest leaves");
            Assert.IsFalse(HostHas(playerId), "the player has left");
            Assert.AreEqual(0, PlayersGone, "players the host counts as dropped");
            Assert.AreEqual(1, _drops, "times the host counted it as dropped");
            Assert.IsFalse(guest.Transport.IsConnected, "the host has closed its link");
            AssertTheyPlayOn(Other);
            Assert.IsFalse(Other.Service.Players.Any(p => p.PlayerId == playerId), "the other guest knows that the player has left");
        }

        // The time is the same at any tick length.
        [Test]
        public void TheHostStandsInForAGuest_ForFiveSeconds([Values(NewApp, LateJoiner)] string kind, [Values(20, 50)] int tickMs)
        {
            _config.TickIntervalMs = tickMs;
            Start();
            LetInAGuestThatStops(kind, out int playerId, out int joinTick);

            FramesUntilTick(joinTick + 5000 / tickMs - 2);
            AssertStoppedInItsCatchUp(playerId);
            Assert.AreEqual(0, PlayersGone, "just before");
            FramesUntilTick(joinTick + 5000 / tickMs + 3);
            Assert.AreEqual(1, PlayersGone, "just after");
        }

        // The app that stands is killed, and no transport has noticed.
        [Test]
        public void AnAppStartedAgain_OnceTheHostCountsItsPlayerAsDropped_IsLetInAtOnce([Values(NewApp, LateJoiner)] string kind)
        {
            Start();
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            var credentials = Credentials(guest);
            FramesUntilTick(joinTick + StandInTicks + 40);
            AssertStoppedInItsCatchUp(playerId);
            guest.Transport.LoseLinkUnnoticed();

            var restarted = Ask(credentials);
            _guests[_guests.IndexOf(guest)] = restarted;
            int asked = _host.Engine.CurrentTick;
            Frames(100, until: () => restarted.Plays || restarted.Refused != null);

            Assert.IsNull(restarted.Refused);
            Assert.IsTrue(restarted.Plays, "the restarted app is in the match");
            Assert.LessOrEqual(_host.Engine.CurrentTick - asked, 20, "ticks until it was");
            AssertTheyPlayOn(restarted, Other);
            Assert.AreEqual(0, PlayersGone, "players the host counts as dropped");
            Assert.AreEqual(1, _drops, "times the host counted the player as dropped");
        }

        // The first app is still there, and its link is open.
        [Test]
        public void ASecondApp_IsLetIn_WhenTheHostCountsTheFirstAsDropped([Values(NewApp, LateJoiner)] string kind)
        {
            Start();
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            FramesUntilTick(joinTick + 20);

            var second = Ask(Credentials(guest));
            _guests.Add(second);
            FramesUntilTick(joinTick + StandInTicks - 2, () => AssertStoppedInItsCatchUp(playerId));
            Assert.IsNull(second.Session, "it waits while the host stands in for the first");
            Assert.IsNull(second.Refused);
            Assert.IsTrue(guest.Transport.IsConnected, "precondition: the first app's link is open");
            Frames(30, until: () => second.Plays || second.Refused != null);

            Assert.IsNull(second.Refused);
            Assert.IsTrue(second.Plays, "it is in the match");
            Assert.IsFalse(guest.Transport.IsConnected, "the host has closed the first app's link");
            AssertTheyPlayOn(second, Other);
            Assert.AreEqual(0, PlayersGone, "players the host counts as dropped");
            Assert.AreEqual(1, _drops, "times the host counted the player as dropped");
        }

        // Its request reaches the host in the update after the one that counted the first app as dropped, before the first link's
        // end is reported. The second app stops too.
        [Test]
        public void ASecondApp_HasFiveSecondsOfItsOwn([Values(NewApp, LateJoiner)] string kind)
        {
            Start();
            _frameMs = 2 * _config.TickIntervalMs;
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            FramesUntilTick(joinTick + StandInTicks - 2);
            Frames(10, until: () => PlayersGone > 0);
            Assert.AreEqual(1, PlayersGone, "precondition: the host counts the first app as dropped");

            _link = 0;
            var second = Ask(Credentials(guest));
            _guests.Add(second);
            Frames(1);
            second.Stands = true;
            Assert.IsFalse(guest.Transport.IsConnected, "precondition: the host has let the second app in");
            Assert.AreEqual(0, PlayersGone, "as it comes in");
            Frames(1);
            var catchup = CatchupOf(playerId);

            FramesUntilTick(catchup.JoinTick + StandInTicks - 2);
            Assert.AreEqual(0, PlayersGone, "just before its five seconds are over");
            FramesUntilTick(catchup.JoinTick + StandInTicks + 4);
            Assert.AreEqual(1, PlayersGone, "just after");
            AssertTheMatchGoesOn("while the apps stand");
        }

        // The app stops for seven and a half seconds.
        [Test]
        public void AGuestThatRunsAgain_AfterTheHostCountedItAsDropped_PlaysOn([Values(NewApp, LateJoiner)] string kind)
        {
            Start();
            _frameMs = SlowHostFrameMs;
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            FramesUntilTick(joinTick + StandInTicks * 3 / 2);
            AssertStoppedInItsCatchUp(playerId);
            Assert.AreEqual(1, PlayersGone, "precondition: the host counts the player as dropped");

            guest.Stands = false;
            Frames(60);

            AssertTheMatchGoesOn("while the guest stood and came back");
            Assert.AreEqual(0, PlayersGone, "players the host counts as dropped");
            Assert.IsTrue(HostHas(playerId));
            Assert.AreEqual(1, HostService.PresumedDropFalsePositiveCount, "times the host took a drop back");
            AssertTheyPlayOn(guest, Other);
        }

        // The app stops for four and a half seconds.
        [Test]
        public void AGuestThatRunsAgain_WithinFiveSeconds_IsNeverCountedAsDropped([Values(SameApp, NewApp, LateJoiner)] string kind)
        {
            Start();
            _frameMs = SlowHostFrameMs;
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            FramesUntilTick(joinTick + StandInTicks - 20);
            AssertStoppedInItsCatchUp(playerId);

            guest.Stands = false;
            Frames(60);

            AssertTheMatchGoesOn("while the guest stood and came back");
            Assert.AreEqual(0, _drops, "times the host counted it as dropped");
            Assert.IsTrue(guest.Plays);
            Assert.IsNull(CatchupOf(playerId), "its catch-up is over");
        }

        // ── Commands the game gives while its app comes back ──

        public enum Given { Slot, Empty, SlotOnce, IssueOnceNotReliable, Reliable, ReliableOnce }

        const string LinkDown = "while the link is down", StateOnItsWay = "while the state is on its way", InTheCallback = "in OnReconnected", GodotOrder = "each frame, after the poll";

        static readonly FieldInfo CatchingUpField = typeof(KlothoEngine).GetField("_isCatchingUp", Priv);

        static bool CatchesUp(Peer peer) => (bool)CatchingUpField.GetValue(peer.Engine);

        // Gives the command, or does nothing after the first of a kind given once. The reliable ones given count in `reliable`.
        static void Give(Peer peer, Given given, ref int gave, ref int reliable)
        {
            if (gave > 0 && (given == Given.SlotOnce || given == Given.ReliableOnce))
                return;
            gave++;
            switch (given)
            {
                case Given.Slot: case Given.SlotOnce: peer.Session.InputCommand(CommandPool.Get<ColdReconnectACommand>()); break;
                case Given.Empty: peer.Session.InputCommand(CommandPool.Get<EmptyCommand>()); break;
                case Given.IssueOnceNotReliable: peer.Engine.IssueOnce(() => CommandPool.Get<ColdReconnectACommand>()); break;
                default: peer.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>()); reliable++; break;
            }
        }

        static FPVector3 BodyOf(KlothoSession session, int playerId)
        {
            var frame = ((EcsSimulation)session.Simulation).Frame;
            var filter = frame.Filter<OwnerComponent, TransformComponent>();
            while (filter.Next(out var body))
                if (frame.GetReadOnly<OwnerComponent>(body).OwnerId == playerId)
                    return frame.GetReadOnly<TransformComponent>(body).Position;
            return default;
        }

        void AssertNothingDiffers(Peer guest, int playerId, int reliable, string during)
        {
            AssertTheMatchGoesOn(during);
            AssertTheyPlayOn(guest, Other);
            Assert.AreEqual(reliable, BodyOf(_host, playerId).y.ToInt(), "the reliable commands the host ran");
            foreach (var peer in _guests)
                Assert.AreEqual(BodyOf(_host, playerId).z, BodyOf(peer.Session, playerId).z, $"the order guest {_guests.IndexOf(peer)} ran them in");
        }

        // The game gives commands from the first update of its app until the catch-up is over. The app stood before that for
        // up to two seconds, so the host has filled the ticks they would go to and the others have verified them.
        [Test]
        public void CommandsGivenWhileTheAppCatchesUp_LeaveNoPeerInAnotherState([Values(NewApp, LateJoiner)] string kind, [Values(40)] int stood, [Values] Given given)
        {
            Start();
            var guest = LetInAGuestThatStops(kind, out int playerId, out _);
            FramesUntilTick(_host.Engine.CurrentTick + stood);
            int gave = 0, reliable = 0;
            _beforeUpdate = peer =>
            {
                if (peer == guest && CatchesUp(guest))
                    Give(guest, given, ref gave, ref reliable);
            };
            guest.Stands = false;
            Frames(200);

            Assert.Greater(gave, 0, "precondition: the game gave a command while its app caught up");
            Assert.IsFalse(CatchesUp(guest), "the catch-up is over");
            AssertNothingDiffers(guest, playerId, reliable, "while the guest came back");
        }

        // IssueOnce while the host stands in for the app: a command that is not sent does not count as sent, and a reliable
        // one, which goes out once the app goes on, counts once. The app stood for three seconds before, so the retries come
        // due several times in the catch-up.
        [Test]
        public void ACommandIssuedInTheCatchUp_CountsAsSentOnceItIs([Values(NewApp, LateJoiner)] string kind, [Values] bool reliable)
        {
            _log = new LogCapture();
            Start();
            var guest = LetInAGuestThatStops(kind, out _, out _);
            FramesUntilTick(_host.Engine.CurrentTick + 120);
            int made = 0;
            var handle = guest.Engine.IssueOnce(() =>
            {
                made++;
                return reliable ? (ICommand)CommandPool.Get<InboundProbeReliableCommand>() : CommandPool.Get<ColdReconnectACommand>();
            });
            int issued = handle.IssueCount, issuedAt = guest.Engine.CurrentTick;
            guest.Stands = false;
            Frames(200, until: () => !CatchesUp(guest));
            Assert.Greater(made, 2, "precondition: retries came due in the catch-up");
            Assert.LessOrEqual(made, 1 + (guest.Engine.CurrentTick - issuedAt) / ReliabilityPolicy.Default.RetryIntervalTicks, "times it was made: a retry that does not go out waits for the interval too");
            Assert.AreEqual((reliable ? 1 : 0, reliable ? 1 : 0), (issued, handle.IssueCount), "times it counts as sent, as it is issued and as the catch-up ends");
            Assert.AreEqual(-1, handle.OutstandingTargetTick, "its target tick, as nothing is out or it holds no input slot");
            Assert.IsFalse(handle.IsResolved);
            Assert.IsFalse(_log.Contains(KLogLevel.Warning, "[Reliable] Retry:"), "the log tells of a retry");

            Frames(60, until: () => handle.IssueCount > issued);
            Assert.AreEqual(issued + 1, handle.IssueCount, "the next retry goes out");
            Assert.AreEqual(reliable ? -1 : guest.Engine.CurrentTick + guest.Engine.InputDelay, handle.OutstandingTargetTick, reliable ? 0 : 1, "its target tick");
        }

        // The state a guest asks for or comes back with tells it which of its reliable commands the host has: their retries go
        // no more. After a reconnect they stay held while the guest is far behind the host.
        [Test]
        public void ACommandTheHostHasTaken_IsNotCountedAgain([Values("a resync", "a reconnect")] string after)
        {
            Start();
            var guest = _guests[0];
            var handle = guest.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
            Frames(100);
            int states = 0, count = 0;
            void Heard() { if (states++ == 0) count = handle.IssueCount; }
            guest.Engine.OnResyncCompleted += _ => { if (after == "a resync") Heard(); };
            guest.Service.OnReconnected += Heard;
            if (after == "a resync")
                guest.Engine.RequestFullStateResync();
            else
            {
                LetInAGuestThatStops(SameApp, out _, out _);
                Frames(60);
                guest.Stands = false;
            }
            Frames(100, until: () => states > 0);
            Assert.AreEqual(1, states, "precondition: the state came");
            Assert.Greater(count, 0, "precondition: the command went out");
            Frames(200);

            Assert.AreEqual(count, handle.IssueCount);
            Assert.IsFalse(handle.IsResolved);
            Assert.AreEqual(1, BodyOf(_host, guest.Service.LocalPlayerId).y.ToInt(), "times the host ran it");
        }

        // A command given in the catch-up goes to a tick past the join tick when an extra delay is on.
        [Test]
        public void ACommandGivenWhileCatchingUp_DoesNotStopTheMatch([Values(12)] int extraDelay, [Values(Given.SlotOnce, Given.Empty)] Given given)
        {
            Start();
            var guest = LetInAGuestThatStops(LateJoiner, out int playerId, out int joinTick);
            guest.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.LateJoin);
            int gave = 0, reliable = 0;
            _beforeUpdate = peer =>
            {
                if (peer == guest && CatchesUp(guest))
                    Give(guest, given, ref gave, ref reliable);
            };
            guest.Stands = false;
            Frames(200);

            Assert.Greater(gave, 0, "precondition: the game gave a command while its app caught up");
            AssertTheMatchGoesOn("while the guest came in");
            AssertTheyPlayOn(guest, Other);
        }

        [Test]
        public void CommandsGivenWhileTheAppReconnects_LeaveNoPeerInAnotherState(
            [Values(LinkDown, StateOnItsWay, InTheCallback, GodotOrder)] string when, [Values(20)] int stood, [Values(Given.Slot, Given.Reliable)] Given given)
        {
            Start();
            var guest = _guests[0];
            int playerId = guest.Service.LocalPlayerId;
            int gave = 0, reliable = 0;
            bool letIn = false, back = false;
            guest.Service.OnReconnected += () =>
            {
                back = true;
                if (when == InTheCallback)
                    Give(guest, given, ref gave, ref reliable);
            };
            _beforeUpdate = peer =>
            {
                if (peer != guest || !guest.Service.IsReconnecting)
                    return;
                if (when == GodotOrder)
                {
                    guest.Transport.PollEvents();
                    if (letIn)
                        Give(guest, given, ref gave, ref reliable);
                }
                else if (when == LinkDown && !letIn || when == StateOnItsWay && letIn)
                    Give(guest, given, ref gave, ref reliable);
            };
            LetInAGuestThatStops(SameApp, out _, out _);
            FramesUntilTick(_host.Engine.CurrentTick + stood);
            letIn = true;
            guest.Stands = false;
            Frames(200);

            Assert.IsTrue(back, "precondition: the reconnect is over");
            Assert.Greater(gave, 0, "precondition: the game gave a command while its app came back");
            AssertNothingDiffers(guest, playerId, reliable, "while the guest came back");
        }

        // The app stands while the state it asked for is on its way.
        [Test]
        public void CommandsGivenWhileAStateAskedForIsOnItsWay_LeaveNoPeerInAnotherState([Values(20)] int stood, [Values(Given.Slot, Given.SlotOnce, Given.IssueOnceNotReliable, Given.Reliable)] Given given)
        {
            Start();
            var guest = _guests[0];
            int playerId = guest.Service.LocalPlayerId;
            int gave = 0, reliable = 0;
            bool back = false;
            guest.Engine.OnResyncCompleted += _ => back = true;
            _beforeUpdate = peer =>
            {
                if (peer == guest && !back)
                    Give(guest, given, ref gave, ref reliable);
            };
            guest.Engine.RequestFullStateResync();
            guest.Stands = true;
            FramesUntilTick(_host.Engine.CurrentTick + 2 * _link + stood);
            guest.Stands = false;
            Frames(200);

            Assert.IsTrue(back, "precondition: the state has arrived");
            Assert.Greater(gave, 0, "precondition: the game gave a command meanwhile");
            AssertTheyPlayWithTheHost(guest, Other);
            Assert.AreEqual(1, guest.Engine.ResyncRequestTotalCount, "states the guest asked for");
            Assert.AreEqual(0, Other.Engine.ResyncRequestTotalCount, "states the other guest asked for");
            foreach (var session in new[] { _host, guest.Session, Other.Session })
                Assert.AreEqual(reliable, BodyOf(session, playerId).y.ToInt(), "the reliable commands that ran");
        }

        // The link of the app is lost as it stands in its catch-up: the first update ends the catch-up and knows of the loss,
        // and the app reconnects in its session. Commands come in each update until it is back.
        [Test]
        public void CommandsGivenWhileTheLinkIsLostInTheCatchUp_LeaveNoPeerInAnotherState([Values(NewApp, LateJoiner)] string kind, [Values(10)] int stood, [Values(20)] int stoodAgain, [Values(Given.Slot, Given.Reliable)] Given given)
        {
            Start();
            var guest = LetInAGuestThatStops(kind, out int playerId, out _);
            FramesUntilTick(_host.Engine.CurrentTick + stood);
            int gave = 0, reliable = 0;
            bool back = false;
            guest.Service.OnReconnected += () => back = true;
            _beforeUpdate = peer =>
            {
                if (peer == guest && !back)
                    Give(guest, given, ref gave, ref reliable);
            };
            Assert.IsTrue(CatchesUp(guest), "precondition: the app stands in its catch-up");
            guest.Transport.LoseLink(DisconnectReason.NetworkFailure);
            guest.Stands = false;
            Frames(400, until: () => CatchupOf(playerId) != null);
            guest.Stands = stoodAgain > 0;
            FramesUntilTick(_host.Engine.CurrentTick + stoodAgain);
            guest.Stands = false;
            Frames(200);

            Assert.IsTrue(back, "precondition: the reconnect is over");
            Assert.Greater(gave, 1, "precondition: the game gave commands while its app came back");
            AssertNothingDiffers(guest, playerId, reliable, "while the guest came back");
        }

        // One command as the state is applied, in a callback that runs before the marker of the state's catch-up has gone.
        [Test]
        public void ACommandGivenAsAStateAskedForIsApplied_LeavesNoPeerInAnotherState([Values] bool completed, [Values(20, 80)] int stood, [Values(Given.SlotOnce, Given.ReliableOnce)] Given given)
        {
            Start();
            var guest = _guests[0];
            int playerId = guest.Service.LocalPlayerId;
            int gave = 0, reliable = 0;
            if (completed)
                guest.Engine.OnResyncCompleted += _ => Give(guest, given, ref gave, ref reliable);
            else
                _stateApplied = engine => Give(guest, given, ref gave, ref reliable);
            guest.Engine.RequestFullStateResync();
            guest.Stands = true;
            FramesUntilTick(_host.Engine.CurrentTick + 2 * _link + stood);
            guest.Stands = false;
            Frames(200);

            Assert.AreEqual(1, gave, "precondition: the game gave a command as the state was applied");
            AssertTheyPlayWithTheHost(guest, Other);
            Assert.AreEqual(1, guest.Engine.ResyncRequestTotalCount, "states the guest asked for");
        }

        public enum Throws { OnHashMismatch, OnDesyncDetected, OnResyncCompleted, OnResyncCompletedOfAReconnect, OnReconnected, OnMatchReset, OnRecordingStopped }

        // A game callback that throws as a state is applied leaves the player in the match, and its input reaches the others.
        [Test]
        public void ACallbackThatThrowsAsAStateIsApplied_LeavesThePlayerInTheMatch([Values] Throws where)
        {
            _log = new LogCapture();
            _guestsRecord = where == Throws.OnRecordingStopped;
            Start();
            var guest = _guests[0];
            int playerId = guest.Service.LocalPlayerId;
            // On a longer link what comes with the state of a reconnect is in the poll that the throw would end.
            guest.Transport.LinkLatencyFrames = where == Throws.OnReconnected ? 10 : 0;
            guest.Transport.ThrowLosesThePoll = where == Throws.OnReconnected;
            Frames(20);
            int threw = 0;
            void Throw() { if (threw++ == 0) throw new InvalidOperationException("the game threw"); }
            if (where == Throws.OnHashMismatch || where == Throws.OnDesyncDetected)
            {
                var apply = (Action<int, byte[], long, FullStateKind>)Delegate.CreateDelegate(typeof(Action<int, byte[], long, FullStateKind>), guest.Engine,
                    typeof(KlothoEngine).GetMethod("HandleFullStateReceived", Priv));
                guest.Service.OnFullStateReceived -= apply;
                guest.Service.OnFullStateReceived += (tick, data, hash, kind) => apply(tick, data, threw == 0 ? hash ^ 1 : hash, kind);
            }
            int heardOfTheDesync = 0;
            guest.Engine.OnDesyncDetected += (_, _) => heardOfTheDesync++;
            if (where == Throws.OnHashMismatch)
                guest.Engine.OnHashMismatch += (_, _, _) => Throw();
            else if (where == Throws.OnDesyncDetected)
                guest.Engine.OnDesyncDetected += (_, _) => Throw();
            else if (where == Throws.OnMatchReset)
                guest.Engine.OnMatchReset += _ => Throw();
            else if (where == Throws.OnRecordingStopped)
                guest.Engine.ReplaySystem.OnRecordingStopped += _ => Throw();
            else if (where == Throws.OnReconnected)
                guest.Service.OnReconnected += Throw;
            else
                guest.Engine.OnResyncCompleted += _ => Throw();

            if (where == Throws.OnResyncCompletedOfAReconnect || where == Throws.OnReconnected)
                guest.Transport.LoseLink(DisconnectReason.NetworkFailure);
            else
                guest.Engine.RequestFullStateResync();
            if (where == Throws.OnMatchReset)
                Assert.IsTrue(ResetTheMatch(), "precondition: the host resets the match");
            Frames(400);

            Assert.GreaterOrEqual(threw, 1, "precondition: the callback threw");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "subscriber threw"), "the log tells of it");
            if (where == Throws.OnHashMismatch)
                Assert.Greater(heardOfTheDesync, 0, "times OnDesyncDetected came");
            Assert.IsTrue(HostHas(playerId), "the host has the player");
            var body = BodyOf(_host, playerId);
            Frames(100);
            Assert.AreNotEqual(body.x.RawValue, BodyOf(_host, playerId).x.RawValue, "its input reaches the host");
            _differences.Clear();
            AssertTheyPlayWithTheHost(guest, Other);
        }

        // The game's credentials store throws in Save, or its device id provider as the credentials are made. The player still
        // gets its match.
        [Test]
        public void AStoreThatThrowsInSave_CostsThePlayerNothing([Values("at the start", "at the start, in its device id", NewApp, LateJoiner)] string when)
        {
            _log = new LogCapture();
            bool asIdIsAsked = when == "at the start, in its device id";
            _storesThrow = when == "at the start";
            if (asIdIsAsked)
                _deviceId = new ADeviceIdThatThrows();
            Start();
            var guest = _guests[0];
            if (when == NewApp || when == LateJoiner)
            {
                Assert.IsFalse(_log.Contains(KLogLevel.Error, "credentials were not saved"), "precondition: the match started without it");
                _storesThrow = true;
                guest = LetInAGuestThatStops(when, out _, out _);
                guest.Stands = false;
            }
            Frames(200);

            Assert.IsTrue(_log.Contains(KLogLevel.Error, "credentials were not saved"), "the log tells of it");
            AssertTheyPlayWithTheHost(guest, Other);
        }

        // The game's credentials store throws in Clear. The player who has lost its place, or leaves, is still out.
        [Test]
        public void AStoreThatThrowsInClear_DoesNotKeepThePlayerIn([Values] bool leaves)
        {
            _log = new LogCapture();
            Start();
            var guest = _guests[0];
            guest.Store.Throws = true;
            var phases = new List<SessionPhase>();
            guest.Service.OnPhaseChanged += phases.Add;
            if (leaves)
                guest.Service.LeaveRoom();
            else
                _hostTransport.DisconnectPeer(guest.Transport.LocalPeerId, new[] { (byte)(128 + (byte)ReconnectRejectReason.TimedOut) });
            Frames(20);

            Assert.IsTrue(_log.Contains(KLogLevel.Error, "credentials were not cleared"), "the log tells of it");
            CollectionAssert.AreEqual(new[] { SessionPhase.Disconnected }, phases);
            CollectionAssert.AreEqual(leaves ? new ReconnectRejectReason[0] : new[] { ReconnectRejectReason.TimedOut }, guest.Failures);
            if (leaves)
                Assert.AreEqual(0, guest.Service.PlayerCount);
        }

        // The match ends while the guest awaits a state, which then brings it the end.
        [Test]
        public void AGameThatThrows_AsAStateBringsItTheEndOfTheMatch_KeepsItsPlace([Values] bool reconnects)
        {
            _log = new LogCapture();
            Start();
            var guest = _guests[0];
            int playerId = guest.Service.LocalPlayerId, threw = 0;
            guest.Engine.OnMatchEnded += (_, _) => { threw++; throw new InvalidOperationException("the game threw"); };
            Game.EndAt = _host.Engine.CurrentTick + 1;
            if (reconnects)
                guest.Transport.LoseLink(DisconnectReason.NetworkFailure);
            else
                guest.Engine.RequestFullStateResync();
            guest.Stands = true;
            Frames(2 * _link + 20);
            guest.Stands = false;
            Frames(40);
            Assert.AreEqual(1, threw, "precondition: the callback threw");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "OnMatchEnded subscriber threw"), "the log tells of it");
            var body = BodyOf(_host, playerId);
            Frames(300);

            Assert.IsTrue(HostHas(playerId), "the host has the player");
            Assert.AreNotEqual(body.x.RawValue, BodyOf(_host, playerId).x.RawValue, "its input reaches the host");
            CollectionAssert.IsEmpty(guest.Failures, "what it was told of its place");
        }

        bool ResetTheMatch() => (bool)typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv).Invoke(_host.Engine, new object[] { _host.Engine.CurrentTick });

        // A corrective reset answers the request, and the game gives a command as it hears of the reset.
        [Test]
        public void ACommandGivenAsAResetAnswersTheRequest_LeavesNoPeerInAnotherState([Values(0, 1)] int after, [Values(10)] int stood, [Values(Given.SlotOnce, Given.ReliableOnce)] Given given)
        {
            Start();
            var guest = _guests[0];
            int gave = 0, reliable = 0;
            guest.Engine.OnMatchReset += _ => Give(guest, given, ref gave, ref reliable);
            guest.Engine.RequestFullStateResync();
            Frames(after);
            Assert.IsTrue(ResetTheMatch(), "precondition: the host resets the match");
            guest.Stands = true;
            Frames(stood);
            guest.Stands = false;
            Frames(200);

            Assert.AreEqual(1, gave, "precondition: the game gave a command as it heard of the reset");
            AssertTheyPlayWithTheHost(guest, Other);
        }

        [Test]
        public void ASessionThatEndsInTheCatchUp_LeavesNoneToItsEnginesNextOne()
        {
            Start();
            var guest = LetInAGuestThatStops(LateJoiner, out _, out _);
            Assert.IsTrue(CatchesUp(guest), "precondition: the app stands in its catch-up");
            guest.Session.Stop(saveReplay: false);

            Assert.IsFalse(CatchesUp(guest));
        }

        // One way takes longer than the input delay: the host has filled the tick a command given in the catch-up aims at as
        // it hears that the catch-up is over.
        [Test]
        public void AReliableCommandGivenInTheCatchUp_LeavesNoPeerInAnotherState_OnALongLink([Values(NewApp, LateJoiner)] string kind)
        {
            _link = 5;
            Start();
            var guest = LetInAGuestThatStops(kind, out int playerId, out _);
            guest.Engine.ApplyExtraDelay(0, ExtraDelaySource.LateJoin);
            FramesUntilTick(_host.Engine.CurrentTick + 40);
            int gave = 0, reliable = 0;
            _beforeUpdate = peer =>
            {
                if (peer == guest && CatchesUp(guest))
                    Give(guest, Given.ReliableOnce, ref gave, ref reliable);
            };
            guest.Stands = false;
            Frames(200);

            Assert.AreEqual(1, reliable, "precondition: the game gave a command while its app caught up");
            AssertNothingDiffers(guest, playerId, reliable, "while the guest came back");
        }

        // The state an app comes in with is applied before its session is there. The player of a restarted app has issued
        // reliable commands before, and the one issued here comes after them.
        [TestCase(NewApp, 0, 0, Given.SlotOnce)]
        [TestCase(NewApp, 0, 0, Given.ReliableOnce)]
        [TestCase(LateJoiner, 0, 8, Given.ReliableOnce)]
        [TestCase(LateJoiner, 40, 0, Given.SlotOnce)]
        public void ACommandGivenAsTheAppTakesTheStateItComesInWith_LeavesNoPeerInAnotherState(string kind, int stood, int extraDelay, Given given)
        {
            Start();
            int before = 0, gave = 0, reliable = 0;
            if (kind == NewApp)
            {
                for (int i = 0; i < 3; i++)
                    Give(_guests[0], Given.Reliable, ref before, ref reliable);
                Frames(60);
            }
            _stateApplied = engine =>
            {
                if (gave++ > 0)
                    return;
                ((KlothoEngine)engine).ApplyExtraDelay(extraDelay, ExtraDelaySource.LateJoin);
                if (given == Given.SlotOnce)
                    engine.InputCommand(CommandPool.Get<ColdReconnectACommand>());
                else
                {
                    engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
                    reliable++;
                }
            };
            var guest = LetInAGuestThatStops(kind, out int playerId, out _);
            FramesUntilTick(_host.Engine.CurrentTick + stood);
            guest.Stands = false;
            Frames(200);

            Assert.AreEqual(1, gave, "precondition: the game gave a command as the state was applied");
            AssertNothingDiffers(guest, playerId, reliable, "while the guest came in");
        }

        // The command an older guest's InputCommand would send now, for the tick after the input delay.
        static void SendAsAnOlderGuest(Peer guest)
        {
            var command = CommandPool.Get<ColdReconnectContinuousCommand>();
            command.PlayerId = guest.Service.LocalPlayerId;
            command.Tick = Math.Max((int)FloorField.GetValue(guest.Engine), guest.Engine.CurrentTick + guest.Engine.InputDelay + guest.Engine.RecommendedExtraDelay);
            guest.Service.SendCommand(command);
        }

        static readonly FieldInfo FloorField = typeof(KlothoEngine).GetField("_lateJoinCommandFloorTick", Priv);

        // An older guest's app sends the game's commands while it catches up, two ticks a frame. A command of its own that the
        // host takes ends the drop, and the host stands in for the player anew: for five seconds if the app stops again.
        [Test]
        public void ACommandSentWhileCatchingUp_EndsTheDrop_AndTheHostStandsInAgain([Values(NewApp, LateJoiner)] string kind)
        {
            _config.CatchupMaxTicksPerFrame = 2;
            _reconnectTimeoutMs = 60000;
            Start();
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            FramesUntilTick(joinTick + StandInTicks + 20);
            Assert.AreEqual(1, PlayersGone, "precondition: the host counts the player as dropped");

            guest.Stands = false;
            Frames(400, until: () =>
            {
                SendAsAnOlderGuest(guest);
                return PlayersGone == 0;
            });
            AssertStoppedInItsCatchUp(playerId);
            Assert.AreEqual(1, HostService.PresumedDropFalsePositiveCount, "precondition: a command of the guest's ended the drop");
            guest.Stands = true;
            int backAt = _host.Engine.CurrentTick, goneAt = -1;
            _standing = _mostStanding = 0;
            FramesUntilTick(backAt + StandInTicks + 20, () =>
            {
                if (goneAt < 0 && PlayersGone > 0)
                    goneAt = _host.Engine.CurrentTick;
            });

            AssertStoppedInItsCatchUp(playerId);
            AssertTheMatchGoesOn("while the guest stands again");
            Assert.That(goneAt - backAt, Is.InRange(StandInTicks - 2, StandInTicks + 4), "ticks from its command to the next drop");
        }

        // The guest's CatchupComplete is lost, and it plays: the host goes on standing in for it, and takes its commands.
        [Test]
        public void AGuestThatPlays_IsNotCountedAsDropped_WhenTheEndOfItsCatchUpNeverArrives([Values(NewApp, LateJoiner)] string kind)
        {
            Start();
            _hostTransport.DropIncoming = (from, data) => data[0] == (byte)NetworkMessageType.CatchupComplete;
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            guest.Stands = false;

            FramesUntilTick(joinTick + 2 * StandInTicks);

            AssertTheMatchGoesOn("while the guest plays");
            AssertStoppedInItsCatchUp(playerId);
            Assert.AreEqual(0, _drops, "times the host counted it as dropped");
            AssertTheyPlayOn(guest, Other);
        }

        // The guest's CatchupComplete is lost, and its app stops after it has played. The host counts the time from its last
        // command, not from its join tick.
        [Test]
        public void AGuestThatPlayed_AndStops_IsCountedAsDropped_FiveSecondsAfterItsLastCommand([Values(NewApp, LateJoiner)] string kind)
        {
            Start();
            _hostTransport.DropIncoming = (from, data) => data[0] == (byte)NetworkMessageType.CatchupComplete;
            var guest = LetInAGuestThatStops(kind, out int playerId, out int joinTick);
            guest.Stands = false;
            FramesUntilTick(joinTick + 2 * StandInTicks);
            Assert.AreEqual(0, _drops, "precondition: the host does not count a guest that plays as dropped");

            guest.Stands = true;
            int stoppedAt = _host.Engine.CurrentTick, goneAt = -1;
            FramesUntilTick(stoppedAt + StandInTicks + 20, () =>
            {
                if (goneAt < 0 && PlayersGone > 0)
                    goneAt = _host.Engine.CurrentTick;
            });

            AssertStoppedInItsCatchUp(playerId);
            AssertTheMatchGoesOn("while the guest stands");
            Assert.That(goneAt - stoppedAt, Is.InRange(StandInTicks, StandInTicks + 6), "ticks from its last frame to the drop");
        }

        // The host has sent stand-ins further ahead than a guest's first command may lie once the app has stood for more than
        // MaxRollbackTicks + 10 ticks. Commands from its old tick on would replace ticks the others have verified.
        [Test]
        public void AGuestThatComesBackInItsSession_TakesAFreshState_OnlyWhenItStoodPastItsLead([Values(60, 61)] int ticks, [Values(false, true)] bool slowHost)
        {
            Start();
            if (slowHost)
                _frameMs = SlowHostFrameMs;
            int desyncs = 0;
            var ranAgain = new List<int>();
            foreach (var engine in new[] { _host.Engine, Other.Engine, _guests[0].Engine })
                engine.OnDesyncDetected += (local, remote) => desyncs++;
            _host.Engine.OnRollbackExecuted += (from, to) =>
            {
                if (to < _verified)
                    ranAgain.Add(to);
            };
            var guest = LetInAGuestThatStops(SameApp, out int playerId, out int joinTick);
            FramesUntilTick(joinTick + ticks);
            AssertStoppedInItsCatchUp(playerId);
            bool past = ticks > _config.MaxRollbackTicks + 10;
            var said = new List<NetworkMessageType>();
            _hostTransport.DropIncoming = (from, data) =>
            {
                var type = (NetworkMessageType)data[0];
                if (type == NetworkMessageType.FullStateRequest || type == NetworkMessageType.CatchupComplete)
                    said.Add(type);
                return false;
            };

            guest.Stands = false;
            Frames(100);

            AssertTheMatchGoesOn("while the guest stood and came back");
            string run = $"(asked {guest.Engine.ResyncRequestTotalCount}, desyncs {desyncs}, ran again {string.Join(" ", ranAgain)})";
            Assert.AreEqual(past ? 1 : 0, guest.Engine.ResyncRequestTotalCount, $"states the guest asked for {run}");
            CollectionAssert.AreEqual(past ? new[] { NetworkMessageType.FullStateRequest, NetworkMessageType.CatchupComplete } : new[] { NetworkMessageType.CatchupComplete },
                said, $"the end of its catch-up follows the state it asked for {run}");
            Assert.AreEqual(0, desyncs, $"desyncs {run}");
            CollectionAssert.IsEmpty(ranAgain, $"ticks the host had verified and ran again {run}");
            Assert.IsNull(CatchupOf(playerId), "its catch-up is over");
            AssertTheyPlayOn(Other);
            AssertTheyPlayWithTheHost(guest);
        }

        // The app's first frame carries the eight seconds it stood for, more than a guest waits for a state it has asked for.
        [Test]
        public void AGuestThatComesBackInItsSession_AfterEightSeconds_AsksForAFreshStateOnce([Values(1, 3)] int retries)
        {
            _config.ResyncMaxRetries = retries;
            Start();
            var guest = LetInAGuestThatStops(SameApp, out int playerId, out _);
            int failed = 0, resets = 0;
            guest.Engine.OnResyncFailed += () => failed++;
            foreach (var engine in new[] { _host.Engine, Other.Engine, guest.Engine })
                engine.OnMatchReset += reason => resets++;
            Frames(8000 / _config.TickIntervalMs);
            AssertStoppedInItsCatchUp(playerId);

            guest.Stands = false;
            Frames(100);

            Assert.AreEqual(1, guest.Engine.ResyncRequestTotalCount, $"states the guest asked for (gave up {failed}, match resets {resets})");
            Assert.AreEqual(0, failed, "times the guest gave up on a state");
            Assert.AreEqual(0, resets, "resets of the match");
            Assert.IsNull(CatchupOf(playerId), "its catch-up is over");
            AssertTheyPlayOn(Other);
            AssertTheyPlayWithTheHost(guest);
        }

        // The app runs again, asks for a fresh state, and stops for good before that state reaches it.
        [Test]
        public void AGuestThatStopsAgain_BeforeItsFreshStateArrives_IsCountedAsDropped_AndTheOthersPlayOn([Values(false, true)] bool watchdog)
        {
            if (!watchdog)
                _config.QuorumMissDropTicks = 0;
            Start();
            var guest = LetInAGuestThatStops(SameApp, out int playerId, out int firstJoinTick);
            FramesUntilTick(firstJoinTick + 100);
            guest.Stands = false;
            Frames(5, until: () => guest.Engine.ResyncRequestTotalCount > 0);
            guest.Stands = true;
            Assert.AreEqual(1, guest.Engine.ResyncRequestTotalCount, "precondition: the guest asked for a fresh state");
            Frames(2 * _link + 4);
            int joinTick = CatchupOf(playerId).JoinTick, goneAt = -1;
            Assert.Greater(joinTick, firstJoinTick, "precondition: the host has served it");

            FramesUntilTick(joinTick + StandInTicks + 20, () =>
            {
                if (goneAt < 0 && PlayersGone > 0)
                    goneAt = _host.Engine.CurrentTick;
            });

            AssertStoppedInItsCatchUp(playerId);
            AssertTheMatchGoesOn("while the guest stands again");
            Assert.That(goneAt - joinTick, Is.InRange(StandInTicks, StandInTicks + 4), "ticks past the join tick of that state the host counts the guest as dropped at");
            AssertTheyPlayOn(Other);
        }

        // The state takes longer to arrive than a guest waits before it asks again.
        [Test]
        public void AGuestThatWaitsLongForItsFreshState_IsServedOnce()
        {
            Start();
            var guest = LetInAGuestThatStops(SameApp, out int playerId, out int joinTick);
            FramesUntilTick(joinTick + 70);
            int served = 0;
            HostService.OnFullStateRequested += (peer, tick) => served++;

            guest.Transport.LinkLatencyFrames = 120;
            guest.Stands = false;
            Frames(600, until: () => CatchupOf(playerId) == null);

            Assert.Greater(guest.Engine.ResyncRequestTotalCount, 1, "precondition: the guest asked again");
            Assert.AreEqual(1, served, "states the host served");
            Assert.IsNull(CatchupOf(playerId), "its catch-up is over");
            Assert.IsTrue(HostHas(playerId), "the player is in the match");
            AssertTheyPlayOn(Other);
        }

        // The host's app stops for a little longer than its rollback window while the guest's runs again, and the others then
        // ask for a state too. The host serves them one it has verified: its stand-ins for the guest go on.
        [Test]
        public void AHostThatStops_WhileAGuestTakesAFreshState_KeepsTheOthersInStep([Values(400, 800)] int beforeMs)
        {
            _config.QuorumMissDropTicks = 0;
            Start();
            var third = Connect(300000, _link);
            _guests.Add(third);
            Frames(400, until: () => third.Session != null && third.Plays && CatchupOf(third.Service.LocalPlayerId) == null);
            Frames(50);
            var guest = LetInAGuestThatStops(SameApp, out int playerId, out _);
            Frames((3000 - beforeMs) / _config.TickIntervalMs);
            AssertStoppedInItsCatchUp(playerId);
            int desyncs = 0;
            foreach (var engine in new[] { _host.Engine, Other.Engine, third.Engine })
                engine.OnDesyncDetected += (local, remote) => desyncs++;
            var served = new List<string>();
            var unverified = new List<string>();
            HostService.OnFullStateRequested += (peer, requested) =>
            {
                string state = $"to peer {peer} at {_host.Engine.LastServedFullStateTick}, verified {_host.Engine.LastVerifiedTick}";
                served.Add(state);
                if (_host.Engine.LastServedFullStateTick > _host.Engine.LastVerifiedTick + 1)
                    unverified.Add(state);
            };

            _hostStands = true;
            Frames(beforeMs / _config.TickIntervalMs);
            guest.Stands = false;
            Frames((1500 - beforeMs) / _config.TickIntervalMs);
            _hostStands = false;
            Frames(200);

            Assert.AreEqual(3, served.Count, $"precondition: every guest asked for a state: {string.Join("; ", served)}");
            CollectionAssert.IsEmpty(unverified, "states the host served past its verified tick");
            Assert.AreEqual(0, desyncs, "desyncs of the host and the others");
            CollectionAssert.IsEmpty(_differences.Where(d => !d.StartsWith("guest 0 ")), "states of the others that differ from the host's");
            Assert.IsNull(CatchupOf(playerId), "its catch-up is over");
            _differences.Clear();
            AssertTheyPlayWithTheHost(guest, Other, third);
        }

        // ── An app that has lost its player's place ──

        // A match in which guest 0's app stops: while it plays, before its countdown is over, or once the host has let it in.
        Peer AGuestThatStops(string kind, out int playerId)
        {
            if (kind == InCountdown)
            {
                _countdownMs = 600000;
                Gather();
                _host.SetReady(true);
                Frames(40, until: () => _guests.All(g => g.Service.Phase == SessionPhase.Countdown));
                GameStartTimeField.SetValue(HostService, 0L);
                GameStartTimeField.SetValue(Other.Service, 0L);
            }
            else
                Start();
            var guest = _guests[0];
            if (kind == InPlay || kind == InCountdown)
            {
                playerId = guest.Service.LocalPlayerId;
                guest.Stands = true;
                Frames(StandInTicks, until: () => PlayersGone == 1);
            }
            else
            {
                guest = LetInAGuestThatStops(kind, out playerId, out int joinTick);
                FramesUntilTick(joinTick + StandInTicks + 20);
            }
            Assert.AreEqual(1, PlayersGone, "precondition: the host counts the player as dropped");
            Assert.AreEqual(kind == InCountdown ? SessionPhase.Countdown : SessionPhase.Playing, guest.Service.Phase, "precondition");
            Assert.IsTrue(guest.Transport.IsConnected, "precondition: its link is open");
            return guest;
        }

        [Test]
        public void AnAppThatStandsUntilItsPlayerHasLeft_IsToldThatItsTimeIsOver([Values(InPlay, InCountdown, SameApp, NewApp, LateJoiner)] string kind)
        {
            var guest = AGuestThatStops(kind, out int playerId);
            Frames(ReconnectTicks + 40, until: () => !HostHas(playerId));
            guest.Stands = false;
            Frames(20);

            Assert.IsFalse(HostHas(playerId), "precondition: the player has left");
            CollectionAssert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, guest.Failures, "what the game was told");
            Assert.AreEqual(SessionPhase.Disconnected, guest.Service.Phase);
            Assert.IsNull(guest.Store.Load(), "the credentials are of no more use");
            AssertTheyPlayOn(Other);
        }

        // Both apps run on one device and keep their credentials in one place.
        [Test]
        public void AnAppWhosePlaceASecondOneTakes_IsToldSo_AndLeavesItsCredentials([Values(InPlay, NewApp, LateJoiner)] string kind)
        {
            var guest = AGuestThatStops(kind, out _);
            var second = Ask(Credentials(guest));
            second.Store = guest.Store;
            _guests.Add(second);
            Frames(60, until: () => second.Plays || second.Refused != null);
            guest.Stands = false;
            Frames(20);

            Assert.IsTrue(second.Plays, "precondition: the second app has the place");
            CollectionAssert.AreEqual(new[] { ReconnectRejectReason.AlreadyConnected }, guest.Failures, "what the first app's game was told");
            Assert.AreEqual(SessionPhase.Disconnected, guest.Service.Phase);
            guest.Session.Stop(saveReplay: false);
            Assert.IsNotNull(second.Store.Load(), "the second app can come back with them");
            AssertTheyPlayOn(second, Other);
            guest.Service.JoinRoom("another");
            guest.Service.LeaveRoom();
            Assert.IsNotNull(second.Store.Load(), "nor does the first one discard them as it leaves its next room before the match");
            second.Session.Stop(saveReplay: false);
            Assert.IsNull(second.Store.Load());
        }

        // The next room's credentials are its own, though its service was not told to leave the first one.
        [Test]
        public void AnAppWhosePlaceASecondOneTook_DiscardsTheCredentialsOfItsNextRoom()
        {
            var guest = AGuestThatStops(InPlay, out _);
            var second = Ask(Credentials(guest));
            _guests.Add(second);
            Frames(60, until: () => second.Plays || second.Refused != null);
            guest.Stands = false;
            Frames(20);
            Assert.IsTrue(second.Plays, "precondition: the second app has the place");
            _guests.Remove(guest);
            guest.Service.JoinRoom("another");
            guest.Service.Phase = SessionPhase.Playing;
            typeof(KlothoNetworkService).GetMethod("SaveReconnectCredentialsIfApplicable", Priv).Invoke(guest.Service, null);
            Assert.IsNotNull(guest.Store.Load(), "precondition: it has credentials of the next room");
            guest.Service.LeaveRoom();

            Assert.IsNull(guest.Store.Load());
        }

        // Its store throws as the next room's credentials are saved, so what it holds is still the second app's.
        [Test]
        public void AnAppWhosePlaceASecondOneTook_LeavesItsCredentials_WhenItsNextRoomsAreNotSaved()
        {
            _log = new LogCapture();
            var guest = AGuestThatStops(InPlay, out _);
            var second = Ask(Credentials(guest));
            _guests.Add(second);
            Frames(60, until: () => second.Plays || second.Refused != null);
            guest.Stands = false;
            Frames(20);
            Assert.IsTrue(second.Plays, "precondition: the second app has the place");
            _guests.Remove(guest);
            Assert.IsNotNull(guest.Store.Load(), "precondition: the store holds credentials");
            guest.Service.JoinRoom("another");
            guest.Service.Phase = SessionPhase.Playing;
            guest.Store.Throws = true;
            typeof(KlothoNetworkService).GetMethod("SaveReconnectCredentialsIfApplicable", Priv).Invoke(guest.Service, null);
            guest.Store.Throws = false;
            guest.Service.LeaveRoom();

            Assert.IsNotNull(guest.Store.Load());
        }

        // The first app asks to come back, and the host keeps the second one's request in place of its.
        [Test]
        public void AnAppWhoseRequestASecondOnesReplaces_IsToldSo_AndLeavesItsCredentials()
        {
            Start();
            var guest = _guests[0];
            var credentials = Credentials(guest);
            guest.Transport.LoseLinkUnnoticed();
            bool Waits() => (int)typeof(KlothoNetworkService).GetField("_heldReconnectCount", Priv).GetValue(HostService) == 1;
            Frames(200, until: Waits);
            Assert.IsTrue(Waits(), "precondition: its request waits");
            guest.Stands = true;
            var second = Ask(credentials);
            second.Store = guest.Store;
            _guests.Add(second);
            Frames(200, until: () => second.Plays || second.Refused != null);
            guest.Stands = false;
            Frames(20);

            Assert.IsTrue(second.Plays, "precondition: the second app has the place");
            CollectionAssert.AreEqual(new[] { ReconnectRejectReason.AlreadyConnected }, guest.Failures);
            guest.Session.Stop(saveReplay: false);
            Assert.IsNotNull(second.Store.Load(), "the second app can come back with them");
        }

        // The app has not come in yet: its connection reports the loss.
        [Test]
        public void AnAppThatLosesItsPlaceInItsHandshake_IsToldWhy()
        {
            Start();
            var credentials = Credentials(_guests[0]);
            int playerId = _guests[0].Service.LocalPlayerId;
            _guests[0].Transport.LoseLink(DisconnectReason.NetworkFailure);
            var first = _guests[0] = Ask(credentials);
            Frames(400, until: () => CatchupOf(playerId) != null);
            first.Stands = true;
            Assert.IsNull(first.Session, "precondition: its handshake runs");
            Frames(StandInTicks + 60, until: () => PlayersGone == 1);
            var second = Ask(credentials);
            _guests.Add(second);
            Frames(200, until: () => second.Plays || second.Refused != null);
            Assert.IsTrue(second.Plays, "precondition: the second app has the place");
            first.Stands = false;
            Frames(20);

            Assert.AreEqual(ReconnectRejectReason.AlreadyConnected, first.Refused);
        }

        // The first app's game leaves the match as soon as it hears that the session is over, before the reason comes.
        [Test]
        public void AnAppWhosePlaceASecondOneTakes_LeavesItsCredentials_WhenItsGameLeavesAtThePhase([Values] bool leavesTheRoomFirst)
        {
            var guest = AGuestThatStops(InPlay, out _);
            PersistedReconnectCredentials kept = null;
            bool left = false;
            guest.Service.OnPhaseChanged += phase =>
            {
                if (phase != SessionPhase.Disconnected || guest.Session.IsStopped)
                    return;
                if (leavesTheRoomFirst && !left)
                {
                    left = true;
                    guest.Session.LeaveRoom();
                }
                guest.Session.Stop(saveReplay: false);
                kept = guest.Store.Load();
            };
            var second = Ask(Credentials(guest));
            _guests.Add(second);
            Frames(60, until: () => second.Plays || second.Refused != null);
            guest.Stands = false;
            Frames(20);

            Assert.IsTrue(second.Plays, "precondition: the second app has the place");
            Assert.IsTrue(guest.Session.IsStopped, "precondition");
            Assert.IsNotNull(kept, "the second app can come back with them");
        }

        // The game hears that it is out of the match once, with the phase set, and a second report of the cut tells it nothing.
        [Test]
        public void AnAppThatIsOutOfTheMatch_IsNotToldAgain()
        {
            var guest = AGuestThatStops(InPlay, out int playerId);
            var phases = new List<SessionPhase>();
            guest.Service.OnReconnectFailed += _ => phases.Add(guest.Service.Phase);
            Frames(ReconnectTicks + 40, until: () => !HostHas(playerId));
            CollectionAssert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, guest.Failures, "precondition");
            CollectionAssert.AreEqual(new[] { SessionPhase.Disconnected }, phases, "the phase as the game was told");
            guest.Transport.SimulateDisconnect(DisconnectReason.RemoteDisconnect);

            CollectionAssert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, guest.Failures, "what the game was told");
        }

        // It holds the commands to the end of the match, and its game is to show that end.
        [Test]
        public void AnAppTheHostCutsAfterTheMatchHasEnded_IsNotToldThatItLostItsPlace()
        {
            var guest = AGuestThatStops(InPlay, out int playerId);
            typeof(KlothoEngine).GetField("_matchEndedDispatched", Priv).SetValue(_host.Engine, true);
            Frames(ReconnectTicks + 40, until: () => !HostHas(playerId));

            Assert.IsFalse(HostHas(playerId), "precondition: the player has left");
            Assert.IsFalse(guest.Transport.IsConnected, "precondition: the host has cut its link");
            Assert.AreEqual(-1, guest.Transport.LastDisconnectPayload);
        }

        // Without a code, or with the one of a refused join, the host has not taken a player's place.
        [Test]
        public void AnAppTheHostCutsForAnotherReason_IsNotToldThatItLostItsPlace([Values(-1, 3, 128)] int code)
        {
            Start();
            var guest = _guests[0];
            _hostTransport.DisconnectPeer(guest.Transport.LocalPeerId, code < 0 ? null : new[] { (byte)code });
            Frames(20);

            Assert.AreEqual(SessionPhase.Disconnected, guest.Service.Phase);
            CollectionAssert.IsEmpty(guest.Failures, "what the game was told");
            Assert.IsNotNull(guest.Store.Load(), "its credentials");
        }
    }
}
