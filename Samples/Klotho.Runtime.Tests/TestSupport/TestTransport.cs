using System;
using System.Collections.Generic;
using xpTURN.Klotho.Network;

namespace xpTURN.Klotho.Helper.Tests
{
    /// <summary>
    /// Network transport layer for local testing.
    /// Allows testing the Klotho system without a real network.
    /// </summary>
    public class TestTransport : INetworkTransport
    {
        private static TestTransport _hostInstance;
        private static Dictionary<int, TestTransport> _peers = new Dictionary<int, TestTransport>();
        private static int _nextPeerId = 1;
        private static HashSet<int> _blockedPeers = new HashSet<int>();

        private Queue<(int peerId, byte[] data)> _incomingMessages = new Queue<(int, byte[])>();
#if KLOTHO_FAULT_INJECTION
        // RTT emulation: messages held until releaseAtMs has elapsed.
        private List<(long releaseAtMs, int peerId, byte[] data)> _delayedMessages = new List<(long, int, byte[])>();
        private static bool _rttLogged;
#endif
        private static int _frame;
        private readonly List<(int releaseFrame, int peerId, byte[] data)> _latencyHeld = new List<(int, int, byte[])>();
        private bool _isHost;
        private bool _isConnected;
        private int _peerId;

        private int _lastDisconnectPayload = -1;

        public bool IsConnected => _isConnected;
        public int LocalPeerId => _peerId;
        public bool IsHost => _isHost;
        public string RemoteAddress { get; private set; }
        public int RemotePort { get; private set; }
        public int LastDisconnectPayload => _lastDisconnectPayload;

        /// <summary>
        /// Number of times DisconnectPeer has been called (test instrumentation).
        /// </summary>
        public int DisconnectPeerCallCount { get; private set; }

        /// <summary>
        /// When true, the host announces a peer it disconnects on its next PollEvents, as LiteNetLib does, instead of
        /// inside DisconnectPeer. Messages already handed to the host in between still reach it.
        /// </summary>
        public bool DeferPeerDisconnected { get; set; }

        private readonly List<int> _deferredPeerDisconnects = new List<int>();

        /// <summary>
        /// When false, a guest's broadcast reaches only the host, which relays it; the direct copy to the other
        /// guests is skipped.
        /// </summary>
        public bool ForwardGuestBroadcasts { get; set; } = true;

        /// <summary>
        /// Latency of this guest's link to the host, in frames (AdvanceFrame). A message that crosses the link is
        /// delivered by the first PollEvents at least that many frames after it was sent: the host's messages to
        /// this guest, this guest's messages to the host, and a guest-to-guest copy by the latency of both links.
        /// Messages keep their order on each link.
        /// </summary>
        public int LinkLatencyFrames { get; set; }

        /// <summary>
        /// When set, a message handed to this transport is dropped, before it is queued, if this returns true for its
        /// sender's peer id and data.
        /// </summary>
        public Func<int, byte[], bool> DropIncoming { get; set; }

        /// <summary>
        /// When true, an exception that a subscriber lets out of PollEvents loses the messages which that poll had yet to
        /// deliver, as LiteNetLib does. When false they stay for the next poll.
        /// </summary>
        public bool ThrowLosesThePoll { get; set; }

        /// <summary>
        /// Starts the next frame of the link-latency clock.
        /// </summary>
        public static void AdvanceFrame() => _frame++;

        /// <summary>
        /// Number of times Send has been called (test instrumentation).
        /// </summary>
        public int SendCallCount { get; private set; }

        // INetworkTransport events
        public event Action OnConnected;
        public event Action<DisconnectReason> OnDisconnected;
        public event Action<int, byte[], int> OnDataReceived;
        public event Action<int> OnPeerConnected;
        public event Action<int> OnPeerDisconnected;

        /// <summary>
        /// With this set, Connect starts nothing and returns false.
        /// </summary>
        public bool RefuseConnect { get; set; }

        public bool Connect(string address, int port)
        {
            if (RefuseConnect)
                return false;
            _isHost = false;
            _peerId = _nextPeerId++;
            _peers[_peerId] = this;
            _isConnected = true;

            // Notify host of connection
            _hostInstance?.NotifyPeerConnected(_peerId);

            OnConnected?.Invoke();
            return true;
        }

        /// <summary>
        /// Start as host (test extension method).
        /// </summary>
        public bool Listen(string address, int port, int maxConnections)
        {
            _isHost = true;
            _peerId = 0;
            _hostInstance = this;
            _isConnected = true;
            OnConnected?.Invoke();
            return true;
        }

        public void Send(int peerId, byte[] data, DeliveryMethod deliveryMethod)
        {
            SendCallCount++;
            // Ignore DeliveryMethod in local tests (always reliable)
            if (peerId == 0 && _hostInstance != null)
            {
                _hostInstance.ReceiveMessage(_peerId, data);
            }
            else if (_peers.TryGetValue(peerId, out var target))
            {
                target.ReceiveMessage(_peerId, data);
            }
        }

