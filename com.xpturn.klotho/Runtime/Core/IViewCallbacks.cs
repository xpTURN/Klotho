namespace xpTURN.Klotho.Core
{
    /// <summary>
    /// View-side callbacks — client-only.
    /// Non-deterministic code is allowed (UI, animation, spawn commands, etc.).
    /// Not called on a spectator: use the engine's events and the session observer there.
    /// </summary>
    public interface IViewCallbacks
    {
        /// <summary>
        /// Invoked when the game starts (spawn commands, UI initialization, etc.).
        /// Called after Start() completes.
        /// </summary>
        void OnGameStart(IKlothoEngine engine);

        /// <summary>
        /// Invoked after a tick is executed (view refresh, etc.).
        /// </summary>
        void OnTickExecuted(int tick);

        /// <summary>
        /// Invoked when Late Join, or the restart of an app to reconnect, completes — game code runs initial logic
        /// here, such as spawn commands. After a restart the player's character may already be in the world.
        /// The invocation timing depends on the mode:
        ///  - **SD mode**: immediately after catchup ends and the warmup burst completes (~100ms delay).
        ///    `CurrentTick` is already ahead by `SDInputLeadTicks` — commands sent here with
        ///    `CurrentTick + InputDelay` will fall inside the server's acceptance window.
        ///  - **P2P mode**: once the host has told this peer that it stopped filling in for it — one round trip after
        ///    the CatchingUp → Active transition. Commands sent until then are dropped, except system commands. A reliable
        ///    one (`IssueOnce` of an `IReliableCommand`) sent while this peer catches up goes out as the catch-up ends.
        /// Invoked after OnCatchupComplete (empty input prefill).
        /// </summary>
        void OnLateJoinActivated(IKlothoEngine engine);
    }
}
