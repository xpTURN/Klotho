using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    /// <summary>
    /// P2P guest → host (ReliableOrdered): this guest's catch-up has ended and it sends its own commands from
    /// <see cref="FirstOwnTick"/> on. A late joiner or an app restarted to reconnect sends it when its engine ends
    /// the catch-up, before its first command; a guest that reconnected within the session or took a resync sends
    /// it when it applies the full state, or the fresh one it then asked for. The host keeps the guest's catch-up —
    /// verified input batches and its stand-in empty commands for the guest's player — until it has this message.
    /// <para>P2P host → guest (ReliableOrdered), as the answer to it: the host has stopped standing in for the guest,
    /// and <see cref="FirstOwnTick"/> is the last tick it filled for the guest's player, or int.MinValue when it filled
    /// none. The guest sends empty commands only until it has this answer, and its own from the tick after.</para>
    /// </summary>
    [KlothoSerializable(MessageTypeId = NetworkMessageType.CatchupComplete)]
    public partial class CatchupCompleteMessage : NetworkMessageBase
    {
        [KlothoOrder]
        public int PlayerId;

        /// <summary>Guest → host: the first tick of this guest's own commands. Host → guest: the last tick the host filled for it.</summary>
        [KlothoOrder]
        public int FirstOwnTick;
    }
}
