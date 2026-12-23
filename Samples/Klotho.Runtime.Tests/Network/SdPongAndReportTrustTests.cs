using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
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
    [TestFixture, NonParallelizable]
    public class SdPongAndReportTrustTests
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
        IKLogger _clientLog;
        ServerNetworkService Srv => (ServerNetworkService)_server.NetworkService;

        [TearDown]
        public void TearDown()
        {
            ServerNetworkService.RttMetricsEnabled = false;
            _clients.Clear();
            _server = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void CreateServer()
        {
            var peer = new SdPeer { Transport = new TestTransport(), Simulation = new TestSimulation() };
            var service = new ServerNetworkService();
            service.Initialize(peer.Transport, _factory, _log);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = false, InputDelayTicks = 1, HardToleranceMs = 200 },
                new SessionConfig { CountdownDurationMs = 0, MinPlayers = 2 });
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
            service.Initialize(peer.Transport, _factory, _clientLog);
            peer.NetworkService = service;
            peer.Engine = new KlothoEngine(
                new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = true, InputDelayTicks = 1, HardToleranceMs = 0 },
                new SessionConfig { CountdownDurationMs = 0 });
            peer.Engine.Initialize(peer.Simulation, service, _clientLog);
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

        void Start(bool commands = false, int link = 0, int warm = 10, IKLogger clientLog = null)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _clientLog = clientLog ?? new NullLog();
            _factory = new CommandFactory();
            _clients.Clear();
            CreateServer();
            AddClient();
            AddClient();
            foreach (var c in _clients) c.NetworkService.SetReady(true);
            Pump(); Pump();
            Assume.That(_server.NetworkService.Phase, Is.EqualTo(SessionPhase.Playing), "precondition: the match plays");
            if (commands)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    var engine = _clients[i].Engine;
                    int b = (i + 1) * 100000;
                    engine.OnPreTick += tick =>
                    {
                        var k = CommandPool.Get<ColdReconnectContinuousCommand>();
                        k.Seq = b;
                        engine.InputCommand(k);
                    };
                }
            }
            _clients[1].Transport.LinkLatencyFrames = link;
            for (int i = 0; i < warm; i++) Tick();
        }

        int[] Peers() => Srv.PeerToPlayerMap.Keys.OrderBy(k => k).ToArray();
        int PlayerOf(int peer) => Srv.PeerToPlayerMap[peer];
        static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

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

        int Ping()
        {
            F("_lastPingTime").SetValue(Srv, 0L);
            Srv.Update();
            return (int)F("_pingSequence").GetValue(Srv);
        }

        long LastPingTimestamp => ((PingMessage)F("_pingMessageCache").GetValue(Srv)).Timestamp;
        void ClearPushInterval() => ((IDictionary)F("_lastPushTimeMs").GetValue(Srv)).Clear();
        IDictionary Smoothers => (IDictionary)F("_rttSmoothers").GetValue(Srv);
        IDictionary LastPushed => (IDictionary)F("_lastPushedExtraDelay").GetValue(Srv);
        IDictionary Reported => (IDictionary)F("_reportedEffective").GetValue(Srv);

        int SampleCount(int player)
        {
            var s = Smoothers[player];
            return s == null ? 0 : (int)s.GetType().GetProperty("SampleCount").GetValue(s);
        }

        string Smoothed(int player) => Srv.TryGetSmoothedRtt(player, out int r) ? r.ToString() : "none";

        int PlayerPing(int player)
        {
            foreach (var p in Srv.Players) if (p.PlayerId == player) return p.Ping;
            return int.MinValue;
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

        int Count(KLogLevel level, string sub)
        {
            int n = 0;
            foreach (var e in _log.Entries) if (e.Level == level && e.Message.Contains(sub)) n++;
            return n;
        }

        // Three honest pongs (each echoing its ping's timestamp at once): the smoother can now decide pushes.
        void FillSmoother(int peer)
        {
            for (int i = 0; i < 3; i++)
            {
                int seq = Ping();
                Deliver(peer, new PongMessage { Sequence = seq, Timestamp = LastPingTimestamp });
            }
            Assume.That(SampleCount(PlayerOf(peer)), Is.GreaterThanOrEqualTo(3), "precondition: the smoother decides pushes");
        }

        // Each forged case starts from no samples, no reports, the seeded push baseline and a clear push interval.
        void ResetPushState(int peer, int seed)
        {
            Smoothers.Clear();
            Reported.Clear();
            ClearPushInterval();
            LastPushed[peer] = seed;
            _log.Clear();
        }


        int SeedOf(int peer) => (int)LastPushed[peer];

        // The server's record of when it sent ping `sequence` moves `ms` back (a server without the record measures from
        // the timestamp the pong echoes).
        void AgePing(int sequence, long ms)
        {
            var f = F("_sentPingTimes");
            if (f == null) return;
            var times = (long[])f.GetValue(Srv);
            times[sequence % times.Length] -= ms;
        }

        // An honest pong: the sequence and the timestamp of the ping the server sent last.
        PongMessage Echo(int sequence) => new PongMessage { Sequence = sequence, Timestamp = LastPingTimestamp };

        int Absorbs(int peer)
        {
            string key = $"\"dir\":\"absorb\",\"peerId\":{peer},";
            return _log.Entries.Count(e => e.Level == KLogLevel.Information && e.Message.Contains(key));
        }

        // T14 — a pong for no ping the server sent (sequence 0, with any timestamp, 0 included) moves no sample, push or
        // player ping.
        [Test]
        public void APongForNoPingSent_MovesNothing()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            ResetPushState(peer, SeedOf(peer));
            // As a peer that has answered no ping yet (a server with no record of answers has nothing to clear).
            ((IDictionary)F("_lastAnsweredPingSequences")?.GetValue(Srv))?.Clear();
            int ping0 = PlayerPing(player);
            for (int i = 0; i < 5; i++)
            {
                ClearPushInterval();
                Deliver(peer, new PongMessage { Sequence = 0, Timestamp = i == 0 ? 0 : Now - 200 });
            }
            Assert.AreEqual(0, SampleCount(player), "samples");
            Assert.AreEqual(0, Pushes(peer).Count, "pushes");
            Assert.AreEqual(ping0, PlayerPing(player), "player ping");
        }

        // T15 — a pong for the next ping, sent before that ping goes out, does not count; the honest pong for it does,
        // once.
        [Test]
        public void APongForAPingNotYetSent_DoesNotCount()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            int s = Ping();
            ResetPushState(peer, SeedOf(peer));
            for (int i = 0; i < 5; i++)
            {
                ClearPushInterval();
                Deliver(peer, new PongMessage { Sequence = s + 1, Timestamp = Now - 200 });
            }
            Assert.AreEqual(0, SampleCount(player), "samples from pongs sent before their ping");
            int next = Ping();
            Assert.AreEqual(s + 1, next, "precondition: the next ping");
            Deliver(peer, Echo(next));
            Assert.AreEqual(1, SampleCount(player), "the honest pong counts");
        }

        // T16 — a pong for a ping the server sent that echoes another timestamp moves no sample or push.
        [Test]
        public void APongEchoingAnotherTimestamp_MovesNothing()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            ResetPushState(peer, SeedOf(peer));
            for (int i = 0; i < 5; i++)
            {
                int s = Ping();
                ClearPushInterval();
                Deliver(peer, new PongMessage { Sequence = s, Timestamp = Now - 1999 });
            }
            Assert.AreEqual(0, SampleCount(player), "samples");
            Assert.AreEqual(0, Pushes(peer).Count, "pushes");
        }

        // T17 — a second pong for one ping moves no second sample.
        [Test]
        public void ASecondPongForOnePing_DoesNotCount()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            ResetPushState(peer, SeedOf(peer));
            int s = Ping();
            var pong = Echo(s);
            for (int i = 0; i < 5; i++) Deliver(peer, pong);
            Assert.AreEqual(1, SampleCount(player), "samples from one ping");
        }

        // T18 — a pong for a ping older than one the peer answered does not count.
        [Test]
        public void APongOlderThanOneAnswered_DoesNotCount()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            ResetPushState(peer, SeedOf(peer));
            int s1 = Ping();
            var older = Echo(s1);
            int s2 = Ping();
            Deliver(peer, Echo(s2));
            Deliver(peer, older);
            Assert.AreEqual(1, SampleCount(player), "samples");
        }

        // T19 — the round trip runs from when the server sent the ping: an honest pong for a ping sent 300 ms ago is a
        // 300 ms sample, and five push the delay the clamp gives (RttSanityMaxMs 240 → 5 ticks + safety 2).
        [Test]
        public void TheRoundTrip_RunsFromTheSend()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            ResetPushState(peer, SeedOf(peer));
            for (int i = 0; i < 5; i++)
            {
                int s = Ping();
                var pong = Echo(s);
                AgePing(s, 300);
                ClearPushInterval();
                Deliver(peer, pong);
            }
            Assert.IsTrue(Srv.TryGetSmoothedRtt(player, out int rtt), "smoothed");
            Assert.That(rtt, Is.InRange(300, 399), "smoothed round trip");
            CollectionAssert.AreEqual(new[] { 7 }, Pushes(peer), "pushes");
        }

        // T20 — a pong that echoes a timestamp the server never sent leaves the player's ping alone.
        [Test]
        public void AForgedTimestamp_LeavesThePlayerPing()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            int s = Ping();
            Deliver(peer, Echo(s));
            int ping = PlayerPing(player);
            int s2 = Ping();
            Deliver(peer, new PongMessage { Sequence = s2, Timestamp = Now + 100000 });
            Assert.AreEqual(ping, PlayerPing(player), "player ping after a pong from the future");
            int s3 = Ping();
            Deliver(peer, new PongMessage { Sequence = s3, Timestamp = long.MinValue / 2 });
            Assert.AreEqual(ping, PlayerPing(player), "player ping after a pong from long ago");
        }

        // T21 — a ping slot holds the last eight pings: a pong for the ping eight before the last does not count, one
        // for the ping seven before does.
        [Test]
        public void TheLastEightPings_AreAnswerable()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            ResetPushState(peer, SeedOf(peer));
            var pongs = new List<PongMessage>();
            for (int i = 0; i < 9; i++) pongs.Add(Echo(Ping()));
            Deliver(peer, pongs[0]);
            Assert.AreEqual(0, SampleCount(player), "a pong for the ping eight before the last");
            Deliver(peer, pongs[1]);
            Assert.AreEqual(1, SampleCount(player), "a pong for the ping seven before the last");
        }

        // T22 — a pong that echoes a ping's timestamp under another sequence (the one that will next take that ping's
        // slot) does not count, and leaves the honest pongs that follow standing.
        [Test]
        public void APingsTimestampUnderAnotherSequence_DoesNotCount()
        {
            Start();
            int peer = Peers()[0], player = PlayerOf(peer);
            ResetPushState(peer, SeedOf(peer));
            int s = Ping();
            long echoed = LastPingTimestamp;
            Deliver(peer, new PongMessage { Sequence = s + 8, Timestamp = echoed });
            Assert.AreEqual(0, SampleCount(player), "samples from the other sequence");
            Deliver(peer, Echo(Ping()));
            Assert.AreEqual(1, SampleCount(player), "the next honest pong");
        }

        // T23 — one peer answering a ping leaves the other's pong for it standing.
        [Test]
        public void OnePeersAnswer_LeavesTheOthers()
        {
            Start();
            var peers = Peers();
            int a = peers[0], b = peers[1];
            Smoothers.Clear();
            int s = Ping();
            var pong = Echo(s);
            Deliver(a, pong);
            Deliver(b, pong);
            Assert.AreEqual(1, SampleCount(PlayerOf(a)), "first peer's samples");
            Assert.AreEqual(1, SampleCount(PlayerOf(b)), "second peer's samples");
        }

        // T24 — a peer that leaves takes its answered ping with it, and so does a match that ends.
        [Test]
        public void ALeavingPeer_TakesItsAnsweredPing()
        {
            Start();
            var answeredField = F("_lastAnsweredPingSequences");
            Assert.IsNotNull(answeredField, "_lastAnsweredPingSequences is missing");
            var answered = (IDictionary)answeredField.GetValue(Srv);
            var peers = Peers();
            int s = Ping();
            Deliver(peers[0], Echo(s));
            Deliver(peers[1], Echo(s));
            Assume.That(answered.Contains(peers[0]) && answered.Contains(peers[1]), "precondition: both answered");
            int left = _clients[0].Transport.LocalPeerId;
            Assume.That(left, Is.EqualTo(PeerOf(_clients[0])), "precondition: the client's peer id");
            _server.Transport.DisconnectPeer(left);
            Assert.IsFalse(answered.Contains(left), "the leaving peer's answered ping");
            Assume.That(answered.Count, Is.EqualTo(1), "precondition: the staying peer's answered ping");
            Srv.LeaveRoom();
            Assert.AreEqual(0, answered.Count, "answered pings after the server leaves the room");
        }

        // T25 — the server logs a report only when it changes the value the server holds for that peer.
        [Test]
        public void AReport_IsLoggedOnlyWhenItChanges()
        {
            Start();
            int peer = Peers()[0];
            _log.Clear();
            foreach (int v in new[] { 3, 3, 4, 4, 3 })
                Deliver(peer, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = v });
            Assert.AreEqual(3, Absorbs(peer), "absorb lines for 3, 3, 4, 4, 3");
            _log.Clear();
            for (int i = 0; i < 1200; i++)
                Deliver(peer, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = 3 });
            Assert.AreEqual(0, Absorbs(peer), "absorb lines for 1,200 reports of the held value");
        }

        // T26 — a report moves only the reporting peer's delay.
        [Test]
        public void AReport_MovesOnlyItsPeersDelay()
        {
            Start();
            var peers = Peers();
            int a = peers[0], b = peers[1];
            FillSmoother(a);
            FillSmoother(b);
            int seedB = SeedOf(b);
            _log.Clear();
            ClearPushInterval();
            Deliver(a, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = 25 });
            for (int i = 0; i < 5; i++) Tick();
            CollectionAssert.AreEqual(new[] { 25 }, Pushes(a), "pushes to the reporting peer");
            Assert.AreEqual(0, Pushes(b).Count, "pushes to the other peer");
            Assert.AreEqual(seedB, SeedOf(b), "the other peer's pushed delay");
            Assert.AreEqual(25, _clients.First(c => PeerOf(c) == a).Engine.RecommendedExtraDelay, "the reporting client's delay");
            Assert.AreEqual(seedB, _clients.First(c => PeerOf(c) == b).Engine.RecommendedExtraDelay, "the other client's delay");
        }

        int PeerOf(SdPeer c)
        {
            int local = c.NetworkService.LocalPlayerId;
            foreach (var kv in Srv.PeerToPlayerMap) if (kv.Value == local) return kv.Key;
            return -1;
        }

        sealed class DiscardingTransport : INetworkTransport
        {
            public bool IsConnected => true;
            public int LocalPeerId => 0;
            public bool Listen(string address, int port, int maxConnections) => true;
            public bool Connect(string address, int port) => true;
            public void Disconnect() { }
            public void DisconnectPeer(int peerId) { }
            public void DisconnectPeer(int peerId, byte[] data) { }
            public IEnumerable<int> GetConnectedPeerIds() => Array.Empty<int>();
            public void Send(int peerId, byte[] data, DeliveryMethod deliveryMethod) { }
            public void Send(int peerId, byte[] data, int length, DeliveryMethod deliveryMethod) { }
            public void Broadcast(byte[] data, DeliveryMethod deliveryMethod) { }
            public void Broadcast(byte[] data, int length, DeliveryMethod deliveryMethod) { }
            public void PollEvents() { }
            public void FlushSendQueue() { }
#pragma warning disable CS0067
            public event Action<int, byte[], int> OnDataReceived;
            public event Action<int> OnPeerConnected;
            public event Action<int> OnPeerDisconnected;
            public event Action OnConnected;
            public event Action<DisconnectReason> OnDisconnected;
#pragma warning restore CS0067
            public int LastDisconnectPayload => -1;
            public string RemoteAddress => null;
            public int RemotePort => 0;
        }

        // T27 — the server sending a ping — its nonce, its record and the message to each client — allocates nothing.
        [Test]
        public void SendingAPing_AllocatesNothing()
        {
            Start();
            Ping();
            object due = 0L;
            var tf = F("_transport");
            var lastPing = F("_lastPingTime");
            var seqField = F("_pingSequence");
            var srv = Srv;
            var transport = tf.GetValue(srv);
            tf.SetValue(srv, new DiscardingTransport());
            try
            {
                int before = (int)seqField.GetValue(srv);
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 20; i++)
                    {
                        lastPing.SetValue(srv, due);
                        srv.Update();
                    }
                });
                Assert.GreaterOrEqual((int)seqField.GetValue(srv) - before, 20, "precondition: the window sent pings");
                Assert.AreEqual(0, bytes, "bytes allocated sending pings");
            }
            finally
            {
                tf.SetValue(srv, transport);
            }
        }
    }
}
