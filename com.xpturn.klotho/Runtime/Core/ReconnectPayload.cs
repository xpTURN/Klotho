using xpTURN.Klotho.Network;

namespace xpTURN.Klotho.Core
{
    /// <summary>
    /// Server payload collected by KlothoConnection on the cold-start Reconnect path.
    /// Valid only when ConnectionResult.Kind == JoinKind.Reconnect.
    /// Mirrors LateJoinPayload — AcceptMessage carries SessionConfig + PlayerIds, FullState is held separately
    /// for engine seeding.
    /// </summary>
    public class ReconnectPayload
    {
        /// <summary>
        /// The original ReconnectAcceptMessage sent by the host — contains SessionConfig block / RandomSeed /
        /// Roster / SharedClock data.
        /// </summary>
        public ReconnectAcceptMessage AcceptMessage { get; set; }

        public int FullStateTick { get; set; }
        public byte[] FullStateData { get; set; }
        public long FullStateHash { get; set; }

        /// <summary>
        /// The newest tick at which the host holds this player's command, from the full state response
        /// (FullStateResponseMessage.NewestHeldTick). The reconnecting peer sends nothing for that tick or an
        /// earlier one, where the host keeps what the app sent before it restarted. int.MinValue when not carried.
        /// </summary>
        public int FullStateNewestHeldTick { get; set; } = int.MinValue;

        /// <summary>
        /// The newest sequence number of this player's reliable commands the host has taken, from the full state
        /// response (FullStateResponseMessage.NewestReliableSequence). The reconnecting peer numbers its own from the one
        /// after it: every peer drops a sequence number the app already used before it restarted. -1 when none was taken
        /// and when not carried.
        /// </summary>
        public int FullStateNewestReliableSequence { get; set; } = -1;

        /// <summary>
        /// The reconnecting player's join tick when it joined late, from the host's accept
        /// (ReconnectAcceptMessage.JoinTick). The reconnecting peer sends none of its commands for an earlier tick and
        /// takes none, as a late joiner does before its join tick. int.MinValue for a player that joined at the start
        /// and when not carried.
        /// </summary>
        public int JoinTick { get; set; } = int.MinValue;
    }
}
