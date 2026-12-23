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
    // A delay a ServerDriven client reported, and the server pushed, comes down ReactiveStep at a time once
    // ReactiveDeEscalateStableTicks server ticks pass with no new report from that client. The first raise within 400
    // server ticks of a step down doubles that client's next interval, up to eight stable intervals; a first raise later
    // than that puts it back. A raise is a report above the delay the server last pushed to that client, so a client
    // reporting back a push raises nothing.
    [TestFixture, NonParallelizable]
    public class SdReportComesDownTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly Type S = typeof(ServerNetworkService);
        static FieldInfo F(string n) => S.GetField(n, Priv);
        static readonly MethodInfo HandleData = S.GetMethod("HandleDataReceived", Priv);
        static readonly MessageSerializer Ser = new MessageSerializer();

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

        readonly List<SdPeer> _clients = new List<SdPeer>();
        SdPeer _server;
        CommandFactory _factory;
        LogCapture _log;
        ServerNetworkService Srv => (ServerNetworkService)_server.NetworkService;

        // The server clock stands still: a ping goes out only when a test sends one, and an honest pong for it
        // is a 0 ms round trip.
        long _clock;
        int _dropReportsFrom = -1;

        [TearDown]
        public void TearDown()
        {
            _clients.Clear();
            _server = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void CreateServer(int rttSanityMaxMs)
        {
            var peer = new SdPeer { Transport = new TestTransport(), Simulation = new TestSimulation() };
            var service = new ServerNetworkService();
            service.Initialize(peer.Transport, _factory, _log);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = false, InputDelayTicks = 1, HardToleranceMs = 200 },
                new SessionConfig { CountdownDurationMs = 0, MinPlayers = 2, RttSanityMaxMs = rttSanityMaxMs });
            peer.Engine.Initialize(peer.Simulation, service, _log);
            peer.Engine.SetCommandFactory(_factory);
            service.SubscribeEngine(peer.Engine);
            service.CreateRoom("test", 4);
            service.Listen("localhost", 7777, 4);
            _server = peer;
        }

        void AddClient()
        {
            var peer = new SdPeer { Transport = new TestTransport(), Simulation = new TestSimulation() };
            var service = new ServerDrivenClientService();
            var log = new NullLog();
            service.Initialize(peer.Transport, _factory, log);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = true, InputDelayTicks = 1, HardToleranceMs = 0 },
                new SessionConfig { CountdownDurationMs = 0 });
            peer.Engine.Initialize(peer.Simulation, service, log);
            peer.Engine.SetCommandFactory(_factory);
            service.SubscribeEngine(peer.Engine);
            service.JoinRoom("test");
            service.Connect("localhost", 7777);
            _clients.Add(peer);
            Pump();
        }

        void Pump(int rounds = 12)
        {
            for (int i = 0; i < rounds; i++)
            {
                _server.Transport.PollEvents();
                _server.NetworkService.Update();
                foreach (var c in _clients)
                    if (c.Transport.IsConnected)
                        c.NetworkService.Update();
            }
        }

        void Tick()
        {
            TestTransport.AdvanceFrame();
            _server.Transport.PollEvents();
            _server.NetworkService.Update();
            if (_server.NetworkService.Phase == SessionPhase.Playing)
                _server.Engine.Update(0.05f);
            foreach (var c in _clients)
            {
                if (!c.Transport.IsConnected) continue;
                c.NetworkService.Update();
                if (c.NetworkService.Phase == SessionPhase.Playing)
                    c.Engine.Update(0.05f);
            }
        }

        void Start(int rttSanityMaxMs = 240)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _factory = new CommandFactory();
            _clients.Clear();
            _dropReportsFrom = -1;
            CreateServer(rttSanityMaxMs);
            AddClient();
            AddClient();
            foreach (var c in _clients) c.NetworkService.SetReady(true);
            Pump(); Pump();
            Assume.That(_server.NetworkService.Phase, Is.EqualTo(SessionPhase.Playing), "precondition: the match plays");
            _clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Srv.SetNowProviderForTest(() => _clock);
            _server.Transport.DropIncoming = (from, data) =>
                from == _dropReportsFrom && Ser.Deserialize(data) is ReactiveExtraDelayReportMessage;
            for (int i = 0; i < 10; i++) Tick();
            ((IDictionary)F("_rttSmoothers").GetValue(Srv)).Clear();
        }

        int[] Peers() => Srv.PeerToPlayerMap.Keys.OrderBy(k => k).ToArray();
        int ServerTick => _server.Engine.CurrentTick;

        KlothoEngine ClientOf(int peer)
        {
            int player = Srv.PeerToPlayerMap[peer];
            return _clients.First(c => c.NetworkService.LocalPlayerId == player).Engine;
        }

        void Deliver(int peer, NetworkMessageBase msg)
        {
            byte[] data;
            int length;
            using (var serialized = Ser.SerializePooled(msg))
            {
                length = serialized.Length;
                data = new byte[length];
                Buffer.BlockCopy(serialized.Data, 0, data, 0, length);
            }
            HandleData.Invoke(Srv, new object[] { peer, data, length });
        }

        void Report(int peer, int value)
        {
            ClearPushInterval();
            Deliver(peer, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = value });
        }

        void ClearPushInterval() => ((IDictionary)F("_lastPushTimeMs").GetValue(Srv)).Clear();

        // The server sends a ping and takes the peer's pong for it, `rttMs` after the send: the server decides a push.
        void Evaluate(int peer, long rttMs = 0)
        {
            ClearPushInterval();
            F("_lastPingTime").SetValue(Srv, 0L);
            Srv.Update();
            int sequence = (int)F("_pingSequence").GetValue(Srv);
            long nonce = ((PingMessage)F("_pingMessageCache").GetValue(Srv)).Timestamp;
            var times = (long[])F("_sentPingTimes").GetValue(Srv);
            times[sequence % times.Length] -= rttMs;
            Deliver(peer, new PongMessage { Sequence = sequence, Timestamp = nonce });
        }

        void TickTo(int serverTick)
        {
            for (int guard = 0; ServerTick < serverTick && guard < 10000; guard++) Tick();
            Assume.That(ServerTick, Is.EqualTo(serverTick), "precondition: the server reached the tick");
        }

        // The peer at `value` from server tick `raisedAt`: the server keeps its push one server tick short of `interval`
        // and pushes a step down at it.
        void AssertStepsDownAfter(int peer, int raisedAt, int interval, int value, string what)
        {
            int pushes = Pushes(peer).Count;
            TickTo(raisedAt + interval - 1);
            Evaluate(peer);
            Assert.AreEqual(pushes, Pushes(peer).Count, $"{what}: pushes one server tick short of {interval}");
            TickTo(raisedAt + interval);
            Evaluate(peer);
            Assert.AreEqual(pushes + 1, Pushes(peer).Count, $"{what}: pushes at {interval}");
            Assert.AreEqual(value - 4, Pushes(peer).Last(), $"{what}: the push at {interval}");
        }

        // A peer whose reports the server drops, with a smoother of 0 ms round trips, and no push logged yet.
        int StartWithAMutedPeer()
        {
            Start();
            int peer = Peers()[0];
            _dropReportsFrom = peer;
            for (int i = 0; i < 3; i++) Evaluate(peer);
            _log.Clear();
            return peer;
        }

        List<int> Pushes(int peer)
        {
            var list = new List<int>();
            string key = $"\"peerId\":{peer},\"tag\":\"DynamicDelayPush\"";
            foreach (var e in _log.Entries)
            {
                if (e.Level != KLogLevel.Information || !e.Message.Contains(key)) continue;
                int i = e.Message.IndexOf("\"newDelay\":", StringComparison.Ordinal) + 11;
                int j = e.Message.IndexOf(',', i);
                list.Add(int.Parse(e.Message.Substring(i, j - i)));
            }
            return list;
        }

        // A reported delay the server pushed comes down ReactiveStep (4) once ReactiveDeEscalateStableTicks (160)
        // server ticks pass with no new report, a step at a time, and stops where the next step would move the push by
        // less than the down threshold (RTT 0 → 2 against 4).
        [Test]
        public void AReportedDelay_ComesDownAStepAfterTheStableInterval()
        {
            Start();
            int peer = Peers()[0];
            _dropReportsFrom = peer;
            for (int i = 0; i < 3; i++) Evaluate(peer);
            _log.Clear();
            Report(peer, 12);
            int t0 = ServerTick;
            CollectionAssert.AreEqual(new[] { 12 }, Pushes(peer), "the report is pushed");
            TickTo(t0 + 159);
            Evaluate(peer);
            CollectionAssert.AreEqual(new[] { 12 }, Pushes(peer), "pushes 159 ticks after the report");
            TickTo(t0 + 160);
            Evaluate(peer);
            CollectionAssert.AreEqual(new[] { 12, 8 }, Pushes(peer), "pushes 160 ticks after the report");
            TickTo(t0 + 320);
            Evaluate(peer);
            CollectionAssert.AreEqual(new[] { 12, 8, 4 }, Pushes(peer), "pushes 320 ticks after the report");
            TickTo(t0 + 480);
            Evaluate(peer);
            CollectionAssert.AreEqual(new[] { 12, 8, 4 }, Pushes(peer), "pushes 480 ticks after the report");
            Assert.AreEqual(4, ClientOf(peer).RecommendedExtraDelay, "the client's delay");
        }

        // A delay a high RTT pushed, which the client reports back, comes down while the RTT stays high: when the RTT
        // falls, the push falls to what is left of it, not to the delay the high RTT gave, and then to the RTT's.
        [Test]
        public void AnEchoedHighRttDelay_ComesDownWhenTheRttFalls()
        {
            Start(rttSanityMaxMs: 1000);
            int peer = Peers()[0];
            _log.Clear();
            for (int i = 0; i < 3; i++) Evaluate(peer, rttMs: 1000);
            CollectionAssert.AreEqual(new[] { 22 }, Pushes(peer), "the high RTT's push (1,000 ms → 20 ticks + safety 2)");
            for (int i = 0; i < 5; i++) Tick();
            Assume.That(ClientOf(peer).RecommendedExtraDelay, Is.EqualTo(22), "precondition: the client applied the push");
            for (int k = 0; k < 26; k++)
            {
                for (int i = 0; i < 20; i++) Tick();
                Evaluate(peer, rttMs: 1000);
            }
            CollectionAssert.AreEqual(new[] { 22 }, Pushes(peer), "pushes while the RTT stays high");
            for (int i = 0; i < 3; i++) Evaluate(peer);
            var pushes = Pushes(peer);
            Assert.AreEqual(2, pushes.Count, "a push once the RTT falls");
            Assert.That(pushes[1], Is.LessThanOrEqualTo(10), "the push once the RTT falls (three steps of 4 below 22)");
            for (int k = 0; k < 20; k++)
            {
                for (int i = 0; i < 20; i++) Tick();
                Evaluate(peer);
            }
            for (int i = 0; i < 5; i++) Tick();
            Assert.AreEqual(2, Pushes(peer).Last(), "the last push");
            Assert.AreEqual(2, ClientOf(peer).RecommendedExtraDelay, "the client's delay");
        }

        // A new raise is pushed at once and restarts the stable interval.
        [Test]
        public void ANewRaise_RestartsTheStableInterval()
        {
            Start();
            int peer = Peers()[0];
            _dropReportsFrom = peer;
            for (int i = 0; i < 3; i++) Evaluate(peer);
            _log.Clear();
            Report(peer, 12);
            int t0 = ServerTick;
            TickTo(t0 + 100);
            Report(peer, 16);
            int t1 = ServerTick;
            CollectionAssert.AreEqual(new[] { 12, 16 }, Pushes(peer), "the raise is pushed at once");
            TickTo(t1 + 159);
            Evaluate(peer);
            CollectionAssert.AreEqual(new[] { 12, 16 }, Pushes(peer), "pushes 159 ticks after the raise");
            TickTo(t1 + 160);
            Evaluate(peer);
            CollectionAssert.AreEqual(new[] { 12, 16, 12 }, Pushes(peer), "pushes 160 ticks after the raise");
        }

        // T43 — the first raise ten server ticks after each step down doubles the peer's next interval: 160, 320, 640, 1,280
        // and 1,280 again, the most; a raise 401 server ticks after a step down puts it back at 160.
        [Test]
        public void ARaiseSoonAfterAStepDown_DoublesTheNextInterval_UpToEightTimes()
        {
            int peer = StartWithAMutedPeer();
            Report(peer, 12);
            AssertStepsDownAfter(peer, ServerTick, 160, 12, "the first raise");
            foreach (int interval in new[] { 320, 640, 1280, 1280 })
            {
                TickTo(ServerTick + 10);
                Report(peer, 12);
                AssertStepsDownAfter(peer, ServerTick, interval, 12, $"a raise soon after a step down ({interval})");
            }
            TickTo(ServerTick + 401);
            Report(peer, 12);
            AssertStepsDownAfter(peer, ServerTick, 160, 12, "a raise long after a step down");
        }

        // T43b — only the first raise after a step down sets the next interval: the peer reports 12 ten server ticks after a
        // step down and 16 ten server ticks after that; the server steps 16 down 320 server ticks after the second raise.
        [Test]
        public void OnlyTheFirstRaiseAfterAStepDown_SetsTheNextInterval()
        {
            int peer = StartWithAMutedPeer();
            Report(peer, 12);
            AssertStepsDownAfter(peer, ServerTick, 160, 12, "precondition: the first raise");
            TickTo(ServerTick + 10);
            Report(peer, 12);
            TickTo(ServerTick + 10);
            Report(peer, 16);
            AssertStepsDownAfter(peer, ServerTick, 320, 16, "the second raise");
        }

        // T43c — a peer that leaves takes its decay interval with it, and so does a match that ends.
        [Test]
        public void ALeavingPeer_TakesItsDecayInterval()
        {
            int peer = StartWithAMutedPeer();
            var decaysField = F("_reportDecays");
            Assert.IsNotNull(decaysField, "_reportDecays is missing");
            var decays = (IDictionary)decaysField.GetValue(Srv);
            Report(peer, 12);
            AssertStepsDownAfter(peer, ServerTick, 160, 12, "precondition: the first raise");
            Assume.That(decays.Contains(peer), "precondition: the peer's decay interval");
            int other = Peers()[1];
            decays[other] = (320, -1);
            _server.Transport.DisconnectPeer(peer);
            Assert.IsFalse(decays.Contains(peer), "the leaving peer's decay interval");
            Assume.That(decays.Contains(other), "precondition: the staying peer's decay interval");
            Srv.LeaveRoom();
            Assert.AreEqual(0, decays.Count, "decay intervals after the server leaves the room");
        }

        // `ticks` server ticks with an evaluation every 20, the peer's round trip `rttMs`.
        void RunFor(int peer, int ticks, long rttMs)
        {
            int end = ServerTick + ticks;
            while (ServerTick < end)
            {
                Evaluate(peer, rttMs);
                for (int i = 0; i < 20; i++) Tick();
            }
        }

        int LastPushed(int peer)
        {
            var pushed = (IDictionary)F("_lastPushedExtraDelay").GetValue(Srv);
            return pushed.Contains(peer) ? (int)pushed[peer] : -1;
        }

        int DecayIntervalOf(int peer)
        {
            var decays = (IDictionary)F("_reportDecays").GetValue(Srv);
            return decays.Contains(peer) ? (((int Interval, int DecayTick))decays[peer]).Interval : 160;
        }

        // T48 — a client's round trip falls in two steps, 940 ms → 440 → 40 (pushes of 21, 11 and 3), with the client
        // reporting back what the server pushes: its report of the middle push down (11) raises nothing, so its decay
        // interval stays 160 and the server pushes 3 within two intervals of the last fall.
        [Test]
        public void ARoundTripFallingInTwoSteps_TheReportOfTheMiddlePushRaisesNothing()
        {
            Start(rttSanityMaxMs: 1000);
            int peer = Peers()[0];
            RunFor(peer, 960, 940);
            Assume.That(LastPushed(peer), Is.EqualTo(21), "precondition: the push for 940 ms");
            RunFor(peer, 100, 440);
            Assume.That(LastPushed(peer), Is.EqualTo(11), "precondition: the push for 440 ms");
            int fell = ServerTick, at3 = -1;
            while (at3 < 0 && ServerTick < fell + 3000)
            {
                Evaluate(peer, 40);
                if (LastPushed(peer) == 3)
                    at3 = ServerTick - fell;
                else
                    for (int i = 0; i < 20; i++) Tick();
            }
            Assert.That(at3, Is.InRange(0, 320), "server ticks after the last fall until the server pushes 3");
            Assert.AreEqual(160, DecayIntervalOf(peer), "the client's decay interval");
        }

        // T48b — a client's own round trip spikes to 440 ms for 80 server ticks and calms to 40 for 320, five times, with
        // the client reporting back what the server pushes: its report of each push up raises nothing, so its decay
        // interval stays 160, and the server pushes 3 at its first evaluation after the last calm.
        [Test]
        public void AClientsOwnRepeatedSpikes_TheReportsOfThePushesRaiseNothing()
        {
            Start(rttSanityMaxMs: 1000);
            int peer = Peers()[0];
            RunFor(peer, 100, 40);
            for (int k = 1; k <= 5; k++)
            {
                RunFor(peer, 80, 440);
                Assume.That(LastPushed(peer), Is.EqualTo(11), $"precondition: the push in spike {k}");
                RunFor(peer, 320, 40);
                Assert.AreEqual(160, DecayIntervalOf(peer), $"the client's decay interval at the end of calm {k}");
            }
            Evaluate(peer, 40);
            Assert.AreEqual(3, LastPushed(peer), "the push at the first evaluation after the last calm");
        }
    }
}
