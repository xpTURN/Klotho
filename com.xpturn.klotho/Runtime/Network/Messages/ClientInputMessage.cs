using System;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    /// <summary>
    /// Client → server: send input (Unreliable, or Reliable when the unacked inputs already fill one packet)
    /// </summary>
    [KlothoSerializable(MessageTypeId = NetworkMessageType.ClientInput)]
    public partial class ClientInputMessage : NetworkMessageBase
    {
        [KlothoOrder]
        public int Tick;

        [KlothoOrder]
        public int PlayerId;

        [KlothoOrder]
        public byte[] CommandData;

        [NonSerialized]
        public int CommandDataLength;

        [NonSerialized]
        internal int _commandDataOffset;

        [NonSerialized]
        internal byte[] _sourceBuffer;

        public ReadOnlySpan<byte> CommandDataSpan
        {
            get
            {
                if (_sourceBuffer != null)
                    return _sourceBuffer.AsSpan(_commandDataOffset, CommandDataLength);
                int len = CommandDataLength > 0 ? CommandDataLength : (CommandData?.Length ?? 0);
                return CommandData.AsSpan(0, len);
            }
        }

        // header(1) + Tick(4) + PlayerId(4) + length prefix(4)
        internal const int HeaderBytes = 1 + 4 + 4 + 4;

        public override int GetSerializedSize()
        {
            return HeaderBytes + CommandDataSpan.Length;
        }

        protected override void SerializeData(ref SpanWriter writer)
        {
            writer.WriteInt32(Tick);
            writer.WriteInt32(PlayerId);
            var span = CommandDataSpan;
            writer.WriteInt32(span.Length);
            if (span.Length > 0)
                writer.WriteRawBytes(span);
        }

        protected override void DeserializeData(ref SpanReader reader)
        {
            Tick = reader.ReadInt32();
            PlayerId = reader.ReadInt32();
            int len = reader.ReadInt32();
            // One bound for both branches: without it the copying branch reads a negative length as no data.
            if (len < 0 || len > reader.Remaining)
                throw new System.IO.InvalidDataException($"ClientInput: length {len} does not fit the {reader.Remaining} remaining bytes");
            _sourceBuffer = reader.SourceBuffer;
            if (_sourceBuffer != null)
            {
                _commandDataOffset = reader.SourceOffset + reader.Position;
                CommandDataLength = len;
                CommandData = null;
                reader.Skip(len);
            }
            else
            {
                CommandData = len > 0 ? reader.ReadRawBytes(len).ToArray() : null;
                CommandDataLength = len;
                _commandDataOffset = 0;
            }
        }
    }
}