        public void Send(int peerId, byte[] data, int length, DeliveryMethod deliveryMethod)
        {
            byte[] exact = new byte[length];
            Array.Copy(data, exact, length);
            Send(peerId, exact, deliveryMethod);
        }

        public void Broadcast(byte[] data, DeliveryMethod deliveryMethod)
        {
            if (_isHost)
            {
                // Host → distribute directly to all clients (excluding self)
                foreach (var kvp in _peers)
                    kvp.Value.ReceiveMessage(_peerId, data);
            }
            else
            {
                // Client → forward to Host (Host relays)
                _hostInstance?.ReceiveAndBroadcast(_peerId, data);
            }
        }

        public void Broadcast(byte[] data, int length, DeliveryMethod deliveryMethod)
        {
            byte[] exact = new byte[length];
            Array.Copy(data, exact, length);
            Broadcast(exact, deliveryMethod);
        }

        public void PollEvents()
        {
            try { DeliverEvents(); }
            catch when (ThrowLosesThePoll)
            {
                _latencyHeld.RemoveAll(entry => entry.releaseFrame <= _frame);
                _incomingMessages.Clear();
                throw;
            }
        }

        private void DeliverEvents()
        {
            if (_deferredPeerDisconnects.Count > 0)
            {
                for (int i = 0; i < _deferredPeerDisconnects.Count; i++)
                    NotifyPeerDisconnected(_deferredPeerDisconnects[i]);
                _deferredPeerDisconnects.Clear();
            }
#if KLOTHO_FAULT_INJECTION
            if (_delayedMessages.Count > 0)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                int write = 0;
                for (int read = 0; read < _delayedMessages.Count; read++)
                {
                    var entry = _delayedMessages[read];
                    if (entry.releaseAtMs <= now)
                        _incomingMessages.Enqueue((entry.peerId, entry.data));
                    else
                        _delayedMessages[write++] = entry;
                }
                if (write != _delayedMessages.Count)
                    _delayedMessages.RemoveRange(write, _delayedMessages.Count - write);
            }
#endif
            if (_latencyHeld.Count > 0)
            {
                // Released ahead of the messages that arrived without latency: they were sent earlier.
                int write = 0;
                for (int read = 0; read < _latencyHeld.Count; read++)
                {
                    var entry = _latencyHeld[read];
                    if (entry.releaseFrame <= _frame)
                        OnDataReceived?.Invoke(entry.peerId, entry.data, entry.data.Length);
                    else
                        _latencyHeld[write++] = entry;
                }
                if (write != _latencyHeld.Count)
                    _latencyHeld.RemoveRange(write, _latencyHeld.Count - write);
            }
            while (_incomingMessages.Count > 0)
            {
                var (peerId, data) = _incomingMessages.Dequeue();
                OnDataReceived?.Invoke(peerId, data, data.Length);
            }
        }

        public void FlushSendQueue() { }

        public System.Collections.Generic.IEnumerable<int> GetConnectedPeerIds() => _peers.Keys;

        public void DisconnectPeer(int peerId)
        {
            DisconnectPeerCallCount++;
            if (!_isHost) return;
            if (_peers.TryGetValue(peerId, out var client))
            {
                client._isConnected = false;
                client._lastDisconnectPayload = -1;
                // NetworkFailure (not RemoteDisconnect) — simulates client-side detection of connection loss,
                // matching the test intent of triggering the client's reconnect flow.
                client.OnDisconnected?.Invoke(DisconnectReason.NetworkFailure);
                _peers.Remove(peerId);
                NotifyOrDeferPeerDisconnected(peerId);
            }
        }

        public void DisconnectPeer(int peerId, byte[] data)
        {
            DisconnectPeerCallCount++;
            if (!_isHost) return;
            if (_peers.TryGetValue(peerId, out var client))
            {
                client._isConnected = false;
                client._lastDisconnectPayload = (data != null && data.Length >= 1) ? data[0] : -1;
                // Server-initiated reject disconnect carrying a reason byte → client observes RemoteDisconnect + payload.
                client.OnDisconnected?.Invoke(DisconnectReason.RemoteDisconnect);
                _peers.Remove(peerId);
                NotifyOrDeferPeerDisconnected(peerId);
            }
        }

        public void Disconnect()
        {
            _isConnected = false;
            if (_isHost)
            {
                // Notify all clients of disconnection
                foreach (var kvp in _peers)
                {
                    kvp.Value.OnPeerDisconnected?.Invoke(0);
                }
                _hostInstance = null;
                _peers.Clear();
            }
            else
            {
                _peers.Remove(_peerId);
                // Notify host of disconnection
                _hostInstance?.NotifyPeerDisconnected(_peerId);
            }
            // NetworkFailure (not LocalDisconnect) — test fault-injection convention.
            // Tests use Disconnect() to simulate client-side connection loss and expect the
            // reconnect flow to engage. For genuine local-leave semantics, use SimulateDisconnect(LocalDisconnect).
            OnDisconnected?.Invoke(DisconnectReason.NetworkFailure);
        }

        /// <summary>
        /// Test helper: simulate a disconnect with the given reason (fault injection).
        /// </summary>
        public void SimulateDisconnect(DisconnectReason reason)
        {
            _isConnected = false;
            OnDisconnected?.Invoke(reason);
        }

