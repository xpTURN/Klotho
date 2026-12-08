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

        public FullStateKind KindEnum
        {
            get => (FullStateKind)Kind;
            set => Kind = (byte)value;
        }
    }
}
