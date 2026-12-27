using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.LiteNetLib;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;
using DeliveryMethod = xpTURN.Klotho.Network.DeliveryMethod;
using DisconnectReason = xpTURN.Klotho.Network.DisconnectReason;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A server-driven client keeps its unacknowledged inputs in a queue and resends all of them in one unreliable message.
    /// The queue holds what one packet of 1,000 bytes carries; an input past that goes once over the reliable channel.
    /// Inputs of ticks the server has already run leave the queue. While the client reconnects it sends no input at all, and a
    /// full-state request does not wait behind the inputs sent over the reliable channel.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class ClientInputPacketSizeTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // The packet, the bytes around a bundle and around each of its commands, and the largest message a server takes:
        // from the documentation and the wire format, not from the code under test.
        const int Packet = 1000;
        const int BundleHeader = 9;
        const int EntryHeader = 8;
        const int Limit = 16384;

        static readonly FieldInfo UnackedField = typeof(ServerDrivenClientService).GetField("_unackedInputs", Priv);
        static readonly FieldInfo LastResendField = typeof(ServerDrivenClientService).GetField("_lastResendTime", Priv);
        static readonly FieldInfo ReconnectStateField = typeof(ServerDrivenClientService).GetField("_reconnectState", Priv);

        LogCapture _log;
        WatchedTransport _wire;
        ServerDrivenClientService _client;
        readonly List<LiteNetLibTransport> _open = new List<LiteNetLibTransport>();

        [SetUp]
        public void SetUp()
        {
            Assert.IsNotNull(UnackedField, "ServerDrivenClientService._unackedInputs is missing");
            Assert.IsNotNull(LastResendField, "ServerDrivenClientService._lastResendTime is missing");
            Assert.IsNotNull(ReconnectStateField, "ServerDrivenClientService._reconnectState is missing");
            StreamPool.Clear();
            _log = new LogCapture();
            _wire = new WatchedTransport(null);
            _client = new ServerDrivenClientService();
            _client.Initialize(_wire, new CommandFactory(), _log);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var t in _open)
                t.Disconnect();
            _open.Clear();
            StreamPool.Clear();
            CommandPool.ClearAll();
        }

        // ── a client on a transport that only writes down what is sent ──

        /// <summary>
        /// Writes down every message sent and the channel it was sent over. Around another transport it passes them on, and
        /// can hold what comes in until it is let go.
        /// </summary>
        sealed class WatchedTransport : INetworkTransport
        {
            readonly INetworkTransport _inner;
            readonly Queue<(int peer, byte[] data)> _held = new Queue<(int, byte[])>();
            public readonly List<(DeliveryMethod Channel, byte[] Data)> Sent = new List<(DeliveryMethod, byte[])>();
            public bool WriteDown = true;
            public int SentCount;
            public bool Hold;

            public WatchedTransport(INetworkTransport inner)
            {
                _inner = inner;
                if (inner == null)
                    return;
                inner.OnConnected += () => OnConnected?.Invoke();
                inner.OnDisconnected += r => OnDisconnected?.Invoke(r);
                inner.OnPeerConnected += p => OnPeerConnected?.Invoke(p);
                inner.OnPeerDisconnected += p => OnPeerDisconnected?.Invoke(p);
                inner.OnDataReceived += (p, data, length) => _held.Enqueue((p, data.AsSpan(0, length).ToArray()));
            }

            public event Action<int, byte[], int> OnDataReceived;
            public event Action<int> OnPeerConnected;
            public event Action<int> OnPeerDisconnected;
            public event Action OnConnected;
            public event Action<DisconnectReason> OnDisconnected;

            public bool IsConnected => _inner?.IsConnected ?? true;
            public int LocalPeerId => _inner?.LocalPeerId ?? 0;
            public int LastDisconnectPayload => _inner?.LastDisconnectPayload ?? -1;
            public string RemoteAddress => _inner?.RemoteAddress;
            public int RemotePort => _inner?.RemotePort ?? 0;

            public bool Listen(string address, int port, int maxConnections) => _inner.Listen(address, port, maxConnections);
            public bool Connect(string address, int port) => _inner.Connect(address, port);
            public void Disconnect() => _inner?.Disconnect();
            public void DisconnectPeer(int peerId) => _inner?.DisconnectPeer(peerId);
            public void DisconnectPeer(int peerId, byte[] data) => _inner?.DisconnectPeer(peerId, data);
            public IEnumerable<int> GetConnectedPeerIds() => _inner?.GetConnectedPeerIds() ?? Array.Empty<int>();
            public void FlushSendQueue() => _inner?.FlushSendQueue();

            public void Send(int peerId, byte[] data, DeliveryMethod deliveryMethod) => Send(peerId, data, data.Length, deliveryMethod);

            public void Send(int peerId, byte[] data, int length, DeliveryMethod deliveryMethod)
            {
                SentCount++;
                if (WriteDown)
                    Sent.Add((deliveryMethod, data.AsSpan(0, length).ToArray()));
                _inner?.Send(peerId, data, length, deliveryMethod);
            }

            public void Broadcast(byte[] data, DeliveryMethod deliveryMethod) => throw new NotSupportedException();
            public void Broadcast(byte[] data, int length, DeliveryMethod deliveryMethod) => throw new NotSupportedException();

            public void PollEvents()
            {
                _inner?.PollEvents();
                while (!Hold && _held.Count > 0)
                {
                    var (peer, data) = _held.Dequeue();
                    OnDataReceived?.Invoke(peer, data, data.Length);
                }
            }

            public void Receive(byte[] data) => OnDataReceived?.Invoke(0, data, data.Length);
        }

        static byte[] Wire(INetworkMessage m) => new MessageSerializer().Serialize(m);

        static T Read<T>(byte[] data) where T : class, INetworkMessage => new MessageSerializer().Deserialize(data, data.Length) as T;

        static byte[] BytesOf(ICommand c)
        {
            var data = new byte[c.GetSerializedSize()];
            var w = new SpanWriter(data);
            c.Serialize(ref w);
            Assert.AreEqual(data.Length, w.Position, "precondition: the command writes the size it gives");
            return data;
        }

        // A command that serializes to the given number of bytes.
        static LargeCompareBlobCommand CommandOf(int bytes, int tick)
        {
            int around = BytesOf(new LargeCompareBlobCommand()).Length;
            var c = new LargeCompareBlobCommand { Tick = tick, Blob = new byte[bytes - around] };
            Array.Fill(c.Blob, (byte)(tick + 1));
            Assert.AreEqual(bytes, BytesOf(c).Length, "precondition: the command has the size asked for");
            return c;
        }

        void Send(int tick, int bytes) => _client.SendClientInput(tick, CommandOf(bytes, tick));

        // Runs the client's resend and returns the ticks of the bundle it sent, none when it sent no message.
        int[] Resend()
        {
            int before = _wire.Sent.Count;
            LastResendField.SetValue(_client, 0L);
            _client.Update();
            if (_wire.Sent.Count == before)
                return Array.Empty<int>();
            Assert.AreEqual(before + 1, _wire.Sent.Count, "a resend is one message");
            Assert.AreEqual(DeliveryMethod.Unreliable, _wire.Sent[before].Channel, "a resend is unreliable");
            return TicksOf(_wire.Sent[before].Data);
        }

        static int[] TicksOf(byte[] data)
        {
            var bundle = Read<ClientInputBundleMessage>(data);
            Assert.IsNotNull(bundle, "a bundle was sent");
            return bundle.Entries.Take(bundle.Count).Select(e => e.Tick).ToArray();
        }

        // The ticks sent one by one over a channel.
        int[] SentOver(DeliveryMethod channel) => _wire.Sent
            .Where(m => m.Channel == channel && m.Data[0] == (byte)NetworkMessageType.ClientInput)
            .Select(m => Read<ClientInputMessage>(m.Data).Tick).ToArray();

        void Verify(int tick) => _wire.Receive(Wire(new VerifiedStateMessage { Tick = tick, ConfirmedInputsData = NoCommands() }));

        void Acknowledge(int tick) => _wire.Receive(Wire(new InputAckMessage { AckedTick = tick }));

        static byte[] NoCommands()
        {
            var data = new byte[4];
            new SpanWriter(data).WriteInt32(0);
            return data;
        }

        static int[] Ticks(int from, int count) => Enumerable.Range(from, count).ToArray();

        // T1 — while the server answers nothing, no unreliable message is larger than one packet, and every input goes out
        // once on its own, over one of the two channels.
        [TestCase(20)]
        [TestCase(49)]
        [TestCase(120)]
        [TestCase(220)]
        [TestCase(500)]
        [TestCase(983)]
        [TestCase(5000)]
        public void WithoutAnAnswer_NoUnreliableMessageIsLargerThanAPacket_AndEveryInputGoesOut(int bytes)
        {
            for (int t = 0; t < 100; t++)
            {
                Send(t, bytes);
                Resend();
            }
            Assert.LessOrEqual(_wire.Sent.Where(m => m.Channel == DeliveryMethod.Unreliable).Select(m => m.Data.Length).DefaultIfEmpty().Max(), Packet);
            CollectionAssert.AreEqual(Ticks(0, 100), SentOver(DeliveryMethod.Unreliable).Concat(SentOver(DeliveryMethod.Reliable)).OrderBy(t => t));
        }

        // T2 — while the queue fits in one packet, each input and the bundle of them are the plain messages, unreliable.
        [Test]
        public void InputsThatFitOnePacket_AreSentUnreliably_AndResentTogether()
        {
            var bundle = new ClientInputBundleMessage();
            bundle.EnsureCapacity(17);
            for (int t = 0; t < 17; t++)
            {
                var data = BytesOf(CommandOf(49, t));
                Send(t, 49);
                Assert.AreEqual(t + 1, _wire.Sent.Count);
                Assert.AreEqual(DeliveryMethod.Unreliable, _wire.Sent[t].Channel);
                CollectionAssert.AreEqual(Wire(new ClientInputMessage { Tick = t, CommandData = data, CommandDataLength = data.Length }), _wire.Sent[t].Data);
                bundle.Entries[t] = new ClientInputBundleMessage.BundleEntry { Tick = t, CommandData = data, CommandDataLength = data.Length };
                bundle.Count = t + 1;
            }
            CollectionAssert.AreEqual(Ticks(0, 17), Resend());
            CollectionAssert.AreEqual(Wire(bundle), _wire.Sent[17].Data);
        }

        // T3 — the input that fills the packet to its last byte is queued; one byte more, and it goes over the reliable
        // channel and is not queued.
        [TestCase(0)]
        [TestCase(1)]
        public void AnInputIsQueued_UpToTheLastByteOfThePacket(int over)
        {
            Send(0, 200);
            Send(1, 300);
            Send(2, Packet - BundleHeader - 3 * EntryHeader - 500 + over);

            CollectionAssert.AreEqual(over == 0 ? Ticks(0, 3) : Ticks(0, 2), SentOver(DeliveryMethod.Unreliable));
            CollectionAssert.AreEqual(over == 0 ? new int[0] : new[] { 2 }, SentOver(DeliveryMethod.Reliable));
            CollectionAssert.AreEqual(over == 0 ? Ticks(0, 3) : Ticks(0, 2), Resend());
            Assert.AreEqual(over == 0 ? Packet : BundleHeader + 2 * EntryHeader + 500, _wire.Sent.Last().Data.Length);
        }

        // T4 — a command alone is queued up to 983 bytes.
        [TestCase(983, true)]
        [TestCase(984, false)]
        public void ACommandAlone_IsQueuedUpTo983Bytes(int bytes, bool queued)
        {
            Send(5, bytes);

            Assert.AreEqual(queued ? DeliveryMethod.Unreliable : DeliveryMethod.Reliable, _wire.Sent.Single().Channel);
            CollectionAssert.AreEqual(BytesOf(CommandOf(bytes, 5)), Read<ClientInputMessage>(_wire.Sent.Single().Data).CommandDataSpan.ToArray());
            CollectionAssert.AreEqual(queued ? new[] { 5 } : new int[0], Resend());
        }

        // T5 — an input sent over the reliable channel is not resent; a smaller one after it still takes the room left.
        [Test]
        public void AnInputSentReliably_IsNotResent()
        {
            for (int t = 0; t < 6; t++)
                Send(t, 220);
            CollectionAssert.AreEqual(Ticks(0, 4), Resend());
            CollectionAssert.AreEqual(Ticks(4, 2), SentOver(DeliveryMethod.Reliable));

            Send(6, 20);
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 6 }, Resend());
        }

        // T6 — an acknowledgement makes room: the next input is queued again.
        [Test]
        public void AfterAnAcknowledgement_InputsAreQueuedAgain()
        {
            for (int t = 0; t < 6; t++)
                Send(t, 220);
            Acknowledge(1);
            Send(6, 220);
            CollectionAssert.AreEqual(new[] { 2, 3, 6 }, Resend());
            Acknowledge(6);
            CollectionAssert.IsEmpty(Resend());
            Send(7, 220);
            CollectionAssert.AreEqual(new[] { 7 }, Resend());
            CollectionAssert.AreEqual(Ticks(4, 2), SentOver(DeliveryMethod.Reliable));
        }

        // T7 — a verified state names the next tick the server runs: the inputs below it are not resent, that tick's is.
        [Test]
        public void AVerifiedState_EndsTheResendOfTheTicksBelowIt()
        {
            for (int t = 10; t < 15; t++)
                Send(t, 49);
            Verify(9);
            CollectionAssert.AreEqual(Ticks(10, 5), Resend());
            Verify(12);
            CollectionAssert.AreEqual(Ticks(12, 3), Resend());
            Verify(15);
            CollectionAssert.IsEmpty(Resend());
        }

        // T8 — a full queue takes new inputs as verified states make room, without an acknowledgement; the room is there when
        // the engine hears of the state.
        [Test]
        public void AVerifiedState_MakesRoomInAFullQueue()
        {
            for (int t = 10; t < 14; t++)
                Send(t, 220);
            _client.OnVerifiedStateReceived += (tick, commands, hash) => Send(14, 220);
            Verify(12);
            CollectionAssert.IsEmpty(SentOver(DeliveryMethod.Reliable));
            CollectionAssert.AreEqual(Ticks(12, 3), Resend());
        }

        // T12 — after the queue is cleared, as a full state does, a bundle holds only what was sent since.
        [Test]
        public void AfterTheQueueIsCleared_ABundleHoldsOnlyWhatWasSentSince()
        {
            for (int t = 0; t < 6; t++)
                Send(t, 220);
            Resend();
            _client.ClearUnackedInputs();
            CollectionAssert.IsEmpty(Resend());
            Send(40, 220);
            CollectionAssert.AreEqual(new[] { 40 }, Resend());
        }

        // T13 — neither an input sent over the reliable channel nor one dropped for a verified state allocates, and each hands
        // its buffers back to the pool.
        [Test]
        public void TheReliableSendAndTheDrop_AllocateNothing_AndHandTheirBuffersBack()
        {
            var command = CommandOf(220, 0);
            var drop = (Action<int>)typeof(ServerDrivenClientService).GetMethod("DropUnackedInputsBelow", Priv).CreateDelegate(typeof(Action<int>), _client);
            _wire.WriteDown = false;
            int tick = 0;
            void Fill() { for (int i = 0; i < 4; i++) _client.SendClientInput(tick++, command); }
            Fill();
            _client.SendClientInput(tick++, command);
            drop(tick);
            int pooled = StreamPool.GetPoolCount(0);
            Assert.Greater(pooled, 3, "precondition: the queue's buffers are in the pool");

            Fill();
            int queued = StreamPool.GetPoolCount(0), sent = _wire.SentCount;
            for (int i = 0; i < 40; i++)
                _client.SendClientInput(tick++, command);
            Assert.AreEqual(sent + 40, _wire.SentCount, "precondition: the inputs were sent");
            Assert.AreEqual(4, ((ICollection)UnackedField.GetValue(_client)).Count, "precondition: none of them was queued");
            Assert.AreEqual(queued, StreamPool.GetPoolCount(0), "buffers after the reliable sends");
            drop(tick);
            Assert.AreEqual(pooled, StreamPool.GetPoolCount(0), "buffers after the drop");

            Assert.AreEqual(0, AllocProbe.SmallestWindow(() =>
            {
                for (int n = 0; n < 50; n++)
                {
                    Fill();
                    for (int i = 0; i < 10; i++)
                        _client.SendClientInput(tick++, command);
                    drop(tick);
                }
            }), "bytes allocated");
        }

        // Brings a client with three queued inputs to a state of the reconnect; the server says what the state needs.
        void ReconnectUpTo(string state)
        {
            for (int i = 0; i < 3; i++)
                Send(i, 20);
            _client.ArmInSessionReconnectForFaultInjection();
            if (state != "WaitingForTransport")
                _client.Update();
            if (state == "WaitingForFullState")
                _wire.Receive(Wire(new ReconnectAcceptMessage()));
            Assert.AreEqual(state, ReconnectStateField.GetValue(_client).ToString(), "precondition: the state of the reconnect");
        }

        // T14 — from the lost link to the full state, no input goes out over any channel, whether queued before, new, or too
        // large for the queue: the reconnect request is the only message.
        [TestCase("WaitingForTransport")]
        [TestCase("SendingRequest")]
        [TestCase("WaitingForFullState")]
        public void WhileReconnecting_NoInputGoesOut(string state)
        {
            ReconnectUpTo(state);
            _wire.Sent.RemoveAll(m => m.Data[0] == (byte)NetworkMessageType.ClientInput);
            Send(3, 20);
            Send(4, 5000);
            for (int i = 0; i < 3; i++)
            {
                LastResendField.SetValue(_client, 0L);
                _client.Update();
            }
            CollectionAssert.AreEqual(new[] { NetworkMessageType.ReconnectRequest }, _wire.Sent.Select(m => (NetworkMessageType)m.Data[0]));
            Assert.AreEqual(3, Queued, "inputs in the queue: only those from before");
        }

        // T15 — once the full state is here, inputs go out and are resent again.
        [Test]
        public void AfterTheReconnect_InputsGoOutAgain()
        {
            ReconnectUpTo("WaitingForFullState");
            Send(3, 20);
            _wire.Receive(Wire(new FullStateResponseMessage { Tick = 10, StateData = new byte[1] }));
            _client.ClearUnackedInputs();
            _wire.Sent.Clear();
            Send(12, 20);
            Send(13, 5000);
            CollectionAssert.AreEqual(new[] { 12 }, SentOver(DeliveryMethod.Unreliable));
            CollectionAssert.AreEqual(new[] { 13 }, SentOver(DeliveryMethod.Reliable));
            CollectionAssert.AreEqual(new[] { 12 }, Resend());
        }

        // T17 — a full-state request has a channel apart from the inputs that go over the reliable one.
        [Test]
        public void AFullStateRequest_GoesOverAnotherChannelThanTheInputs()
        {
            Send(0, 5000);
            _client.SendFullStateRequest(1);
            CollectionAssert.AreEqual(new[] { (DeliveryMethod.Reliable, NetworkMessageType.ClientInput), (DeliveryMethod.ReliableOrdered, NetworkMessageType.FullStateRequest) },
                _wire.Sent.Select(m => (m.Channel, (NetworkMessageType)m.Data[0])));
        }

        // ── a server and a client on LiteNetLib ──

        ServerNetworkService _server;
        KlothoEngine _serverEngine, _clientEngine;
        LiteNetLibTransport _serverTransport;
        int _inputsAtServer;
        readonly Dictionary<int, (int player, int size, byte mark)> _ran = new Dictionary<int, (int, int, byte)>();
        readonly Dictionary<int, int> _issued = new Dictionary<int, int>();
        Func<int, int> _sizeAt;

        static KlothoEngine EngineOf(IKlothoNetworkService service, TestSimulation simulation, ICommandFactory factory, IKLogger log)
        {
            var engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 25, MaxRollbackTicks = 50, UsePrediction = true, InputDelayTicks = 4, InputResendIntervalMs = 1 },
                new SessionConfig { CountdownDurationMs = 0, MinPlayers = 1 });
            engine.Initialize(simulation, service, log);
            engine.SetCommandFactory(factory);
            return engine;
        }

        void Step(float deltaTime)
        {
            _serverTransport.PollEvents();
            if (_server.Phase == SessionPhase.Playing) _serverEngine.Update(deltaTime);
            else _server.Update();
            _serverTransport.FlushSendQueue();
            if (_client.Phase == SessionPhase.Playing) _clientEngine.Update(deltaTime);
            else _client.Update();
            _wire.FlushSendQueue();
            Thread.Sleep(1);
        }

        // One tick on both sides, then waits until the server has every input the client sent for it.
        void PlayTick()
        {
            Step(0.025f);
            Until(() => _inputsAtServer >= _issued.Count, "the server has every input the client issued");
        }

        void Until(Func<bool> done, string what)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                Assert.Less(sw.ElapsedMilliseconds, 5000, what);
                _serverTransport.PollEvents();
                _wire.PollEvents();
                _wire.FlushSendQueue();
                _serverTransport.FlushSendQueue();
                Thread.Sleep(1);
            }
        }

        // The client issues a command of _sizeAt(tick) bytes on every tick once the match runs; the server's log of the
        // inputs it ran starts empty.
        void StartOverLiteNetLib(int bytes)
        {
            _ran.Clear();
            _issued.Clear();
            _inputsAtServer = 0;
            _sizeAt = t => bytes;
            var factory = new CommandFactory();
            _open.Add(_serverTransport = new LiteNetLibTransport(null));
            _server = new ServerNetworkService();
            _server.Initialize(_serverTransport, factory, _log);
            var simulation = new TestSimulation();
            simulation.OnTickCommands = (tick, commands) =>
            {
                foreach (var c in commands.OfType<LargeCompareBlobCommand>())
                    _ran[tick] = (c.PlayerId, BytesOf(c).Length, c.Blob[0]);
            };
            _serverEngine = EngineOf(_server, simulation, factory, _log);
            _server.SubscribeEngine(_serverEngine);
            _server.CreateRoom("test", 2);
            Assert.IsTrue(_server.Listen("127.0.0.1", 0, 2));
            var seen = new HashSet<int>();
            _serverTransport.OnDataReceived += (peer, data, length) =>
            {
                if (data[0] == (byte)NetworkMessageType.ClientInput && seen.Add(BitConverter.ToInt32(data, 1)))
                    _inputsAtServer++;
            };

            var inner = new LiteNetLibTransport(null);
            _open.Add(inner);
            _wire = new WatchedTransport(inner);
            _client = new ServerDrivenClientService();
            _client.Initialize(_wire, factory, _log);
            _clientEngine = EngineOf(_client, new TestSimulation(), factory, _log);
            _client.SubscribeEngine(_clientEngine);
            _client.JoinRoom("test");
            var manager = (LiteNetManager)typeof(LiteNetLibTransport).GetField("_netManager", Priv).GetValue(_serverTransport);
            _client.Connect("127.0.0.1", manager.LocalPort);

            StepUntil(() => _client.LocalPlayerId > 0 && _client.Phase == SessionPhase.Synchronized, "joined");
            _client.SetReady(true);
            StepUntil(() => _client.Phase == SessionPhase.Playing && _server.Phase == SessionPhase.Playing, "playing");
            for (int i = 0; i < 40; i++)
                Step(0.025f);
            _log.Clear();
            _wire.Sent.Clear();
            _clientEngine.OnPreTick += tick =>
            {
                var c = CommandOf(_sizeAt(tick), tick);
                _clientEngine.InputCommand(c);
                if (NotSent() == 0)
                    _issued[c.Tick] = _sizeAt(tick);
            };
        }

        void StepUntil(Func<bool> done, string what)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                Assert.Less(sw.ElapsedMilliseconds, 10000, what);
                Step(0f);
            }
        }

        int NotSent() => _log.Entries.Count(e => e.Level == KLogLevel.Error && e.Message.Contains("not sent"));

        int Queued => ((ICollection)UnackedField.GetValue(_client)).Count;

        // Every input issued so far ran on the server on its own tick, with its own bytes.
        void AssertAllRan()
        {
            int last = _issued.Keys.Max();
            _clientEngine.Stop();
            for (int i = 0; i < 200 && _serverEngine.CurrentTick <= last; i++)
            {
                _serverTransport.PollEvents();
                _serverEngine.Update(0.025f);
            }
            Assert.Greater(_serverEngine.CurrentTick, last, "precondition: the server ran past the last input");
            CollectionAssert.IsEmpty(_issued.Where(i => !_ran.TryGetValue(i.Key, out var r) || r.size != i.Value).Select(i => $"tick {i.Key}: {i.Value} bytes"), "inputs the server did not run");
        }

        // T9 — with 120-byte commands and no word from the server for 40 frames, the client goes on ticking, the server runs
        // every input, and once the answers come the queue empties.
        [Test]
        public void OverLiteNetLib_AClientThatHearsNothing_GoesOnTicking_AndEveryInputArrives()
        {
            StartOverLiteNetLib(120);
            for (int i = 0; i < 10; i++)
                PlayTick();
            int from = _clientEngine.CurrentTick;
            _wire.Hold = true;
            for (int i = 0; i < 40; i++)
                PlayTick();
            // It slows down on its own once it is past half its prediction window.
            Assert.Greater(_clientEngine.CurrentTick, from + 25, "the client goes on ticking");
            Assert.AreEqual(7, Queued, "precondition: the queue is full");
            Assert.LessOrEqual(_wire.Sent.Where(m => m.Channel == DeliveryMethod.Unreliable).Max(m => m.Data.Length), Packet);

            _wire.Hold = false;
            Until(() => Queued == 0, "the queue empties");
            AssertAllRan();
        }

        // T10 — a command of 1,500 bytes and one that just makes the largest message a server takes run on their ticks.
        [TestCase(1500)]
        [TestCase(Limit - 13)]
        public void OverLiteNetLib_ALargeInput_RunsOnItsTick(int bytes)
        {
            StartOverLiteNetLib(49);
            _sizeAt = t => t % 10 == 0 ? bytes : 49;
            for (int i = 0; i < 60; i++)
                PlayTick();
            Assert.Greater(_issued.Values.Count(b => b == bytes), 4, "precondition: large inputs were issued");
            Assert.AreEqual(0, NotSent());
            AssertAllRan();
            CollectionAssert.IsEmpty(_wire.Sent.Where(m => m.Channel == DeliveryMethod.Unreliable && m.Data.Length > Packet));
        }

        // T11 — one byte more, and it is not sent over any channel: an error is logged.
        [Test]
        public void OverLiteNetLib_AnInputPastTheServersLimit_IsNotSent()
        {
            StartOverLiteNetLib(49);
            PlayTick();
            _wire.Sent.Clear();
            _sizeAt = t => Limit - 12;
            for (int i = 0; i < 5; i++)
                Step(0.025f);
            Assert.AreEqual(1, NotSent(), "one error for the type");
            CollectionAssert.IsEmpty(SentOver(DeliveryMethod.Reliable));
            CollectionAssert.IsEmpty(_wire.Sent.Where(m => m.Data.Length > Packet));
            Assert.IsTrue(_wire.IsConnected, "the client stays connected");
        }

        // T16 — a client whose unacknowledged input makes a bundle of exactly one packet reconnects: the first message the
        // server gets on the new link is the reconnect request, and the first connection is the one that holds.
        [Test]
        public void OverLiteNetLib_AClientWithAFullPacketOfInputs_ReconnectsAtTheFirstAttempt()
        {
            StartOverLiteNetLib(20);
            for (int i = 0; i < 10; i++)
                PlayTick();
            Until(() => Queued == 0, "the queue empties");
            _sizeAt = t => 983;
            while (Queued == 0)
                _clientEngine.Update(0.025f);
            Assert.AreEqual(1, Queued, "precondition: one input makes the bundle");

            var firsts = new List<NetworkMessageType>();
            var fresh = new HashSet<int>();
            _serverTransport.OnPeerConnected += peer => fresh.Add(peer);
            _serverTransport.OnDataReceived += (peer, data, length) =>
            {
                if (fresh.Remove(peer))
                    firsts.Add((NetworkMessageType)data[0]);
            };
            int back = 0;
            _client.OnReconnected += () => back++;
            _client.ArmInSessionReconnectForFaultInjection();
            _wire.Disconnect();
            StepUntil(() => back > 0, "the client is back");
            CollectionAssert.AreEqual(new[] { NetworkMessageType.ReconnectRequest }, firsts, "the first message of each connection");
        }

        // T18 — a full-state request sent behind a backlog of large inputs reaches the server before the backlog has.
        [Test]
        public void OverLiteNetLib_AFullStateRequest_DoesNotWaitForTheInputsBeforeIt()
        {
            StartOverLiteNetLib(49);
            for (int i = 0; i < 5; i++)
                PlayTick();
            const int backlog = 60;
            int arrived = 0, before = -1;
            _serverTransport.OnDataReceived += (peer, data, length) =>
            {
                if (data[0] == (byte)NetworkMessageType.ClientInput && length > Packet)
                    arrived++;
                else if (data[0] == (byte)NetworkMessageType.FullStateRequest)
                    before = arrived;
            };
            int from = _clientEngine.CurrentTick + 10;
            for (int i = 0; i < backlog; i++)
                Send(from + i, 16000);
            _client.SendFullStateRequest(from);
            Until(() => arrived == backlog && before >= 0, "the server has the inputs and the request");
            Assert.Less(before, backlog / 2, "large inputs the server had when the request came");
        }
    }
}