        /// <summary>
        /// The link of this guest is lost for the given reason. Each end hears of it once.
        /// </summary>
        public void LoseLink(DisconnectReason reason)
        {
            _peers.Remove(_peerId);
            SimulateDisconnect(reason);
            _hostInstance?.NotifyOrDeferPeerDisconnected(_peerId);
        }

        /// <summary>
        /// The link of this guest is lost and only the guest hears of it. The host goes on counting the peer, and what it
        /// sends there reaches nobody. What this guest sent before still arrives.
        /// </summary>
        public void LoseLinkUnnoticed()
        {
            _peers[_peerId] = new TestTransport();
            SimulateDisconnect(DisconnectReason.NetworkFailure);
        }

        /// <summary>
        /// Packet drop probability (0.0 ~ 1.0). 0 means no drops.
        /// Simulates unreliable transport: messages destined for this transport are randomly discarded.
        /// </summary>
        public float PacketDropRate { get; set; }

        private static Random _dropRng = new Random(42);

        /// <summary>
        /// Resets the packet drop RNG seed (ensures test reproducibility).
        /// </summary>
        public static void ResetDropRng(int seed = 42) => _dropRng = new Random(seed);

        private void ReceiveMessage(int fromPeerId, byte[] data)
        {
            if (_blockedPeers.Contains(fromPeerId) || _blockedPeers.Contains(_peerId))
                return;
            if (PacketDropRate > 0f && _dropRng.NextDouble() < PacketDropRate)
                return; // Packet dropped
#if KLOTHO_FAULT_INJECTION
            int rtt = xpTURN.Klotho.Diagnostics.FaultInjection.EmulatedRttMs;
            if (rtt > 0)
            {
                if (!_rttLogged)
                {
                    _rttLogged = true;
                    System.Console.WriteLine($"[FaultInjection] TestTransport: RTT emulation active ({rtt}ms round-trip)");
                }
                long releaseAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (rtt / 2);
                _delayedMessages.Add((releaseAt, fromPeerId, data));
                return;
            }
#endif
            Enqueue(fromPeerId, data);
        }

        private void Enqueue(int fromPeerId, byte[] data)
        {
            if (DropIncoming != null && DropIncoming(fromPeerId, data))
                return;
            int latency = LinkLatencyFrames;
            if (fromPeerId != 0 && _peers.TryGetValue(fromPeerId, out var sender))
                latency += sender.LinkLatencyFrames;
            if (latency > 0)
                _latencyHeld.Add((_frame + latency, fromPeerId, data));
            else
                _incomingMessages.Enqueue((fromPeerId, data));
        }

        private void ReceiveAndBroadcast(int fromPeerId, byte[] data)
        {
            // Host also receives
            if (!_blockedPeers.Contains(fromPeerId) && !_blockedPeers.Contains(_peerId))
                Enqueue(fromPeerId, data);

            // Forward to other clients (excluding sender)
            if (!ForwardGuestBroadcasts)
                return;
            foreach (var kvp in _peers)
            {
                if (kvp.Key != fromPeerId)
                {
                    kvp.Value.ReceiveMessage(fromPeerId, data);
                }
            }
        }

        private void NotifyPeerConnected(int peerId)
        {
            OnPeerConnected?.Invoke(peerId);
        }

        private void NotifyOrDeferPeerDisconnected(int peerId)
        {
            if (DeferPeerDisconnected)
                _deferredPeerDisconnects.Add(peerId);
            else
                NotifyPeerDisconnected(peerId);
        }

        private void NotifyPeerDisconnected(int peerId)
        {
            OnPeerDisconnected?.Invoke(peerId);
        }

        /// <summary>
        /// Discards all queued incoming messages (test helper). Models a resync-snap resume:
        /// a stalled peer's queued send sweep contains the exact-stall-tick cmd, which would
        /// mask the frontier-ahead-landing recovery shape.
        /// </summary>
        public int DrainIncomingMessages()
        {
            int count = _incomingMessages.Count + _latencyHeld.Count;
            _incomingMessages.Clear();
            _latencyHeld.Clear();
            return count;
        }

        /// <summary>
        /// Blocks message send/receive for a specific peer (for fault injection).
        /// </summary>
        public static void BlockPeer(int peerId) => _blockedPeers.Add(peerId);

        /// <summary>
        /// Unblocks message send/receive for a specific peer.
        /// </summary>
        public static void UnblockPeer(int peerId) => _blockedPeers.Remove(peerId);

        /// <summary>
        /// Resets all instances (for tests).
        /// </summary>
        public static void Reset()
        {
            _hostInstance = null;
            _peers.Clear();
            _nextPeerId = 1;
            _blockedPeers.Clear();
            _frame = 0;
#if KLOTHO_FAULT_INJECTION
            _rttLogged = false;
#endif
        }

        /// <summary>
        /// Number of connected peers (host only).
        /// </summary>
        public int PeerCount => _isHost ? _peers.Count : 0;
    }
}
