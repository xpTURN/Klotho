using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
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
    /// A prediction goes back to <see cref="CommandPool"/> once nothing holds it. A peer-to-peer peer hands it back
    /// when it leaves the pending list: reconciled with the real command, dropped by a rollback, or cleared by a full
    /// state, a late join or a spectator reset. A server-driven client and a spectator hand theirs back after the tick
    /// that ran them. The pool hands the same instances out again, and the per-tick sorts make no comparison delegate.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class PredictionPoolReturnTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo PendingField = typeof(KlothoEngine).GetField("_pendingCommands", Priv);
        static readonly FieldInfo TickCommandsField = typeof(KlothoEngine).GetField("_tickCommandsCache", Priv);
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly MethodInfo HandleFullStateMethod = typeof(KlothoEngine).GetMethod("HandleFullStateReceived", Priv);
        static readonly MethodInfo ApplyLateJoinMethod = typeof(KlothoEngine).GetMethod("ApplyP2PLateJoinFullState", Priv);
        static readonly FieldInfo ResyncStateField = typeof(KlothoEngine).GetField("_resyncState", Priv);
        static readonly FieldInfo ExpectingFullStateField = typeof(KlothoEngine).GetField("_expectingFullState", Priv);
        static readonly Type ResyncStateEnum = typeof(KlothoEngine).GetNestedType("ResyncState", BindingFlags.NonPublic);

        const int Warmup = 400;
        const int Frames = 4000;

        sealed class NullLog : IKLogger
        {
            public bool IsEnabled(KLogLevel level) => false;
            public void Log(KLogLevel level, string message, Exception exception) { }
        }

        sealed class ComparisonListener : EventListener
        {
            public volatile bool On;
            public int Comparisons;
            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "Microsoft-Windows-DotNETRuntime")
                    EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
            }
            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (!On || e.EventName == null || !e.EventName.StartsWith("GCAllocationTick")) return;
                int i = e.PayloadNames.IndexOf("TypeName");
                if (i >= 0 && e.Payload[i] is string name && name.StartsWith("System.Comparison`1[") && name.Contains("ICommand"))
                    System.Threading.Interlocked.Increment(ref Comparisons);
            }
        }

        // Tally of the predictions seen in one window: a prediction is one (peer, tick, player) slot,
        // and every instance seen in a slot goes into one reference set.
        sealed class Tally
        {
            readonly HashSet<ICommand> _distinct = new HashSet<ICommand>(ReferenceEqualityComparer.Instance);
            readonly HashSet<(object, int, int)> _slots = new HashSet<(object, int, int)>();
            public int MaxHeld;
            public int Predictions => _slots.Count;
            public int Distinct => _distinct.Count;

            public void Observe(object owner, IEnumerable<ICommand> predictions)
            {
                int held = 0;
                foreach (var c in predictions)
                {
                    _slots.Add((owner, c.Tick, c.PlayerId));
                    _distinct.Add(c);
                    held++;
                }
                MaxHeld = Math.Max(MaxHeld, held);
            }
        }

        KlothoTestHarness _h;
        readonly List<SdPeer> _sdClients = new List<SdPeer>();
        SdPeer _sdServer;
        CommandFactory _sdFactory;
        IKLogger _sdLog;

        [TearDown]
        public void TearDown()
        {
#if DEBUG
            CommandPool.SetDiagnosticLogger(null);
#endif
            _h?.Reset();
            _h = null;
            _sdClients.Clear();
            _sdServer = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── P2P ──────────────────────────────────────────────────────────────

        static void Send(KlothoEngine engine, string form, int baseSeq)
        {
            int n = 0;
            engine.OnPreTick += tick =>
            {
                if (form == "oneshot")
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = baseSeq + n++;
                    engine.InputCommand(a);
                }
                else
                {
                    var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                    c.Seq = form == "const" ? baseSeq : baseSeq + n++ / 8;
                    engine.InputCommand(c);
                }
            };
        }

        void StartP2P(int link, string form)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(new NullLog());
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            int seq = 0;
            foreach (var peer in _h.AllPeers)
                Send(peer.Engine, form, ++seq * 100000);
            _h.Guests[1].Transport.LinkLatencyFrames = link;
            for (int i = 0; i < Warmup; i++)
                _h.Tick();
        }

        // A prediction leaves the pending list for the pool, and the pool hands it out again; nothing goes back
        // twice.
        // Every command a peer sends is one-shot, so every prediction is the empty command.
        [Test]
        public void P2P_PredictionsGoBackToThePool()
        {
            const int link = 8;
            const string form = "oneshot";
            StartP2P(link, form);
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            int rollbacks = 0;
            foreach (var peer in _h.AllPeers)
                peer.Engine.OnRollbackExecuted += (a, b) => rollbacks++;
            var tally = new Tally();
            for (int f = 0; f < Frames; f++)
            {
                _h.Tick();
                foreach (var peer in _h.AllPeers)
                    tally.Observe(peer, (List<ICommand>)PendingField.GetValue(peer.Engine));
            }

            Assume.That(tally.Predictions, Is.GreaterThan(Frames), "precondition: the peers predict");
            Assume.That(rollbacks, Is.GreaterThan(0), "precondition: the peers roll back");
            Assert.That(tally.Distinct, Is.LessThanOrEqualTo(tally.Predictions / 100),
                $"the pool hands the predictions out again ({tally.Distinct} instances for {tally.Predictions} predictions)");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "no prediction goes back twice or from outside the pool");
        }

        // The per-tick sorts make no comparison delegate.
        [Test]
        public void P2P_SortsMakeNoComparisonDelegate()
        {
            StartP2P(8, "oneshot");
            using var listener = new ComparisonListener();
            listener.On = true;
            for (int f = 0; f < Frames; f++)
                _h.Tick();
            listener.On = false;
            Assert.That(listener.Comparisons, Is.EqualTo(0), "allocation samples of Comparison<ICommand>");
        }

        // ── Server-driven ────────────────────────────────────────────────────

        sealed class SdPeer
        {
            public TestTransport Transport;
            public IKlothoNetworkService NetworkService;
            public KlothoEngine Engine;
            public TestSimulation Simulation;
        }

        void CreateSdServer()
        {
            var peer = new SdPeer { Transport = new TestTransport(), Simulation = new TestSimulation() };
            var service = new ServerNetworkService();
            service.Initialize(peer.Transport, _sdFactory, _sdLog);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = false, InputDelayTicks = 1, HardToleranceMs = 200 },
                new SessionConfig { CountdownDurationMs = 0, MinPlayers = 2 });
            peer.Engine.Initialize(peer.Simulation, service, _sdLog);
            peer.Engine.SetCommandFactory(_sdFactory);
            service.SubscribeEngine(peer.Engine);
            service.CreateRoom("test", 4);
            service.Listen("localhost", 7777, 4);
            _sdServer = peer;
        }

        void AddSdClient()
        {
            var peer = new SdPeer { Transport = new TestTransport(), Simulation = new TestSimulation() };
            var service = new ServerDrivenClientService();
            service.Initialize(peer.Transport, _sdFactory, _sdLog);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = true, InputDelayTicks = 1, HardToleranceMs = 0 },
                new SessionConfig { CountdownDurationMs = 0 });
            peer.Engine.Initialize(peer.Simulation, service, _sdLog);
            peer.Engine.SetCommandFactory(_sdFactory);
            service.SubscribeEngine(peer.Engine);
            service.JoinRoom("test");
            service.Connect("localhost", 7777);
            _sdClients.Add(peer);
            SdPump();
        }

        void SdPump(int rounds = 12)
        {
            for (int i = 0; i < rounds; i++)
            {
                _sdServer.Transport.PollEvents();
                _sdServer.NetworkService.Update();
                foreach (var c in _sdClients)
                    if (c.Transport.IsConnected)
                        c.NetworkService.Update();
            }
        }

        void SdTick()
        {
            TestTransport.AdvanceFrame();
            _sdServer.Transport.PollEvents();
            _sdServer.NetworkService.Update();
            if (_sdServer.NetworkService.Phase == SessionPhase.Playing)
                _sdServer.Engine.Update(0.05f);
            foreach (var c in _sdClients)
            {
                if (!c.Transport.IsConnected) continue;
                c.NetworkService.Update();
                if (c.NetworkService.Phase == SessionPhase.Playing)
                    c.Engine.Update(0.05f);
            }
        }

        void StartSd(int link, string form)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _sdLog = new NullLog();
            _sdFactory = new CommandFactory();
            _sdClients.Clear();
            CreateSdServer();
            AddSdClient();
            AddSdClient();
            foreach (var c in _sdClients) c.NetworkService.SetReady(true);
            SdPump(); SdPump();
            Assume.That(_sdServer.NetworkService.Phase, Is.EqualTo(SessionPhase.Playing), "precondition: the match plays");
            for (int i = 0; i < 10; i++) SdTick();
            int seq = 0;
            foreach (var c in _sdClients)
            {
                var engine = c.Engine; int b = ++seq * 100000, n = 0;
                engine.OnPreTick += tick =>
                {
                    if (form == "oneshot") { var a = CommandPool.Get<ColdReconnectACommand>(); a.Seq = b + n++; engine.InputCommand(a); }
                    else { var k = CommandPool.Get<ColdReconnectContinuousCommand>(); k.Seq = b; engine.InputCommand(k); }
                };
            }
            _sdClients[1].Transport.LinkLatencyFrames = link;
            for (int i = 0; i < Warmup; i++) SdTick();
        }

        static IEnumerable<ICommand> SdPredictions(KlothoEngine engine)
        {
            var buffer = (InputBuffer)InputBufferField.GetValue(engine);
            foreach (var c in (List<ICommand>)TickCommandsField.GetValue(engine))
                if (!(c is ISystemCommand) && !ReferenceEquals(buffer.GetCommand(c.Tick, c.PlayerId), c))
                    yield return c;
        }

        // A server-driven client's predictions and gap-tick empty commands go back to the pool after the tick they
        // ran.
        // Every command a client sends is one-shot, so every prediction is the empty command.
        [TestCase(0)]
        [TestCase(8)]
        public void SD_PredictionsGoBackToThePool(int link)
        {
            const string form = "oneshot";
            StartSd(link, form);
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            var ticks0 = _sdClients.Select(c => c.Engine.CurrentTick).ToArray();
            var tally = new Tally();
            for (int f = 0; f < Frames; f++)
            {
                SdTick();
                foreach (var c in _sdClients)
                    tally.Observe(c, SdPredictions(c.Engine).ToList());
            }

            for (int i = 0; i < _sdClients.Count; i++)
                Assume.That(_sdClients[i].Engine.CurrentTick - ticks0[i], Is.GreaterThan(100), $"precondition: client {i} runs");
            Assume.That(tally.Predictions, Is.GreaterThan(Frames / 2), "precondition: the clients predict");
            Assert.That(tally.Distinct, Is.LessThanOrEqualTo(tally.Predictions / 100),
                $"the pool hands the predictions out again ({tally.Distinct} instances for {tally.Predictions} predictions)");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "no prediction goes back twice or from outside the pool");
        }

        // The server-driven sorts make no comparison delegate.
        [Test]
        public void SD_SortsMakeNoComparisonDelegate()
        {
            StartSd(0, "const");
            using var listener = new ComparisonListener();
            listener.On = true;
            for (int f = 0; f < Frames; f++) SdTick();
            listener.On = false;
            Assert.That(listener.Comparisons, Is.EqualTo(0), "allocation samples of Comparison<ICommand>");
        }

        // ── Spectator ────────────────────────────────────────────────────────

        static readonly FieldInfo SpectatorBootstrappedField = typeof(KlothoEngine).GetField("_spectatorBootstrapped", Priv);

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

        // A spectator's predicted ticks hand their predictions back after they ran.
        // Every command a peer sends is one-shot, so every prediction is the empty command.
        [Test]
        public void Spectator_PredictionsGoBackToThePool()
        {
            StartP2P(0, "oneshot");
            var spectator = new Spectator(new NullLog());
            for (int i = 0; i < 200 && !spectator.Bootstrapped; i++)
            {
                _h.Tick();
                spectator.Update();
            }
            Assume.That(spectator.Bootstrapped, "precondition: the spectator bootstrapped");
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            var tally = new Tally();
            for (int f = 0; f < Frames; f++)
            {
                _h.Tick();
                spectator.Update();
                tally.Observe(spectator, SdPredictions(spectator.Engine).ToList());
            }

            Assume.That(tally.Predictions, Is.GreaterThan(Frames / 4), "precondition: the spectator predicts");
            Assert.That(tally.Distinct, Is.LessThanOrEqualTo(tally.Predictions / 100),
                $"the pool hands the predictions out again ({tally.Distinct} instances for {tally.Predictions} predictions)");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "no prediction goes back twice or from outside the pool");
        }

        // ── A full state, a late join and a spectator reset hand the held predictions back ──

        [TestCase("resync")]
        [TestCase("latejoin")]
        [TestCase("spectatorReset")]
        public void ClearingThePendingList_HandsThePredictionsBack(string path)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(new LogCapture());
            _h.CreateHost(4);
            _h.AddGuest();
            _h.StartPlaying();
            ((TestSimulation)_h.Host.Simulation).UseDeterministicHash = true;
            _h.AdvanceAllToTick(50);

            var guest = _h.Guests[0];
            var pending = (List<ICommand>)PendingField.GetValue(guest.Engine);
            pending.Clear();
            // A command type no peer of this harness sends, with its pool stack emptied first, so the stack
            // holds only what the path hands back (the empty commands the input buffer returns can fill theirs).
            var drained = new List<ColdReconnectContinuousCommand>();
            for (int i = 0; i < 64; i++)
                drained.Add(CommandPool.Get<ColdReconnectContinuousCommand>());
            var held = new List<ICommand>();
            for (int i = 0; i < 5; i++)
            {
                var e = CommandPool.Get<ColdReconnectContinuousCommand>();
                e.PlayerId = 1;
                e.Tick = 100 + i;
                pending.Add(e);
                held.Add(e);
            }
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            const int applyTick = 60;
            byte[] state = guest.Simulation.SerializeFullState();
            long hash = guest.Simulation.GetStateHash();
            switch (path)
            {
                case "resync":
                    ResyncStateField.SetValue(guest.Engine, Enum.ToObject(ResyncStateEnum, 1));
                    HandleFullStateMethod.Invoke(guest.Engine, new object[] { applyTick, state, hash, FullStateKind.Unicast });
                    break;
                case "latejoin":
                    ExpectingFullStateField.SetValue(guest.Engine, true);
                    ApplyLateJoinMethod.Invoke(guest.Engine, new object[] { applyTick, state, hash });
                    break;
                default:
                    guest.Engine.ResetToTick(applyTick);
                    break;
            }
            Assume.That(pending.Count, Is.EqualTo(0), "precondition: the path clears the pending list");

            var rented = new List<ColdReconnectContinuousCommand>();
            for (int i = 0; i < 70; i++)
                rented.Add(CommandPool.Get<ColdReconnectContinuousCommand>());
            var handedOut = new HashSet<ICommand>(rented, ReferenceEqualityComparer.Instance);
            int back = held.Count(handedOut.Contains);
            foreach (var e in rented)
                CommandPool.Return(e);
            foreach (var e in drained)
                CommandPool.Return(e);

            Assert.That(back, Is.EqualTo(held.Count), "the pool hands out again every prediction the path cleared");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "no prediction goes back twice or from outside the pool");
        }
    }
}
