using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Layers;
using NUnit.Framework;

using xpTURN.Klotho.LiteNetLib;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using DeliveryMethod = xpTURN.Klotho.Network.DeliveryMethod;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// The LiteNetLib transport refuses a peer's message by the fragment count its fragments carry, before LiteNetLib makes
    /// room for it, and disconnects the peer. Over real sockets on the loopback address.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class LiteNetLibMessageLimitTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int Limit = 16384;
        // 17 fragments of 1,014 bytes: the most the transport lets through under a limit of 16,384.
        const int MostDelivered = 17 * 1014;

        readonly List<LiteNetLibTransport> _open = new List<LiteNetLibTransport>();
        LogCapture _log;
        LiteNetLibTransport _server;
        readonly List<(int peer, int length)> _received = new List<(int, int)>();
        readonly List<int> _connected = new List<int>();
        readonly List<int> _gone = new List<int>();

        [SetUp]
        public void SetUp()
        {
            _log = new LogCapture();
            _received.Clear();
            _connected.Clear();
            _gone.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var t in _open)
                t.Disconnect();
            _open.Clear();
        }

        // Listens on a port the system picks and returns it.
        static int Listen(LiteNetLibTransport t)
        {
            Assert.IsTrue(t.Listen("127.0.0.1", 0, 8));
            return ManagerOf(t).LocalPort;
        }

        LiteNetLibTransport Open(bool logged = false)
        {
            var t = new LiteNetLibTransport(logged ? _log : null);
            _open.Add(t);
            return t;
        }

        // A listening transport with the given limit, set before or after it listens, and its peers.
        LiteNetLibTransport[] Connect(int limit, int peers = 1, bool limitFirst = false)
        {
            _server = Open(logged: true);
            _server.OnDataReceived += (p, d, n) => _received.Add((p, n));
            _server.OnPeerConnected += p => _connected.Add(p);
            _server.OnPeerDisconnected += p => _gone.Add(p);
            if (limitFirst) _server.MaxInboundMessageBytes = limit;
            int port = Listen(_server);
            if (!limitFirst) _server.MaxInboundMessageBytes = limit;
            var clients = new LiteNetLibTransport[peers];
            for (int i = 0; i < peers; i++)
            {
                clients[i] = Open();
                Assert.IsTrue(clients[i].Connect("127.0.0.1", port));
                int want = i + 1;
                var c = clients[i];
                Assert.IsTrue(Until(() => _connected.Count == want && c.IsConnected), "precondition: connected");
            }
            return clients;
        }

        bool Until(Func<bool> done, int ms = 5000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                foreach (var t in _open)
                    t.PollEvents();
                if (done())
                    return true;
                Thread.Sleep(1);
            }
            return done();
        }

        void Settle(int ms) => Until(() => false, ms);

        // T12 — a message is delivered up to the fragments the limit takes; one byte more, and it never is and its sender is
        // disconnected, while the other peer stays.
        [TestCase(Limit, true, false)]
        [TestCase(MostDelivered, true, false)]
        [TestCase(MostDelivered + 1, false, false)]
        [TestCase(MostDelivered + 1, false, true)]
        [TestCase(1_000_000, false, false)]
        public void AMessagePastTheLimit_IsNotDelivered_AndItsSenderIsDisconnected(int length, bool delivered, bool limitFirst)
        {
            var peers = Connect(Limit, peers: 2, limitFirst);
            peers[1].Send(0, new byte[length], DeliveryMethod.ReliableOrdered);
            Assert.IsTrue(Until(() => _received.Count > 0 || _gone.Count > 0), "neither delivered nor disconnected");
            Settle(60);

            CollectionAssert.AreEqual(delivered ? new[] { (_connected[1], length) } : new (int, int)[0], _received);
            CollectionAssert.AreEqual(delivered ? new int[0] : new[] { _connected[1] }, _gone);
            Assert.AreEqual(delivered ? 0 : 1, _log.Entries.Count(e => e.Level == KLogLevel.Warning && e.Message.Contains("MaxInboundMessageBytes")), "one warning");
            peers[0].Send(0, new byte[100], DeliveryMethod.ReliableOrdered);
            Assert.IsTrue(Until(() => _received.Contains((_connected[0], 100))), "the other peer is still heard");
        }

        // T12 — fragments that announce 65,535 parts, 11 bytes each: the transport holds none and disconnects their sender.
        // Without a limit it holds the 64 it takes per peer.
        [TestCase(Limit, false)]
        [TestCase(Limit, true)]
        [TestCase(0, false)]
        public void FragmentsThatAnnounceAHugeMessage_HoldNothing(int limit, bool merged)
        {
            var peer = Connect(limit)[0];
            SendRawFragments(peer, 64, 65535, merged);
            var held = (System.Collections.ICollection)typeof(LiteNetPeer).GetField("_holdedFragments", Priv).GetValue(ManagerOf(_server).FirstPeer);
            if (limit == 0)
            {
                Assert.IsTrue(Until(() => held.Count == 64), "precondition: without a limit LiteNetLib holds them");
                Assert.IsEmpty(_gone);
                return;
            }
            Assert.IsTrue(Until(() => _gone.Count == 1), "the sender is disconnected");
            Assert.AreEqual(0, held.Count, "messages held");
        }

        static LiteNetManager ManagerOf(LiteNetLibTransport t) => (LiteNetManager)typeof(LiteNetLibTransport).GetField("_netManager", Priv).GetValue(t);

        static Socket SocketOf(LiteNetLibTransport t) => (Socket)typeof(LiteNetManager).GetField("_udpSocketv4", Priv).GetValue(ManagerOf(t));

        void SendRawFragments(LiteNetLibTransport from, int count, int total, bool merged)
        {
            var socket = SocketOf(from);
            var to = new IPEndPoint(IPAddress.Loopback, ManagerOf(_server).LocalPort);
            for (int i = 0; i < count; i++)
            {
                var b = Fragment(total, id: i + 1, sequence: i);
                if (merged) b = Merge(Plain(), b);
                socket.SendTo(b, to);
                if (i % 16 == 15) Settle(2);
            }
        }

        // ── packets by hand ──

        // A fragment on the reliable unordered channel with one byte of data.
        static byte[] Fragment(int total, int id = 1, int sequence = 0)
        {
            var b = new byte[11];
            b[0] = 1 | 0x80;
            BitConverter.TryWriteBytes(b.AsSpan(1), (ushort)sequence);
            BitConverter.TryWriteBytes(b.AsSpan(4), (ushort)id);
            BitConverter.TryWriteBytes(b.AsSpan(8), (ushort)total);
            return b;
        }

        // An unreliable packet whose data would read as a huge fragment count.
        static byte[] Plain() => Enumerable.Repeat((byte)0xFF, 12).Select((v, i) => i == 0 ? (byte)0 : v).ToArray();

        static byte[] Merge(params byte[][] packets)
        {
            var b = new List<byte> { 13 };
            foreach (var p in packets)
            {
                b.AddRange(BitConverter.GetBytes((ushort)p.Length));
                b.AddRange(p);
            }
            return b.ToArray();
        }

        static byte[] Cut(byte[] b, int length) => b.Take(length).ToArray();

        static IEnumerable<TestCaseData> Packets()
        {
            yield return new TestCaseData(Fragment(17), true).SetName("Filter_Fragment17_Passes");
            yield return new TestCaseData(Fragment(18), false).SetName("Filter_Fragment18_Drops");
            yield return new TestCaseData(Plain(), true).SetName("Filter_NotAFragment_Passes");
            yield return new TestCaseData(new byte[0], true).SetName("Filter_Empty_Passes");
            yield return new TestCaseData(Cut(Fragment(65535), 9), true).SetName("Filter_ShortFragmentHeader_Passes");
            yield return new TestCaseData(Cut(Fragment(65535), 10), false).SetName("Filter_FragmentHeaderAlone_Drops");
            yield return new TestCaseData(Merge(Plain(), Fragment(17), Plain()), true).SetName("Filter_Merged17_Passes");
            yield return new TestCaseData(Merge(Plain(), Fragment(18), Plain()), false).SetName("Filter_Merged18_Drops");
            yield return new TestCaseData(Merge(Fragment(17), Merge(Plain(), Fragment(18))), false).SetName("Filter_MergedInMerged18_Drops");
            yield return new TestCaseData(Cut(Merge(Plain(), Fragment(65535)), 24), true).SetName("Filter_MergedCutShort_Passes");
            yield return new TestCaseData(Merge(Fragment(17), new byte[0], Fragment(18)), true).SetName("Filter_MergedAfterAnEmptyOne_Passes");
        }

        // T11 — what the filter drops: a fragment, alone or in a merged packet, of a message with more than 17 fragments under a
        // limit of 16,384. What LiteNetLib does not read as a packet it leaves to LiteNetLib. Without a limit it drops nothing.
        [TestCaseSource(nameof(Packets))]
        public void TheFilter(byte[] packet, bool passes)
        {
            Connect(Limit, peers: 0);
            var filter = (PacketLayerBase)typeof(LiteNetLibTransport).GetField("_inboundFilter", Priv).GetValue(_server);
            var from = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 9);
            // The bytes after the packet belong to an earlier one: the filter must not read them.
            var buffer = packet.Concat(Enumerable.Repeat((byte)0xFF, 64)).ToArray();
            int length = packet.Length;
            filter.ProcessInboundPacket(ref from, ref buffer, ref length);
            Assert.AreEqual(passes ? packet.Length : 0, length);

            _server.MaxInboundMessageBytes = 0;
            length = packet.Length;
            filter.ProcessInboundPacket(ref from, ref buffer, ref length);
            Assert.AreEqual(packet.Length, length, "without a limit");
            Settle(5); // the refused address is no peer of the transport
            Assert.IsEmpty(_gone);
        }

        // Hands the server's filter a fragment of a huge message from the address.
        void Refuse(IPEndPoint from)
        {
            var filter = (PacketLayerBase)typeof(LiteNetLibTransport).GetField("_inboundFilter", Priv).GetValue(_server);
            var packet = Fragment(65535);
            int length = packet.Length;
            filter.ProcessInboundPacket(ref from, ref packet, ref length);
            Assert.AreEqual(0, length, "precondition: refused");
        }

        int Waiting()
        {
            var filter = typeof(LiteNetLibTransport).GetField("_inboundFilter", Priv).GetValue(_server);
            return ((System.Collections.ICollection)filter.GetType().GetField("_refused", Priv).GetValue(filter)).Count;
        }

        sealed class HookedLog : IKLogger
        {
            public Action<string> OnWarning;
            public bool IsEnabled(KLogLevel level) => true;
            public void Log(KLogLevel level, string message, Exception exception)
            {
                if (level == KLogLevel.Warning) OnWarning(message);
            }
        }

        // T16 — a poll cuts the senders refused before it began. One refused while it cuts them waits for the next poll, so
        // that senders refused as fast as they are taken do not keep it.
        [Test]
        public void APoll_CutsOnlyTheSendersRefusedBeforeIt()
        {
            Connect(Limit, peers: 2);
            var held = ManagerOf(_server).ToArray();
            Assert.AreEqual(2, held.Length, "precondition: peers held");
            int cut = 0;
            var log = new HookedLog { OnWarning = m => { if (m.Contains("MaxInboundMessageBytes") && ++cut == 1) Refuse(held[1]); } };
            typeof(LiteNetLibTransport).GetField("_logger", Priv).SetValue(_server, log);

            Refuse(held[0]);
            _server.PollEvents();
            Assert.AreEqual(1, cut, "cut by the first poll");
            Assert.AreEqual(ConnectionState.Connected, held[1].ConnectionState);
            _server.PollEvents();
            Assert.AreEqual(2, cut, "cut by the second poll");
        }

        // T17 — at most 32 refused senders wait for a poll. One whose fragments found no room is cut later all the same: it
        // sends them again.
        [Test]
        public void ASenderRefusedWhileTheQueueIsFull_IsCutLater()
        {
            var peer = Connect(Limit)[0];
            for (int i = 0; i < 100; i++)
                Refuse(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 1000 + i));
            Assert.AreEqual(32, Waiting());
            peer.Send(0, new byte[1_000_000], DeliveryMethod.ReliableOrdered);
            Thread.Sleep(60);
            Assert.AreEqual(32, Waiting(), "its first fragments found no room");
            Assert.IsEmpty(_gone);

            Assert.IsTrue(Until(() => _gone.Count == 1), "the sender is disconnected");
            Assert.IsEmpty(_received);
        }

        // T13 — what the listening side sends is not limited, nor is what a transport receives once it connects, though it has
        // listened with a limit before.
        [Test]
        public void TheLimit_HoldsOnlyForWhatAListeningTransportReceives()
        {
            var peer = Connect(Limit)[0];
            int got = 0;
            peer.OnDataReceived += (p, d, n) => got = n;
            _server.Send(_connected[0], new byte[500_000], DeliveryMethod.ReliableOrdered);
            Assert.IsTrue(Until(() => got == 500_000), "the peer receives the host's message");

            var other = Open();
            int from = -1;
            other.OnPeerConnected += p => from = p;
            int port = Listen(other);
            _server.Disconnect();
            _connected.Clear();
            _received.Clear();
            Assert.IsTrue(_server.Connect("127.0.0.1", port));
            Assert.IsTrue(Until(() => from >= 0 && _connected.Count == 1));
            other.Send(from, new byte[500_000], DeliveryMethod.ReliableOrdered);
            Assert.IsTrue(Until(() => _received.Count == 1), "the transport that listened before receives the host's message");
            Assert.AreEqual(500_000, _received[0].length);
        }

        // T14 — a transport nobody limits takes a large message.
        [Test]
        public void WithoutALimit_ALargeMessageIsDelivered()
        {
            Assert.AreEqual(0, new LiteNetLibTransport(null).MaxInboundMessageBytes);
            var peer = Connect(0)[0];
            peer.Send(0, new byte[2_000_000], DeliveryMethod.ReliableOrdered);
            Assert.IsTrue(Until(() => _received.Count == 1));
            Assert.AreEqual(2_000_000, _received[0].length);
        }

        // T12 — a host hands its limit to the transport it listens on, in either order.
        [TestCase(true)]
        [TestCase(false)]
        public void AHostsLimit_ReachesTheTransport(bool roomFirst)
        {
            _server = Open(logged: true);
            _server.OnPeerConnected += p => _connected.Add(p);
            _server.OnPeerDisconnected += p => _gone.Add(p);
            var host = new KlothoNetworkService();
            host.Initialize(_server, new xpTURN.Klotho.Core.CommandFactory(), _log);
            if (roomFirst) host.CreateRoom("t", 4);
            int port = Listen(_server);
            if (!roomFirst) host.CreateRoom("t", 4);
            var peer = Open();
            Assert.IsTrue(peer.Connect("127.0.0.1", port));
            Assert.IsTrue(Until(() => _connected.Count == 1 && peer.IsConnected));
            peer.Send(0, new byte[MostDelivered + 1], DeliveryMethod.ReliableOrdered);
            Assert.IsTrue(Until(() => _gone.Count == 1));
            Assert.IsTrue(_log.Contains(KLogLevel.Warning, "MaxInboundMessageBytes"), "the transport refused it, not the host");
        }
    }
}
