using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// Peer-to-peer verified-input batches — the catchup of a late joiner, a reconnected guest and a resynced guest,
    /// and a spectator's input. A peer takes a player's reliable command from a batch only when its sequence number
    /// is above the last one it took from that player, so a player's reliable commands that share a tick and sort
    /// against their sequence all reach it, and a peer that catches up runs each tick with the host's command list.
    /// </summary>
    [TestFixture]
    public class P2PCatchupReliableOrderTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo SpectatorBootstrappedField = typeof(KlothoEngine).GetField("_spectatorBootstrapped", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);

        // Y then X sorts against issue order by type id, Z then Y by OrderKey.
        static readonly Type X = typeof(EarlierTypeReliableCommand);
        static readonly Type Y = typeof(InboundProbeReliableCommand);
        static readonly Type Z = typeof(HigherKeyReliableCommand);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static int ReliableAt(KlothoEngine engine, int tick, int playerId)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(engine));
            return byTick.TryGetValue(tick, out var list) ? list.Count(c => c.PlayerId == playerId && c is IReliableCommand) : 0;
        }

        static string Describe(ICommand c)
            => c is IReliableCommand r ? $"{c.CommandTypeId}:{c.PlayerId}:{r.SequenceNumber}" : $"{c.CommandTypeId}:{c.PlayerId}";

        // The commands a peer runs on the tick, in the order it runs them.
        static string CommandList(KlothoEngine engine, int tick)
            => string.Join(" ", Buffer(engine).GetCommandList(tick).Select(Describe));

        static int SequenceOf(ICommand c) => ((IReliableCommand)c).SequenceNumber;

        static readonly MethodInfo PoolGet = typeof(CommandPool).GetMethod(nameof(CommandPool.Get));

        // Issued commands go back to the pool and are reused, so what a test checks later is read as it is issued.
        readonly struct Issued
        {
            public readonly int Tick;
            public readonly int Sequence;

            public Issued(ICommand c)
            {
                Tick = c.Tick;
                Sequence = SequenceOf(c);
            }
        }

        static Issued IssueOne(TestPeer peer, Type type)
        {
            ICommand made = null;
            peer.Engine.IssueOnce(() => made = (ICommand)PoolGet.MakeGenericMethod(type).Invoke(null, null));
            Assert.IsNotNull(made, "precondition: the command was issued");
            return new Issued(made);
        }

        // Two reliable commands issued in one frame share a tick.
        static (Issued First, Issued Second) IssueTwo(TestPeer peer, Type first, Type second)
        {
            var a = IssueOne(peer, first);
            var b = IssueOne(peer, second);
            Assert.AreEqual(a.Tick, b.Tick, "precondition: both commands share a tick");
            Assert.Less(a.Sequence, b.Sequence, "precondition: the first issued has the lower sequence number");
            return (a, b);
        }

        void Start(bool commandHash)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            Host.Simulation.UseDeterministicHash = commandHash;
            foreach (var g in _h.Guests)
                g.Simulation.UseDeterministicHash = commandHash;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        void AssertNoErrors()
        {
            var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), "errors: " + string.Join(" | ", errors));
        }

        // Records the tick the host serves its next full state at.
        sealed class ServedTick : IDisposable
        {
            readonly KlothoNetworkService _host;
            public int Tick = -1;

            public ServedTick(KlothoNetworkService host)
            {
                _host = host;
                _host.OnFullStateRequested += OnServed;
            }

            void OnServed(int peerId, int tick)
            {
                if (Tick < 0)
                    Tick = tick;
            }

            public void Dispose() => _host.OnFullStateRequested -= OnServed;
        }

        // Watches one tick on a receiver and on the host, frame by frame: how many of the player's reliable commands
        // each holds, and both command lists at the first frame the receiver has verified past the tick — before
        // either buffer drops it.
        sealed class TickWatch
        {
            readonly KlothoEngine _receiver;
            readonly KlothoEngine _host;
            readonly int _tick;
            readonly int _playerId;
            int _receiverHolds;
            int _hostHolds;
            int _hostHoldsAtCompare;
            string _receiverList;
            string _hostList;

            public TickWatch(KlothoEngine receiver, KlothoEngine host, int tick, int playerId)
            {
                _receiver = receiver;
                _host = host;
                _tick = tick;
                _playerId = playerId;
            }

            public void Sample()
            {
                _receiverHolds = Math.Max(_receiverHolds, ReliableAt(_receiver, _tick, _playerId));
                _hostHolds = Math.Max(_hostHolds, ReliableAt(_host, _tick, _playerId));
                if (_receiverList == null && _receiver.LastVerifiedTick > _tick)
                {
                    _receiverList = CommandList(_receiver, _tick);
                    _hostList = CommandList(_host, _tick);
                    _hostHoldsAtCompare = ReliableAt(_host, _tick, _playerId);
                }
            }

            public void AssertHoldsBoth(string receiver)
            {
                Assert.AreEqual(2, _hostHolds, "precondition: the host holds both commands");
                Assert.IsNotNull(_receiverList, $"precondition: the {receiver} verified past the tick while it was watched");
                Assert.AreEqual(2, _hostHoldsAtCompare, "precondition: the host still held both commands when the lists were taken");
                Assert.AreEqual(2, _receiverHolds, $"the {receiver} dropped one of the player's reliable commands");
                Assert.AreEqual(_hostList, _receiverList, $"the {receiver} runs the tick with a command list other than the host's");
            }
        }

        // Resyncs one guest the way its desync path does, and returns the full-state tick.
        int ResyncGuest(TestPeer guest)
        {
            int resyncTick = -1;
            Action<int> onResync = t => resyncTick = t;
            guest.Engine.OnResyncCompleted += onResync;
            RequestResyncMethod.Invoke(guest.Engine, null);
            for (int i = 0; i < 100 && resyncTick < 0; i++)
                _h.Tick();
            guest.Engine.OnResyncCompleted -= onResync;
            Assert.GreaterOrEqual(resyncTick, 0, "precondition: the resync completed");
            return resyncTick;
        }

        // ── the host's batch ──

        [TestCase(typeof(InboundProbeReliableCommand), typeof(EarlierTypeReliableCommand))]
        [TestCase(typeof(HigherKeyReliableCommand), typeof(InboundProbeReliableCommand))]
        public void TheHostsBatch_WritesAPlayersReliableCommandsInSequenceOrder(Type first, Type second)
        {
            Start(commandHash: false);
            var made = IssueTwo(G2, first, second);
            int tick = made.First.Tick;
            for (int i = 0; i < 200 && Host.Engine.LastVerifiedTick <= tick; i++)
                _h.Tick();
            Assert.Greater(Host.Engine.LastVerifiedTick, tick, "precondition: the host verified the tick");
            Assert.AreEqual(2, ReliableAt(Host.Engine, tick, G2.LocalPlayerId), "precondition: the host holds both commands");

            Assert.IsTrue(Host.Engine.TrySerializeVerifiedInputRange(tick, tick, out byte[] data, out int length));
            var written = new List<ICommand>();
            try
            {
                var reader = new SpanReader(data, 0, length);
                var factory = new CommandFactory();
                int count = reader.ReadInt32();
                for (int i = 0; i < count; i++)
                    written.Add(factory.DeserializeCommandRaw(ref reader));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(data);
            }

            var sequences = written.Where(c => c.PlayerId == G2.LocalPlayerId && c is IReliableCommand).Select(SequenceOf).ToList();
            CollectionAssert.AreEqual(new[] { made.First.Sequence, made.Second.Sequence }, sequences,
                "the batch writes the player's reliable commands out of sequence order");
            CollectionAssert.AreEquivalent(Buffer(Host.Engine).GetCommandList(tick).Select(Describe).ToList(), written.Select(Describe).ToList(),
                "the batch carries other commands than the host runs on the tick");
        }

        // ── the peers that take it ──

        [TestCase(typeof(InboundProbeReliableCommand), typeof(EarlierTypeReliableCommand))]
        [TestCase(typeof(HigherKeyReliableCommand), typeof(InboundProbeReliableCommand))]
        public void AResyncedGuest_KeepsAPlayersReliableCommandsThatSortAgainstTheirSequence_AndDoesNotDesync(Type first, Type second)
        {
            Start(commandHash: true);
            var made = IssueTwo(G2, first, second);
            int tick = made.First.Tick;
            _h.Tick();
            Assert.AreEqual(2, ReliableAt(G1.Engine, tick, G2.LocalPlayerId), "precondition: the guest took both before the resync");

            int fullStateTick = ResyncGuest(G1);
            Assert.That(fullStateTick, Is.InRange(0, tick), "precondition: the tick is inside the guest's catchup");
            var watch = new TickWatch(G1.Engine, Host.Engine, tick, G2.LocalPlayerId);
            for (int i = 0; i < 30; i++)
            {
                _h.Tick();
                watch.Sample();
            }
            for (int i = 0; i < 40; i++)
                _h.Tick();

            watch.AssertHoldsBoth("resynced guest");
            AssertNoErrors();
        }

        [Test]
        public void ALateJoiner_KeepsAPlayersReliableCommandsThatSortAgainstTheirSequence()
        {
            Start(commandHash: false);
            var made = IssueTwo(G2, Y, X);
            int tick = made.First.Tick;
            _h.Tick();
            _h.Tick();

            TestPeer late;
            TickWatch watch;
            using (var served = new ServedTick(Host.NetworkService))
            {
                late = _h.AddLateJoinGuest();
                watch = new TickWatch(late.Engine, Host.Engine, tick, G2.LocalPlayerId);
                _h.PumpMessages(20);
                watch.Sample();
                for (int i = 0; i < 200 && (late.Phase != SessionPhase.Playing || _h.IsCatchingUp(late)); i++)
                {
                    _h.Tick();
                    watch.Sample();
                }
                Assert.That(served.Tick, Is.InRange(0, tick), "precondition: the tick is inside the late joiner's catchup");
            }
            Assert.IsTrue(late.Phase == SessionPhase.Playing && !_h.IsCatchingUp(late), "precondition: late joiner active");
            for (int i = 0; i < 30; i++)
            {
                _h.Tick();
                watch.Sample();
            }

            watch.AssertHoldsBoth("late joiner");
        }

        [Test]
        public void AReconnectedGuest_KeepsAPlayersReliableCommandsThatSortAgainstTheirSequence_AndDoesNotDesync()
        {
            Start(commandHash: true);
            _h.DisconnectPeer(G1);
            for (int i = 0; i < 20; i++)
                _h.Tick();
            var made = IssueTwo(G2, Y, X);
            int tick = made.First.Tick;

            using (var served = new ServedTick(Host.NetworkService))
            {
                _h.ReconnectPeer(G1);
                Assert.That(served.Tick, Is.InRange(0, tick), "precondition: the tick is inside the guest's catchup");
            }
            var watch = new TickWatch(G1.Engine, Host.Engine, tick, G2.LocalPlayerId);
            for (int i = 0; i < 40; i++)
            {
                _h.Tick();
                watch.Sample();
            }
            for (int i = 0; i < 60; i++)
                _h.Tick();

            watch.AssertHoldsBoth("reconnected guest");
            AssertNoErrors();
        }

        // A spectator wired the way KlothoSession wires one: the engine is made once the accept brings the configs,
        // and it takes the host's confirmed input and full state through the spectator service.
        sealed class Spectator
        {
            public readonly TestTransport Transport = new TestTransport();
            public readonly SpectatorService Service = new SpectatorService();
            public readonly TestSimulation Simulation = new TestSimulation();
            public KlothoEngine Engine;

            public bool Bootstrapped => Engine != null && (bool)SpectatorBootstrappedField.GetValue(Engine);

            public Spectator(IKLogger logger)
            {
                var factory = new CommandFactory();
                Service.Initialize(Transport, factory, null, logger);
                ISimulationConfig simulationConfig = null;
                Service.OnSimulationConfigReceived += c => simulationConfig = c;
                Service.OnSessionConfigReceived += sessionConfig =>
                {
                    var engine = new KlothoEngine(simulationConfig, sessionConfig);
                    engine.Initialize(Simulation, logger);
                    engine.SetCommandFactory(factory);
                    Engine = engine;
                    Service.SetEngine(engine);
                    Service.OnSpectatorStarted += info => engine.StartSpectator(info);
                    Service.OnConfirmedInputReceived += (tick, cmd) => engine.ReceiveConfirmedCommand(cmd);
                    Service.OnTickConfirmed += tick => engine.ConfirmSpectatorTick(tick);
                    Service.OnFullStateReceived += (tick, stateData, _, _) =>
                    {
                        Simulation.RestoreFromFullState(stateData);
                        engine.ResetToTick(tick);
                    };
                };
                Service.Connect("localhost", 7777);
            }

            public void Update()
            {
                Service.Update();
                Engine?.Update(0.025f);
            }
        }

        [Test]
        public void ASpectator_KeepsAPlayersReliableCommandsThatSortAgainstTheirSequence()
        {
            Start(commandHash: false);
            var spectator = new Spectator(_log);
            for (int i = 0; i < 200 && !spectator.Bootstrapped; i++)
            {
                _h.Tick();
                spectator.Update();
            }
            Assert.IsTrue(spectator.Bootstrapped, "precondition: the spectator took the host's full state");
            for (int i = 0; i < 10; i++)
            {
                _h.Tick();
                spectator.Update();
            }

            var made = IssueTwo(G2, Y, X);
            var watch = new TickWatch(spectator.Engine, Host.Engine, made.First.Tick, G2.LocalPlayerId);
            for (int i = 0; i < 60; i++)
            {
                _h.Tick();
                spectator.Update();
                watch.Sample();
            }

            watch.AssertHoldsBoth("spectator");
        }

        // Reliable commands of three players — each player's in sequence order — reach a late joiner through its
        // catchup, and it runs each tick as the host does, the tick of its own PlayerJoinCommand included.
        [Test]
        public void ALateJoiner_RunsEachCaughtUpTickWithTheHostsCommandList()
        {
            Start(commandHash: false);
            var g1Made = IssueTwo(G1, X, Y);
            var commandTicks = new[] { g1Made.First.Tick, IssueOne(G2, Z).Tick, IssueOne(Host, Y).Tick };
            _h.Tick();

            var lists = new Dictionary<int, (string Late, string Host)>();
            int joinTick = -1;
            TestPeer late;
            int fullStateTick;
            using (var served = new ServedTick(Host.NetworkService))
            {
                late = _h.AddLateJoinGuest();
                void Sample()
                {
                    if (served.Tick < 0)
                        return;
                    for (int t = served.Tick; t <= late.Engine.LastVerifiedTick; t++)
                    {
                        if (lists.ContainsKey(t))
                            continue;
                        lists[t] = (CommandList(late.Engine, t), CommandList(Host.Engine, t));
                        if (Buffer(Host.Engine).GetCommandList(t).Any(c => c is PlayerJoinCommand))
                            joinTick = t;
                    }
                }
                _h.PumpMessages(20);
                Sample();
                for (int i = 0; i < 200 && (late.Phase != SessionPhase.Playing || _h.IsCatchingUp(late)); i++)
                {
                    _h.Tick();
                    Sample();
                }
                for (int i = 0; i < 30; i++)
                {
                    _h.Tick();
                    Sample();
                }
                fullStateTick = served.Tick;
            }

            foreach (int t in commandTicks)
                Assert.IsTrue(lists.ContainsKey(t), $"precondition: tick {t} of a reliable command was compared (full state at {fullStateTick})");
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the tick of the late joiner's PlayerJoinCommand was caught up");
            foreach (var kv in lists.OrderBy(kv => kv.Key))
                Assert.AreEqual(kv.Value.Host, kv.Value.Late, $"tick {kv.Key}: the late joiner runs a command list other than the host's");
        }
    }
}
