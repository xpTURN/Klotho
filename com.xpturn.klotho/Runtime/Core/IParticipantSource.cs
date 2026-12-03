using System.Collections.Generic;

namespace xpTURN.Klotho.Core
{
    /// <summary>
    /// A simulation whose state holds the players that have taken part in the session. A peer-to-peer engine reads
    /// it to rebuild its roster after a corrective reset or a resync has replaced the state.
    /// </summary>
    internal interface IParticipantSource
    {
        /// <summary>
        /// Adds to <paramref name="into"/> the id of every player the current state holds as a participant. A player
        /// that has left is still one. Returns false and adds nothing when the simulation does not track participants.
        /// </summary>
        bool TryCollectParticipantIds(List<int> into);
    }
}
