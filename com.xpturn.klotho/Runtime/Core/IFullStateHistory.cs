namespace xpTURN.Klotho.Core
{
    /// <summary>
    /// A simulation that can serialize the full state of a tick it still holds a rollback snapshot of. A peer-to-peer
    /// host serves a full state at the end of its verified ticks through it, or to a spectator at an earlier one, so the
    /// state holds only verified inputs; a simulation that does not implement it is served at the host's current tick.
    /// </summary>
    public interface IFullStateHistory
    {
        /// <summary>
        /// Serializes the full state at <paramref name="tick"/> and its hash, as
        /// <see cref="ISimulation.SerializeFullStateWithHash"/> would at that tick, leaving the current state as it was.
        /// Returns false when no snapshot of that tick is held.
        /// </summary>
        bool TrySerializeFullStateAt(int tick, out byte[] data, out long hash);
    }
}
