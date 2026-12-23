using System;
using System.Collections;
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
    /// A server-driven client hands back to <see cref="CommandPool"/> the local command a verified batch overwrites: the
    /// pool hands the commands a game rents out again, and a command made with <c>new</c> is reported by the dev-build
    /// ownership check and kept out of the pool.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class SdLocalCommandPoolReturnTests
    {
        static readonly FieldInfo PoolsField = typeof(CommandPool).GetField("_pools", BindingFlags.NonPublic | BindingFlags.Static);

        const int Warmup = 400;
        const int Frames = 4000;

        sealed class NullLog : IKLogger
        {
            public bool IsEnabled(KLogLevel level) => false;
            public void Log(KLogLevel level, string message, Exception exception) { }
        }

        sealed class SdPeer
        {
            public TestTransport Transport;
            public IKlothoNetworkService NetworkService;
            public KlothoEngine Engine;
            public TestSimulation Simulation;
        }

        // The commands one client issued in the window, and every instance among them.
        sealed class Sent
        {
            public int Count;
            public readonly HashSet<ICommand> Distinct = new HashSet<ICommand>(ReferenceEqualityComparer.Instance);
        }

        readonly List<SdPeer> _sdClients = new List<SdPeer>();
        SdPeer _sdServer;
        CommandFactory _sdFactory;
        IKLogger _sdLog;
        bool _window;

        [SetUp]
        public void RequireReflectedMembers()
        {
            Assert.IsNotNull(PoolsField, "CommandPool._pools is missing");
        }

        [TearDown]
        public void TearDown()
        {
#if DEBUG
            CommandPool.SetDiagnosticLogger(null);
#endif
            _sdClients.Clear();
            _sdServer = null;
            _window = false;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // The instances the pool holds for one command type, read without renting any.
        static List<ICommand> Pooled(int commandTypeId)
        {
            var pools = (IDictionary)PoolsField.GetValue(null);
            return pools.Contains(commandTypeId) ? ((Stack<ICommand>)pools[commandTypeId]).ToList() : new List<ICommand>();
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

        // One frame: the transport's frame moves (a link's held messages go out on theirs), then the server and every
        // client update.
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

        // The server and two clients, the second on a `link`-frame link; every client issues one command a tick in
        // `form`: "const" and "oneshot" rent theirs from the pool as a game does, "new" makes each with new.
        Sent[] StartSd(int link, string form)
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
            var sent = new[] { new Sent(), new Sent() };
            for (int i = 0; i < _sdClients.Count; i++)
            {
                var engine = _sdClients[i].Engine;
                var mine = sent[i];
                int b = (i + 1) * 100000, n = 0;
                engine.OnPreTick += tick =>
                {
                    ICommand c;
                    if (form == "oneshot") { var a = CommandPool.Get<ColdReconnectACommand>(); a.Seq = b + n++; c = a; }
                    else if (form == "new") c = new ColdReconnectContinuousCommand { Seq = b };
                    else { var k = CommandPool.Get<ColdReconnectContinuousCommand>(); k.Seq = b; c = k; }
                    if (_window) { mine.Count++; mine.Distinct.Add(c); }
                    engine.InputCommand(c);
                };
            }
            _sdClients[1].Transport.LinkLatencyFrames = link;
            for (int i = 0; i < Warmup; i++) SdTick();
            return sent;
        }

        // Runs the window and checks that every client ran through it.
        void RunTheWindow()
        {
            var ticks0 = _sdClients.Select(c => c.Engine.CurrentTick).ToArray();
            _window = true;
            for (int f = 0; f < Frames; f++) SdTick();
            _window = false;
            for (int i = 0; i < _sdClients.Count; i++)
                Assume.That(_sdClients[i].Engine.CurrentTick - ticks0[i], Is.GreaterThan(Frames / 2), $"precondition: client {i} runs");
        }

        // T4 — every client rents its commands from the pool, and a verified batch overwrites each: the pool hands them
        // out again, so a client sees a few instances, not one a command; nothing goes back twice.
        [Test]
        public void TheCommandsAVerifiedBatchOverwrites_GoBackToThePool(
            [Values(0, 8)] int link,
            [Values("const", "oneshot")] string form)
        {
            var sent = StartSd(link, form);
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            RunTheWindow();

            for (int i = 0; i < sent.Length; i++)
            {
                Assume.That(sent[i].Count, Is.GreaterThanOrEqualTo(Frames / 2), $"precondition: client {i} issues");
                Assert.That(sent[i].Distinct.Count, Is.LessThanOrEqualTo(sent[i].Count / 10),
                    $"client {i}: the pool hands the commands out again ({sent[i].Distinct.Count} instances for {sent[i].Count} commands)");
            }
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "no command goes back twice or from outside the pool");
        }

        // T5 — a command made with new goes through the dev-build ownership check when a verified batch overwrites it: it
        // is reported and kept out of the pool.
        [Test]
        public void ACommandMadeWithNew_IsReportedWhenAVerifiedBatchOverwritesIt_AndKeptOutOfThePool()
        {
#if !DEBUG
            Assert.Ignore("the pool's ownership check is dev-build-only");
#else
            var sent = StartSd(0, "new");
            var ownership = new LogCapture();
            CommandPool.SetDiagnosticLogger(ownership);
            RunTheWindow();
            CommandPool.SetDiagnosticLogger(null);

            int issued = sent.Sum(s => s.Count);
            Assume.That(issued, Is.GreaterThanOrEqualTo(Frames), "precondition: the clients issue");
            Assert.That(ownership.Entries.Count, Is.GreaterThanOrEqualTo(issued * 9 / 10),
                $"the ownership check reported {ownership.Entries.Count} of {issued} commands made with new");
            var made = new HashSet<ICommand>(sent.SelectMany(s => s.Distinct), ReferenceEqualityComparer.Instance);
            Assert.IsFalse(Pooled(ColdReconnectContinuousCommand.TYPE_ID).Any(made.Contains), "a command made with new is in the pool");
#endif
        }
    }
}
