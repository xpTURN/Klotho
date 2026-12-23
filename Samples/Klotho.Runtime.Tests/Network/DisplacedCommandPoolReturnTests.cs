using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A command an overwrite displaces goes back to <see cref="CommandPool"/>: the server's input collector hands back the
    /// input a later copy replaces and the empty one it keeps out of a real input's slot, and a peer-to-peer peer hands
    /// back the unsealed empty command a late real command replaces. An instance that arrives twice stays where it is,
    /// and an empty command made with <c>new</c> is reported by the dev-build ownership check and kept out of the pool.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class DisplacedCommandPoolReturnTests
    {
        static readonly FieldInfo PoolsField = typeof(CommandPool).GetField("_pools", BindingFlags.NonPublic | BindingFlags.Static);
        static readonly FieldInfo OutstandingField = typeof(CommandPool).GetField("_outstanding", BindingFlags.NonPublic | BindingFlags.Static);
        static readonly FieldInfo LastResendField = typeof(ServerDrivenClientService).GetField("_lastResendTime", BindingFlags.NonPublic | BindingFlags.Instance);

        sealed class NullLog : IKLogger
        {
            public bool IsEnabled(KLogLevel level) => false;
            public void Log(KLogLevel level, string message, Exception exception) { }
        }

        // Counts the server's accepted inputs that overwrote one already in their slot.
        sealed class OverwriteCount : IKLogger
        {
            public int Overwrites;
            public bool IsEnabled(KLogLevel level) => true;
            public void Log(KLogLevel level, string message, Exception exception)
            {
                if (message != null && message.StartsWith("[Server][DIAG] Accept:") && message.Contains("overwrite=True"))
                    Overwrites++;
            }
        }

        sealed class SdPeer
        {
            public TestTransport Transport;
            public IKlothoNetworkService NetworkService;
            public KlothoEngine Engine;
            public TestSimulation Simulation;
        }

        readonly List<SdPeer> _sdClients = new List<SdPeer>();
        SdPeer _sdServer;
        CommandFactory _sdFactory;

        [SetUp]
        public void SetUp()
        {
            Assert.IsNotNull(PoolsField, "CommandPool._pools is missing");
            CommandPool.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
#if DEBUG
            CommandPool.SetDiagnosticLogger(null);
#endif
            _sdClients.Clear();
            _sdServer = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // Whether the pool holds this very instance, read without renting any.
        static bool InPool(ICommand command)
        {
            var pools = (IDictionary)PoolsField.GetValue(null);
            return pools.Contains(command.CommandTypeId)
                && ((Stack<ICommand>)pools[command.CommandTypeId]).Any(c => ReferenceEquals(c, command));
        }

        static T Rent<T>(int playerId, int tick) where T : CommandBase, new()
        {
            var command = CommandPool.Get<T>();
            command.PlayerId = playerId;
            command.Tick = tick;
            return command;
        }

        // A collector with one player (10) on one peer (1).
        static ServerInputCollector NewCollector()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);
            return collector;
        }

        // The dev-build ownership reports from here on; empty in a release build.
        static LogCapture WatchOwnership()
        {
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            return ownership;
        }

        // T1 — a real input over a real input: the displaced one goes back to the pool, and the arrival is collected.
        [Test]
        public void ARealInputOverARealInput_SendsTheDisplacedOneBackToThePool()
        {
            var collector = NewCollector();
            var first = Rent<StopCommand>(10, 0);
            var second = Rent<StopCommand>(10, 0);
            var ownership = WatchOwnership();

            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, first));
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, second));

            Assert.IsTrue(InPool(first), "the displaced input is in the pool");
            Assert.IsFalse(InPool(second), "the arrival is not in the pool");
            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsTrue(ReferenceEquals(commands[0], second), "the arrival is collected");
            Assert.AreEqual(0, ownership.Entries.Count, "no ownership report");
        }

        // T2 — an empty input over a real input: the empty one is kept out of the slot and goes back to the pool, and the
        // call still accepts it.
        [Test]
        public void AnEmptyInputOverARealInput_IsAcceptedAndSentBackToThePool()
        {
            var collector = NewCollector();
            var real = Rent<StopCommand>(10, 0);
            var empty = Rent<EmptyCommand>(10, 0);
            var ownership = WatchOwnership();

            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, real));
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, empty));

            Assert.IsTrue(InPool(empty), "the empty input is in the pool");
            Assert.IsFalse(InPool(real), "the real input is not in the pool");
            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsTrue(ReferenceEquals(commands[0], real), "the real input is collected");
            Assert.AreEqual(0, ownership.Entries.Count, "no ownership report");
        }

        // T3 — the same instance twice: it stays in the slot and out of the pool.
        [Test]
        public void TheSameInputInstanceTwice_StaysInItsSlot()
        {
            var collector = NewCollector();
            var input = Rent<StopCommand>(10, 0);
            var ownership = WatchOwnership();

            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, input));
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, input));

            Assert.IsFalse(InPool(input), "the input is not in the pool");
            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsTrue(ReferenceEquals(commands[0], input), "the input is collected");
            Assert.AreEqual(0, ownership.Entries.Count, "no ownership report");
        }

        // T4 — a real input over an empty input: the displaced empty one goes back to the pool.
        [Test]
        public void ARealInputOverAnEmptyInput_SendsTheDisplacedEmptyBackToThePool()
        {
            var collector = NewCollector();
            var empty = Rent<EmptyCommand>(10, 0);
            var real = Rent<StopCommand>(10, 0);
            var ownership = WatchOwnership();

            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, empty));
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, real));

            Assert.IsTrue(InPool(empty), "the displaced empty input is in the pool");
            Assert.IsFalse(InPool(real), "the real input is not in the pool");
            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsTrue(ReferenceEquals(commands[0], real), "the real input is collected");
            Assert.AreEqual(0, ownership.Entries.Count, "no ownership report");
        }

        // ── Server-driven server ──

        void CreateSdServer(IKLogger log)
        {
            var peer = new SdPeer { Transport = new TestTransport(), Simulation = new TestSimulation() };
            var service = new ServerNetworkService();
            service.Initialize(peer.Transport, _sdFactory, log);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = false, InputDelayTicks = 1, HardToleranceMs = 200 },
                new SessionConfig { CountdownDurationMs = 0, MinPlayers = 2 });
            peer.Engine.Initialize(peer.Simulation, service, log);
            peer.Engine.SetCommandFactory(_sdFactory);
            service.SubscribeEngine(peer.Engine);
            service.CreateRoom("test", 4);
            service.Listen("localhost", 7777, 4);
            _sdServer = peer;
        }

        void AddSdClient(IKLogger log)
        {
            var peer = new SdPeer { Transport = new TestTransport(), Simulation = new TestSimulation() };
            var service = new ServerDrivenClientService();
            service.Initialize(peer.Transport, _sdFactory, log);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = true, InputDelayTicks = 1, HardToleranceMs = 0 },
                new SessionConfig { CountdownDurationMs = 0 });
            peer.Engine.Initialize(peer.Simulation, service, log);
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

        // One frame: the transport's frame moves, then the server and every client update. Each client resends all its
        // unacknowledged inputs this frame: its resend stamp is set back past the resend interval.
        void SdTickResendingEveryFrame()
        {
            TestTransport.AdvanceFrame();
            _sdServer.Transport.PollEvents();
            _sdServer.NetworkService.Update();
            if (_sdServer.NetworkService.Phase == SessionPhase.Playing)
                _sdServer.Engine.Update(0.05f);
            foreach (var c in _sdClients)
            {
                if (!c.Transport.IsConnected) continue;
                LastResendField.SetValue(c.NetworkService, 0L);
                c.NetworkService.Update();
                if (c.NetworkService.Phase == SessionPhase.Playing)
                    c.Engine.Update(0.05f);
            }
        }

        // T5 — two clients on 2-frame links resend every unacknowledged input each frame, so the server's collector
        // overwrites each input with later copies before it runs its tick: the pool's dev-build ownership set does not
        // grow, and nothing goes back twice.
        [Test]
        public void TheInputsResentCopiesDisplaceOnTheServer_GoBackToThePool()
        {
#if !DEBUG
            Assert.Ignore("the pool's ownership set is dev-build-only");
#endif
            Assert.IsNotNull(LastResendField, "ServerDrivenClientService._lastResendTime is missing");
            Assert.IsNotNull(OutstandingField, "CommandPool._outstanding is missing");
            TestTransport.Reset();
            StreamPool.Clear();
            _sdFactory = new CommandFactory();
            _sdClients.Clear();
            var serverLog = new OverwriteCount();
            var clientLog = new NullLog();
            CreateSdServer(serverLog);
            AddSdClient(clientLog);
            AddSdClient(clientLog);
            foreach (var c in _sdClients) c.NetworkService.SetReady(true);
            SdPump(); SdPump();
            Assume.That(_sdServer.NetworkService.Phase, Is.EqualTo(SessionPhase.Playing), "precondition: the match plays");
            for (int i = 0; i < 10; i++) SdTickResendingEveryFrame();
            for (int i = 0; i < _sdClients.Count; i++)
            {
                var engine = _sdClients[i].Engine;
                int seq = (i + 1) * 100000;
                engine.OnPreTick += tick =>
                {
                    var input = CommandPool.Get<ColdReconnectContinuousCommand>();
                    input.Seq = seq;
                    engine.InputCommand(input);
                };
            }
            foreach (var c in _sdClients) c.Transport.LinkLatencyFrames = 2;
            for (int i = 0; i < 400; i++) SdTickResendingEveryFrame();

            var outstanding = (ICollection<ICommand>)OutstandingField.GetValue(null);
            int overwrites0 = serverLog.Overwrites;
            int outstanding0 = outstanding.Count;
            var ownership = WatchOwnership();
            for (int i = 0; i < 1000; i++) SdTickResendingEveryFrame();
            int overwrites = serverLog.Overwrites - overwrites0;
            int growth = outstanding.Count - outstanding0;
#if DEBUG
            CommandPool.SetDiagnosticLogger(null);
#endif

            Assert.That(overwrites, Is.GreaterThanOrEqualTo(1000), "precondition: the server overwrites resent inputs");
            Assert.That(growth, Is.LessThanOrEqualTo(0), $"the ownership set grew by {growth} over {overwrites} overwrites");
            Assert.AreEqual(0, ownership.Entries.Count, "no command goes back twice or from outside the pool");
        }

        // ── Peer-to-peer ──

        const int RemoteTick = 12;

        // A peer runs past a remote tick it holds an empty command for, then the remote's real command for that tick
        // arrives. Returns whether the pool held the empty one and the real one right after the arrival, and the
        // ownership reports of the arrival; afterwards checks that the real command replaced the empty one.
        static (bool emptyPooled, bool realPooled, int reports) DeliverARealCommandOverTheEmptyOneRun(EmptyCommand empty)
        {
            var h = new ReplayFidelityHarness();
            h.WithholdRemote(RemoteTick);
            h.DeliverRemote(RemoteTick, empty);
            h.AdvanceTo(RemoteTick + 3);
            Assume.That(InPool(empty), Is.False, "precondition: the peer holds the empty command it ran");

            var real = CommandPool.Get<StopCommand>();
            var ownership = WatchOwnership();
            h.DeliverRemote(RemoteTick, real);
            var result = (InPool(empty), InPool(real), ownership.Entries.Count);
#if DEBUG
            CommandPool.SetDiagnosticLogger(null);
#endif

            h.Pump(3);
            h.AdvanceTo(30);
            var replay = h.StopAndGetReplay();
            Assume.That(replay.GetCommandsForTick(RemoteTick).Any(c => c is StopCommand),
                "precondition: the real command replaced the empty one");
            return result;
        }

        // T6 — the unsealed empty command a peer ran goes back to the pool when the late real command replaces it.
        [Test]
        public void TheUnsealedEmptyCommandALateRealCommandReplaces_GoesBackToThePool()
        {
            var (emptyPooled, realPooled, reports) = DeliverARealCommandOverTheEmptyOneRun(CommandPool.Get<EmptyCommand>());

            Assert.IsTrue(emptyPooled, "the replaced empty command is in the pool");
            Assert.IsFalse(realPooled, "the real command is not in the pool");
            Assert.AreEqual(0, reports, "no ownership report");
        }

        // T7 — an empty command made with new goes through the dev-build ownership check when a late real command
        // replaces it: it is reported and kept out of the pool.
        [Test]
        public void AnEmptyCommandMadeWithNew_IsReportedWhenALateRealCommandReplacesIt_AndKeptOutOfThePool()
        {
#if !DEBUG
            Assert.Ignore("the pool's ownership check is dev-build-only");
#else
            var (emptyPooled, _, reports) = DeliverARealCommandOverTheEmptyOneRun(new EmptyCommand());

            Assert.AreEqual(1, reports, "the ownership check reports the empty command made with new");
            Assert.IsFalse(emptyPooled, "the empty command made with new is not in the pool");
#endif
        }
    }
}
