using System;
using xpTURN.Klotho.Network;

namespace xpTURN.Klotho.Core
{
    /// <summary>
    /// Tracks a reliable command issued via <see cref="IKlothoEngine.IssueOnce"/>. The framework
    /// retries the command on the configured cadence and escalates lead margin on PastTick reject
    /// until either (a) the caller resolves via <see cref="Confirm"/> (state-driven ack), or
    /// (b) the framework receives a wire-level ack (Duplicate reject, when policy enables it),
    /// or (c) the caller abandons via <see cref="Cancel"/>.
    /// </summary>
    public interface IReliableCommandHandle
    {
        /// <summary>Command type id of the first sent cmd. Retries must produce the same type — used to filter reject events.</summary>
        int CommandTypeId { get; }

        /// <summary>
        /// Number of times the command was sent, or was held to be sent later (initial + retries). One that was dropped is
        /// not counted, so it can be 0 after <see cref="IKlothoEngine.IssueOnce"/>. A reliable command
        /// (<c>IReliableCommand</c>) that the engine sends again because of a full state is not counted, but a peer-to-peer
        /// guest's next retry comes right after that state, and is counted unless the host has the command already or this
        /// guest still holds it. One of a peer-to-peer host stays at 1: no retry of it is sent. One of a ServerDriven client
        /// has no retries: it counts as 1 from the start, also when it is lost on the way.
        /// </summary>
        int IssueCount { get; }

        /// <summary>Per-command extra delay currently applied to retries. Bumped on PastTick reject by ExtraDelayStep, capped at ExtraDelayMax.</summary>
        int CurrentExtraDelay { get; }

        /// <summary>True once the handle has been resolved (via Confirm, Duplicate ack, or Cancel).</summary>
        bool IsResolved { get; }

        /// <summary>
        /// Target tick of the last send, without the engine's RecommendedExtraDelay
        /// (= sendTick + InputDelay + CurrentExtraDelay, where sendTick is the tick at which the
        /// last InputCommand was emitted): the command itself goes out for a tick at least that much later. -1 if no send has
        /// happened yet or since the last resync or reconnect (<see cref="IKlothoEngine.OnResyncCompleted"/>), and for a
        /// command that holds no input slot (<c>ISystemCommand</c>, and so every <c>IReliableCommand</c>). Used by the
        /// caller's OnPollInput to skip emitting per-tick filler cmds that would collide with this slot.
        /// </summary>
        int OutstandingTargetTick { get; }

        /// <summary>
        /// Returns true if a sender.Send at the given OnPollInput tick would collide with the
        /// outstanding retry's target tick (single cmd per (tick, playerId) slot, which keeps the first one: the input
        /// would be lost).
        /// </summary>
        bool WouldCollideAt(int pollTick);

        /// <summary>
        /// State-driven ack — caller observed the commit via the simulation frame (e.g. character entity exists).
        /// Fires <see cref="OnResolved"/>. Idempotent — subsequent calls after IsResolved are no-ops.
        /// </summary>
        void Confirm();

        /// <summary>Caller abandons retry (e.g. match ended before commit). Fires <see cref="OnResolved"/>.</summary>
        void Cancel();

        /// <summary>Fired when the framework receives a reject for this handle's cmd (regardless of whether it resolves).</summary>
        event Action<RejectionReason> OnRejected;

        /// <summary>Fired exactly once when the handle becomes resolved.</summary>
        event Action OnResolved;
    }
}
