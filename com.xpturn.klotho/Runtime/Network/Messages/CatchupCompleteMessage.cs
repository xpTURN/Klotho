using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    /// <summary>
    /// P2P guest → host (ReliableOrdered): this guest's catch-up has ended and it sends its own commands from
    /// <see cref="FirstOwnTick"/> on. A late joiner or an app restarted to reconnect sends it when its engine ends
    /// the catch-up, before its first command; a guest that reconnected within the session or took a resync sends
    /// it when it applies the full state. The host keeps the guest's catch-up — verified input batches and its
    /// stand-in empty commands for the guest's player — until it has this message.
    /// </summary>
    [KlothoSerializable(MessageTypeId = NetworkMessageType.CatchupComplete)]
    public partial class CatchupCompleteMessage : NetworkMessageBase
    {
        [KlothoOrder]
        public int PlayerId;

        /// <summary>The first tick of this guest's own commands.</summary>
        [KlothoOrder]
        public int FirstOwnTick;
    }
}
