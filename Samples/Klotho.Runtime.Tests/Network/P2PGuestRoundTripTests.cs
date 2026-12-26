using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest that plays pings the host once a second, as the host pings it, and takes its round trip to
    /// the host only from the host's answers to its own pings: once a ping, for one of its last eight, echoing the nonce
    /// that ping carried. Once it has three answers, its smoothed round trip gives its one-way link in ticks — half the
    /// round trip, rounded down, and one more — and it reads 0 until then, as a host does. The harness measures no round trip, so the
    /// guest's record of when it sent a ping is moved back for a longer one, and pongs are serialized and fed to
    /// HandleDataReceived. A guest sending its ping and taking the host's answer allocates nothing. A guest that reconnects
    /// within the session sends no ping until its reconnect completes, and pings the host again once it has.
    /// </summary>
    [TestFixture]
    public class P2PGuestRoundTripTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo LastPingTimeField = typeof(KlothoNetworkService).GetField("_lastPingTime", Priv);
        static readonly FieldInfo PingSequenceField = typeof(KlothoNetworkService).GetField("_pingSequence", Priv);
        static readonly FieldInfo SentPingTimesField = typeof(KlothoNetworkService).GetField("_sentPingTimes", Priv);
        static readonly FieldInfo SentPingNoncesField = typeof(KlothoNetworkService).GetField("_sentPingNonces", Priv);
        static readonly FieldInfo HostRttSmootherField = typeof(KlothoNetworkService).GetField("_hostRttSmoother", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo AnsweredPingsField = typeof(KlothoNetworkService).GetField("_lastAnsweredPingSequences", Priv);
        static readonly FieldInfo ReconnectStateField = typeof(KlothoNetworkService).GetField("_reconnectState", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly MethodInfo HandlePongMethod = typeof(KlothoNetworkService).GetMethod("HandlePongMessage", Priv);
        static readonly MethodInfo OwnLinkTicksMethod = typeof(KlothoEngine).GetMethod("TryGetOwnLinkTicks", Priv);
        static readonly MessageSerializer Serializer = new MessageSerializer();

        const int HostPeerId = 0;

        KlothoTestHarness _h;

        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { LastPingTimeField, PingSequenceField, SentPingTimesField, SentPingNoncesField, HostRttSmootherField, TransportField, AnsweredPingsField,
                         ReconnectStateField, LastTransportReconnectField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(HandleDataReceivedMethod, "HandleDataReceived is missing");
            Assert.IsNotNull(HandlePongMethod, "HandlePongMessage is missing");
            Assert.IsNotNull(OwnLinkTicksMethod, "TryGetOwnLinkTicks is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
        }

        // With `holdGuestPings`, the guests' own pings wait until a test sends one, so the only answers a guest takes are
        // those the test gives it.
        void Start(bool holdGuestPings = true)
        {
            TestTransport.Reset();
            _h = new KlothoTestHarness(new LogCapture());
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            if (holdGuestPings)
            {
                foreach (var guest in _h.Guests)
                    LastPingTimeField.SetValue(guest.NetworkService, long.MaxValue / 4);
            }
            _h.StartPlaying();
        }

        static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        static void Deliver(TestPeer to, int fromPeer, NetworkMessageBase msg)
        {
            byte[] data;
            int length;
            using (var serialized = Serializer.SerializePooled(msg))
            {
                length = serialized.Length;
                data = new byte[length];
                Buffer.BlockCopy(serialized.Data, 0, data, 0, length);
            }
            HandleDataReceivedMethod.Invoke(to.NetworkService, new object[] { fromPeer, data, length });
        }

        // The guest sends a ping now; its sequence.
        static int Ping(TestPeer guest)
        {
            LastPingTimeField.SetValue(guest.NetworkService, 0L);
            guest.NetworkService.Update();
            return (int)PingSequenceField.GetValue(guest.NetworkService);
        }

        static long NonceOf(TestPeer guest, int sequence)
        {
            var nonces = (long[])SentPingNoncesField.GetValue(guest.NetworkService);
            return nonces[sequence % nonces.Length];
        }

        // The guest's record of when it sent ping `sequence` moves `ms` back, and the host's honest answer arrives.
        static void Answer(TestPeer guest, int sequence, long ms, int fromPeer = HostPeerId)
        {
            var times = (long[])SentPingTimesField.GetValue(guest.NetworkService);
            times[sequence % times.Length] -= ms;
            Deliver(guest, fromPeer, new PongMessage { Timestamp = NonceOf(guest, sequence), Sequence = sequence });
        }

        static int SamplesOf(TestPeer guest)
            => HostRttSmootherField.GetValue(guest.NetworkService) is PlayerRttSmoother s ? s.SampleCount : 0;

        // The peer's link in ticks, or -1 while it has none.
        static int OwnLinkTicks(TestPeer peer)
        {
            var args = new object[] { 0 };
            return (bool)OwnLinkTicksMethod.Invoke(peer.Engine, args) ? (int)args[0] : -1;
        }

        // T33 — over three seconds of frames with the guests' ping clocks aged, each playing guest pings the host at least
        // twice and has its round trip from the host's answers; no guest receives a ping from another guest.
        [Test]
        public void APlayingGuest_PingsTheHost_AndHasItsRoundTrip()
        {
            Start(holdGuestPings: false);
            var pingsAtTheHost = new Dictionary<int, int>();
            int guestToGuest = 0;
            _h.Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (Serializer.Deserialize(data, length) is PingMessage)
                    pingsAtTheHost[peerId] = (pingsAtTheHost.TryGetValue(peerId, out int n) ? n : 0) + 1;
            };
            foreach (var guest in _h.Guests)
            {
                guest.Transport.OnDataReceived += (peerId, data, length) =>
                {
                    if (peerId != HostPeerId && Serializer.Deserialize(data, length) is PingMessage)
                        guestToGuest++;
                };
            }
            _h.AgeGuestPingClocks = true;
            for (int i = 0; i < 120; i++)
                _h.Tick();

            foreach (var guest in _h.Guests)
            {
                Assert.GreaterOrEqual(pingsAtTheHost.TryGetValue(guest.Transport.LocalPeerId, out int n) ? n : 0, 2, $"pings of p{guest.LocalPlayerId} at the host");
                Assert.IsTrue(guest.NetworkService.TryGetHostRoundTripMs(out _), $"p{guest.LocalPlayerId} has its round trip to the host");
            }
            Assert.AreEqual(0, guestToGuest, "pings a guest received from another guest");
            Assert.IsFalse(_h.Host.NetworkService.TryGetHostRoundTripMs(out _), "the host has a round trip to itself");
        }

        // T34 — a guest's round trip comes only from the host's answers to the guest's own pings: an honest pong from
        // another peer, a pong for a ping the guest never sent, one echoing another timestamp and a second answer to a ping
        // move no sample; three honest answers of 200 ms give a smoothed round trip of 200 ms.
        [Test]
        public void AGuestsRoundTrip_ComesOnlyFromTheHostsAnswersToItsOwnPings()
        {
            Start();
            int first = Ping(G1);

            Answer(G1, first, 0, fromPeer: G2.Transport.LocalPeerId);
            Deliver(G1, HostPeerId, new PongMessage { Timestamp = NonceOf(G1, first + 1), Sequence = first + 1 });
            Deliver(G1, HostPeerId, new PongMessage { Timestamp = Now - 200, Sequence = first });
            Assert.AreEqual(0, SamplesOf(G1), "samples after pongs the host did not send for the guest's ping");

            Answer(G1, first, 200);
            Assert.AreEqual(1, SamplesOf(G1), "samples after the host's answer");
            Answer(G1, first, 0);
            Assert.AreEqual(1, SamplesOf(G1), "samples after a second answer to the same ping");

            Answer(G1, Ping(G1), 200);
            Assert.IsFalse(G1.NetworkService.TryGetHostRoundTripMs(out _), "a round trip from two answers");
            Answer(G1, Ping(G1), 200);
            Assert.IsTrue(G1.NetworkService.TryGetHostRoundTripMs(out int roundTrip), "a round trip from three answers");
            Assert.That(roundTrip, Is.InRange(200, 240), "the smoothed round trip");
        }

        // T35 — a guest has no link until it has a round trip, then half its round trip in ticks rounded down and one more:
        // 230 ms at a 25 ms tick is 5 ticks. The host has none.
        [Test]
        public void AGuestsLink_IsHalfItsRoundTripInTicksAndOneMore_OnceItHasOne()
        {
            Start();
            Assert.AreEqual(-1, OwnLinkTicks(G1), "the link with no answer");
            Answer(G1, Ping(G1), 230);
            Answer(G1, Ping(G1), 230);
            Assert.AreEqual(-1, OwnLinkTicks(G1), "the link with two answers");
            Answer(G1, Ping(G1), 230);
            Assert.AreEqual(5, OwnLinkTicks(G1), "the link with three answers of 230 ms");
            Assert.AreEqual(-1, OwnLinkTicks(_h.Host), "the host's link");
        }

        sealed class DiscardingTransport : INetworkTransport
        {
            public bool IsConnected => true;
            public int LocalPeerId => 1;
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

        // T36 — a guest sending its ping and taking the host's answer to it allocates nothing. The guest's transport
        // discards what it is given for the window, as the harness's copies each message.
        [Test]
        public void AGuestsPingAndTheHostsAnswer_AllocateNothing()
        {
            Start();
            for (int i = 0; i < 3; i++)
                Answer(G1, Ping(G1), 100);
            var service = G1.NetworkService;
            var takePong = (Action<int, PongMessage>)HandlePongMethod.CreateDelegate(typeof(Action<int, PongMessage>), service);
            var nonces = (long[])SentPingNoncesField.GetValue(service);
            var pong = new PongMessage();
            object due = 0L;
            int before = (int)PingSequenceField.GetValue(service);
            var transport = TransportField.GetValue(service);
            TransportField.SetValue(service, new DiscardingTransport());
            try
            {
                int sequence = before;
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 20; i++)
                    {
                        LastPingTimeField.SetValue(service, due);
                        service.Update();
                        sequence++;
                        pong.Sequence = sequence;
                        pong.Timestamp = nonces[sequence % nonces.Length];
                        takePong(HostPeerId, pong);
                    }
                });
                Assert.GreaterOrEqual((int)PingSequenceField.GetValue(service) - before, 20, "precondition: the window sent pings");
                Assert.AreEqual(sequence, ((Dictionary<int, int>)AnsweredPingsField.GetValue(service))[HostPeerId], "precondition: the guest took the answers");
                Assert.AreEqual(0, bytes, "bytes allocated sending pings and taking the answers");
            }
            finally
            {
                TransportField.SetValue(service, transport);
            }
        }

        // T45 — a guest that reconnects within the session pings the host again once its reconnect completes: within two
        // ping intervals the host receives a ping from it, and the guest takes the host's answer to a ping sent after it
        // lost its connection into its round trip.
        [Test]
        public void AGuestThatReconnects_PingsTheHostAgain_OnceItsReconnectCompletes()
        {
            Start(holdGuestPings: false);
            _h.AgeGuestPingClocks = true;
            for (int i = 0; i < 60; i++)
                _h.Tick();
            int samplesBefore = SamplesOf(G1);
            Assert.That(samplesBefore, Is.InRange(1, PlayerRttSmoother.BUFFER_SIZE - 1), "precondition: g1 has round trip samples, with room for more");

            bool reconnected = false;
            int pingsAfter = 0;
            _h.Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (reconnected && peerId == G1.Transport.LocalPeerId && Serializer.Deserialize(data, length) is PingMessage)
                    pingsAfter++;
            };
            int sequenceAtTheLoss = (int)PingSequenceField.GetValue(G1.NetworkService);
            G1.Transport.Disconnect();
            Assert.AreEqual("WaitingForTransport", ReconnectStateField.GetValue(G1.NetworkService).ToString(), "precondition: g1 reconnects within the session");
            LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
            for (int frame = 0; frame < 200 && !reconnected; frame++)
            {
                _h.Tick();
                if (!G1.Transport.IsConnected && G1.Phase == SessionPhase.Playing)
                {
                    if (!_h.IsCatchingUp(G1))
                        G1.NetworkService.Update();
                    G1.Engine.Update(0.025f);
                }
                reconnected = ReconnectStateField.GetValue(G1.NetworkService).ToString() == "None";
            }
            Assert.IsTrue(reconnected, "precondition: g1's reconnect completed");

            for (int i = 0; i < 80; i++)
                _h.Tick();
            Assert.Greater(pingsAfter, 0, "pings the host received from g1 after its reconnect");
            Assert.Greater(((Dictionary<int, int>)AnsweredPingsField.GetValue(G1.NetworkService))[HostPeerId], sequenceAtTheLoss,
                "the last of g1's pings the host answered");
            Assert.Greater(SamplesOf(G1), 0, "g1's round trip samples since it lost its connection");
        }
    }
}
