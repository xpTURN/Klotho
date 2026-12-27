using System;
using System.Collections.Concurrent;
using System.Net;

using LiteNetLib.Layers;

namespace xpTURN.Klotho.LiteNetLib
{
    /// <summary>
    /// Drops a peer's fragment of a message with more fragments than the transport takes, before LiteNetLib makes room
    /// for that message: it sizes it from the fragment count each fragment carries. Runs on the receive thread; the
    /// senders are handed over through <see cref="TryTakeRefused"/>.
    /// </summary>
    internal sealed class InboundFragmentFilter : PacketLayerBase
    {
        // LiteNetLib's packet header: property in the low five bits of the first byte, whose high bit marks a fragment.
        // A fragment carries, after its channeled header (4), a fragment id (2), its part (2) and the part count (2).
        private const int PropertyMask = 0x1F;
        private const int FragmentedFlag = 0x80;
        private const int MergedProperty = 13;
        private const int FragmentCountOffset = 8;
        private const int FragmentHeaderBytes = 10;

        // What one fragment carries at the smallest MTU, the one a connection has without MTU discovery.
        internal const int FragmentPayloadBytes = 1024 - FragmentHeaderBytes;

        private const int MaxRefused = 32;

        private readonly ConcurrentQueue<(IPAddress address, int port)> _refused = new ConcurrentQueue<(IPAddress, int)>();
        private volatile int _maxFragments;

        internal InboundFragmentFilter() : base(0) { }

        // 0 is no limit.
        internal void SetMaxMessageBytes(int bytes)
            => _maxFragments = bytes <= 0 ? 0 : (int)(((long)bytes + FragmentPayloadBytes - 1) / FragmentPayloadBytes);

        internal int RefusedCount => _refused.Count;

        internal bool TryTakeRefused(out IPAddress address, out int port)
        {
            bool taken = _refused.TryDequeue(out var sender);
            address = sender.address;
            port = sender.port;
            return taken;
        }

        public override void ProcessInboundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int length)
        {
            int max = _maxFragments;
            if (max == 0 || !CarriesTooMany(data, 0, length, max))
                return;
            length = 0; // LiteNetLib drops an empty packet
            if (_refused.Count < MaxRefused)
                _refused.Enqueue((endPoint.Address, endPoint.Port));
        }

        public override void ProcessOutBoundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int offset, ref int length) { }

        private static bool CarriesTooMany(byte[] data, int start, int length, int max)
        {
            if (length < 1)
                return false;
            if ((data[start] & PropertyMask) != MergedProperty)
                return (data[start] & FragmentedFlag) != 0 && length >= FragmentHeaderBytes
                    && BitConverter.ToUInt16(data, start + FragmentCountOffset) > max;

            // A merged packet: [size (2)][packet] after its one-byte header, the packets may be merged ones too.
            int end = start + length;
            int pos = start + 1;
            while (pos + 2 <= end)
            {
                int size = BitConverter.ToUInt16(data, pos);
                pos += 2;
                if (size == 0 || end - pos < size)
                    return false;
                if (CarriesTooMany(data, pos, size, max))
                    return true;
                pos += size;
            }
            return false;
        }
    }
}
