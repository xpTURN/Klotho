using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    public enum FullStateKind : byte
    {
        Unicast = 0,
        CorrectiveReset,
        InitialState,
    }

    [KlothoSerializable(MessageTypeId = NetworkMessageType.FullState)]
    public partial class FullStateResponseMessage : NetworkMessageBase
    {
        [KlothoOrder]
        public int Tick;

        [KlothoOrder]
        public long StateHash;

        [KlothoOrder]
        public byte[] StateData;

        [KlothoOrder]
        public byte Kind;

        // Diagnostic fingerprint of the sender's static environment (static colliders folded with
        // the navigation fingerprint). The receiver compares it against its own to
        // surface a static/navmesh mismatch at join time (neither is in StateHash).
        // 0 means "not provided" — both producers avoid 0, so the receiver skips it.
        [KlothoOrder]
        public long StaticFingerprint;

        // P2P host's response to a player — late join, reconnect or resync: the newest tick past the host's last
        // verified tick at which the host holds the receiving player's command, an unsealed empty one aside, or that
        // verified tick when it holds none. After the full state of a reconnect, within the session or by an app restarted
        // to reconnect, or of a resync clears its inputs, the peer goes on from there; a late joiner does not read it.
        // A spectator's response and the corrective-reset broadcast carry Tick - 1, and the SD server leaves it at
        // 0; none of them is read.
        [KlothoOrder]
        public int NewestHeldTick;

        // P2P host's response to a player: the newest sequence number of the receiving player's reliable commands the
        // host has taken, or -1 when it has taken none. The state holds the effect of those up to it, or the catch-up
        // brings them. The peer drops its own copies of them and sends the later ones again after the full state of a
        // reconnect within the session or of a resync; an app restarted to reconnect numbers its own from the one after
        // it. Every other response, the SD server's included, carries -1, and none of them is read.
        [KlothoOrder]
        public int NewestReliableSequence = -1;

        public FullStateKind KindEnum
        {
            get => (FullStateKind)Kind;
            set => Kind = (byte)value;
        }
    }
}
