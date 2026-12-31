using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A player who joins a server-driven match between the start of its countdown and its first tick. The join completes
    /// once the match runs, with the world the server made, and the match starts as it would have without the join.
    /// </summary>
    [TestFixture]
    public class SdCountdownJoinTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        sealed class Peer
        {
            public TestTransport Transport = new TestTransport();
            public IKlothoNetworkService Service;
            public KlothoEngine Engine;
            public TestSimulation Simulation = new TestSimulation();
        }

        sealed class Newcomer
        {
            public TestTransport Transport = new TestTransport();
            public KlothoConnection Connection;
            public ConnectionResult Result;
            public Exception Failure;
            public string Outcome => Failure != null ? $"failed: {Failure.Message}" : Result == null ? "waits" : $"{Result.Kind} at tick {Result.LateJoinPayload?.FullStateTick}";
        }

        sealed class Validator : IPlayerIdentityValidator
        {
            public sealed class Handle : IIdentityValidation
            {
                public Validator Of;
                // The member that throws.
                public string ThrowsIn;
                public int Disposed;
                void MayThrow(string member)
                {
                    if (member == ThrowsIn) throw new InvalidOperationException("the handle");
                }
                public bool IsComplete { get { MayThrow("IsComplete"); return Of.Done; } }
                public IdentityValidationOutcome Outcome { get { MayThrow("Outcome"); return IdentityValidationOutcome.Accept("account", "Name", new byte[] { 5 }); } }
                public void Dispose() { Disposed++; MayThrow("Dispose"); }
            }

            public bool Done = true, Throws, DisposeThrows;
            public readonly List<Handle> Handles = new List<Handle>();
            // For each request, whether it was of a late joiner.
            public readonly List<bool> Asked = new List<bool>();
            public IIdentityValidation BeginValidate(in IdentityValidationRequest request)
            {
                Asked.Add(request.IsLateJoin);
                if (Throws) throw new InvalidOperationException("the validator");
                Handles.Add(new Handle { Of = this, ThrowsIn = DisposeThrows ? "Dispose" : null });
                return Handles[Handles.Count - 1];
            }
        }

        LogCapture _log;
        CommandFactory _factory;
        Peer _server;
        readonly List<Peer> _clients = new List<Peer>();
        readonly List<Newcomer> _newcomers = new List<Newcomer>();

        ServerNetworkService Service => (ServerNetworkService)_server.Service;

        [TearDown]
        public void TearDown()
        {
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static void Set(object target, string field, object value) => target.GetType().GetField(field, Priv).SetValue(target, value);

        static SimulationConfig Config(bool server) => new SimulationConfig
        {
            Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = !server, InputDelayTicks = 1, HardToleranceMs = server ? 200 : 0,
        };

        void Wire(Peer peer, SessionConfig session)
        {
            peer.Engine = new KlothoEngine(Config(peer == _server), session);
            peer.Service.Initialize(peer.Transport, _factory, _log);
            peer.Engine.Initialize(peer.Simulation, peer.Service, _log);
            peer.Engine.SetCommandFactory(_factory);
            if (peer.Service is ServerNetworkService server) server.SubscribeEngine(peer.Engine);
            else ((ServerDrivenClientService)peer.Service).SubscribeEngine(peer.Engine);
        }

        void Lobby(int maxPlayers = 4, bool lateJoin = true, IPlayerIdentityValidator validator = null)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _factory = new CommandFactory();
            _clients.Clear();
            _newcomers.Clear();
            _server = new Peer { Service = new ServerNetworkService() };
            Wire(_server, new SessionConfig { CountdownDurationMs = 60000, MinPlayers = 2, MaxPlayers = maxPlayers, AllowLateJoin = lateJoin });
            if (validator != null) Service.SetIdentityValidator(validator);
            Service.CreateRoom("test", maxPlayers);
            Service.Listen("localhost", 7777, maxPlayers + 1);
            for (int i = 0; i < 2; i++)
            {
                var client = new Peer { Service = new ServerDrivenClientService() };
                Wire(client, new SessionConfig { CountdownDurationMs = 0 });
                client.Service.JoinRoom("test");
                ((ServerDrivenClientService)client.Service).Connect("localhost", 7777);
                _clients.Add(client);
                Pump(12);
            }
            Assert.AreEqual(2, Service.PlayerCount, "precondition: two players in the room");
        }

        void Countdown()
        {
            foreach (var client in _clients) client.Service.SetReady(true);
            Pump(6);
            Assert.AreEqual(SessionPhase.Countdown, Service.Phase, "precondition: the countdown runs");
        }

        void EndCountdown() => Set(Service, "_gameStartTime", 0L);

        Newcomer Join(int rounds = 30, int connectTimeoutMs = 15000)
        {
            var n = new Newcomer();
            n.Connection = KlothoConnection.Connect(n.Transport, "localhost", 7777, r => n.Result = r, e => n.Failure = e, _log, connectTimeoutMs: connectTimeoutMs);
            _newcomers.Add(n);
            Pump(rounds);
            return n;
        }

        void Pump(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                TestTransport.AdvanceFrame();
                _server.Transport.PollEvents();
                Service.Update();
                if (Service.Phase == SessionPhase.Playing) _server.Engine.Update(0.05f);
                foreach (var client in _clients) if (client.Transport.IsConnected) client.Service.Update();
                foreach (var n in _newcomers) if (n.Result == null && n.Failure == null) { n.Transport.PollEvents(); n.Connection.Update(); }
            }
        }

        // The rounds take far less than the second that the server waits for a player's ack of the first world.
        void MatchStarts()
        {
            EndCountdown();
            Pump(12);
            Assert.AreEqual(KlothoState.Running, _server.Engine.State, $"the match starts with the acks of its two players — {Outcome}");
        }

        string Outcome => $"server {Service.Phase} {_server.Engine.State} at {_server.Engine.CurrentTick}, {Service.PlayerCount} players; " + string.Join("; ", _newcomers.Select(n => n.Outcome));

        void AssertJoined(Newcomer n)
        {
            Assert.AreEqual(JoinKind.LateJoin, n.Result?.Kind, Outcome);
            Assert.AreEqual(KlothoState.Running, _server.Engine.State, Outcome);
            Assert.GreaterOrEqual(n.Result.LateJoinPayload.FullStateTick, 0, Outcome);
        }

        [Test]
        public void AJoinDuringTheCountdown_CompletesWhenTheMatchRuns_AndDoesNotDelayIt()
        {
            Lobby();
            Countdown();
            var n = Join();
            Assert.AreEqual("waits", n.Outcome, "no world to give yet");
            Assert.AreEqual(2, Service.PlayerCount, Outcome);
            // All its samples are in: one more reply is no sample.
            var syncStates = (IDictionary)typeof(ServerNetworkService).GetField("_peerSyncStates", Priv).GetValue(Service);
            var held = syncStates.Values.Cast<PeerSyncState>().Single(s => !s.Completed);
            var reply = new SyncReplyMessage { Magic = (long)typeof(ServerNetworkService).GetField("_sessionMagic", Priv).GetValue(Service), Sequence = held.SyncPacketsSent, Attempt = held.Attempt };
            typeof(ServerNetworkService).GetMethod("HandleSyncReply", Priv).Invoke(Service, new object[] { held.PeerId, reply });
            MatchStarts();
            Pump(12);
            AssertJoined(n);
            Assert.AreEqual(3, Service.PlayerCount, Outcome);
        }

        [Test]
        public void AJoinWhileTheServerWaitsForTheAcks_DoesNotDelayTheMatch()
        {
            Lobby();
            Countdown();
            var acks = new List<(int Peer, NetworkMessageBase Ack)>();
            _server.Transport.DropIncoming = (peer, data) =>
            {
                if (!(new MessageSerializer().Deserialize(data, data.Length) is PlayerBootstrapReadyMessage ack)) return false;
                acks.Add((peer, ack));
                return true;
            };
            EndCountdown();
            Pump(4);
            Assert.AreEqual(KlothoState.BootstrapPending, _server.Engine.State, "precondition: the server waits for the acks");
            Assert.AreEqual(2, acks.Count, "precondition: both players have answered");
            Set(Service, "_bootstrapWindowOpenedTimeMs", long.MaxValue / 2);
            var n = Join(rounds: 0);
            int notices = 0;
            n.Transport.DropIncoming = (peer, data) =>
            {
                if (new MessageSerializer().Deserialize(data, data.Length) is SyncRequestMessage request && request.Sequence == 6) notices++;
                return false;
            };
            Pump(30);
            Assert.AreEqual("waits", n.Outcome, Outcome);
            Assert.AreEqual(1, notices, "what tells it that it is held goes out once in two seconds");
            foreach (var (peer, ack) in acks)
                typeof(ServerNetworkService).GetMethod("HandlePlayerBootstrapReady", Priv).Invoke(Service, new object[] { peer, ack });
            Pump(12);
            AssertJoined(n);
        }

        [Test]
        public void ANewcomerToTheRunningMatch_IsAskedOncePerSample()
        {
            Lobby();
            Countdown();
            MatchStarts();
            var n = Join(rounds: 0);
            int requests = 0;
            n.Transport.DropIncoming = (peer, data) =>
            {
                if (new MessageSerializer().Deserialize(data, data.Length) is SyncRequestMessage)
                    requests++;
                return false;
            };
            Pump(12);
            AssertJoined(n);
            Assert.AreEqual(5, requests);
        }

        [Test]
        public void AHandshakeThatEndsAfterTheStart_GoesOnAsALateJoin()
        {
            Lobby();
            var n = Join(rounds: 2);
            Assert.AreEqual("waits", n.Outcome, "precondition: the handshake is under way");
            Countdown();
            Pump(30);
            Assert.AreEqual("waits", n.Outcome, Outcome);
            MatchStarts();
            Pump(12);
            AssertJoined(n);
        }

        [Test]
        public void AValidationThatEndsAfterTheStart_GoesOnAsALateJoin()
        {
            var validator = new Validator();
            Lobby(validator: validator);
            validator.Done = false;
            var n = Join();
            Countdown();
            validator.Done = true;
            Pump(4);
            Assert.AreEqual("waits", n.Outcome, Outcome);
            MatchStarts();
            Pump(12);
            AssertJoined(n);
            var player = (PlayerInfo)Service.Players.Last();
            Assert.AreEqual(("account", "Name"), (player.Account, player.DisplayName));
            CollectionAssert.AreEqual(new byte[] { 5 }, player.Entitlement);
            Assert.AreEqual(3, validator.Asked.Count, "a lobby may take a ticket only once");
        }

        [Test]
        public void AValidationThatEndsAfterTheStart_IsToldThatLateJoinIsOff()
        {
            var validator = new Validator();
            Lobby(lateJoin: false, validator: validator);
            validator.Done = false;
            var n = Join();
            Countdown();
            validator.Done = true;
            Pump(4);
            Assert.AreEqual(JoinFailReason.LateJoinDisabled, (n.Failure as JoinFailedException)?.Reason, Outcome);
        }

        // The validator hears that the player is a late joiner, and is not asked about one the session does not take.
        [Test]
        public void AHandshakeThatEndsAsTheMatchRuns_IsALateJoin_WhereTheSessionTakesThem([Values] bool lateJoin)
        {
            var validator = new Validator();
            Lobby(lateJoin: lateJoin, validator: validator);
            var n = Join(rounds: 2);
            _newcomers.Clear();
            Countdown();
            MatchStarts();
            validator.Asked.Clear();
            _newcomers.Add(n);
            _server.Transport.DeferPeerDisconnected = true;
            for (int i = 0; i < 30 && n.Result == null && n.Failure == null; i++)
                Pump(1);
            if (lateJoin)
            {
                AssertJoined(n);
                CollectionAssert.AreEqual(new[] { true }, validator.Asked);
                return;
            }
            Assert.AreEqual(JoinFailReason.LateJoinDisabled, (n.Failure as JoinFailedException)?.Reason, Outcome);
            Assert.AreEqual(2, Service.PeerSyncStateCount, "handshakes the server knows of, those of the two players included");
            Pump(4);
            Assert.AreEqual(2, Service.PlayerCount, Outcome);
            CollectionAssert.IsEmpty(validator.Asked);
        }

        [Test]
        public void AValidationThatRunsAsTheMatchDoes_IsWaitedFor()
        {
            var validator = new Validator();
            Lobby(validator: validator);
            Countdown();
            MatchStarts();
            validator.Done = false;
            var n = Join();
            Assert.AreEqual("waits", n.Outcome, Outcome);
            validator.Done = true;
            Pump(4);
            AssertJoined(n);
        }

        // A server does not stand in for a client that catches up: it takes the commands the client gives meanwhile.
        [Test]
        public void ACommandAClientGivesWhileItCatchesUp_GoesToTheServer()
        {
            Lobby();
            Countdown();
            MatchStarts();
            var client = (ServerDrivenClientService)_clients[0].Service;
            int inputs = 0;
            _server.Transport.DropIncoming = (peer, data) =>
            {
                var message = new MessageSerializer().Deserialize(data, data.Length);
                if (message is ClientInputMessage || message is ClientInputBundleMessage) inputs++;
                return false;
            };
            _clients[0].Engine.StartCatchingUp();
            _clients[0].Engine.InputCommand(CommandPool.Get<EmptyCommand>());
            client.FlushSendQueue();
            Pump(2);
            Assert.AreEqual(1, inputs);
        }

        [Test]
        public void TheGameClosesTheRoomAsTheFirstOfTwoWhoWaitComesIn()
        {
            Lobby();
            Countdown();
            Join();
            Join();
            int joined = 0;
            Service.OnPlayerJoined += player =>
            {
                joined++;
                Service.LeaveRoom();
            };
            EndCountdown();
            Assert.DoesNotThrow(() => Pump(12));
            Assert.AreEqual(1, joined);
        }

        [Test]
        public void AHandshakeThatEndsAfterTheStart_IsToldThatLateJoinIsOff()
        {
            Lobby(lateJoin: false);
            var n = Join(rounds: 2);
            Countdown();
            Pump(30);
            Assert.AreEqual(JoinFailReason.LateJoinDisabled, (n.Failure as JoinFailedException)?.Reason, Outcome);
        }

        // Player 3 has left the lobby: it has a place, and the match no player id.
        [Test]
        public void AHandshakeThatEndsAfterTheStart_WithNoPlayerIdLeft_IsRefusedAtOnce()
        {
            Lobby();
            var third = Join();
            Assert.AreEqual(4, Join().Result?.LocalPlayerId, "precondition");
            third.Transport.Disconnect();
            Pump(4);
            CollectionAssert.AreEqual(new[] { 1, 2, 4 }, Service.Players.Select(p => p.PlayerId), "precondition");
            ((PlayerInfo)Service.Players.Last()).IsReady = true;
            var n = Join(rounds: 2);
            Countdown();
            Pump(20);
            Assert.AreEqual(JoinFailReason.RoomFull, (n.Failure as JoinFailedException)?.Reason, Outcome);
        }

        [Test]
        public void AHandshakeThatEndsAfterTheStart_TakesTheLastPlace()
        {
            Lobby(maxPlayers: 3);
            var n = Join(rounds: 2);
            Countdown();
            MatchStarts();
            Pump(40);
            AssertJoined(n);
            Assert.AreEqual(3, n.Result.LocalPlayerId, Outcome);
        }

        // The game's code fails once as the server tells it of the player.
        [Test]
        public void TheGameThrowsAsAPlayerComesIn_AndThePlayerIsInTheMatch([Values] bool held, [Values] bool asItIsCounted)
        {
            Lobby();
            Countdown();
            var n = held ? Join() : null;
            int thrown = 0;
            void Throw() { if (thrown++ == 0) throw new InvalidOperationException("the game"); }
            int joined = 0;
            Service.OnPlayerJoined += player => joined++;
            if (asItIsCounted)
                Service.OnPlayerCountChanged += count => { if (count == 3) Throw(); };
            else
                Service.OnPlayerJoined += player => Throw();
            EndCountdown();
            Pump(12);
            n ??= Join(rounds: 0);
            Pump(40);
            Assert.AreEqual(1, thrown, "precondition: the game was told");
            Assert.AreEqual(1, joined);
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "subscriber threw"), "the log tells of it");
            AssertJoined(n);
        }

        [Test]
        public void ANewcomerThatLeavesWhileItWaits_TakesNoPlace_AndTheNextOneGetsIt()
        {
            Lobby(maxPlayers: 3);
            Countdown();
            var first = Join();
            var refused = Join();
            Assert.AreEqual(JoinFailReason.RoomFull, (refused.Failure as JoinFailedException)?.Reason, "the one who waits holds the last place");
            first.Transport.Disconnect();
            Pump(4);
            var next = Join();
            MatchStarts();
            Pump(12);
            AssertJoined(next);
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, Service.Players.Select(p => p.PlayerId).ToArray(), Outcome);
        }

        // Its app has died, or its link is silent, and the server hears of it once the match runs.
        [Test]
        public void ANewcomerThatIsGoneAsTheMatchStarts_TakesNoPlaceInIt([Values] bool itsLastAnswerIsOnItsWay)
        {
            Lobby(maxPlayers: 3);
            Countdown();
            var gone = Join();
            if (itsLastAnswerIsOnItsWay)
            {
                gone.Transport.LinkLatencyFrames = 6;
                ((IDictionary)typeof(ServerNetworkService).GetField("_peerSyncStates", Priv).GetValue(Service)).Values.Cast<PeerSyncState>().Single(s => !s.Completed).LastSyncSentTime -= 5000;
                Pump(9);
            }
            _newcomers.Remove(gone);
            MatchStarts();
            Pump(40);
            Assert.AreEqual(2, Service.PlayerCount, Outcome);
            gone.Transport.Disconnect();
            Pump(4);
            var next = Join();
            AssertJoined(next);
            Assert.AreEqual(3, next.Result.LocalPlayerId, "the player's own place");
        }

        // Its handshake ends in the lobby, in the countdown or in the running match, and the check of its ticket after that.
        [Test]
        public void ANewcomerThatIsGoneBeforeItsValidationEnds_TakesNoPlace([Range(0, 2)] int startsBefore)
        {
            var validator = new Validator();
            Lobby(maxPlayers: 3, validator: validator);
            Newcomer gone = null;
            void ItsAppDies()
            {
                validator.Done = false;
                gone = Join();
                Assert.AreEqual(3, validator.Asked.Count, "precondition: its ticket is being checked");
                _newcomers.Remove(gone);
            }
            if (startsBefore == 0) ItsAppDies();
            Countdown();
            if (startsBefore == 1) ItsAppDies();
            MatchStarts();
            if (startsBefore == 2) ItsAppDies();
            validator.Done = true;
            Pump(40);
            Assert.AreEqual(2, Service.PlayerCount, Outcome);
            gone.Transport.Disconnect();
            Pump(4);
            var next = Join();
            AssertJoined(next);
            Assert.AreEqual(3, next.Result.LocalPlayerId, "the player's own place");
        }

        [Test]
        public void ANewcomerWhoseAppStandsAsTheMatchStarts_ComesInWhenItRunsAgain()
        {
            Lobby(maxPlayers: 3);
            Countdown();
            var n = Join();
            _newcomers.Remove(n);
            MatchStarts();
            Pump(40);
            Assert.AreEqual(2, Service.PlayerCount, "precondition");
            _newcomers.Add(n);
            Pump(12);
            AssertJoined(n);
        }

        // The server does not tell the player that it holds the join: nothing completes it.
        [Test]
        public void ANewcomerWhoseValidatorThrows_GivesUp([Values] bool duringTheCountdown)
        {
            var validator = new Validator();
            Lobby(validator: validator);
            Countdown();
            if (!duringTheCountdown) MatchStarts();
            validator.Throws = true;
            var n = Join(rounds: 0);
            var connectStart = typeof(KlothoConnection).GetField("_connectStartMs", Priv);
            var syncStates = (IDictionary)typeof(ServerNetworkService).GetField("_peerSyncStates", Priv).GetValue(Service);
            int thrown = 0;
            for (int ms = 0; ms < 40000; ms += 500)
            {
                connectStart.SetValue(n.Connection, (long)connectStart.GetValue(n.Connection) - 500);
                foreach (var state in syncStates.Values.Cast<PeerSyncState>().Where(s => !s.Completed))
                    state.LastSyncSentTime -= 500;
                try { Pump(1); }
                catch (InvalidOperationException e) when (e.Message == "the validator") { thrown++; }
            }
            Assert.AreEqual(1, thrown, "precondition");
            Assert.AreEqual(JoinFailReason.TimedOut, (n.Failure as JoinFailedException)?.Reason, Outcome);
        }

        // The checks of two players' tickets run, and the handle of the first throws as they end.
        [Test]
        public void ANewcomerWhoseValidationThrowsLater_IsRefused_AndTheRoomGoesOn([Values] bool duringTheCountdown, [Values("IsComplete", "Outcome")] string member)
        {
            var validator = new Validator();
            Lobby(validator: validator);
            Countdown();
            if (!duringTheCountdown) MatchStarts();
            validator.Done = false;
            var refused = Join();
            var next = Join();
            var handle = validator.Handles[2];
            Assert.AreEqual(("waits", "waits", 0), (refused.Outcome, next.Outcome, handle.Disposed), "precondition: their tickets are being checked");
            handle.ThrowsIn = member;
            validator.Done = true;
            Pump(4);
            Assert.AreEqual(JoinFailReason.IdentityValidationFailed, (refused.Failure as JoinFailedException)?.Reason, Outcome);
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "identity validation threw"), "the log tells of it");
            Assert.AreEqual(1, handle.Disposed, "times the handle was disposed");
            if (duringTheCountdown) MatchStarts();
            Pump(12);
            AssertJoined(next);
        }

        [Test]
        public void ANewcomerWhoseValidationTimesOut_IsRefused([Values] bool duringTheCountdown, [Values] bool disposeThrows)
        {
            var validator = new Validator();
            Lobby(maxPlayers: 3, validator: validator);
            Countdown();
            if (!duringTheCountdown) MatchStarts();
            validator.Done = false;
            validator.DisposeThrows = disposeThrows;
            var n = Join();
            Assert.AreEqual("waits", n.Outcome, "precondition: its ticket is being checked");
            foreach (var pending in ((IDictionary)typeof(ServerNetworkService).GetField("_pendingValidation", Priv).GetValue(Service)).Values)
                pending.GetType().GetField("BeginMs").SetValue(pending, 0L);
            Pump(4);
            Assert.AreEqual(JoinFailReason.IdentityValidationFailed, (n.Failure as JoinFailedException)?.Reason, Outcome);
            Assert.AreEqual((1, disposeThrows), (validator.Handles[2].Disposed, _log.Contains(KLogLevel.Error, "threw in Dispose")), "times the handle was disposed, and whether the log tells of a throw");
            validator.Done = true;
            if (duringTheCountdown) MatchStarts();
            AssertJoined(Join());
        }

        // The handle throws as the server is done with it: at once, later, as the app leaves while its ticket is being
        // checked, or as the room closes.
        [Test]
        public void AHandleThatThrowsInDispose_CostsNothing([Values] bool duringTheCountdown, [Values("at once", "later", "it leaves", "the room closes")] string when)
        {
            var validator = new Validator();
            Lobby(maxPlayers: 3, validator: validator);
            Countdown();
            if (!duringTheCountdown) MatchStarts();
            validator.Done = when == "at once";
            validator.DisposeThrows = true;
            var n = Join();
            if (when == "it leaves")
            {
                _newcomers.Clear();
                n.Transport.Disconnect();
                Pump(2);
            }
            if (when == "the room closes")
            {
                Service.LeaveRoom();
                Assert.AreEqual(SessionPhase.Disconnected, Service.Phase);
            }
            else
            {
                validator.Done = true;
                Pump(4);
                if (duringTheCountdown) MatchStarts();
                AssertJoined(when == "it leaves" ? Join() : n);
            }
            Assert.IsTrue(validator.Handles.Skip(2).All(handle => handle.Disposed == 1), "the handles are disposed once");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "threw in Dispose"), "the log tells of it");
        }

        // The wait starts over as the server takes the last sample, however much of it the handshake has used up.
        [Test]
        public void TheConnectionsLimitCountsFromTheHold()
        {
            Lobby();
            Countdown();
            var n = Join(rounds: 1, connectTimeoutMs: 3000);
            var connectStart = typeof(KlothoConnection).GetField("_connectStartMs", Priv);
            void Age() => connectStart.SetValue(n.Connection, (long)connectStart.GetValue(n.Connection) - 2000);
            Age();
            Pump(30);
            Age();
            Pump(2);
            Assert.AreEqual("waits", n.Outcome, Outcome);
        }

        // A connection gives up its limit after its start, or after the server has last told it that it holds the join.
        [Test]
        public void TheConnectionOutlastsALongCountdown([Values(3000, 15000)] int connectTimeoutMs)
        {
            Lobby();
            Countdown();
            var n = Join(connectTimeoutMs: connectTimeoutMs);
            var connectStart = typeof(KlothoConnection).GetField("_connectStartMs", Priv);
            var syncStates = (IDictionary)typeof(ServerNetworkService).GetField("_peerSyncStates", Priv).GetValue(Service);
            for (int ms = 0; ms < 40000; ms += 500)
            {
                connectStart.SetValue(n.Connection, (long)connectStart.GetValue(n.Connection) - 500);
                foreach (var state in syncStates.Values.Cast<PeerSyncState>().Where(s => !s.Completed))
                    state.LastSyncSentTime -= 500;
                Pump(2);
            }
            Assert.AreEqual("waits", n.Outcome, "40 seconds in");
            MatchStarts();
            Pump(12);
            AssertJoined(n);
        }

        // ── A match of real sessions ──

        // The commands of a player move its body. A player who joins the match gets its body when it enters the world.
        sealed class Game : ISimulationCallbacks, IViewCallbacks, ICommandSystem
        {
            public readonly HashSet<int> Entered = new HashSet<int>();
            public Action<IKlothoEngine> StateApplied;
            public int Activated;

            public void RegisterSystems(EcsSimulation simulation) => simulation.AddSystem(this, SystemPhase.PreUpdate);

            public void OnFullStateApplied(IKlothoEngine engine, Frame frame) => StateApplied?.Invoke(engine);

            public void OnInitializeWorld(IKlothoEngine engine)
            {
                AddBody(engine.InitFrame, 1);
                AddBody(engine.InitFrame, 2);
            }

            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId)
            {
                Entered.Add(playerId);
                AddBody(frame, playerId);
            }

            static void AddBody(Frame frame, int player)
            {
                var body = frame.CreateEntity();
                frame.Add(body, new OwnerComponent { OwnerId = player });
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
                move.Seq = tick + playerId;
                sender.Send(move);
            }

            public void OnGameStart(IKlothoEngine engine) { }
            public void OnTickExecuted(int tick) { }
            public void OnLateJoinActivated(IKlothoEngine engine) => Activated++;
        }

        sealed class Player
        {
            public readonly TestTransport Transport = new TestTransport { LinkLatencyFrames = 1 };
            public readonly Game Game = new Game();
            public readonly List<(int Tick, long State)> Verified = new List<(int, long)>();
            public KlothoConnection Connection;
            public ConnectionResult Result;
            public KlothoSession Session;
            public int Resyncs, Reconnects, LeadFrames, LeadSum;
            public bool SessionWaits;
            public double Lead => LeadSum / (double)Math.Max(1, LeadFrames);
        }

        // A server and its players, one tick a frame, with the state of each at every tick that it ran on the server's word.
        sealed class Match
        {
            const int TickMs = 25;
            readonly LogCapture _log;
            readonly TestTransport _transport = new TestTransport();
            readonly ServerNetworkService _service = new ServerNetworkService();
            readonly KlothoEngine _engine;
            int _framesSinceCountdown = -1;

            public readonly Game Game = new Game();
            public readonly Dictionary<int, long> Verified = new Dictionary<int, long>();
            public readonly List<Player> Players = new List<Player>();
            public int FirstTickAfterFrames = -1;
            public int PlayerCount => _service.PlayerCount;
            public SessionPhase Phase => _service.Phase;

            static SessionConfig Rules() => new SessionConfig { CountdownDurationMs = 60000, MinPlayers = 2, MaxPlayers = 4, RandomSeed = 77 };

            public Match(LogCapture log)
            {
                _log = log;
                TestTransport.Reset();
                StreamPool.Clear();
                var config = new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = TickMs, MaxRollbackTicks = 50, InputDelayTicks = 4, UsePrediction = false, HardToleranceMs = 0 };
                var factory = new CommandFactory();
                _service.Initialize(_transport, factory, log);
                var simulation = new EcsSimulation(config.MaxEntities, config.GetSnapshotCapacity(), config.TickIntervalMs, log);
                Game.RegisterSystems(simulation);
                simulation.LockAssetRegistry();
                _engine = new KlothoEngine(config, Rules()) { EnableReplayRecording = false };
                _engine.Initialize(simulation, _service, log, Game);
                _engine.SetCommandFactory(factory);
                _engine.OnFrameVerified += tick =>
                {
                    if (FirstTickAfterFrames < 0) FirstTickAfterFrames = _framesSinceCountdown;
                    Verified[tick] = simulation.GetStateHash();
                };
                _service.SubscribeEngine(_engine);
                _service.CreateRoom("match", 4);
                _service.Listen("localhost", 7777, 8);
            }

            public Player Join(Player player = null)
            {
                player ??= new Player();
                player.Connection = KlothoConnection.Connect(player.Transport, "localhost", 7777, result => player.Result = result, e => Assert.Fail(e.Message), _log);
                Players.Add(player);
                Frames(30);
                return player;
            }

            // From here the server's clock goes on by a tick a frame and the clients' clocks stand before the start of the
            // match, so a slow machine does not move the first tick or the lead of a client.
            public void EndCountdown()
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _framesSinceCountdown = 0;
                _service.SetNowProviderForTest(() => now + _framesSinceCountdown * TickMs);
                Set(_service, "_gameStartTime", long.MinValue);
                foreach (var client in Players.Select(p => p.Session?.NetworkService).Where(s => s?.Phase == SessionPhase.Countdown))
                {
                    Set(client, "_gameStartTime", long.MinValue);
                    Set(client, "_sharedClock", new SharedTimeClock(long.MaxValue, 0));
                }
            }

            public void Frames(int count, Action each = null)
            {
                for (int i = 0; i < count; i++)
                {
                    each?.Invoke();
                    TestTransport.AdvanceFrame();
                    if (_framesSinceCountdown >= 0) _framesSinceCountdown++;
                    _transport.PollEvents();
                    _service.Update();
                    if (Phase == SessionPhase.Playing) _engine.Update(TickMs / 1000f);
                    foreach (var player in Players) Update(player);
                }
            }

            void Update(Player player)
            {
                if (player.Session != null)
                {
                    player.Session.Update(TickMs / 1000f);
                    if (_engine.State != KlothoState.Running) return;
                    player.LeadFrames++;
                    player.LeadSum += player.Session.Engine.CurrentTick - player.Session.Engine.LastVerifiedTick;
                    return;
                }
                player.Transport.PollEvents();
                player.Connection.Update();
                if (player.Result == null || player.SessionWaits) return;
                var session = player.Session = KlothoSession.Create(new KlothoSessionSetup { Logger = _log, Connection = player.Result, SimulationCallbacks = player.Game, ViewCallbacks = player.Game, SessionConfig = Rules(), EnableReplayRecording = false });
                session.Engine.OnFrameVerified += tick => player.Verified.Add((tick, session.Simulation.GetStateHash()));
                session.Engine.OnTickExecutedWithState += (tick, state) =>
                {
                    if (state == FrameState.Verified) player.Verified.Add((tick, session.Simulation.GetStateHash()));
                };
                session.Engine.OnResyncCompleted += tick => player.Resyncs++;
                ((ServerDrivenClientService)session.NetworkService).OnReconnecting += () => player.Reconnects++;
            }

            public void Stop()
            {
                foreach (var player in Players) player.Session?.Stop(saveReplay: false);
            }
        }

        Match Play(bool withNewcomer)
        {
            var match = new Match(_log = new LogCapture());
            match.Join();
            match.Join();
            foreach (var player in match.Players) player.Session.SetReady(true);
            match.Frames(10);
            Assert.AreEqual(SessionPhase.Countdown, match.Phase, "precondition: the countdown runs");
            if (withNewcomer) match.Join();
            match.EndCountdown();
            match.Frames(160);
            match.Stop();
            return match;
        }

        // The state a client is sent has another hash than the client gets from it: its match ends, or goes on from that state
        // where the game is to decide, also when the game throws as it hears of that.
        [Test]
        public void AClientWhoseStateDoesNotMatch_LeavesTheMatch_UnlessTheGameIsToDecide([Values("nothing", "OnHashMismatch", "OnDesyncDetected", "OnResyncFailed")] string throws, [Values] bool aborts)
        {
            var match = Running();
            var player = match.Players[0];
            var engine = player.Session.Engine;
            ((SimulationConfig)engine.SimulationConfig).AutoAbortOnRecoveryExhausted = aborts;
            int completed = 0;
            engine.OnResyncCompleted += _ => completed++;
            var service = (ServerDrivenClientService)player.Session.NetworkService;
            var apply = (Action<int, byte[], long>)Delegate.CreateDelegate(typeof(Action<int, byte[], long>), engine, typeof(KlothoEngine).GetMethod("HandleServerDrivenFullStateReceived", BindingFlags.NonPublic | BindingFlags.Instance));
            service.OnServerFullStateReceived -= apply;
            service.OnServerFullStateReceived += (tick, data, hash) => apply(tick, data, hash ^ 1);
            var heard = new List<string>();
            void Hear(string what)
            {
                heard.Add(what);
                if (what == throws) throw new InvalidOperationException("the game");
            }
            engine.OnHashMismatch += (_, _, _) => Hear("OnHashMismatch");
            engine.OnDesyncDetected += (_, _) => Hear("OnDesyncDetected");
            engine.OnResyncFailed += () => Hear("OnResyncFailed");
            engine.OnMatchAborted += reason => Hear("OnMatchAborted");
            // Without the server's inputs the state is of a tick past the last one the client has verified.
            player.Transport.DropIncoming = (from, data) => data[0] == (byte)NetworkMessageType.VerifiedState;
            match.Frames(20);
            service.SendFullStateRequest(engine.CurrentTick);
            match.Frames(20);

            CollectionAssert.AreEqual(new[] { "OnHashMismatch", "OnDesyncDetected", "OnResyncFailed", "OnMatchAborted" }.Take(aborts ? 4 : 3), heard);
            Assert.AreEqual((aborts ? KlothoState.Aborted : KlothoState.Running, aborts ? 0 : 1), (engine.State, completed));
            Assert.AreEqual(throws != "nothing", _log.Contains(KLogLevel.Error, $"an {throws} subscriber threw"), "the log tells of it");
            match.Stop();
        }

        // The game of a client that was there first throws as it hears of the player who comes in.
        [Test]
        public void TheGameOfAClientThrowsAsAPlayerComesIn_AndTheClientPlaysOn([Values] bool asItIsCounted)
        {
            var match = Running();
            var client = match.Players[0];
            client.Transport.ThrowLosesThePoll = true;
            var service = client.Session.NetworkService;
            int threw = 0, joined = 0;
            void Throw() { if (threw++ == 0) throw new InvalidOperationException("the game"); }
            service.OnPlayerJoined += player => joined++;
            if (asItIsCounted)
                service.OnPlayerCountChanged += count => Throw();
            else
                service.OnPlayerJoined += player => Throw();
            match.Join();
            match.Frames(100);

            Assert.AreEqual((1, 1), (threw, joined), "times it threw, and times OnPlayerJoined came");
            Assert.IsTrue(_log.Contains(KLogLevel.Error, "A subscriber threw as player 3 joined"), "the log tells of it");
            Assert.AreEqual((0, 0, 3), (client.Resyncs, client.Reconnects, service.PlayerCount), "resyncs, reconnects and players");
            Assert.Greater(client.Verified.Select(v => v.Tick).Distinct().Count(), 100, "ticks that the client verified");
            CollectionAssert.IsEmpty(client.Verified.Where(v => !match.Verified.TryGetValue(v.Tick, out long state) || state != v.State).Select(v => v.Tick).Distinct(), "ticks at which the client's state is not the server's");
            match.Stop();
        }

        // The game of a client that comes in throws as its catch-up ends. The callback in which a game gives its first commands
        // comes all the same.
        [Test]
        public void AGameThatThrowsInOnCatchupComplete_StillGetsOnLateJoinActivated()
        {
            var match = Running();
            int threw = 0;
            var newcomer = new Player();
            newcomer.Game.StateApplied = engine =>
            {
                if (threw == 0)
                    engine.OnCatchupComplete += () => { if (threw++ == 0) throw new InvalidOperationException("the game"); };
            };
            match.Join(newcomer);
            match.Frames(60);

            Assert.AreEqual((1, 1), (threw, newcomer.Game.Activated), "times it threw, and times OnLateJoinActivated came");
            match.Stop();
        }

        // A client that reconnects sends no input: a command it issues then is lost, and is given again at the next retry.
        [Test]
        public void ACommandIssuedWhileAClientReconnects_CountsOnceItGoesOut()
        {
            var match = Running();
            var player = match.Players[0];
            player.Transport.LoseLink(DisconnectReason.NetworkFailure);
            match.Frames(2);
            var service = (ServerDrivenClientService)player.Session.NetworkService;
            bool Reconnects() => typeof(ServerDrivenClientService).GetField("_reconnectState", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(service).ToString() != "None";
            Assert.IsTrue(Reconnects(), "precondition: the client reconnects");
            var handle = player.Session.Engine.IssueOnce(() => CommandPool.Get<ColdReconnectACommand>());

            Assert.AreEqual((0, -1), (handle.IssueCount, handle.OutstandingTargetTick), "the count and the target tick, as it is issued");
            match.Frames(60, each: () => Assert.IsTrue(!Reconnects() || handle.IssueCount == 0, "it counts while the client reconnects"));
            Assert.IsFalse(Reconnects(), "the client is back");
            Assert.Greater(handle.IssueCount, 0, "the count, once the client is back");
            match.Stop();
        }

        Match Running()
        {
            var match = new Match(_log = new LogCapture());
            match.Join();
            match.Join();
            foreach (var player in match.Players) player.Session.SetReady(true);
            match.Frames(10);
            match.EndCountdown();
            match.Frames(100);
            Assert.AreEqual(KlothoState.Running, match.Players[0].Session.Engine.State, "precondition: the match runs");
            return match;
        }

        [Test]
        public void AJoinDuringTheCountdown_GetsTheWorldOfTheServer_AndTheOthersPlayAsWithoutIt()
        {
            var alone = Play(withNewcomer: false);
            var match = Play(withNewcomer: true);
            var newcomer = match.Players[2];
            Assert.AreEqual(JoinKind.LateJoin, newcomer.Result?.Kind);
            Assert.Multiple(() =>
            {
                Assert.AreEqual(alone.FirstTickAfterFrames, match.FirstTickAfterFrames, "frames from the end of the countdown to the first tick");
                for (int i = 0; i < 2; i++)
                    Assert.AreEqual(alone.Players[i].Lead, match.Players[i].Lead, 0.1, $"ticks that player {i + 1} runs ahead of the server");
                Assert.Greater(newcomer.Verified.Select(v => v.Tick).Distinct().Count(), 100, "ticks that the newcomer verified");
                CollectionAssert.IsEmpty(newcomer.Verified.Where(v => !match.Verified.TryGetValue(v.Tick, out long state) || state != v.State).Select(v => v.Tick).Distinct(), "ticks at which the newcomer's state is not the server's");
                Assert.IsFalse(_log.Contains(KLogLevel.Error, "Determinism failure"), "a determinism failure");
                CollectionAssert.AreEqual(new[] { 0, 0, 0 }, match.Players.Select(p => p.Resyncs), "resyncs");
                Assert.AreEqual(3, match.PlayerCount);
                foreach (var game in match.Players.Select(p => p.Game).Prepend(match.Game))
                    CollectionAssert.AreEqual(new[] { 3 }, game.Entered, "the players who entered the world after its start");
            });
        }

        [Test]
        public void APlayerWhoComesIn_HoldsTheConfigsSentBefore([Values] bool duringTheCountdown)
        {
            var match = new Match(_log = new LogCapture());
            match.Join();
            match.Join();
            var others = match.Players.ToArray();
            foreach (var player in others) player.Session.SetReady(true);
            match.Frames(10);
            foreach (var player in others) player.Session.SendPlayerConfig(new LimitBlobPlayerConfig { Blob = new[] { (byte)(10 + player.Session.LocalPlayerId) } });
            match.Frames(5);
            Assert.AreEqual(SessionPhase.Countdown, match.Phase, "precondition: the countdown runs");
            var newcomer = new Player();
            var read = new List<int>();
            newcomer.Game.StateApplied = engine =>
            {
                if (read.Count == 0)
                    read.AddRange(new[] { 1, 2 }.Select(p => engine.TryGetPlayerConfig<LimitBlobPlayerConfig>(p, out var config) ? (int)config.Blob[0] : -1));
            };
            if (duringTheCountdown) match.Join(newcomer);
            match.EndCountdown();
            match.Frames(40);
            if (!duringTheCountdown) match.Join(newcomer);
            match.Frames(20);

            CollectionAssert.AreEqual(new[] { 11, 12 }, read, "the configs of players 1 and 2, as the newcomer's first state is applied");
            foreach (var player in match.Players)
                CollectionAssert.AreEqual(new[] { 11, 12 }, new[] { 1, 2 }.Select(p => (int)player.Session.Engine.GetPlayerConfig<LimitBlobPlayerConfig>(p).Blob[0]), $"the configs of players 1 and 2 for player {player.Session.LocalPlayerId}");
            match.Stop();
        }

        // The app stands still from the end of its join to the session its game makes from it, and the link goes meanwhile.
        [Test]
        public void ALinkLostBeforeTheSessionIsMade_IsHandledByTheSession([Values(DisconnectReason.NetworkFailure, DisconnectReason.RemoteDisconnect)] DisconnectReason how)
        {
            var match = new Match(_log = new LogCapture());
            match.Join();
            match.Join();
            foreach (var player in match.Players) player.Session.SetReady(true);
            match.Frames(10);
            match.EndCountdown();
            match.Frames(20);
            var newcomer = new Player { SessionWaits = true };
            match.Join(newcomer);
            Assert.IsNotNull(newcomer.Result, "precondition: the join is complete");
            newcomer.Transport.SimulateDisconnect(how);
            newcomer.SessionWaits = false;
            match.Frames(2);

            Assert.AreEqual((how == DisconnectReason.NetworkFailure ? SessionPhase.Playing : SessionPhase.Disconnected, how == DisconnectReason.NetworkFailure ? 1 : 0),
                (newcomer.Session.NetworkService.Phase, newcomer.Reconnects));
            match.Stop();
        }
    }
}
