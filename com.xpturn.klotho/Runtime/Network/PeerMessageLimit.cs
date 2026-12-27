namespace xpTURN.Klotho.Network
{
    /// <summary>
    /// The largest message an authority — a peer-to-peer host or a server — takes from a peer.
    /// </summary>
    internal static class PeerMessageLimit
    {
        internal const int Default = 16384;

        // 0 is no limit. A first message may take MaxPreAuthMessageBytes, so a limit is never below it.
        internal static int Normalize(int bytes)
        {
            if (bytes <= 0)
                return 0;
            return bytes < PlayerJoinMessage.MaxPreAuthMessageBytes ? PlayerJoinMessage.MaxPreAuthMessageBytes : bytes;
        }
    }

    /// <summary>
    /// A network service that knows how large a command of its own the authority takes.
    /// </summary>
    internal interface IOwnCommandLimit
    {
        /// <summary>Serialized size of the largest command, int.MaxValue where nothing limits it.</summary>
        int MaxOwnCommandBytes { get; }
    }
}
