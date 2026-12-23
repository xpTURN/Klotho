using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    // Reliable commands that sort around InboundProbeReliableCommand (9405, OrderKey 0): this one before it by
    // type id, the next one after both by OrderKey.
    [KlothoSerializable(9400)]
    public partial class EarlierTypeReliableCommand : CommandBase, IReliableCommand
    {
        [KlothoOrder(0)] public int SequenceNumber { get; set; }
        public int OrderKey => 0;
    }

    [KlothoSerializable(9406)]
    public partial class HigherKeyReliableCommand : CommandBase, IReliableCommand
    {
        [KlothoOrder(0)] public int SequenceNumber { get; set; }
        public int OrderKey => 1;
    }

    /// <summary>
    /// Server-driven, end to end: a server and two real clients over TestTransport, through the handshake into
    /// Playing. A client that sends a command kind its path does not carry is disconnected and the other client
    /// never sees the command; an honest reliable command still runs, and still goes through the entitlement gate.
    /// A player's reliable commands run in the order the player issued them, on the server and on every client.
    /// The fixture helpers follow the Brawler EditMode ServerDrivenIntegrationTests.
    /// </summary>
    [TestFixture]
    public class SdAuthorityEndToEndTests
    {
        private sealed class Peer
        {
            public TestTransport Transport;
            public IKlothoNetworkService NetworkService;
            public KlothoEngine Engine;
            public TestSimulation Simulation;
            public int LocalPlayerId => NetworkService.LocalPlayerId;
        }

        // Drops the probe reliable command, accepts everything else.
        private sealed class DropProbeGate : IReliableCommandEntitlementGate
        {
            public int ProbeChecks;

            public ReliableCommandVerdict Check(int playerId, byte[] entitlement, ICommand command)
            {
                if (!(command is InboundProbeReliableCommand))
                    return ReliableCommandVerdict.Accept();
                ProbeChecks++;
                return ReliableCommandVerdict.Drop();
            }
        }

        private const int Ghost = 77;

        private LogCapture _log;
        private CommandFactory _commandFactory;
        private Peer _server;
        private readonly List<Peer> _clients = new List<Peer>();
        // Every node's simulation hashes the commands it runs, so a command one client drops desyncs it.
        private bool _commandHash;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _commandFactory = new CommandFactory();
            _clients.Clear();
            _server = null;
            _commandHash = false;
        }

        [TearDown]
        public void TearDown() => TestTransport.Reset();

        // ── fixture ──

        private void CreateServer(int maxPlayers = 4, int minPlayers = 2, int countdownMs = 0)
        {
            var peer = new Peer { Transport = new TestTransport(), Simulation = new TestSimulation { UseDeterministicHash = _commandHash } };
            var service = new ServerNetworkService();
            service.Initialize(peer.Transport, _commandFactory, _log);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig
                {
                    Mode = NetworkMode.ServerDriven,
                    TickIntervalMs = 50,
                    MaxRollbackTicks = 50,
                    UsePrediction = false,
                    InputDelayTicks = 1,
                    HardToleranceMs = 200,
                },
                new SessionConfig { CountdownDurationMs = countdownMs, MinPlayers = minPlayers });
            peer.Engine.Initialize(peer.Simulation, service, _log);
            peer.Engine.SetCommandFactory(_commandFactory);
            service.SubscribeEngine(peer.Engine);
            service.CreateRoom("test", maxPlayers);
            service.Listen("localhost", 7777, maxPlayers);
            _server = peer;
        }

        private Peer AddClient()
        {
            var peer = new Peer { Transport = new TestTransport(), Simulation = new TestSimulation { UseDeterministicHash = _commandHash } };
            var service = new ServerDrivenClientService();
            service.Initialize(peer.Transport, _commandFactory, _log);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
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
            peer.Engine.Initialize(peer.Simulation, service, _log);
            peer.Engine.SetCommandFactory(_commandFactory);
            service.SubscribeEngine(peer.Engine);
            service.JoinRoom("test");
            service.Connect("localhost", 7777);
            _clients.Add(peer);
            PumpMessages();
            return peer;
        }

        private void PumpMessages(int rounds = 12)
        {
            for (int i = 0; i < rounds; i++)
            {
                _server.Transport.PollEvents();
                _server.NetworkService.Update();
                foreach (var client in _clients)
                    if (client.Transport.IsConnected)
                        client.NetworkService.Update();
            }
        }

        private void StartPlaying()
        {
            foreach (var client in _clients)
                client.NetworkService.SetReady(true);
            PumpMessages();
            PumpMessages();
            Assert.AreEqual(SessionPhase.Playing, _server.NetworkService.Phase, "precondition: the server is Playing");
            foreach (var client in _clients)
                Assert.AreEqual(SessionPhase.Playing, client.NetworkService.Phase, "precondition: every client is Playing");
        }

        private void Tick(int count = 1, float deltaTime = 0.05f)
        {
            for (int n = 0; n < count; n++)
            {
                _server.Transport.PollEvents();
                _server.NetworkService.Update();
                if (_server.NetworkService.Phase == SessionPhase.Playing)
                    _server.Engine.Update(deltaTime);
                foreach (var client in _clients)
                {
                    if (!client.Transport.IsConnected) continue;
                    client.NetworkService.Update();
                    if (client.NetworkService.Phase == SessionPhase.Playing)
                        client.Engine.Update(deltaTime);
                }
            }
        }

        private static List<int> Roster(KlothoEngine engine)
            => (List<int>)typeof(KlothoEngine).GetField("_activePlayerIds", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);

        // What a client receives in verified states: (tick, command type, issuing player, joined player for a join).
        private sealed class VerifiedLog
        {
            public readonly List<(int Tick, Type Type, int PlayerId, int Joined)> Entries = new List<(int, Type, int, int)>();
            public int LastTick = -1;

            public bool Contains(Type type, int playerId)
                => Entries.Exists(e => e.Type == type && e.PlayerId == playerId);

            public bool ContainsJoinOf(int joined)
                => Entries.Exists(e => e.Type == typeof(PlayerJoinCommand) && e.Joined == joined);
        }

        private static VerifiedLog Watch(Peer client)
        {
            var log = new VerifiedLog();
            ((ServerDrivenClientService)client.NetworkService).OnVerifiedStateReceived += (tick, commands, hash) =>
            {
                log.LastTick = Math.Max(log.LastTick, tick);
                for (int i = 0; i < commands.Count; i++)
                    log.Entries.Add((tick, commands[i].GetType(), commands[i].PlayerId,
                        commands[i] is PlayerJoinCommand join ? join.JoinedPlayerId : -1));
            };
            return log;
        }

        private (Peer sender, Peer other, VerifiedLog otherSees) Playing(bool commandHash = false)
        {
            _commandHash = commandHash;
            CreateServer();
            var sender = AddClient();
            var other = AddClient();
            StartPlaying();
            Tick(10);
            return (sender, other, Watch(other));
        }

        private void AssertSenderCutOff_OthersUnaffected(Peer sender, Peer other, VerifiedLog otherSees, int drops, int sentAtTick)
        {
            Assert.AreEqual(1, _server.Transport.DisconnectPeerCallCount - drops, "the server disconnects the sender");
            Assert.IsFalse(sender.Transport.IsConnected, "the sender is cut off");
            Assert.Greater(otherSees.LastTick, sentAtTick + 10, "the other client keeps receiving verified ticks");
            CollectionAssert.DoesNotContain(Roster(_server.Engine), Ghost, "no ghost in the server's roster");
            CollectionAssert.DoesNotContain(Roster(other.Engine), Ghost, "no ghost in the other client's roster");
        }

        // A client that resimulates a confirmed tick with fewer commands than the server ran warns of the lookup
        // mismatch; under the command hash its state hash then differs from the server's.
        private void AssertNoClientDesynced()
        {
            Assert.IsFalse(_log.Contains(KLogLevel.Warning, "Command lookup mismatch"), "no client runs fewer commands than the server");
            Assert.IsFalse(_log.Contains(KLogLevel.Error, "Determinism failure"), "no client desyncs");
        }

        // ── a client sends a command kind its path does not carry ──

        [Test]
        public void Client_PlayerJoinThroughItsInput_IsDisconnected_AndNoOtherNodeSeesIt()
        {
            var (sender, other, otherSees) = Playing();
            int drops = _server.Transport.DisconnectPeerCallCount, sentAt = _server.Engine.CurrentTick;

            sender.Engine.InputCommand(new PlayerJoinCommand { JoinedPlayerId = Ghost });
            Tick(40);

            AssertSenderCutOff_OthersUnaffected(sender, other, otherSees, drops, sentAt);
            Assert.IsFalse(otherSees.ContainsJoinOf(Ghost), "the forged join never reaches a verified state");
        }

        [Test]
        public void Client_PlayerJoinThroughReliableSubmit_IsDisconnected_AndNoOtherNodeSeesIt()
        {
            var (sender, other, otherSees) = Playing();
            int drops = _server.Transport.DisconnectPeerCallCount, sentAt = _server.Engine.CurrentTick;

            ((ServerDrivenClientService)sender.NetworkService).SendReliableCommand(
                new PlayerJoinCommand { PlayerId = sender.LocalPlayerId, JoinedPlayerId = Ghost });
            Tick(40);

            AssertSenderCutOff_OthersUnaffected(sender, other, otherSees, drops, sentAt);
            Assert.IsFalse(otherSees.ContainsJoinOf(Ghost), "the forged join never reaches a verified state");
        }

        // A reliable command in the per-tick input would skip the entitlement gate, which runs on ReliableCommandSubmit only.
        [Test]
        public void Client_ReliableCommandThroughItsInput_IsDisconnected_SoTheGateCannotBeSkipped()
        {
            var (sender, other, otherSees) = Playing();
            ((ServerNetworkService)_server.NetworkService).SetReliableCommandEntitlementGate(new DropProbeGate());
            int drops = _server.Transport.DisconnectPeerCallCount, sentAt = _server.Engine.CurrentTick;

            sender.Engine.InputCommand(new InboundProbeReliableCommand { SequenceNumber = 1 });
            Tick(40);

            AssertSenderCutOff_OthersUnaffected(sender, other, otherSees, drops, sentAt);
            Assert.IsFalse(otherSees.Contains(typeof(InboundProbeReliableCommand), sender.LocalPlayerId),
                "the gated command never runs");
        }

        // A slot command on ReliableCommandSubmit would run on the server beside the player's slot input of that tick,
        // while a client keeps one command per player slot.
        [Test]
        public void Client_EmptyCommandThroughReliableSubmit_IsDisconnected()
        {
            var (sender, other, otherSees) = Playing();
            int drops = _server.Transport.DisconnectPeerCallCount, sentAt = _server.Engine.CurrentTick;

            ((ServerDrivenClientService)sender.NetworkService).SendReliableCommand(
                new EmptyCommand { PlayerId = sender.LocalPlayerId });
            Tick(40);

            AssertSenderCutOff_OthersUnaffected(sender, other, otherSees, drops, sentAt);
        }

        [Test]
        public void Client_GameSlotCommandThroughReliableSubmit_IsDisconnected()
        {
            var (sender, other, otherSees) = Playing();
            int drops = _server.Transport.DisconnectPeerCallCount, sentAt = _server.Engine.CurrentTick;

            ((ServerDrivenClientService)sender.NetworkService).SendReliableCommand(
                new StopCommand { PlayerId = sender.LocalPlayerId });
            Tick(40);

            AssertSenderCutOff_OthersUnaffected(sender, other, otherSees, drops, sentAt);
            Assert.IsFalse(otherSees.Contains(typeof(StopCommand), sender.LocalPlayerId), "the slot command never runs");
        }

        [Test]
        public void Client_SlotCommandThroughReliableSubmit_DesyncsNoClient()
        {
            var (sender, _, otherSees) = Playing(commandHash: true);
            int sentAt = _server.Engine.CurrentTick;

            ((ServerDrivenClientService)sender.NetworkService).SendReliableCommand(
                new EmptyCommand { PlayerId = sender.LocalPlayerId });
            Tick(40);

            Assert.Greater(otherSees.LastTick, sentAt + 10, "the other client keeps receiving verified ticks");
            AssertNoClientDesynced();
        }

        // ── an honest reliable command ──

        [Test]
        public void Client_ReliableCommandThroughIssueOnce_RunsAndReachesTheOtherClient()
        {
            var (sender, other, otherSees) = Playing();
            int drops = _server.Transport.DisconnectPeerCallCount;

            sender.Engine.IssueOnce(() => new InboundProbeReliableCommand());
            Tick(40);

            Assert.AreEqual(0, _server.Transport.DisconnectPeerCallCount - drops, "an honest reliable command does not disconnect");
            Assert.IsTrue(sender.Transport.IsConnected);
            Assert.IsTrue(otherSees.Contains(typeof(InboundProbeReliableCommand), sender.LocalPlayerId),
                "the server ran it and the other client received it");
        }

        [Test]
        public void Client_ReliableCommandThroughIssueOnce_IsStillGated()
        {
            var (sender, other, otherSees) = Playing();
            var gate = new DropProbeGate();
            ((ServerNetworkService)_server.NetworkService).SetReliableCommandEntitlementGate(gate);
            int drops = _server.Transport.DisconnectPeerCallCount;

            sender.Engine.IssueOnce(() => new InboundProbeReliableCommand());
            Tick(40);

            Assert.GreaterOrEqual(gate.ProbeChecks, 1, "the gate is consulted on ReliableCommandSubmit");
            Assert.AreEqual(0, _server.Transport.DisconnectPeerCallCount - drops, "a gated command is dropped, not disconnected");
            Assert.IsFalse(otherSees.Contains(typeof(InboundProbeReliableCommand), sender.LocalPlayerId), "the dropped command never runs");
        }

        // ── raw messages from a client ──

        private static void SendRaw(Peer from, INetworkMessage message)
            => from.Transport.Send(0, new MessageSerializer().Serialize(message), DeliveryMethod.Reliable);

        private static IPlayerInfo FindPlayer(IKlothoNetworkService service, int playerId)
        {
            foreach (var player in service.Players)
                if (player.PlayerId == playerId) return player;
            return null;
        }

        // The readies a client receives. The harness clients join without a roster, so a relayed ready is
        // read off the wire rather than from the client's player list.
        private static List<(int PlayerId, bool IsReady)> CaptureReadies(Peer client)
        {
            var readies = new List<(int, bool)>();
            var serializer = new MessageSerializer();
            client.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (serializer.Deserialize(data, length) is PlayerReadyMessage ready)
                    readies.Add((ready.PlayerId, ready.IsReady));
            };
            return readies;
        }

        // ── a ready is the sender's own ──

        [Test]
        public void ForgedReadyForAnotherPlayer_DoesNotStartTheMatch()
        {
            CreateServer(minPlayers: 2);
            var a = AddClient();
            var b = AddClient();
            a.NetworkService.SetReady(true);
            PumpMessages();
            Assert.AreNotEqual(SessionPhase.Playing, _server.NetworkService.Phase, "precondition: B is not ready");

            SendRaw(a, new PlayerReadyMessage { PlayerId = b.LocalPlayerId, IsReady = true });
            PumpMessages();

            Assert.AreNotEqual(SessionPhase.Playing, _server.NetworkService.Phase, "a forged ready does not start the match");
            Assert.IsFalse(FindPlayer(_server.NetworkService, b.LocalPlayerId).IsReady, "B never readied");
            Assert.IsTrue(FindPlayer(_server.NetworkService, a.LocalPlayerId).IsReady, "A's own ready stands");
        }

        [Test]
        public void ForgedUnready_LeavesTheOtherPlayerReady()
        {
            CreateServer(minPlayers: 3);   // two clients never reach the start gate
            var a = AddClient();
            var b = AddClient();
            b.NetworkService.SetReady(true);
            PumpMessages();
            Assert.IsTrue(FindPlayer(_server.NetworkService, b.LocalPlayerId).IsReady, "precondition: B is ready");

            SendRaw(a, new PlayerReadyMessage { PlayerId = b.LocalPlayerId, IsReady = false });
            PumpMessages();

            Assert.IsTrue(FindPlayer(_server.NetworkService, b.LocalPlayerId).IsReady, "A cannot un-ready B");
        }

        [Test]
        public void ReadyFromAPeerBoundToNoPlayer_IsIgnoredAndNotRelayed()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            var b = AddClient();
            var seenByB = CaptureReadies(b);
            var handler = typeof(ServerNetworkService).GetMethod("HandlePlayerReadyMessage", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(handler, "reflection: HandlePlayerReadyMessage");

            handler.Invoke(_server.NetworkService, new object[] { new PlayerReadyMessage { PlayerId = a.LocalPlayerId, IsReady = true }, 99 });
            PumpMessages();

            Assert.IsFalse(FindPlayer(_server.NetworkService, a.LocalPlayerId).IsReady, "a peer bound to no player cannot ready one");
            Assert.AreEqual(0, seenByB.Count, "nothing is relayed");
        }

        [Test]
        public void RelayedReady_NamesTheSender()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            var b = AddClient();
            var seenByB = CaptureReadies(b);

            SendRaw(a, new PlayerReadyMessage { PlayerId = b.LocalPlayerId, IsReady = true });
            PumpMessages();

            Assert.AreEqual(1, seenByB.Count, "B receives the relay");
            Assert.AreEqual(a.LocalPlayerId, seenByB[0].PlayerId, "the relay names A, who sent it — not B");
        }

        // ── a forged ready leaves a warning ──
        // A ready naming another player in the room is warned once per sending peer, in every build. An id that
        // names no player — 0 from an honest client that has no id yet — and a peer bound to no player are not.

        private int ForgedReadyWarnings()
        {
            int count = 0;
            foreach (var entry in _log.Entries)
                if (entry.Level == KLogLevel.Warning && entry.Message.Contains("[ServerNetworkService] PlayerReady"))
                    count++;
            return count;
        }

        [Test]
        public void ForgedReady_IsWarnedOncePerPeer()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            var b = AddClient();
            _log.Clear();

            SendRaw(a, new PlayerReadyMessage { PlayerId = b.LocalPlayerId, IsReady = true });
            SendRaw(a, new PlayerReadyMessage { PlayerId = b.LocalPlayerId, IsReady = true });
            PumpMessages();

            Assert.AreEqual(1, ForgedReadyWarnings(), "two forgeries from one peer leave one warning");
            Assert.IsTrue(_log.Contains(KLogLevel.Warning, $"claimed playerId={b.LocalPlayerId}, bound to {a.LocalPlayerId}"),
                "the warning names the claimed and the bound player");
        }

        [Test]
        public void ForgedReady_IsWarnedForEachForgingPeer()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            var b = AddClient();
            _log.Clear();

            SendRaw(a, new PlayerReadyMessage { PlayerId = b.LocalPlayerId, IsReady = true });
            SendRaw(b, new PlayerReadyMessage { PlayerId = a.LocalPlayerId, IsReady = true });
            PumpMessages();

            Assert.AreEqual(2, ForgedReadyWarnings(), "each forging peer leaves its own warning");
        }

        [Test]
        public void ReadyBeforeTheClientHasItsId_CountsForTheSender_WithoutAWarning()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            AddClient();
            Assert.IsNull(FindPlayer(_server.NetworkService, 0), "precondition: no player has id 0");
            _log.Clear();

            // An honest client that calls SetReady before its id arrives sends player 0.
            SendRaw(a, new PlayerReadyMessage { PlayerId = 0, IsReady = true });
            PumpMessages();

            Assert.IsTrue(FindPlayer(_server.NetworkService, a.LocalPlayerId).IsReady, "the ready is the sender's");
            Assert.AreEqual(0, ForgedReadyWarnings());
        }

        [Test]
        public void ReadyNamingNoPlayer_CountsForTheSender_WithoutAWarning()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            AddClient();
            Assert.IsNull(FindPlayer(_server.NetworkService, 99), "precondition: no player has id 99");
            _log.Clear();

            SendRaw(a, new PlayerReadyMessage { PlayerId = 99, IsReady = true });
            PumpMessages();

            Assert.IsTrue(FindPlayer(_server.NetworkService, a.LocalPlayerId).IsReady, "the ready is the sender's");
            Assert.AreEqual(0, ForgedReadyWarnings());
        }

        [Test]
        public void ReadyFromAPeerBoundToNoPlayer_IsNotWarned()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            AddClient();
            _log.Clear();
            var handler = typeof(ServerNetworkService).GetMethod("HandlePlayerReadyMessage", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(handler, "reflection: HandlePlayerReadyMessage");

            handler.Invoke(_server.NetworkService, new object[] { new PlayerReadyMessage { PlayerId = a.LocalPlayerId, IsReady = true }, 99 });

            Assert.AreEqual(0, ForgedReadyWarnings());
        }

        // ── the future-input slack ──
        // The expected window comes from the server's config and the slack the test sets.

        [Test]
        public void FutureInputSlack_SetAfterTheEngineIsSubscribed_ResizesTheWindow()
        {
            CreateServer();
            var service = (ServerNetworkService)_server.NetworkService;
            var config = _server.Engine.SimulationConfig;

            service.FutureInputSlackTicks = 512;

            Assert.AreEqual(1 + config.MaxRollbackTicks + config.MaxRollbackTicks / 2 + config.InputDelayTicks + 512,
                service.InputCollector.FutureInputWindowTicks);
        }

        [Test]
        public void FutureInputSlack_Negative_CountsAsZero()
        {
            CreateServer();
            var service = (ServerNetworkService)_server.NetworkService;
            var config = _server.Engine.SimulationConfig;

            service.FutureInputSlackTicks = -5;

            Assert.AreEqual(0, service.FutureInputSlackTicks);
            Assert.AreEqual(1 + config.MaxRollbackTicks + config.MaxRollbackTicks / 2 + config.InputDelayTicks,
                service.InputCollector.FutureInputWindowTicks);
        }

        // ── the reliable inbox ──
        // A player's pending reliable commands are capped (64 by default): a peer that sends past the cap is
        // disconnected and its pending commands are dropped. A player who leaves before the match hands no
        // pending command or sequence on to the next player given its id. A command that reaches the server
        // while it is still counting down is kept.

        private const int DefaultReliableInboxLimit = 64;

        private static void SubmitReliable(Peer client, int sequence)
            => ((ServerDrivenClientService)client.NetworkService).SendReliableCommand(
                new InboundProbeReliableCommand { PlayerId = client.LocalPlayerId, SequenceNumber = sequence });

        private static int CountProbes(VerifiedLog log, int playerId)
        {
            int count = 0;
            foreach (var entry in log.Entries)
                if (entry.Type == typeof(InboundProbeReliableCommand) && entry.PlayerId == playerId)
                    count++;
            return count;
        }

        [Test]
        public void ReliableFloodInTheLobby_DisconnectsTheSender()
        {
            CreateServer(minPlayers: 3);
            var a = AddClient();
            AddClient();
            int drops = _server.Transport.DisconnectPeerCallCount;

            for (int seq = 0; seq <= DefaultReliableInboxLimit; seq++)
                SubmitReliable(a, seq);
            PumpMessages();

            Assert.AreEqual(1, _server.Transport.DisconnectPeerCallCount - drops, "the sender past the cap is disconnected");
            Assert.IsFalse(a.Transport.IsConnected);
        }

        [Test]
        public void ReliableFloodInAMatch_DisconnectsTheSender_AndNoneOfItRuns()
        {
            var (sender, _, otherSees) = Playing();
            int senderId = sender.LocalPlayerId;
            int drops = _server.Transport.DisconnectPeerCallCount;

            for (int seq = 0; seq <= DefaultReliableInboxLimit; seq++)
                SubmitReliable(sender, seq);
            Tick(40);

            Assert.AreEqual(1, _server.Transport.DisconnectPeerCallCount - drops, "the sender past the cap is disconnected");
            Assert.AreEqual(0, CountProbes(otherSees, senderId), "none of the flood runs");
        }

        [Test]
        public void ReliableCommandsUpToTheCap_AllRun()
        {
            var (sender, _, otherSees) = Playing();
            int senderId = sender.LocalPlayerId;
            int drops = _server.Transport.DisconnectPeerCallCount;

            for (int seq = 0; seq < DefaultReliableInboxLimit; seq++)
                SubmitReliable(sender, seq);
            Tick(40);

            Assert.AreEqual(0, _server.Transport.DisconnectPeerCallCount - drops, "the cap itself is allowed");
            Assert.AreEqual(DefaultReliableInboxLimit, CountProbes(otherSees, senderId), "every command runs");
        }

        [Test]
        public void PlayerWhoLeavesTheLobby_HandsNoReliableStateToTheNextPlayerWithItsId()
        {
            CreateServer(minPlayers: 2);
            var a = AddClient();
            var b = AddClient();
            int id = a.LocalPlayerId;
            SubmitReliable(a, 1000);
            PumpMessages();
            a.Transport.Disconnect();
            _clients.Remove(a);
            PumpMessages();
            var c = AddClient();
            Assert.AreEqual(id, c.LocalPlayerId, "precondition: the next player gets the freed id");
            var bSees = Watch(b);

            b.NetworkService.SetReady(true);
            c.NetworkService.SetReady(true);
            PumpMessages();
            PumpMessages();
            Assert.AreEqual(SessionPhase.Playing, _server.NetworkService.Phase, "precondition: the match runs");
            Tick(20);
            int before = CountProbes(bSees, id);
            Assert.AreEqual(0, before, "the leaver's pending command does not run as the new player's");

            SubmitReliable(c, 0);
            Tick(40);
            Assert.AreEqual(1, CountProbes(bSees, id) - before, "the new player's first command is not taken for a duplicate");
        }

        [Test]
        public void ReliableCommandReachingTheServerDuringItsCountdown_IsKept()
        {
            const int countdownMs = 200;
            CreateServer(countdownMs: countdownMs);
            var a = AddClient();
            var b = AddClient();
            var bSees = Watch(b);
            a.NetworkService.SetReady(true);
            b.NetworkService.SetReady(true);
            PumpMessages();
            Assert.AreEqual(SessionPhase.Countdown, _server.NetworkService.Phase, "precondition: the server counts down");

            System.Threading.Thread.Sleep(countdownMs + 100);
            a.NetworkService.Update();   // this client reaches the start time before the server does
            Assert.AreEqual(SessionPhase.Playing, a.NetworkService.Phase, "precondition: the client plays");
            a.Engine.IssueOnce(() => new InboundProbeReliableCommand());
            _server.Transport.PollEvents();
            Assert.AreEqual(SessionPhase.Countdown, _server.NetworkService.Phase,
                "precondition: the command reached the server during its countdown");

            Tick(40);
            Assert.IsTrue(bSees.Contains(typeof(InboundProbeReliableCommand), a.LocalPlayerId), "the command runs");
        }

        // ── a player's reliable commands whose ordering keys sort against their sequence ──
        // A client takes a tick's commands in ordering-key order and drops a reliable command whose sequence is not
        // above the last one it took from that player. The server therefore places a command that would sort before
        // the player's command already placed on a tick on the next tick: every command runs, in the order the
        // player issued them, and no client desyncs.

        private static int CountOf(VerifiedLog log, Type type, int playerId)
        {
            int count = 0;
            foreach (var entry in log.Entries)
                if (entry.Type == type && entry.PlayerId == playerId)
                    count++;
            return count;
        }

        private static int TickOf(VerifiedLog log, Type type, int playerId)
            => log.Entries.Find(e => e.Type == type && e.PlayerId == playerId).Tick;

        [Test]
        public void ReliablePairsSortingAgainstTheirSequence_AllRun_AndNoClientDesyncs()
        {
            var (sender, _, otherSees) = Playing(commandHash: true);
            int senderId = sender.LocalPlayerId;
            int drops = _server.Transport.DisconnectPeerCallCount;
            var service = (ServerDrivenClientService)sender.NetworkService;

            for (int k = 0; k < 5; k++)
            {
                service.SendReliableCommand(new InboundProbeReliableCommand { PlayerId = senderId, SequenceNumber = 2 * k });
                service.SendReliableCommand(new EarlierTypeReliableCommand { PlayerId = senderId, SequenceNumber = 2 * k + 1 });
            }
            Tick(40);

            Assert.AreEqual(0, _server.Transport.DisconnectPeerCallCount - drops, "honest reliable commands do not disconnect");
            Assert.AreEqual(5, CountOf(otherSees, typeof(InboundProbeReliableCommand), senderId), "the server runs every command");
            Assert.AreEqual(5, CountOf(otherSees, typeof(EarlierTypeReliableCommand), senderId), "the server runs every command");
            AssertNoClientDesynced();
        }

        [Test]
        public void TwoIssueOnceCallsSortingAgainstTheirOrder_RunInIssueOrder_AndNoClientDesyncs()
        {
            var (sender, _, otherSees) = Playing(commandHash: true);
            int senderId = sender.LocalPlayerId;

            sender.Engine.IssueOnce(() => new InboundProbeReliableCommand());
            sender.Engine.IssueOnce(() => new EarlierTypeReliableCommand());
            Tick(40);

            Assert.IsTrue(otherSees.Contains(typeof(InboundProbeReliableCommand), senderId), "the command issued first runs");
            Assert.IsTrue(otherSees.Contains(typeof(EarlierTypeReliableCommand), senderId), "the command issued second runs");
            Assert.Less(TickOf(otherSees, typeof(InboundProbeReliableCommand), senderId),
                TickOf(otherSees, typeof(EarlierTypeReliableCommand), senderId), "the command issued first runs first");
            AssertNoClientDesynced();
        }

        [Test]
        public void TwoIssueOnceCallsWhoseOrderKeysSortAgainstTheirOrder_RunInIssueOrder_AndNoClientDesyncs()
        {
            var (sender, _, otherSees) = Playing(commandHash: true);
            int senderId = sender.LocalPlayerId;

            sender.Engine.IssueOnce(() => new HigherKeyReliableCommand());
            sender.Engine.IssueOnce(() => new InboundProbeReliableCommand());
            Tick(40);

            Assert.IsTrue(otherSees.Contains(typeof(HigherKeyReliableCommand), senderId), "the command issued first runs");
            Assert.IsTrue(otherSees.Contains(typeof(InboundProbeReliableCommand), senderId), "the command issued second runs");
            Assert.Less(TickOf(otherSees, typeof(HigherKeyReliableCommand), senderId),
                TickOf(otherSees, typeof(InboundProbeReliableCommand), senderId), "the command issued first runs first");
            AssertNoClientDesynced();
        }

        // ── a ready after the match started ──
        // Once the match has started, a ready is checked for its setup fingerprints and then dropped: it changes
        // no player, is not relayed, and does not call StartGame again.

        [Test]
        public void ReadyAfterTheMatchStarted_ChangesNothing_AndIsNotRelayed()
        {
            var (sender, other, _) = Playing();
            var seenByOther = CaptureReadies(other);
            _log.Clear();

            SendRaw(sender, new PlayerReadyMessage { PlayerId = sender.LocalPlayerId, IsReady = false });
            PumpMessages();
            Assert.IsTrue(FindPlayer(_server.NetworkService, sender.LocalPlayerId).IsReady, "an un-ready after the start changes nothing");

            SendRaw(sender, new PlayerReadyMessage { PlayerId = sender.LocalPlayerId, IsReady = true });
            PumpMessages();

            Assert.AreEqual(0, seenByOther.Count, "nothing is relayed");
            Assert.IsFalse(_log.Contains(KLogLevel.Warning, "StartGame called twice"), "StartGame is not called again");
        }

        // ── inputs far in the future ──

        // The window the server should apply, from its own config — not read back from the server.
        // 256 is the default slack.
        private int FutureWindow()
        {
            var config = _server.Engine.SimulationConfig;
            return 1 + config.MaxRollbackTicks + config.MaxRollbackTicks / 2 + config.InputDelayTicks + 256;
        }

        private ServerInputCollector Collector()
        {
            var field = typeof(ServerNetworkService).GetField("_inputCollector", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "reflection: _inputCollector");
            return (ServerInputCollector)field.GetValue(_server.NetworkService);
        }

        private int CollectorTickSlots()
        {
            var field = typeof(ServerInputCollector).GetField("_inputs", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "reflection: _inputs");
            return ((System.Collections.IDictionary)field.GetValue(Collector())).Count;
        }

        private static byte[] CommandBytes(int playerId, int tick, out int length)
        {
            var command = new StopCommand(playerId, tick);
            var bytes = new byte[command.GetSerializedSize()];
            var writer = new SpanWriter(bytes);
            command.Serialize(ref writer);
            length = writer.Position;
            return bytes;
        }

        private static ClientInputMessage Input(int playerId, int tick)
        {
            var data = CommandBytes(playerId, tick, out int length);
            return new ClientInputMessage { Tick = tick, PlayerId = playerId, CommandData = data, CommandDataLength = length };
        }

        private static List<int> CaptureAcks(Peer client)
        {
            var acks = new List<int>();
            var serializer = new MessageSerializer();
            client.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (serializer.Deserialize(data, length) is InputAckMessage ack)
                    acks.Add(ack.AckedTick);
            };
            return acks;
        }

        // Delivers what clients sent without running the server's simulation, so the last executed tick holds.
        private void PumpServerOnly(int rounds = 4)
        {
            for (int i = 0; i < rounds; i++)
            {
                _server.Transport.PollEvents();
                _server.NetworkService.Update();
            }
        }

        [Test]
        public void InputPastTheFutureWindow_IsNotKept()
        {
            var (sender, _, _) = Playing();
            int last = Collector().LastExecutedTick, window = FutureWindow();

            SendRaw(sender, Input(sender.LocalPlayerId, last + window));
            SendRaw(sender, Input(sender.LocalPlayerId, last + window + 1));
            PumpServerOnly();

            Assert.AreEqual(last, Collector().LastExecutedTick, "precondition: the server did not advance");
            Assert.IsTrue(Collector().HasInput(last + window, sender.LocalPlayerId), "the last tick inside the window is kept");
            Assert.IsFalse(Collector().HasInput(last + window + 1, sender.LocalPlayerId), "the first tick past it is not");
        }

        [Test]
        public void ManyFutureInputs_DoNotGrowTheCollector()
        {
            var (sender, _, _) = Playing();
            int last = Collector().LastExecutedTick, window = FutureWindow();

            for (int i = 1; i <= 20000; i++)
                SendRaw(sender, Input(sender.LocalPlayerId, last + window + i));
            PumpServerOnly();

            Assert.AreEqual(last, Collector().LastExecutedTick, "precondition: the server did not advance");
            Assert.LessOrEqual(CollectorTickSlots(), window, "no slot is kept past the window");
        }

        [Test]
        public void DroppedFutureInput_IsNotAcked()
        {
            var (sender, _, _) = Playing();
            var acks = CaptureAcks(sender);
            int last = Collector().LastExecutedTick, window = FutureWindow();

            SendRaw(sender, Input(sender.LocalPlayerId, last + window + 5));
            PumpMessages();

            Assert.IsFalse(acks.Exists(t => t > last + window), "no ack names a tick past the window; acks=" + string.Join(",", acks));
        }

        [Test]
        public void BundleAck_ExcludesADroppedFutureEntry()
        {
            var (sender, _, _) = Playing();
            var acks = CaptureAcks(sender);
            int last = Collector().LastExecutedTick, window = FutureWindow();
            int inside = last + window, outside = last + window + 10;

            var bundle = new ClientInputBundleMessage { PlayerId = sender.LocalPlayerId, Count = 2 };
            bundle.EnsureCapacity(2);
            bundle.Entries[0] = new ClientInputBundleMessage.BundleEntry { Tick = inside, CommandData = CommandBytes(sender.LocalPlayerId, inside, out int l0), CommandDataLength = l0 };
            bundle.Entries[1] = new ClientInputBundleMessage.BundleEntry { Tick = outside, CommandData = CommandBytes(sender.LocalPlayerId, outside, out int l1), CommandDataLength = l1 };
            SendRaw(sender, bundle);
            PumpMessages();

            Assert.Contains(inside, acks, "the entry inside the window is acked");
            Assert.IsFalse(acks.Exists(t => t > inside), "no ack names a tick past the window; acks=" + string.Join(",", acks));
        }

        // An honest client cannot get further ahead than its prediction limit (MaxRollbackTicks past the last
        // verified tick) plus input delay, the capped recommended extra delay and a command's own extra delay.
        // Drive it there with the server's simulation stopped and check the server keeps that input.
        [Test]
        public void HonestClientAtItsMaximumLead_IsKept()
        {
            var (sender, _, _) = Playing();
            var config = _server.Engine.SimulationConfig;
            var verifiedField = typeof(KlothoEngine).GetField("_lastServerVerifiedTick", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(verifiedField, "reflection: _lastServerVerifiedTick");

            for (int i = 0; i < 4000; i++)
            {
                PumpServerOnly(1);
                sender.NetworkService.Update();
                sender.Engine.Update(0.05f);
                if (sender.Engine.CurrentTick - (int)verifiedField.GetValue(sender.Engine) >= config.MaxRollbackTicks) break;
            }
            int last = Collector().LastExecutedTick;
            Assert.AreEqual(config.MaxRollbackTicks, sender.Engine.CurrentTick - (int)verifiedField.GetValue(sender.Engine),
                "precondition: the client sits at its prediction limit");

            sender.Engine.ApplyExtraDelay(config.MaxRollbackTicks / 2, ExtraDelaySource.DynamicPush);
            Assert.AreEqual(config.MaxRollbackTicks / 2, sender.Engine.RecommendedExtraDelay, "precondition: recommended extra delay at its cap");
            int extraDelay = ReliabilityPolicy.Default.ExtraDelayMax;
            int target = sender.Engine.CurrentTick + config.InputDelayTicks + config.MaxRollbackTicks / 2 + extraDelay;
            sender.Engine.InputCommand(new StopCommand(), extraDelay);
            sender.NetworkService.Update();
            PumpServerOnly();

            Assert.AreEqual(last, Collector().LastExecutedTick, "precondition: the server did not advance");
            Assert.IsTrue(Collector().HasInput(target, sender.LocalPlayerId), $"an honest input at the maximum lead ({target - last} ticks) is kept");
        }

        // A client's command keeps its own extra delay as a lead: the server holds it at the normal target plus the
        // extra delay, the client sends nothing for the ticks the lead skips, and the server's fill lets the other
        // client verify past it.
        [TestCase(1)]
        [TestCase(20)]
        [TestCase(40)]
        public void ClientCommandWithAnExtraDelay_KeepsItsLead_AndSendsNothingForTheTicksItSkips(int extraDelay)
        {
            var (sender, _, otherSees) = Playing();
            var config = _server.Engine.SimulationConfig;
            int normal = sender.Engine.CurrentTick + config.InputDelayTicks + sender.Engine.RecommendedExtraDelay;
            sender.Engine.InputCommand(new StopCommand(), extraDelay);
            sender.NetworkService.Update();
            PumpServerOnly();

            Assert.IsTrue(Collector().HasInput(normal + extraDelay, sender.LocalPlayerId), "the server holds the command at its lead");
            for (int t = normal; t < normal + extraDelay; t++)
                Assert.IsFalse(Collector().HasInput(t, sender.LocalPlayerId), $"the client sent an input for tick {t}");

            Tick(80);
            Assert.IsTrue(otherSees.Contains(typeof(StopCommand), sender.LocalPlayerId), "the other client verifies the command");
            Assert.Greater(otherSees.LastTick, normal + extraDelay, "the other client verifies past the command");
        }

        [Test]
        public void HonestInputsEveryTick_AreNeverDroppedAsFuture()
        {
            var (sender, other, otherSees) = Playing();
            var config = _server.Engine.SimulationConfig;
            Collector().GetAndResetStats(out _, out _, out _, out _);

            for (int i = 0; i < 200; i++)
            {
                if (i == 100)
                    sender.Engine.ApplyExtraDelay(config.MaxRollbackTicks / 2, ExtraDelaySource.DynamicPush);
                sender.Engine.InputCommand(new StopCommand());
                other.Engine.InputCommand(new StopCommand());
                Tick();
            }
            Tick(40);

            Collector().GetAndResetStats(out int accepted, out _, out _, out int futureTick);
            Assert.Greater(accepted, 100, "honest inputs reached the server");
            Assert.AreEqual(0, futureTick, "no honest input is dropped as a future tick");
            Assert.IsTrue(otherSees.Contains(typeof(StopCommand), sender.LocalPlayerId), "the sender's inputs reach verified states");
        }
    }
}
