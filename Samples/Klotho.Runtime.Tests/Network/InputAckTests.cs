using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// What a server answers a client's input with. The client drops every queued input up to the tick of the answer, so the
    /// answer stops before an input that was lost: the client sends that one again. An input that comes again after the
    /// server ran it is dropped without a word; one the server never had is refused as late.
    /// </summary>
    [TestFixture]
    public class InputAckTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const float Tick = 0.025f;
        const int Delay = 4;

        static readonly FieldInfo LastResendField = typeof(ServerDrivenClientService).GetField("_lastResendTime", Priv);
        static readonly FieldInfo GameStartTimeField = typeof(ServerNetworkService).GetField("_gameStartTime", Priv);

        sealed class Client
        {
            public HeldTransport Wire;
            public ServerDrivenClientService Service;
            public KlothoEngine Engine;
            public readonly List<int> Acks = new List<int>();
            public readonly List<int> Refused = new List<int>();
            public int Id => Service.LocalPlayerId;
        }

        /// <summary>The client's end of the link: holds what comes in until it is let go.</summary>
        sealed class HeldTransport : INetworkTransport
        {
            readonly TestTransport _inner = new TestTransport();
            readonly Queue<(int peer, byte[] data)> _held = new Queue<(int, byte[])>();
            public bool Hold;

            public HeldTransport()
            {
                _inner.OnConnected += () => OnConnected?.Invoke();
                _inner.OnDisconnected += r => OnDisconnected?.Invoke(r);
                _inner.OnPeerConnected += p => OnPeerConnected?.Invoke(p);
                _inner.OnPeerDisconnected += p => OnPeerDisconnected?.Invoke(p);
                _inner.OnDataReceived += (p, data, length) => _held.Enqueue((p, data.AsSpan(0, length).ToArray()));
            }

            public event Action<int, byte[], int> OnDataReceived;
            public event Action<int> OnPeerConnected;
            public event Action<int> OnPeerDisconnected;
            public event Action OnConnected;
            public event Action<DisconnectReason> OnDisconnected;

            public bool IsConnected => _inner.IsConnected;
            public int LocalPeerId => _inner.LocalPeerId;
            public int LastDisconnectPayload => _inner.LastDisconnectPayload;
            public string RemoteAddress => _inner.RemoteAddress;
            public int RemotePort => _inner.RemotePort;

            public bool Listen(string address, int port, int maxConnections) => _inner.Listen(address, port, maxConnections);
            public bool Connect(string address, int port) => _inner.Connect(address, port);
            public void Disconnect() => _inner.Disconnect();
            public void DisconnectPeer(int peerId) => _inner.DisconnectPeer(peerId);
            public void DisconnectPeer(int peerId, byte[] data) => _inner.DisconnectPeer(peerId, data);
            public IEnumerable<int> GetConnectedPeerIds() => _inner.GetConnectedPeerIds();
            public void FlushSendQueue() => _inner.FlushSendQueue();
            public void Send(int peerId, byte[] data, DeliveryMethod method) => _inner.Send(peerId, data, method);
            public void Send(int peerId, byte[] data, int length, DeliveryMethod method) => _inner.Send(peerId, data, length, method);
            public void Broadcast(byte[] data, DeliveryMethod method) => _inner.Broadcast(data, method);
            public void Broadcast(byte[] data, int length, DeliveryMethod method) => _inner.Broadcast(data, length, method);

            public void PollEvents()
            {
                _inner.PollEvents();
                while (!Hold && _held.Count > 0)
                {
                    var (peer, data) = _held.Dequeue();
                    OnDataReceived?.Invoke(peer, data, data.Length);
                }
            }
        }

        LogCapture _log;
        CommandFactory _factory;
        TestTransport _serverWire;
        ServerNetworkService _server;
        KlothoEngine _serverEngine;
        readonly List<Client> _clients = new List<Client>();
        readonly Dictionary<(int player, int tick), Type> _ran = new Dictionary<(int, int), Type>();

        [SetUp]
        public void SetUp()
        {
            Assert.IsNotNull(LastResendField, "ServerDrivenClientService._lastResendTime is missing");
            Assert.IsNotNull(GameStartTimeField, "ServerNetworkService._gameStartTime is missing");
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _factory = new CommandFactory();
            _clients.Clear();
            _ran.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static KlothoEngine EngineOf(IKlothoNetworkService service, TestSimulation simulation, ICommandFactory factory, IKLogger log, int players, int countdownMs = 0)
        {
            var engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 25, MaxRollbackTicks = 50, UsePrediction = true, InputDelayTicks = Delay },
                new SessionConfig { CountdownDurationMs = countdownMs, MinPlayers = players });
            engine.Initialize(simulation, service, log);
            engine.SetCommandFactory(factory);
            return engine;
        }

        // A server that takes players.
        void Open(int players, int countdownMs = 0)
        {
            _serverWire = new TestTransport();
            _server = new ServerNetworkService();
            _server.Initialize(_serverWire, _factory, _log);
            var simulation = new TestSimulation();
            simulation.OnTickCommands = (tick, commands) =>
            {
                foreach (var c in commands)
                    if (!(c is EmptyCommand))
                        _ran[(c.PlayerId, tick)] = c.GetType();
            };
            _serverEngine = EngineOf(_server, simulation, _factory, _log, players, countdownMs);
            _server.SubscribeEngine(_serverEngine);
            _server.CreateRoom("test", 4);
            _server.Listen("localhost", 7777, 4);
        }

        Client Join(int players)
        {
            var c = new Client { Wire = new HeldTransport(), Service = new ServerDrivenClientService() };
            c.Service.Initialize(c.Wire, _factory, _log);
            c.Engine = EngineOf(c.Service, new TestSimulation(), _factory, _log, players);
            c.Service.SubscribeEngine(c.Engine);
            c.Service.OnInputAckReceived += c.Acks.Add;
            c.Service.OnCommandRejected += (tick, type, reason) => c.Refused.Add(tick);
            c.Service.JoinRoom("test");
            c.Service.Connect("localhost", 7777);
            _clients.Add(c);
            Messages();
            return c;
        }

        // Every client is ready: the match runs, or its countdown does.
        void Ready(SessionPhase phase = SessionPhase.Playing)
        {
            foreach (var c in _clients)
                c.Service.SetReady(true);
            for (int i = 0; i < 3; i++)
                Messages();
            Assert.AreEqual(phase, _server.Phase, "precondition: the phase the match is in");
            Assert.AreEqual(-1, Ran, "precondition: the server has run no tick");
        }

        // A server that has not run a tick yet, and its clients.
        void Start(int clients)
        {
            Open(clients);
            for (int i = 0; i < clients; i++)
                Join(clients);
            Ready();
        }

        void Leave(Client c)
        {
            c.Service.LeaveRoom();
            c.Wire.Disconnect();
            _clients.Remove(c);
            Messages();
        }

        // Passes messages around; no engine runs a tick.
        void Messages(int rounds = 12)
        {
            for (int i = 0; i < rounds; i++)
            {
                _serverWire.PollEvents();
                _server.Update();
                foreach (var c in _clients)
                    c.Service.Update();
            }
        }

        int Ran => _server.InputCollector.LastExecutedTick;

        // The server runs ticks up to this one, on what it has.
        void RunServerTo(int tick)
        {
            for (int i = 0; i < 500 && Ran < tick; i++)
                _serverEngine.Update(Tick);
            Assert.AreEqual(tick, Ran, "precondition: the last tick the server ran");
        }

        static byte[] BytesOf(ICommand c)
        {
            var data = new byte[c.GetSerializedSize()];
            var w = new SpanWriter(data);
            c.Serialize(ref w);
            return data;
        }

        static void SendRaw(Client from, INetworkMessage message)
        {
            var data = new MessageSerializer().Serialize(message);
            from.Wire.Send(0, data, DeliveryMethod.Unreliable);
        }

        // The client's input for each tick, in a message of its own; returns the answers.
        int[] Single(Client from, params int[] ticks)
        {
            from.Acks.Clear();
            foreach (int tick in ticks)
            {
                var data = BytesOf(new StopCommand(from.Id, tick));
                SendRaw(from, new ClientInputMessage { Tick = tick, PlayerId = from.Id, CommandData = data, CommandDataLength = data.Length });
                Messages(2);
            }
            return from.Acks.ToArray();
        }

        // The client's inputs for the ticks in one message; returns the answers.
        int[] Bundle(Client from, params int[] ticks)
        {
            from.Acks.Clear();
            var bundle = new ClientInputBundleMessage { PlayerId = from.Id, Count = ticks.Length };
            bundle.EnsureCapacity(ticks.Length);
            for (int i = 0; i < ticks.Length; i++)
            {
                var data = BytesOf(new StopCommand(from.Id, ticks[i]));
                bundle.Entries[i] = new ClientInputBundleMessage.BundleEntry { Tick = ticks[i], CommandData = data, CommandDataLength = data.Length };
            }
            SendRaw(from, bundle);
            Messages(2);
            return from.Acks.ToArray();
        }

        int Warnings(string text) => _log.Entries.Count(e => e.Level == KLogLevel.Warning && e.Message.Contains(text));

        // ── the tick of the answer ──

        // T1 — an input the server lacks holds the answer before it, and the answer goes on once it is there.
        [Test]
        public void TheAnswer_StopsBeforeAMissingInput_AndGoesOnOnceItIsThere()
        {
            Start(1);
            RunServerTo(9);
            CollectionAssert.AreEqual(new[] { 10, 11, 11, 11 }, Single(_clients[0], 10, 11, 13, 14), "12 is missing");
            CollectionAssert.AreEqual(new[] { 14, 15 }, Single(_clients[0], 12, 15), "12 came");
        }

        // T2 — once the server has run the tick the input is missing at, the answer goes past it.
        [Test]
        public void TheAnswer_GoesPastAMissingInput_OnceTheServerRanItsTick()
        {
            Start(1);
            RunServerTo(9);
            CollectionAssert.AreEqual(new[] { 9, 9 }, Single(_clients[0], 11, 12), "precondition: 10 is missing");
            RunServerTo(10);
            CollectionAssert.AreEqual(new[] { 13 }, Single(_clients[0], 13));
        }

        // T3 — a client sends no input for the ticks its delay jumps over. A bundle holds all the client still queues, so
        // its answer is its last tick, and the next input goes on from there.
        [Test]
        public void TheAnswerToABundle_IsItsLastTick_AndTheNextInputGoesOnFromIt()
        {
            Start(1);
            RunServerTo(9);
            CollectionAssert.AreEqual(new[] { 9, 9 }, Single(_clients[0], 14, 15), "precondition: 10 to 13 are missing");
            CollectionAssert.AreEqual(new[] { 15 }, Bundle(_clients[0], 14, 15));
            CollectionAssert.AreEqual(new[] { 16, 16 }, Single(_clients[0], 16, 18));
        }

        // T6 — a player's missing input does not hold another player's answers.
        [Test]
        public void AMissingInput_HoldsOnlyItsOwnPlayersAnswer()
        {
            Start(2);
            RunServerTo(9);
            CollectionAssert.AreEqual(new[] { 9 }, Single(_clients[0], 11), "precondition: the first player's 10 is missing");
            CollectionAssert.AreEqual(new[] { 10, 11 }, Single(_clients[1], 10, 11));
        }

        // T14 — before the first tick runs, an input past a missing one gets no answer: there is no tick to name.
        [Test]
        public void BeforeTheFirstTick_AnInputPastAMissingOne_GetsNoAnswer()
        {
            Start(1);
            CollectionAssert.IsEmpty(Single(_clients[0], 3));
            CollectionAssert.AreEqual(new[] { 0 }, Single(_clients[0], 0));
        }

        // ── an input for a tick the server has run ──

        // T7 — one the server ran is dropped without a refusal, a warning or a count, and answered.
        [Test]
        public void AnInputTheServerRan_ComesAgain_AndIsNotRefused([Values(false, true)] bool bundled)
        {
            Start(1);
            RunServerTo(9);
            Single(_clients[0], 10, 11);
            RunServerTo(11);
            Assert.AreEqual(typeof(StopCommand), _ran[(_clients[0].Id, 10)], "precondition: the server ran it");
            _server.InputCollector.GetAndResetStats(out _, out _, out _);
            _log.Clear();

            var acks = bundled ? Bundle(_clients[0], 10, 11) : Single(_clients[0], 10, 11);

            CollectionAssert.AreEqual(bundled ? new[] { 11 } : new[] { 10, 11 }, acks);
            CollectionAssert.IsEmpty(_clients[0].Refused, "refusals");
            Assert.AreEqual(0, Warnings("past tick"), "warnings");
            _server.InputCollector.GetAndResetStats(out _, out int pastTick, out _);
            Assert.AreEqual(0, pastTick, "counted as late");
        }

        // T8 — one the server never had is refused as late, each time it comes.
        [Test]
        public void AnInputTheServerNeverHad_IsRefusedEachTimeItComes()
        {
            Start(1);
            RunServerTo(9);
            Single(_clients[0], 10, 12);
            RunServerTo(12);

            Single(_clients[0], 11, 11, 10);

            CollectionAssert.AreEqual(new[] { 11, 11 }, _clients[0].Refused);
        }

        static ServerInputCollector Collector(List<int> refused, int window)
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.SetFutureInputWindow(window);
            collector.AddPlayer(10);
            collector.OnCommandRejected += (peer, tick, type, reason) => refused.Add(tick);
            return collector;
        }

        static bool Give(ServerInputCollector collector, int tick) => collector.TryAcceptInput(1, tick, 10, new StopCommand(10, tick));

        const int KnownTicks = 256;

        // T9 — a tick is not taken for one the server had an input for because it lies a whole length from it, nor because
        // it is the first tick, nor when it is below zero.
        [Test]
        public void OnlyTheTicksTheServerHadAnInputFor_AreNotRefused([Values(0, 20, 1000)] int window)
        {
            var refused = new List<int>();
            var collector = Collector(refused, window);
            collector.CollectTickInputs(KnownTicks);
            Assert.IsTrue(Give(collector, KnownTicks + 5));
            for (int tick = KnownTicks + 1; tick <= KnownTicks + 5; tick++)
                collector.CollectTickInputs(tick);

            foreach (int tick in new[] { KnownTicks + 5, KnownTicks + 4, 5, 0, -5, int.MinValue })
                Assert.IsFalse(Give(collector, tick), $"tick {tick}");

            CollectionAssert.AreEqual(new[] { KnownTicks + 4, 5, 0, -5, int.MinValue }, refused);
        }

        // T13 — the server still knows the last 256 ticks, however far ahead it takes inputs.
        [Test]
        public void EveryTickOfTheLast256_IsKnown([Values(0, 20, 1000)] int window)
        {
            var refused = new List<int>();
            var collector = Collector(refused, window);
            int ticks = KnownTicks * 3;
            for (int tick = 0; tick < ticks; tick++)
            {
                Give(collector, tick);
                collector.CollectTickInputs(tick);
            }
            for (int tick = ticks - KnownTicks; tick < ticks; tick++)
                Give(collector, tick);
            CollectionAssert.IsEmpty(refused);
        }

        // T19 — a game that takes inputs from very far ahead does not pay for it in memory.
        [Test]
        public void AWideFutureWindow_CostsNoMemory()
        {
            Give(Collector(new List<int>(), 20), 0);
            var collector = Collector(new List<int>(), 10_000_000);
            var command = new StopCommand(10, 0);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, command));
            Assert.Less(GC.GetAllocatedBytesForCurrentThread() - before, 16 * 1024);
        }

        // T10 — a player who takes over the id of one who left, and a collector that was reset, start with no ticks taken.
        [Test]
        public void TheTicksTaken_AreForgotten([Values(false, true)] bool reset)
        {
            var refused = new List<int>();
            var collector = Collector(refused, 20);
            Give(collector, 3);
            for (int tick = 0; tick <= 3; tick++)
                collector.CollectTickInputs(tick);
            Assert.IsFalse(Give(collector, 3));
            CollectionAssert.IsEmpty(refused, "precondition: the tick is known");

            if (reset)
            {
                collector.Reset();
                collector.CollectTickInputs(3);
            }
            else
                collector.RemovePlayer(10);
            collector.AddPlayer(10);
            Give(collector, 3);
            CollectionAssert.AreEqual(new[] { 3 }, refused);
        }

        // T11 — taking an input, and dropping one that comes again, allocate nothing once the player has sent one.
        [Test]
        public void AnInput_AllocatesNothing()
        {
            const int ticks = 200;
            var command = new StopCommand(10, 0);
            ServerInputCollector collector = null;
            // The other player's inputs are there, so the server already keeps a slot for each tick.
            void Prepare()
            {
                collector = new ServerInputCollector();
                collector.Configure(new Dictionary<int, int> { { 1, 10 }, { 2, 11 } });
                collector.AddPlayer(10);
                collector.AddPlayer(11);
                for (int tick = 0; tick <= ticks; tick++)
                    collector.TryAcceptInput(2, tick, 11, new StopCommand(11, tick));
                collector.TryAcceptInput(1, 0, 10, command);
            }
            void Take()
            {
                for (int tick = 1; tick <= ticks; tick++)
                    collector.TryAcceptInput(1, tick, 10, command);
            }
            Prepare();
            Take();
            Assert.IsTrue(collector.HasInput(ticks, 10), "precondition: the inputs are taken");
            Assert.AreEqual(0, AllocProbe.SmallestWindow(Take, Prepare), "bytes allocated by taking inputs");

            for (int tick = 0; tick <= ticks; tick++)
                collector.CollectTickInputs(tick);
            Take();
            Assert.AreEqual(0, AllocProbe.SmallestWindow(Take), "bytes allocated by dropping them when they come again");
        }

        // ── a player who leaves before the match ──

        // T15 — what a game issued for a player in the lobby does not run as the next one's, who is given the id.
        [Test]
        public void ACommandIssuedInTheLobby_DoesNotRunAsTheNextPlayers()
        {
            Open(2);
            var gone = Join(2);
            int id = gone.Id;
            gone.Engine.InputCommand(new StopCommand());
            Messages();
            Assert.IsTrue(Enumerable.Range(0, 30).Any(tick => _server.InputCollector.HasInput(tick, id)), "precondition: the server took the command");
            Leave(gone);
            Assert.AreEqual(id, Join(2).Id, "precondition: the next player is given the id");
            Join(2);
            Ready();

            RunServerTo(30);

            CollectionAssert.IsEmpty(_ran.Keys);
        }

        // T16 — nor does anything it sent the server itself, in the lobby or in the countdown, and what another player sent
        // for the same ticks does.
        [Test]
        public void TheInputsOfAPlayerWhoLeftBeforeTheMatch_DoNotRun([Values(false, true)] bool bundled, [Values(false, true)] bool countdown)
        {
            var ticks = Enumerable.Range(0, 41).ToArray();
            Open(2, countdown ? 60000 : 0);
            var gone = Join(2);
            var other = Join(2);
            int id = gone.Id;
            if (countdown)
                Ready(SessionPhase.Countdown);
            foreach (var c in new[] { gone, other })
                Assert.IsNotEmpty(bundled ? Bundle(c, ticks) : Single(c, ticks), "precondition: the server took the inputs");
            Leave(gone);
            if (countdown)
            {
                GameStartTimeField.SetValue(_server, 0L);
                Messages();
            }
            else
            {
                Assert.AreEqual(id, Join(2).Id, "precondition: the next player is given the id");
                Ready();
            }

            RunServerTo(45);

            CollectionAssert.IsEmpty(_ran.Keys.Where(k => k.player == id), "ran for the id of the one who left");
            CollectionAssert.AreEquivalent(ticks, _ran.Keys.Where(k => k.player == other.Id).Select(k => k.tick), "ran for the other");
        }

        // T17 — what a game issued in the lobby for a player who stays runs, though another leaves, and though it is past
        // what a client sends again.
        [Test]
        public void ACommandIssuedInTheLobby_RunsWhenItsPlayerStays([Values(0, 2000)] int bytes)
        {
            Open(2);
            var gone = Join(2);
            var stays = Join(2);
            stays.Engine.InputCommand(new LargeCompareBlobCommand { Blob = new byte[bytes] });
            Messages();
            Leave(gone);
            Join(2);
            Ready();

            RunServerTo(30);

            CollectionAssert.AreEqual(new[] { (stays.Id, typeof(LargeCompareBlobCommand)) }, _ran.Select(r => (r.Key.player, r.Value)));
        }

        // T18 — a late input of the next player is refused, though the server had one of the player before for that tick.
        [Test]
        public void ALateInputOfTheNextPlayer_IsRefused()
        {
            Open(2);
            var gone = Join(2);
            Single(gone, 5);
            Leave(gone);
            var next = Join(2);
            Join(2);
            Ready();
            RunServerTo(9);

            Single(next, 5);

            CollectionAssert.AreEqual(new[] { 5 }, next.Refused);
        }

        // T20 — the inputs dropped go back to the pool, and nothing else goes with them.
        [Test]
        public void TheInputsDropped_GoBackToThePool()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 }, { 2, 11 } });
            collector.AddPlayer(10);
            collector.AddPlayer(11);
            var dropped = CommandPool.Get<StopCommand>();
            var kept = CommandPool.Get<StopCommand>();
            Assert.IsTrue(collector.TryAcceptInput(1, 3, 10, dropped));
            Assert.IsTrue(collector.TryAcceptInput(2, 3, 11, kept));

            collector.ClearInputs(10);

            Assert.AreSame(dropped, CommandPool.Get<StopCommand>());
            Assert.AreNotSame(kept, CommandPool.Get<StopCommand>());
            Assert.AreEqual(2, collector.ActivePlayerCount, "the active set");
            var ran = collector.CollectTickInputs(3);
            Assert.IsInstanceOf<EmptyCommand>(ran[0]);
            Assert.AreSame(kept, ran[1]);
        }

        // ── a client and the server ──

        // One frame: the client issues a command on every tick it runs. A resend goes out when asked for and not otherwise.
        void Frame(bool resend)
        {
            _serverWire.PollEvents();
            _serverEngine.Update(Tick);
            var c = _clients[0];
            LastResendField.SetValue(c.Service, resend ? 0L : long.MaxValue / 2);
            c.Engine.Update(Tick);
        }

        void Play(int frames, int resendEvery = 0)
        {
            for (int i = 1; i <= frames; i++)
                Frame(resendEvery > 0 && i % resendEvery == 0);
        }

        Client StartClient()
        {
            Start(1);
            var c = _clients[0];
            c.Engine.OnPreTick += tick => c.Engine.InputCommand(new StopCommand());
            Play(60, 4);
            return c;
        }

        // T4 — an input lost on the way out runs on the server: the answers to the ones after it do not take it from the queue.
        [Test]
        public void ALostInput_IsSentAgain_AndRuns()
        {
            var c = StartClient();
            int lost = -1;
            _serverWire.DropIncoming = (peer, data) =>
            {
                if (lost >= 0 || data[0] != (byte)NetworkMessageType.ClientInput)
                    return false;
                lost = BitConverter.ToInt32(data, 1);
                return true;
            };
            Play(3);
            Assert.GreaterOrEqual(lost, 0, "precondition: an input was lost");
            Assert.Less(Ran, lost, "precondition: its tick has not run");
            Assert.GreaterOrEqual(c.Acks.Last(), lost - 1, "precondition: the ones before it are answered");
            Frame(true);
            Play(40);
            Assert.Greater(Ran, lost, "precondition: its tick has run");
            Assert.IsTrue(_ran.ContainsKey((c.Id, lost)), "the input that was lost ran");
        }

        // T12 — a client that hears nothing for 0.6 s sends the same inputs again and again. None of them is refused, and
        // the client does not take its inputs for late ones.
        [Test]
        public void AClientThatHearsNothingForAWhile_DoesNotRaiseItsDelay()
        {
            var c = StartClient();
            int before = c.Engine.RecommendedExtraDelay, from = Ran;
            c.Refused.Clear();
            c.Wire.Hold = true;
            Play(24, 2);
            c.Wire.Hold = false;
            Play(60, 2);
            CollectionAssert.IsEmpty(c.Refused, "refusals");
            Assert.AreEqual(before, c.Engine.RecommendedExtraDelay, "the delay");
            CollectionAssert.IsEmpty(Enumerable.Range(from, Ran - from).Where(t => !_ran.ContainsKey((c.Id, t))), "ticks without the client's input");
        }
    }
}
