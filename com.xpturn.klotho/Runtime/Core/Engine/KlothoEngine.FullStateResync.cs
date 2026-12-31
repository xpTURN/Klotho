using System;
using System.Collections.Generic;
using xpTURN.Klotho.Logging;

using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Replay;

namespace xpTURN.Klotho.Core
{
    public partial class KlothoEngine
    {
        // Full state resync. internal so the resync-policy invariant
        // (ResyncPolicy.RESYNC_RESPONSE_COOLDOWN_MS < RESYNC_TIMEOUT_MS) can be pinned by a test:
        // a serve cooldown at or above this retry interval would drop every legitimate retry.
        internal const int RESYNC_TIMEOUT_MS = 5000;

        private enum ResyncState { None, Requested, Applying }
        private ResyncState _resyncState = ResyncState.None;
        private float _resyncElapsedMs;
        private int _resyncRetryCount;
        private bool _expectingFullState;

        // True while the SD Client is waiting for the server's initial FullState broadcast at session start.
        // Used for branching at the entry of HandleServerDrivenFullStateReceived and for blocking tick progression in the parent Update.
        // Mutually exclusive with _expectingFullState (Late Join).
        private bool _expectingInitialFullState;

        // Full state cache (host side)
        private byte[] _cachedFullState;
        private long _cachedFullStateHash;
        private int _cachedFullStateTick = -1;
        private bool _staticMismatchLogged;

        // Registration audit for the fingerprint sources — see AuditFingerprintSources. One shot per
        // engine: the flag records that the AUDIT RAN, not that it warned, so a source registered after
        // the first fingerprint call is never re-examined (a deliberate limit — the sibling startup
        // warning has the same, earlier, snapshot horizon).
        private bool _fingerprintSourcesAudited;

        // Counts FullStateResponse messages dropped by the silent-ignore guard in
        // HandleFullStateReceived (received outside Requested / expectingFullState state).
        // Exposed to the network-service telemetry emitter.
        private int _unexpectedFullStateDropCount;

        // Whether the last full state received was applied: false when it was ignored or the retreat guard skipped it.
        private bool _lastFullStateApplied;
        internal bool LastFullStateApplied => _lastFullStateApplied;
        internal int UnexpectedFullStateDropCount => _unexpectedFullStateDropCount;

        // The requests of this guest's resync whose answer has not arrived — a timed-out request is still answered — and
        // the tick of the last resync state applied. A later answer that arrives once the resync is applied is applied
        // too (HandleFullStateReceived): the host registered this guest's catch-up anew when it answered the later
        // request, from the tick it served then. Cleared when no answer is awaited any more: a reconnect, a resync given
        // up, the end of the session. A corrective reset leaves them: the host may answer a request it takes after it.
        private int _resyncAnswersAwaited;
        internal bool AwaitsResyncAnswer => _resyncAnswersAwaited > 0;
        private int _lastResyncAppliedTick = int.MinValue;

        // Whether the last full state applied was such a later answer. The network service sends this guest's
        // CatchupComplete again after it.
        internal bool LastFullStateWasLaterResyncAnswer { get; private set; }

        // Peer-to-peer guest: its own reliable commands, in sequence order, from when it asks for a full state, loses its
        // link or starts from the state it came in with, until it goes on from the state it applied and its catch-up, if it
        // runs one, has ended. They are neither stored nor sent meanwhile, so the sequence number the host sends with the
        // state stays the newest the host has taken: a command sent in between could run on the host at a tick this guest
        // never runs it at, or one the host has stood in for this guest at. Applying a later state adds those the input
        // buffer held (ResetInputsAfterFullState).
        private bool _holdsOwnReliableCommands;
        private readonly List<ICommand> _heldReliableCommands = new List<ICommand>();

        // The held command InputCommand is given to send, which it does not hold again.
        private ICommand _releasedReliableCommand;

        // How long the commands are held after a state is applied while another answer is awaited, and for how long they
        // have been. A guest that gave its resync up holds them for as long as a request waits for its answer at most.
        private const float ReliableHoldMs = ResyncPolicy.RESYNC_RESPONSE_COOLDOWN_MS + 500f;
        private float _reliableHoldMs;

        // The answers still awaited when the hold last ended without them: the host answers the requests that reach it
        // before the guest has its answer with a single state, so as many may never come. The commands are not held for
        // them again. One that comes is taken as any other.
        private int _resyncAnswersOverdue;

        // Set when this guest gives its resync up. Its ticks stand far behind the host's then, and a command sent at one
        // of them reaches the host past its rollback window: the commands wait for the host's corrective reset, or the
        // next full state, which brings the guest back to the host's ticks.
        private bool _holdsUntilReset;

        // FullStateResponseMessage.NewestReliableSequence of the last such state applied: this guest's reliable commands
        // up to it are the host's to bring, and InputCommand drops this guest's copies.
        private int _hostReliableSequence = -1;

        // The tick of the last full state this host served, and its current tick then. The network service registers
        // the requester's catch-up from the served tick.
        internal int LastServedFullStateTick { get; private set; } = -1;
        internal int LastServedFullStateAtTick { get; private set; } = -1;

        // Local tick-0 state hash, for the bootstrap-FullState comparison in HandleFullStateReceived.
        // 0 = unavailable (see where it is written), and the comparison is then skipped.
        private long _bootstrapStateHash;

        // Counts hash-mismatch observations in ApplyFullState. Quantifies the residual
        // divergence frequency — operational input for corrective-reset priority.
        private int _resyncHashMismatchCount;
        internal int ResyncHashMismatchCount => _resyncHashMismatchCount;

        // Per-peer desync escalation state. Keyed by remotePlayerId; the post-apply
        // self-state-mismatch bridge uses SelfDesyncPeerKey. A match with one peer no longer wipes
        // another peer's accumulation, so 3+-player partial desyncs reach the resync threshold.
        //  - _desyncCountByPeer:          consecutive desync count per peer (the escalation counter).
        //  - _lastCountedDesyncTickByPeer: per-peer dedup — LAST (most-recent-arrival) counted tick;
        //    one count per (peer, tick).
        //  - _lastMismatchedTickByPeer:    per-peer MAX mismatched tick — the forward-progress gate
        //    for clearing a peer's counter on a recovery match. NOT mergeable with the dedup field:
        //    LAST vs MAX diverge under non-consecutive out-of-order arrival.
        private readonly Dictionary<int, int> _desyncCountByPeer = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _lastCountedDesyncTickByPeer = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _lastMismatchedTickByPeer = new Dictionary<int, int>();
        private const int SelfDesyncPeerKey = -1;

        // Per player id, the newest tick whose sync hash matched this peer's (int.MinValue: none). The host skips the
        // rung-1 rollback of a mismatch with one peer when another peer matched at that tick or later (HandleNetworkDesync).
        private int[] _newestMatchedTickByPlayer = Array.Empty<int>();

        // Peak per-peer desync count reached during the match. Quantifies divergence
        // pressure: low peak = sporadic, high peak ≥ DesyncThresholdForResync = repeated
        // escalation. Resets when the desync streak ends.
        private int _consecutiveDesyncPeak;
        internal int ConsecutiveDesyncPeak => _consecutiveDesyncPeak;

        // Total RequestFullStateResync invocations across the match. Separate from
        // _resyncRetryCount which resets after a completed resync; this counter never resets
        // so the operator sees the lifetime resync-request burden. Update compares it too, to tell a request
        // sent in the same update.
        private int _resyncRequestTotalCount;
        internal int ResyncRequestTotalCount => _resyncRequestTotalCount;

        // Desync detections that occur after at least one successful resync — i.e. the
        // resync recovered to a clean state and the match diverged again. A high value
        // signals non-deterministic serialization or a persistent state bug.
        private int _postResyncDesyncCount;
        internal int PostResyncDesyncCount => _postResyncDesyncCount;

        private bool _hasCompletedResync;

        // Corrective Reset
        private long _lastCorrectiveResetMs;
        // Tick (frame) of the most recent corrective-reset broadcast. A guest failure report whose
        // divergence tick predates this is stale (in-flight, sent before the guest could apply the
        // reset) and must not abort an exhausted budget — only a report at/after the reset tick
        // means the reset itself failed to converge.
        private int _lastCorrectiveResetTick = -1;
        internal int LastCorrectiveResetTick => _lastCorrectiveResetTick;

        // The newest of this peer's reliable commands the last corrective reset discarded, by sequence number, or -1.
        private int _ownReliableSequenceAtReset = -1;

        // Recovery ladder rungs 3-4: host-side corrective-reset attempt budget,
        // fed by guest ResyncFailureReport messages. Attempts decay back to zero after a quiet
        // period (max(CorrectiveResetCooldownMs x 2, ResyncMaxRetries x RESYNC_TIMEOUT_MS +
        // CorrectiveResetCooldownMs) without reports — must exceed the worst-case RetryExhausted
        // cadence) so isolated episodes hours apart do not accumulate toward an abort.
        private int _correctiveResetAttempts;
        private long _lastResyncFailureReportMs;

        /// <summary>
        /// Event handler for ReplaySystem.OnInitialStateSnapshotSet.
        /// When the game code calls SetInitialStateSnapshot(data, hash, tick), fills _cachedFullState* based on tick 0.
        /// The tick is deliberately NOT taken from the caller here: _cachedFullStateTick goes out on the wire
        /// (SendFullStateResponse in the SD bootstrap-timeout path), so relabelling it would change a wire value.
        /// It is harmless today because the only sender is the SD SERVER, whose snapshot really is tick 0 — an
        /// SD client's mid-match snapshot is mislabelled in this cache but never sent. The replay file records
        /// the true tick separately (IReplayMetadata.InitialStateTick).
        /// The SD Server later reuses this cache in BroadcastFullState at the tail of HandleGameStart.
        /// On P2P / SD Client the cache is not broadcast, but it is always set for consistency and future reuse.
        /// </summary>
        private void HandleInitialStateSnapshotSet(byte[] snapshot, long hash)
        {
            _cachedFullState = snapshot;
            _cachedFullStateHash = hash;
            _cachedFullStateTick = 0;
        }

        #region Full State Resync

        /// <summary>
        /// Returns true when a corrective reset was actually broadcast — cooldown-suppressed
        /// or guarded calls return false so they do not consume a rung-3 attempt.
        /// </summary>
        private bool TryCorrectiveReset(int divergenceTick)
        {
            if (!_networkService.IsHost) return false;
            if (State.IsEnded()) return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastCorrectiveResetMs < _simConfig.CorrectiveResetCooldownMs)
            {
                _logger?.KWarning($"[KlothoEngine][CorrectiveReset] cooldown active, skip (elapsed={now - _lastCorrectiveResetMs}ms)");
                return false;
            }
            _lastCorrectiveResetMs = now;
            _lastCorrectiveResetTick = CurrentTick;

            // A command taken this update rolls back at its end (RequestRollback). The state sent is the one with that
            // rollback run: the reset discards every command before its tick.
            FlushPendingRollback();

            if (_cachedFullStateTick != CurrentTick)
            {
                var (data, hash) = _simulation.SerializeFullStateWithHash();
                _cachedFullState = data;
                _cachedFullStateHash = hash;
                _cachedFullStateTick = CurrentTick;
            }

            _logger?.KWarning($"[KlothoEngine][CorrectiveReset] broadcast: tick={CurrentTick}, divergenceTick={divergenceTick}");
            _networkService.BroadcastFullState(CurrentTick, _cachedFullState, _cachedFullStateHash, FullStateKind.CorrectiveReset);

            // Host self-apply — mirrors HandleFullStateReceived post-processing (host does not receive
            // its own broadcast). CorrectiveReset allows retreat, so the result is never Skipped.
            // Capture the pre-reset verified tick BEFORE ApplyFullState (ResetTransient below overwrites
            // _lastVerifiedTick to CurrentTick-1, which would include unrecorded predicted ticks). F47:
            // the reset's state jump has no replay record, so truncate here too — the host originates
            // every corrective reset and must not leave its own replay running past the jump (M1).
            int preResetTotalTicks = ComputeReplayTotalTicks();
            ApplyFullState(CurrentTick, _cachedFullState, _cachedFullStateHash, ApplyReason.CorrectiveReset);
            TruncateReplayForStateJump(ApplyReason.CorrectiveReset, preResetTotalTicks, CurrentTick);
            ResetInputsAfterFullState(CurrentTick, correctiveReset: true);
            ResetTransientSyncStateAfterFullState(CurrentTick);
            // A guest verifies a tick only with the host's input for it, so the last tick the host has sent an
            // input for is the last one a guest can have hashed before this reset reaches it.
            (_networkService as KlothoNetworkService)?.IgnoreRemoteSyncHashesThrough(Math.Max(CurrentTick - 1, _lastSentCmdTick));
            _lastMatchedSyncTick = CurrentTick;
            _prevMatchedSyncTick = 0;
            ClearPerPeerDesyncState();
            _resyncRetryCount = 0;
            return true;
        }

        private void HandleHashMismatchForCorrectiveReset(int tick, long localHash, long remoteHash)
        {
            TryCorrectiveReset(tick);
        }

        /// <summary>
        /// Host-side handler for guest ResyncFailureReport messages (recovery ladder rungs 3-4).
        /// Spends one corrective-reset attempt per report; when the budget
        /// (CorrectiveResetMaxAttempts) is exhausted, either broadcasts MatchAbort and aborts
        /// locally (AutoAbortOnRecoveryExhausted) or logs an error and defers to the game layer.
        /// Cooldown-suppressed resets do not consume attempts. When the budget is exhausted, a
        /// report whose divergence tick predates the latest reset is stale (in-flight before the
        /// guest applied that reset) and is absorbed rather than aborting — only a report at/after
        /// the reset tick proves the reset failed and warrants the abort. The
        /// decay quiet-period is derived from the worst-case report cadence;
        /// see _correctiveResetAttempts.
        /// </summary>
        private void HandleResyncFailureReported(int playerId, int tick)
        {
            if (!_networkService.IsHost) return;
            if (State.IsEnded()) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Quiet period must exceed the WORST-CASE report cadence — RetryExhausted reports
            // can only arrive every ResyncMaxRetries × RESYNC_TIMEOUT_MS; a shorter window
            // decays the budget before every increment and rung 4 becomes unreachable.
            // Defaults: max(10s, 3×5s + 5s) = 20s.
            long decayQuietMs = Math.Max(
                _simConfig.CorrectiveResetCooldownMs * 2L,
                (long)_simConfig.ResyncMaxRetries * RESYNC_TIMEOUT_MS + _simConfig.CorrectiveResetCooldownMs);
            if (_lastResyncFailureReportMs > 0 && now - _lastResyncFailureReportMs > decayQuietMs)
            {
                _logger?.KInformation($"[KlothoEngine][RecoveryLadder] attempt budget decayed after quiet period ({now - _lastResyncFailureReportMs}ms), attempts {_correctiveResetAttempts} -> 0");
                _correctiveResetAttempts = 0;
            }
            _lastResyncFailureReportMs = now;

            if (_correctiveResetAttempts >= _simConfig.CorrectiveResetMaxAttempts)
            {
                // The budget is spent — but a report whose divergence tick PREDATES the latest
                // corrective reset is stale: it was in flight before the guest could apply that
                // reset, so it is answering pre-reset state and must not abort a reset that has not
                // yet had a chance to converge. A report at/after the reset tick
                // means the guest applied the reset and still diverges — the reset failed, so abort.
                // (Time-based cooldown was the wrong signal: under zero latency a fresh post-reset
                // report arrives within the cooldown yet legitimately warrants an abort.)
                // Gating only the exhaustion path (not the climb below) leaves the budget-build and
                // the host self-detection reset cadence untouched.
                if (_lastCorrectiveResetTick >= 0 && tick < _lastCorrectiveResetTick)
                {
                    _logger?.KInformation($"[KlothoEngine][RecoveryLadder] stale exhausted report absorbed (reportTick={tick} < lastResetTick={_lastCorrectiveResetTick}): playerId={playerId}");
                    return;
                }
                if (_simConfig.AutoAbortOnRecoveryExhausted)
                {
                    _logger?.KError($"[KlothoEngine][RecoveryLadder] exhausted ({_correctiveResetAttempts}/{_simConfig.CorrectiveResetMaxAttempts}), aborting match: playerId={playerId}, tick={tick}");
                    _networkService.BroadcastMatchAbort((byte)AbortReason.StateDivergence);
                    AbortMatch(AbortReason.StateDivergence);
                }
                else
                {
                    _logger?.KError($"[KlothoEngine][RecoveryLadder] exhausted ({_correctiveResetAttempts}/{_simConfig.CorrectiveResetMaxAttempts}) but AutoAbortOnRecoveryExhausted=false — game layer must decide: playerId={playerId}, tick={tick}");
                }
                return;
            }

            _logger?.KWarning($"[KlothoEngine][RecoveryLadder] resync failure reported: playerId={playerId}, tick={tick}, attempts={_correctiveResetAttempts}/{_simConfig.CorrectiveResetMaxAttempts}");
            if (TryCorrectiveReset(tick))
                _correctiveResetAttempts++;
        }

        /// <summary>
        /// Guest-side handler for the host's MatchAbort broadcast (rung 4).
        /// </summary>
        private void HandleMatchAbortReceived(int reason)
        {
            _logger?.KError($"[KlothoEngine][RecoveryLadder] MatchAbort received from host: reason={(AbortReason)reason}");
            AbortMatch((AbortReason)reason);
        }

        // A throw is contained: what comes after it tells the host that this peer has given up, or ends the match.
        private void RaiseResyncFailed()
        {
            try { OnResyncFailed?.Invoke(); }
            catch (Exception ex) { _logger?.KError($"[KlothoEngine][FullStateResync] an OnResyncFailed subscriber threw — ignored: {ex}"); }
        }

        internal void RequestFullStateResync()
        {
            if (_resyncState != ResyncState.None)
                return;

            if (_networkService.IsHost)
                return;

            _resyncRetryCount++;
            _resyncRequestTotalCount++;

            if (_resyncRetryCount > _simConfig.ResyncMaxRetries)
            {
                _logger?.KError($"[KlothoEngine][FullStateResync] failed: max retry count exceeded");
                RaiseResyncFailed();
                // Rung-3 escalation: local retries are exhausted — hand the episode
                // to the host's recovery ladder. Reset the retry counter so the desync path can
                // attempt fresh local resyncs if the host's corrective reset restores flow.
                _networkService.SendResyncFailureReport(CurrentTick, ResyncFailureReason.RetryExhausted, 0, 0);
                _resyncRetryCount = 0;
                // The answers asked for are no longer awaited: the network service stops expecting them with the
                // report, and one that arrives late is dropped as unexpected rather than applied as a later answer.
                _resyncAnswersAwaited = 0;
                _holdsUntilReset = true;
                _reliableHoldMs = 0f;
                return;
            }

            _resyncState = ResyncState.Requested;
            _resyncElapsedMs = 0;
            CloseFollowWindow();
            HoldOwnReliableCommands();

            _logger?.KWarning($"[KlothoEngine][FullStateResync] requested (attempt {_resyncRetryCount}/{_simConfig.ResyncMaxRetries})");
            _resyncAnswersOverdue = Math.Min(_resyncAnswersOverdue, _resyncAnswersAwaited);
            _resyncAnswersAwaited++;
            _networkService.SendFullStateRequest(CurrentTick);
        }

        // A network service that does not carry the host's sequence number leaves the commands as they are.
        private void HoldOwnReliableCommands()
        {
            _holdsOwnReliableCommands = _networkService is KlothoNetworkService;
            _holdsUntilReset = false;
            _reliableHoldMs = 0f;
        }

        // False when the list has the command already.
        private bool HoldReliableCommand(ICommand command)
        {
            int sequence = ((IReliableCommand)command).SequenceNumber;
            int index = _heldReliableCommands.Count;
            while (index > 0 && ((IReliableCommand)_heldReliableCommands[index - 1]).SequenceNumber > sequence)
                index--;
            if (index > 0 && ((IReliableCommand)_heldReliableCommands[index - 1]).SequenceNumber == sequence)
            {
                CommandPool.Return(command);
                return false;
            }
            _heldReliableCommands.Insert(index, command);
            return true;
        }

        // Once per update that runs ticks, after the network service's, and as a catch-up ends: this guest has applied the
        // full state it asked for, or given it up, and its CatchupComplete is out. A catch-up that ends while the guest
        // awaits another state, its link lost, releases nothing. While another answer to its resync may still come the
        // commands are held on too: the host leaves out of that state what reaches it after it has served it.
        // The answer comes once the host's cooldown has passed; a host that was sent several requests meanwhile answers
        // only the last, so the hold ends ReliableHoldMs after the state applied at the latest. A guest that gave its
        // resync up holds them until the host's reset (_holdsUntilReset), for RESYNC_TIMEOUT_MS at most. A frame counts
        // for one tick interval at most, so that a hitch does not use up the hold. A command the game issues while these
        // go out joins the list behind them.
        private void ReleaseHeldReliableCommands(float deltaTime)
        {
            if (!_holdsOwnReliableCommands || _resyncState == ResyncState.Requested)
                return;
            if (_holdsUntilReset || _resyncAnswersAwaited > _resyncAnswersOverdue || LiesTooFarBehindToSend())
            {
                _reliableHoldMs += Math.Min(deltaTime * 1000f, _simConfig.TickIntervalMs);
                if (_reliableHoldMs <= (_holdsUntilReset ? RESYNC_TIMEOUT_MS : ReliableHoldMs))
                    return;
                _resyncAnswersOverdue = _resyncAnswersAwaited;
            }
            while (_heldReliableCommands.Count > 0)
            {
                _releasedReliableCommand = _heldReliableCommands[0];
                _heldReliableCommands.RemoveAt(0);
                InputCommand(_releasedReliableCommand);
            }
            _holdsOwnReliableCommands = false;
        }

        // The host moves a reliable command that comes too late to a later tick, while this guest runs it at its own once
        // it has filled its slots up to there: before the end of the host's stand-ins is known it must not lie that far
        // behind when it sends one.
        private bool LiesTooFarBehindToSend()
            => _awaitsStandInEnd && _networkService is KlothoNetworkService service
                && CurrentTick < service.NewestTickTooLateForTheHost();

        internal void EndResyncWait() => _resyncState = ResyncState.None;

        // Set when a corrective reset has taken this guest back to a tick it no longer holds the commands of, and when a
        // full state it applied does not match its hash. It asks for a full state once the message that brought either is
        // done with (AskNextUpdate): the marker of the state just applied goes first, and the host drops every request it
        // holds of this guest when that comes.
        private bool _asksNextUpdate;

        private void AskNextUpdate()
        {
            if (!_asksNextUpdate)
                return;
            _asksNextUpdate = false;
            RequestFullStateResync();
        }

        private void CheckResyncTimeout(float deltaTime)
        {
            // The host sends a full state with the reconnect. A request that times out meanwhile is lost with the link, or
            // asks for a second state; given up, the reconnect's own state would come as an unexpected one.
            if (_networkService is KlothoNetworkService service && service.IsReconnecting)
                return;
            _resyncElapsedMs += deltaTime * 1000f;
            if (_resyncElapsedMs >= RESYNC_TIMEOUT_MS)
            {
                _logger?.KWarning($"[KlothoEngine][FullStateResync] timed out, retrying...");
                _resyncState = ResyncState.None;
                RequestFullStateResync();
            }
        }

        public void ExpectFullState()
        {
            _expectingFullState = true;
        }

        public void CancelExpectFullState()
        {
            _expectingFullState = false;
        }

        /// <summary>
        /// SD client only: arms the routing flag so the next FullState arrival is treated as the
        /// initial-state broadcast (HandleInitialFullStateReceived path) rather than a determinism resync.
        /// Called from the SD client transport layer when it learns the game is starting — works for both
        /// countdown-enabled (covered by HandleCountdownStarted) and countdown-skip configurations.
        /// </summary>
        public void MarkExpectingInitialFullState()
        {
            _expectingInitialFullState = true;
        }

        /// <summary>
        /// Outcome of <see cref="ApplyFullState"/>. Skipped means the retreat guard rejected the
        /// state and NOTHING was applied — callers must skip all post-processing (clearing input
        /// history for a state that was never applied stalls the chain).
        /// <para><b>DerivativeRebuildFailed</b> — the state was applied AND its hash matched, but the
        /// game's <see cref="ISimulationCallbacks.OnFullStateApplied"/> hook threw while rebuilding a
        /// peer-local derivative (navmesh, …). Distinct from HashMismatch on purpose: the restored
        /// state is trustworthy, so this must NOT take the SD unrecoverable/abort branch — what is
        /// wrong is this peer's local derivative, which usually means its assets or config disagree
        /// with the authority's. Re-requesting the same full state re-runs the same deterministic
        /// rebuild and fails identically, so there is no automatic recovery to trigger; the value
        /// exists so a caller can refuse to report this peer as healthy and so the KError beside it
        /// is not the only trace.</para>
        /// </summary>
        private enum FullStateApplyResult { Applied, Skipped, HashMismatch, DerivativeRebuildFailed }

        /// <summary>
        /// Common full-state restoration for P2P/SD. The caller performs mode-specific post-processing.
        /// </summary>
        private FullStateApplyResult ApplyFullState(int tick, byte[] stateData, long stateHash, ApplyReason reason)
        {
            // Retreat guard — CorrectiveReset/LateJoin/InitialFullState allow retreat; others do not.
            bool allowRetreat = reason == ApplyReason.CorrectiveReset
                               || reason == ApplyReason.LateJoin
                               || reason == ApplyReason.InitialFullState;
            if (!allowRetreat && _lastVerifiedTick >= tick)
            {
                _logger?.KWarning($"[KlothoEngine][ApplyFullState] skip retreat: _lastVerifiedTick={_lastVerifiedTick} >= tick={tick}, reason={reason}");
                return FullStateApplyResult.Skipped;
            }

            // 1. Replace local state
            _simulation.RestoreFromFullState(stateData);

            // 1.5. Hash verification
            long localHash = _simulation.GetStateHash();
            bool hashMatched = localHash == stateHash;
            _logger?.KInformation($"[KlothoEngine][FullStateResync] hash check: tick={tick} local=0x{localHash:X16} remote=0x{stateHash:X16} match={hashMatched}");
            if (!hashMatched)
            {
                _resyncHashMismatchCount++;
                _logger?.KError($"[KlothoEngine][FullStateResync] hash mismatch: local=0x{localHash:X16}, remote=0x{stateHash:X16}. Deserialization may be non-deterministic - resync state unreliable");
                // The registered component set is itself state-hash input, so a registry difference
                // makes every hash differ regardless of world contents. Compare this line with the
                // other peer's before reading the per-component breakdown below — if they differ,
                // the components are a symptom and the builds are the cause.
                //
                // Information, not Error: this is context for the failure just reported, not a
                // second failure. Logging it at Error double-counts one problem and — as Unity's
                // test framework showed — fails any test that deliberately provokes a mismatch and
                // expects exactly one error. Same level as the component/static diagnostics below.
                _logger?.KInformation(
                    $"[KlothoEngine][Registry] local: types={GetLocalLayoutTypeCount()} " +
                    $"fp=0x{GetLocalLayoutFingerprint():X16} " +
                    $"— compare with the peer's [Registry] line; a mismatch means different builds (e.g. Unity Editor vs player build)");

                // Diagnostic — per-component hash to identify which component(s) diverged.
                if (_simulation is xpTURN.Klotho.ECS.EcsSimulation ecsSimDiag)
                {
                    ecsSimDiag.LogComponentHashes(_logger, "ClientApplyMismatch");
                    ecsSimDiag.LogStaticFingerprint(_logger, "ClientApplyMismatch");
                }

                // External notification only. Escalation accounting happens in the caller via
                // RegisterDesyncForEscalation — calling it here would be suppressed by the
                // in-progress guard (_resyncState is still Applying at this point). A throw is contained, as
                // OnFullStateApplied's is (FinishFullStateApply): it would leave the state half applied, and a guest
                // whose resync never ends sends none of its input.
                try { OnHashMismatch?.Invoke(tick, localHash, stateHash); }
                catch (Exception ex) { _logger?.KError($"[KlothoEngine][FullStateResync] an OnHashMismatch subscriber threw at tick={tick} — ignored: {ex}"); }
                try { OnDesyncDetected?.Invoke(localHash, stateHash); }
                catch (Exception ex) { _logger?.KError($"[KlothoEngine][FullStateResync] an OnDesyncDetected subscriber threw at tick={tick} — ignored: {ex}"); }
            }

            // 2. Reset snapshot manager
            if (_simulation is xpTURN.Klotho.ECS.EcsSimulation ecsSim)
                ecsSim.ClearSnapshots();

            // Mismatches held for a later report describe the state this replaces, and the service's tick moves below,
            // which would report them all at once.
            (_networkService as KlothoNetworkService)?.DropHeldSyncHashMismatches();

            // 3. Tick synchronization
            CurrentTick = tick;
            _lateSystemCommandFloorTick = tick;
            
            // Keep the service's piggyback tick in sync — _localTick is otherwise only updated
            // inside tick execution, so every send before the first post-restore tick (LateJoin/
            // Reconnect prefill included) would carry a stale (or zero) SenderTick and blow up the
            // receiver's advantage by hundreds of ticks — max throttle right in the catchup
            // window (found via Sweep RelaySealDropCount).
            _networkService?.SetLocalTick(CurrentTick);

            // Peer-to-peer: the roster follows the state a corrective reset, a resync, a late join or a cold reconnect
            // has brought.
            if (_simConfig.Mode != NetworkMode.ServerDriven
                && (reason == ApplyReason.CorrectiveReset || reason == ApplyReason.ResyncRequest || reason == ApplyReason.LateJoin)
                && _networkService != null
                && _simulation is IParticipantSource participantSource)
                RebuildRosterFromState(participantSource);

            // 4. Save new snapshot
            SaveSnapshot(CurrentTick);

            // 5. Clear event buffer
            // _eventBuffer.ClearAll() already returns this engine's buffered events to EventPool
            // slot-by-slot. EventPool is process-global (static, shared across engines/threads),
            // so an engine-scoped EventPool.ClearAll() here would wipe other
            // live engines' _outstanding tracking + pooled stock. Do NOT ClearAll the pool here.
            _eventBuffer.ClearAll();

            // Watermark cascade: ClearAll discards all buffered Synced events, so previously-
            // dispatched ticks no longer have buffered evidence. Lower watermark below tick so
            // future Synced events at tick or later can dispatch.
            if (_syncedDispatchHighWaterMark >= tick)
                _syncedDispatchHighWaterMark = tick - 1;

            // 6. Reset accumulator
            _accumulator = 0.0f;

            // Clamp _lastBatchedTick on corrective reset to prevent FireVerifiedInputBatch under-fire.
            if (reason == ApplyReason.CorrectiveReset)
                _lastBatchedTick = Math.Min(_lastBatchedTick, tick - 1);

            bool derivativeRebuildFailed = FinishFullStateApply(tick, hashMatched, reason);

            if (!hashMatched)
                return FullStateApplyResult.HashMismatch;   // the worse signal wins and stays honest
            return derivativeRebuildFailed
                ? FullStateApplyResult.DerivativeRebuildFailed
                : FullStateApplyResult.Applied;
        }

        /// <summary>
        /// What follows a full state on every peer that has taken one, a spectator included: the match end the state
        /// holds, the navmesh and the game's <see cref="ISimulationCallbacks.OnFullStateApplied"/>. Runs once the
        /// engine is at the state's tick. Returns whether a peer-local derivative could not be rebuilt.
        /// </summary>
        private bool FinishFullStateApply(int tick, bool hashMatched, ApplyReason reason)
        {
            // fire-forward backstop: if the restored timeline is a match-ended state
            // but OnMatchEnded never fired, fire it once. Covers a match-end Synced event lost from the
            // event ring (ring-wipe) or skipped by a forward-jump ClearAll — both recover via
            // this ApplyFullState path. The _matchEndedDispatched guard keeps exactly-once (never un-fire);
            // hashMatched-only so an untrusted (HashMismatch) state never fires it. The payload is the
            // simulation's engine-agnostic IMatchEndEvent (winner/reason; game subtype not preserved here).
            if (hashMatched && !_matchEndedDispatched && _simulation.IsMatchEndedState)
            {
                var endEvt = _simulation.GetActiveMatchEnd();
                if (endEvt != null)
                {
                    _matchEndedDispatched = true;
                    try { OnMatchEnded?.Invoke(tick, endEvt); }
                    catch (Exception ex) { _logger?.KError($"[KlothoEngine][FullStateResync] an OnMatchEnded subscriber threw at tick={tick} — ignored: {ex}"); }
                }
            }

            // Peer-local derivative rebuild hook: the restored frame is live from
            // this point (even on HashMismatch the local sim runs on it), so out-of-hash
            // derivatives (navmesh) must be rebuilt to match it before the next tick.
            //
            // The hook runs on the HashMismatch branch too, deliberately: the local sim keeps
            // ticking on the restored state either way, so its derivatives have to track it. That
            // also means an UNTRUSTED building set reaches the rebaker, which is why the rebaker's
            // re-validation is kept (it is provably redundant on the trusted path — every building
            // cleared a trial rebake of the whole set at placement time and the checks are all
            // per-building or pairwise-monotone — but that proof does not cover a mismatched state).
            // If a check that looks at the building set AS A WHOLE is ever added, that monotonicity
            // argument breaks and this path throws for the first time.
            //
            // Caught here rather than left to the callers because the engine owes them a return
            // value and cannot undo the apply. A throw escaping this method skips not just this
            // return but every caller's post-apply bookkeeping — replay truncation, sync-state
            // reset, and the SD client's StartCatchingUp among them — leaving a live restored state
            // with half-open books. Catch is deliberately unbounded: the contract this defends is
            // "the implementation does not throw", and a violation of it arrives as an arbitrary
            // type, so narrowing to the exceptions today's callee happens to raise would reopen
            // the hole. The KError below carries the full exception so the breadth costs diagnosis
            // nothing, and the game seam is expected to handle its own domain errors regardless.
            bool derivativeRebuildFailed = false;

            // The navmesh half of that rebuild, done by the engine. The restored BuildingComponents
            // are frame state but the mesh is still whatever this peer had, so it has to be made to
            // match — and it has to happen HERE rather than on the next tick, because the receive
            // path compares this peer's nav fingerprint against the sender's post-rebake one
            // immediately after the apply. A peer one tick stale reports a false mismatch, and that
            // report is one-shot: the false one consumes the report a real divergence in the same
            // window would have needed.
            //
            // ⚠ Its own block, deliberately NOT inside the `_simulationCallbacks != null` guard
            // below. The test harnesses initialize without callbacks (three of them, and roughly
            // fifty call sites), so anything placed behind that guard cannot be reached by a test at
            // all — a net that is always green. That mistake has been made in this codebase before,
            // in the same seam, and it is why this reads as duplicated structure rather than being
            // folded into the block below.
            //
            // Runs on the HashMismatch branch too, for the same reason the game hook does: the local
            // simulation keeps ticking on the restored state either way, so its derivatives have to
            // track it. That also means an UNTRUSTED building set reaches the rebaker, which is why
            // the rebaker's re-validation is kept.
            if (_simulation is xpTURN.Klotho.ECS.EcsSimulation ecsNav && _navRebakeDriver != null)
            {
                try
                {
                    var navFrame = ecsNav.Frame;
                    _navRebakeDriver.CorrectNow(ref navFrame);
                }
                catch (Exception ex)
                {
                    derivativeRebuildFailed = true;
                    _logger?.KError(
                        $"[KlothoEngine][FullStateResync] the navmesh correction threw at tick={tick} " +
                        $"reason={reason} hashMatched={hashMatched} — the state stays applied but this " +
                        $"peer's navmesh no longer matches it, so the next fingerprint comparison will " +
                        $"report a divergence this peer caused. {ex}");
                }
            }

            if (_simulationCallbacks != null && _simulation is xpTURN.Klotho.ECS.EcsSimulation ecsApplied)
            {
                try
                {
                    _simulationCallbacks.OnFullStateApplied(this, ecsApplied.Frame);
                }
                catch (Exception ex)
                {
                    derivativeRebuildFailed = true;
                    _logger?.KError(
                        $"[KlothoEngine][FullStateResync] OnFullStateApplied threw at tick={tick} reason={reason} " +
                        $"hashMatched={hashMatched} — the state stays applied but this peer's out-of-hash " +
                        $"derivatives (navmesh) no longer match it. Implementations must not throw; the game seam " +
                        $"should handle its own domain errors. {ex}");
                }
            }

            return derivativeRebuildFailed;
        }

        private readonly List<int> _participantScratch = new List<int>();
        private readonly List<int> _rosterScratch = new List<int>();

        /// <summary>
        /// The roster after a corrective reset, a resync, a late join or a cold reconnect has replaced the state: the
        /// players the state holds as participants that the network service still lists. The state holds a join from
        /// its tick on, whether or not this peer had run that tick, and the service's list is what drops a player that
        /// has left, whose participant entry stays. The local player is no exception: a late joiner whose state is
        /// from before its join tick is out of its own roster, as it is out of every other peer's, and comes in when it
        /// runs its join. Players already in the roster keep their order and the others follow in the state's order.
        /// A state that holds no participant leaves the roster as it is.
        /// </summary>
        private void RebuildRosterFromState(IParticipantSource source)
        {
            _participantScratch.Clear();
            if (!source.TryCollectParticipantIds(_participantScratch) || _participantScratch.Count == 0)
                return;

            var players = _networkService.Players;
            _rosterScratch.Clear();
            for (int i = 0; i < _activePlayerIds.Count; i++)
            {
                int id = _activePlayerIds[i];
                if (_participantScratch.Contains(id) && IsListedPlayer(players, id))
                    _rosterScratch.Add(id);
            }
            for (int i = 0; i < _participantScratch.Count; i++)
            {
                int id = _participantScratch[i];
                if (!_rosterScratch.Contains(id) && IsListedPlayer(players, id))
                    _rosterScratch.Add(id);
            }

            bool changed = _rosterScratch.Count != _activePlayerIds.Count;
            for (int i = 0; !changed && i < _rosterScratch.Count; i++)
                changed = _rosterScratch[i] != _activePlayerIds[i];
            if (!changed)
                return;

            // The guests rebuild their rosters to match the host's, so the host's own is expected to come out unchanged.
            if (_networkService.IsHost)
                _logger?.KWarning($"[KlothoEngine][Roster] Host roster differs from the restored state: rosterCount={_activePlayerIds.Count}, rebuiltCount={_rosterScratch.Count}, participants={_participantScratch.Count}, tick={CurrentTick}");
            else
                _logger?.KInformation($"[KlothoEngine][Roster] Rebuilt from the restored state: rosterCount={_activePlayerIds.Count}, rebuiltCount={_rosterScratch.Count}, participants={_participantScratch.Count}, tick={CurrentTick}");

            _activePlayerIds.Clear();
            _activePlayerIds.AddRange(_rosterScratch);
        }

        private static bool IsListedPlayer(IReadOnlyList<IPlayerInfo> players, int playerId)
        {
            for (int i = 0; i < players.Count; i++)
            {
                if (players[i].PlayerId == playerId)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The input buffer after a full state has actually been applied, reset just before
        /// <see cref="ResetTransientSyncStateAfterFullState"/> at the same two places.
        /// A corrective reset keeps the inputs at <paramref name="tick"/> and later on every peer. Each of them is the
        /// peer's own or one the host holds and relays, so the peers keep agreeing, and an input already sent for one
        /// of those ticks stays where it was sent. Any other full state clears the buffer, and the catchup brings back
        /// what the host holds. This peer then goes on after the tick the host sends with the full state: the newest at
        /// which the host holds this peer's command, an unsealed empty one aside.
        /// </summary>
        private void ResetInputsAfterFullState(int tick, bool correctiveReset)
        {
            if (correctiveReset)
            {
                _inputBuffer.SnapshotReliableHighWaterBefore(tick, _reliableHighWaterScratch);
                _ownReliableSequenceAtReset = _reliableHighWaterScratch.TryGetValue(LocalPlayerId, out int sequence) ? sequence : -1;
                _inputBuffer.ClearBefore(tick);
                return;
            }

            // The catchup brings back the reliable commands held at `tick` and later, and the state holds the effect
            // of those before it. Each player's high-water for that earlier part survives the clear, so a retry of
            // one is dropped here as it is on the host. This guest's own go by the host's sequence number instead: those
            // the host has not taken are held here and sent again (ReleaseHeldReliableCommands), at a new tick.
            _inputBuffer.SnapshotReliableHighWaterBefore(tick, _reliableHighWaterScratch);
            HoldOwnReliableCommands();
            if (_holdsOwnReliableCommands)
            {
                ICommand own;
                while ((own = _inputBuffer.TakeReliableCommand(LocalPlayerId)) != null)
                    HoldReliableCommand(own);
                _reliableHighWaterScratch.Remove(LocalPlayerId);
                _hostReliableSequence = ((KlothoNetworkService)_networkService).FullStateNewestReliableSequence;
            }
            _inputBuffer.Clear();
            _inputBuffer.RestoreReliableHighWater(_reliableHighWaterScratch);
            _lateJoinPrefillEndTick = int.MinValue;
            _ownCommandFloorTick = int.MinValue;
            // The forward gap fill starts after the host's tick, so a command lost on the way after that tick is sent
            // again and none at or before it is. An input that would aim at that tick or before goes to the tick after
            // it, as after a corrective reset. Below `tick` no input aims that low, and the marker is cleared so that an earlier
            // reset's cannot match by chance.
            if (_networkService is KlothoNetworkService service)
            {
                int newestHeldTick = service.FullStateNewestHeldTick;
                _lastSentCmdTick = newestHeldTick;
                _lastOwnSlotTick = newestHeldTick;
                _sentTickAtCorrectiveReset = newestHeldTick >= tick ? newestHeldTick : -1;
            }
            else if (_lastSentCmdTick < 0)
            {
                _lastSentCmdTick = tick - 1;
                _lastOwnSlotTick = tick - 1;
            }
        }

        /// <summary>
        /// Shared transient-state reset after a full state has actually been applied
        /// (HandleFullStateReceived post-processing and the corrective-reset self-apply mirror).
        /// The input buffer is reset just before, by <see cref="ResetInputsAfterFullState"/>.
        /// </summary>
        private void ResetTransientSyncStateAfterFullState(int tick)
        {
            for (int i = 0; i < _pendingCommands.Count; i++)
                CommandPool.Return(_pendingCommands[i]);
            _pendingCommands.Clear();
            // State-jump watermark, NOT a promotion — does not call RecordVerifiedTick.
            // For corrective reset / resync, recording has already been truncated (StopRecording) BEFORE
            // this runs, so IsRecording is false here; the cleared buffer is never recorded.
            _lastVerifiedTick = tick - 1;
            _lastMismatchedSyncTick = -1; // new baseline — stale mismatch records no longer apply
            _hasPendingRollback = false;
            _pendingRollbackTick = -1;

            // Drop deferred-hash-send entries staged before the jump. After a
            // FullState apply (esp. a backward jump), pre-jump check-tick entries are orphans; the
            // chain re-advance would otherwise re-cross them and re-send (duplicate) the recomputed
            // hash, or leak entries below the new verified floor. Re-arm is driven by ExecuteTick
            // recompute, so clearing loses no legitimate send.
            _deferredHashSendTicks.Clear();

            // Drop the network layer's stale sync hashes >= tick (local + remote)
            // so the post-apply recompute is not compared against a pre-reset remote hash across the
            // reset boundary (false mismatch). P2P-only — this method is never reached on the SD path.
            _networkService?.InvalidateSyncHashes(tick);
        }

        /// <summary>
        /// Truncates the replay recording at a mid-match state jump (corrective reset / resync) so the
        /// recording never holds ticks past the last verified one — the jump has no replay record and
        /// replaying past it diverges (F47). Shared by every state-jump entry point that records on the
        /// P2P line: the host's <see cref="TryCorrectiveReset"/> self-apply and the guest's
        /// <see cref="HandleFullStateReceived"/>. Session-start applies (LateJoin / InitialFullState) are
        /// NOT truncated — recording boundaries, not mid-match jumps; reconnect recovery flows as
        /// ResyncRequest and IS truncated (also a state jump).
        /// <para><paramref name="preResetTotalTicks"/> MUST be captured BEFORE ApplyFullState —
        /// <see cref="ResetTransientSyncStateAfterFullState"/> overwrites _lastVerifiedTick to tick-1,
        /// which would include unrecorded predicted ticks. A second call after the first truncation is a
        /// no-op (IsRecording already false), so repeated attempts never double-finalize.</para>
        /// </summary>
        private void TruncateReplayForStateJump(ApplyReason reason, int preResetTotalTicks, int resetTick)
        {
            if (!_replaySystem.IsRecording) return;
            if (reason != ApplyReason.CorrectiveReset && reason != ApplyReason.ResyncRequest) return;
            int truncateAt = preResetTotalTicks < 0 ? 0 : preResetTotalTicks;
            // A throw is contained, as OnResyncCompleted's is: the recording has ended by then.
            try
            {
                _replaySystem.StopRecording(truncateAt, reason == ApplyReason.CorrectiveReset
                    ? ReplayEndReason.CorrectiveReset
                    : ReplayEndReason.ResyncRequest);
            }
            catch (Exception ex)
            {
                _logger?.KError($"[KlothoEngine][Replay] an OnRecordingStopped subscriber threw at tick={resetTick} — ignored: {ex}");
            }
            _logger?.KWarning($"[KlothoEngine][Replay] truncated at {reason}: resetTick={resetTick}, totalTicks={truncateAt}");
        }

        /// <summary>
        /// Sender-side static environment fingerprint for outbound FullState messages:
        /// static collider geometry folded with the peer-local navigation fingerprint
        /// (the navmesh, including runtime rebakes, is outside the state hash).
        /// Returns 0 when neither source is present (wire sentinel: "not provided").
        /// </summary>
        public long GetLocalStaticFingerprint()
        {
            return ComputeLocalStaticFingerprint();
        }

        /// <summary>
        /// Static colliders XOR navigation fingerprint. Both sources are per-peer static and
        /// excluded from the state hash; folding keeps the existing single wire field
        /// (FullStateResponseMessage.StaticFingerprint) — no wire change. 0 stays reserved as
        /// the "not provided" sentinel.
        /// </summary>
        private long ComputeLocalStaticFingerprint()
        {
            if (_simulation is not xpTURN.Klotho.ECS.EcsSimulation)
                return 0;

            // Component-registry layout is folded in first. It is always present, so peers now
            // always have something comparable — and a registry difference is worth surfacing
            // HERE, at join, rather than letting it appear later as an inexplicable state-hash
            // divergence (the registered type set is state-hash input; see LayoutFingerprint).
            //
            // Split into (layout ^ environment) so the Ready path can carry the two halves in
            // separate wire fields and react to them differently (a layout difference is fatal
            // from tick 0; an environment difference is not part of the state hash). This value
            // stays bit-identical to the pre-split fold: the environment half is raw and the
            // 0 -> 1 sentinel normalization still happens here and only here.
            long fp = GetLocalLayoutFingerprint()
                    ^ ComputeLocalEnvironmentFingerprintRaw();

            if (fp == 0)
                fp = 1; // preserve the 0 = "not provided" wire sentinel
            return fp;
        }

        /// <summary>
        /// Environment half only — static colliders XOR navigation XOR the game's own slot, with the
        /// component registry deliberately EXCLUDED so the two Ready-path fields stay orthogonal
        /// (a layout difference must not also move this value). Raw: no 0 -> 1 normalization, so a
        /// peer with no environment source at all reports 0 and receivers skip it, exactly as the
        /// combined path treats "not provided".
        /// </summary>
        private long ComputeLocalEnvironmentFingerprintRaw() => GetFingerprintBreakdown().Environment;

        /// <summary>
        /// The four fingerprint terms this peer can report, resolved once. Three consumers need them: the
        /// environment fold above, the static-mismatch diagnostic in CheckStaticGeometryFingerprint, and the
        /// replay recording's anchor capture. Each term keeps whatever sentinel its own source defines —
        /// notably FPNavAgentSystem returns 0 only when there is no mesh and normalizes its own
        /// 0 -&gt; 1 otherwise — so callers must NOT re-normalize per term. 0 stays "not provided".
        /// </summary>
        private readonly struct FingerprintBreakdown
        {
            public readonly long Layout;
            public readonly long StaticCollider;
            public readonly long Nav;
            public readonly long Game;

            public FingerprintBreakdown(long layout, long staticCollider, long nav, long game)
            {
                Layout = layout;
                StaticCollider = staticCollider;
                Nav = nav;
                Game = game;
            }

            /// <summary>Environment half — registry deliberately excluded (see the Ready-path split).</summary>
            public long Environment => StaticCollider ^ Nav ^ Game;
        }

        private FingerprintBreakdown GetFingerprintBreakdown()
        {
            long layout = GetLocalLayoutFingerprint();

            if (_simulation is not xpTURN.Klotho.ECS.EcsSimulation ecs)
                return new FingerprintBreakdown(layout, 0, 0, 0);

            // Latch FIRST, then count: the audit walks the system list three times and allocates a
            // small list per interface. Once per engine that is free; per call it would ride along
            // on every resync and on the replay snapshot path.
            if (!_fingerprintSourcesAudited)
                AuditFingerprintSources(ecs);

            var svc = ecs.GetSystem<xpTURN.Klotho.Deterministic.Physics.IStaticColliderService>();
            var nav = ecs.GetSystem<xpTURN.Klotho.Deterministic.Navigation.INavFingerprintSource>();
            // The game's own slot. The two sources above are things the engine can see for
            // itself; this is for what it cannot — a shape catalog, a tuning table, an asset id
            // map: data that must be identical across builds and is deliberately outside the
            // state hash. Without it a game with such data has nowhere to put it but inside one
            // of the engine's terms, which then reports its divergence as a navmesh problem.
            var game = ecs.GetSystem<xpTURN.Klotho.ECS.IGameFingerprintSource>();

            return new FingerprintBreakdown(
                layout,
                svc?.GetStaticFingerprint() ?? 0,
                nav?.GetNavFingerprint() ?? 0,
                game?.GetGameFingerprint() ?? 0);
        }

        /// <summary>
        /// Reports fingerprint sources that are registered more than once, where the fingerprint is
        /// resolved. Sibling of <c>WarnOnUnfoldedRebakeInputs</c>: that one says "no source at all",
        /// this one says "two or more, and only the first is folded".
        ///
        /// <para><b>Why here.</b> The three terms above come from <c>GetSystem&lt;T&gt;</c>, which is
        /// <c>SystemRunner.Find&lt;T&gt;</c> — the FIRST registered match, in registration order. A game
        /// with two nav systems therefore has exactly one mesh covered, chosen by wiring order, and the
        /// other one silently outside every cross-peer check. That is worse than silence: the check is
        /// independent of the state hash, so the uncovered divergence surfaces later as an agent desync
        /// while the static comparison reports a match.</para>
        ///
        /// <para><b>Why not at startup.</b> Registration is the game's to schedule — <c>AddSystem</c> is
        /// public and the engine has no point that is guaranteed to be after it. Auditing here does not
        /// fix that, but it aligns the audit with the feature: it sees exactly what the fingerprint
        /// comparison itself sees, at the same instant. It cannot be blinder than the thing it audits.</para>
        ///
        /// <para><b>A warning, not an error</b>, for the reason the sibling records: a second source may
        /// be a deliberate choice (folded into the game slot instead), and promoting this to a stop
        /// condition would make those games unjudgeable. Diagnostic only — no term, wire value or
        /// selection rule changes.</para>
        /// </summary>
        private void AuditFingerprintSources(xpTURN.Klotho.ECS.EcsSimulation ecs)
        {
            _fingerprintSourcesAudited = true;

            WarnOnMultipleFingerprintSources<xpTURN.Klotho.Deterministic.Physics.IStaticColliderService>(ecs);
            WarnOnMultipleFingerprintSources<xpTURN.Klotho.Deterministic.Navigation.INavFingerprintSource>(ecs);
            WarnOnMultipleFingerprintSources<xpTURN.Klotho.ECS.IGameFingerprintSource>(ecs);
        }

        private void WarnOnMultipleFingerprintSources<T>(xpTURN.Klotho.ECS.EcsSimulation ecs) where T : class
        {
            // Buffer per call rather than a cached one: this runs once per engine, and a shared buffer
            // would be a cross-room race (a server ticks its rooms on the ThreadPool).
            var found = new List<T>();
            if (ecs.GetSystems(found) < 2)
                return;

            // found[0] is the folded one: FindAll and Find walk the same entry list in the same order.
            // Telling a game to fold the game slot INTO the game slot would be unactionable, so that
            // case gets its own remedy.
            string remedy = typeof(T) == typeof(xpTURN.Klotho.ECS.IGameFingerprintSource)
                ? "Combine them into ONE IGameFingerprintSource whose GetGameFingerprint folds every table "
                  + "you need compared"
                : "Fold the extra sources into IGameFingerprintSource.GetGameFingerprint(), or call "
                  + "GetSystems<T>(List<T>) and fold all of them yourself";

            _logger?.KWarning(
                $"[KlothoEngine] {found.Count} systems implement {typeof(T).Name}, but only the first " +
                $"({found[0].GetType().Name}) is folded into the static environment fingerprint — " +
                $"GetSystem<T> returns the first registered match, so which one that is depends on " +
                $"registration order. The rest are NOT cross-checked at join, and a divergence in them " +
                $"surfaces several ticks later as a dynamic-body/agent desync while the static comparison " +
                $"reports a match. {remedy}. If you already fold them elsewhere, this line is a known " +
                $"false positive.");
        }

        /// <summary>
        /// Receiver-side check: compares the server-sent static environment fingerprint (static
        /// colliders + navmesh) against the local one and logs on mismatch. Independent of the
        /// state-hash check — neither source is part of the state hash, so a divergence would
        /// otherwise surface only several ticks later as a dynamic-body/agent desync. A wire
        /// value of 0 means "not provided" and is skipped. A navmesh mismatch at join time can
        /// also mean the joining peer has not yet re-applied runtime rebakes (buildings) from
        /// the received state — the game seam must rebake after FullState apply.
        /// </summary>
        public void CheckStaticGeometryFingerprint(long serverStaticFingerprint)
        {
            if (serverStaticFingerprint == 0) return;

            long localFp = ComputeLocalStaticFingerprint();
            if (localFp == 0) return; // nothing registered locally to compare

            if (localFp == serverStaticFingerprint)
            {
                _staticMismatchLogged = false; // matched — re-arm so a later divergence logs again
                return;
            }

            if (_staticMismatchLogged) return; // already reported this divergence — suppress per-resync spam
            _staticMismatchLogged = true;
            // Break the fold down so the reader can tell WHICH source diverged by comparing this
            // line with the peer's, instead of only knowing that the XOR differs.
            var fp = GetFingerprintBreakdown();
            _logger?.KError(
                $"[KlothoEngine] Static environment mismatch: server=0x{serverStaticFingerprint:X16} local=0x{localFp:X16} " +
                $"— local sources: registry(types={GetLocalLayoutTypeCount()})=0x{fp.Layout:X16} " +
                $"colliders=0x{fp.StaticCollider:X16} nav=0x{fp.Nav:X16} " +
                $"game=0x{fp.Game:X16}. " +
                $"Compare each against the peer's: a registry difference means different builds (e.g. Unity Editor vs player build); " +
                $"a game difference is whatever that game folded in (shape catalog, tuning tables); " +
                $"otherwise check RegisterSystems static load / post-FullState rebake");
        }

        private void HandleFullStateReceived(int tick, byte[] stateData, long stateHash, FullStateKind kind)
        {
            _lastFullStateApplied = false;
            bool isResync = _resyncState == ResyncState.Requested;
            bool isCorrectiveReset = kind == FullStateKind.CorrectiveReset;

            // An answer to a request of this guest's resync. One that arrives after the resync was applied, for a later
            // tick than the state applied, is applied as a resync too.
            bool resyncAnswerAwaited = kind == FullStateKind.Unicast && _resyncAnswersAwaited > 0;
            if (resyncAnswerAwaited)
                _resyncAnswersAwaited--;
            LastFullStateWasLaterResyncAnswer = false;
            if (resyncAnswerAwaited && !isResync && !_expectingFullState && _resyncState == ResyncState.None
                && tick > _lastResyncAppliedTick)
            {
                isResync = true;
                LastFullStateWasLaterResyncAnswer = true;
            }

            // The host broadcasts the tick-0 state to everyone at bootstrap. A peer that was present at game
            // start already produced the identical snapshot locally, so dropping this copy is correct — but
            // it is not an anomaly, and counting it as one made unexpectedFullStateDrop useless: it fired
            // exactly once per guest per session, every session. Late joiners are the peers that need the
            // payload, and they arrive here with _expectingFullState set.
            //
            // The drop is also the one moment we can compare tick-0 state across peers for free, so a hash
            // difference is escalated instead of ignored: it means the two sides disagreed before the first
            // tick, which no later desync report can attribute. _bootstrapStateHash is taken in
            // HandleGameStart for every session and cleared by Stop(), so 0 here means the local tick-0
            // state was never established (this peer never reached HandleGameStart) and there is nothing
            // to compare against.
            if (kind == FullStateKind.InitialState && !isResync && !_expectingFullState)
            {
                if (_bootstrapStateHash != 0 && _bootstrapStateHash != stateHash)
                {
                    _unexpectedFullStateDropCount++;
                    _logger?.KError(
                        $"[KlothoEngine][FullStateResync] Bootstrap FullState disagrees with the local tick-0 state: " +
                        $"remote=0x{stateHash:X16} local=0x{_bootstrapStateHash:X16} — the peers diverged before tick 0 " +
                        $"(check RegisterSystems static load / OnInitializeWorld determinism)");
                    return;
                }
                _logger?.KDebug($"[KlothoEngine][FullStateResync] Bootstrap FullState ignored — already held locally (tick={tick}, hash=0x{stateHash:X16})");
                return;
            }

            if (!isResync && !_expectingFullState && !isCorrectiveReset)
            {
                _unexpectedFullStateDropCount++;
                _logger?.KWarning($"[KlothoEngine][FullStateResync] FullStateResponse received but not in Requested state, ignoring (drops={_unexpectedFullStateDropCount})");
                return;
            }

            if (isResync)
                _resyncState = ResyncState.Applying;
            _expectingFullState = false;

            // Common restoration
            ApplyReason reason = isCorrectiveReset
                ? ApplyReason.CorrectiveReset
                : (isResync ? ApplyReason.ResyncRequest : ApplyReason.LateJoin);
            // Capture the pre-reset verified tick BEFORE ApplyFullState — the post-apply
            // ResetTransientSyncStateAfterFullState overwrites _lastVerifiedTick to tick-1 (which would
            // include unrecorded predicted ticks). Same clamp value as ComputeReplayTotalTicks.
            int preResetTotalTicks = ComputeReplayTotalTicks();
            int verifiedBefore = _lastVerifiedTick;
            CaptureResyncTransforms();
            var applyResult = ApplyFullState(tick, stateData, stateHash, reason);
            ComputeResyncErrorDeltas(reason, tick, applyResult);

            if (applyResult == FullStateApplyResult.Skipped)
            {
                // Retreat guard rejected the state — NOTHING was applied. Skip all post-processing
                // (clearing input history here would stall the chain with the state unapplied,
                // and re-arm the retry path: the host replies with its CurrentTick, or a P2P host
                // with the end of its verified ticks, which it holds back while this guest may have verified
                // further (GuestMayPassOverAnswer), so a timeout retry (~5s ≈ 200 ticks later) passes the guard.
                // A later answer is not waited for: the guest returns to the state it was in before the answer
                // arrived, so a desync after it asks again.
                if (isResync && !LastFullStateWasLaterResyncAnswer)
                    _resyncState = ResyncState.Requested;
                else if (isResync)
                    _resyncState = ResyncState.None;
                _logger?.KWarning($"[KlothoEngine][FullStateResync] apply skipped (retreat guard) at tick={tick}; awaiting timeout retry");
                return;
            }
            _lastFullStateApplied = true;
            if (isResync)
                _lastResyncAppliedTick = isCorrectiveReset ? tick - 1 : tick;

            // DerivativeRebuildFailed counts as matched here because it IS matched — the restored
            // state and its hash are sound, only this peer's out-of-hash derivative rebuild failed.
            // So the state bookkeeping below is correct as-is and must run. What must NOT happen is
            // treating the peer as fully healthy, which is why the value is distinct and logged.
            bool hashMatched = applyResult != FullStateApplyResult.HashMismatch;
            bool derivativeRebuildFailed = applyResult == FullStateApplyResult.DerivativeRebuildFailed;

            // Truncate the replay at a corrective reset / resync (F47): the reset's state jump has no
            // replay record, so replaying past it diverges. Applied OR HashMismatch (both applied state;
            // Skipped already returned). Shared seam — see TruncateReplayForStateJump (reason gate,
            // pre-reset capture, Stop() double-finalize guard).
            TruncateReplayForStateJump(reason, preResetTotalTicks, tick);

            if (!hashMatched && !_networkService.IsHost)
            {
                // Rung-3 feedback: a post-apply mismatch means the recovery state
                // itself diverges — local retries cannot fix that, so the host decides whether
                // to spend another corrective reset or abort.
                _networkService.SendResyncFailureReport(tick, ResyncFailureReason.ApplyMismatch, _simulation.GetStateHash(), stateHash);
            }

            // P2P-only post-processing (new state is the baseline regardless of hash).
            // The matched-sync baseline only advances when the hash agrees so a mismatched
            // tick does not become a known-good rollback target for HandleNetworkDesync.
            ResetInputsAfterFullState(tick, isCorrectiveReset);
            ResetTransientSyncStateAfterFullState(tick);

            // A guest that restarts at the state's tick mid-match follows the host back up (a late join's catch-up ends
            // with its own marker and prefill instead).
            CloseFollowWindow();
            if (!_networkService.IsHost && (reason == ApplyReason.ResyncRequest || reason == ApplyReason.CorrectiveReset))
                OpenFollowWindow();

            // The state brings the commands an earlier reset has left this guest without.
            if (!isCorrectiveReset)
                _asksNextUpdate = false;

            if (isResync)
            {
                // The state replaces every tick before `tick`, and the host may still send hashes it computed for them.
                (_networkService as KlothoNetworkService)?.IgnoreRemoteSyncHashesThrough(tick - 1);
            }

            if (isCorrectiveReset)
            {
                // A guest hears hashes from the host alone, and the host had verified nothing from the reset tick on.
                (_networkService as KlothoNetworkService)?.IgnoreRemoteSyncHashesThrough(tick - 1);
                // Inputs already sent stay where they were sent. InputCommand reads this to tell the first input
                // after the reset from those.
                _sentTickAtCorrectiveReset = _lastSentCmdTick;
                // An answer to a request the host takes after it reset comes after the reset, and is taken as a later
                // one. The host drops the requests it holds when it resets, so one may never come.
                _holdsUntilReset = false;
                // This guest had verified the reset's tick and discarded the commands of it, which nobody sends again.
                _asksNextUpdate = verifiedBefore >= tick && !HasAllJoinedCommands(tick);
            }

            if (hashMatched)
            {
                _lastMatchedSyncTick = tick;
                _prevMatchedSyncTick = 0;
                ClearPerPeerDesyncState();
                _resyncRetryCount = 0;
            }
            // else: preserve _lastMatchedSyncTick / per-peer desync counts / _resyncRetryCount
            // so the mid-match desync path keeps accumulating toward escalation.

            // Resync path: state restoration + event firing
            if (isResync)
            {
                if (hashMatched)
                {
                    _hasCompletedResync = true;
                    // Still "complete" even when the derivative rebuild failed: the state is
                    // restored and sound, and suppressing the event would strand a game layer
                    // that waits on it. The qualifier keeps the log from reading clean — the
                    // KError from ApplyFullState carries the cause.
                    if (derivativeRebuildFailed)
                        _logger?.KWarning($"[KlothoEngine][FullStateResync] complete: tick={tick} (WITH a failed peer-local derivative rebuild — see the preceding KError)");
                    else
                        _logger?.KWarning($"[KlothoEngine][FullStateResync] complete: tick={tick}");
                    // The marker of this state's catch-up goes out after this: a reliable command the game gives here
                    // waits for it, and any other but a system command is dropped. A throw is contained: that marker would
                    // not go, and the host would count the player as dropped.
                    try { OnResyncCompleted?.Invoke(tick); }
                    catch (Exception ex) { _logger?.KError($"[KlothoEngine][FullStateResync] an OnResyncCompleted subscriber threw at tick={tick} — ignored: {ex}"); }
                }
                else
                {
                    _resyncState = ResyncState.None;
                    // Bridge into the desync escalation pipeline: the resync state
                    // is None again here, so the in-progress guard does not suppress it. No rung-1
                    // rollback — a mismatch right after applying a full state is a divergence in
                    // the state representation itself; rolling back to the anchor cannot help.
                    _logger?.KWarning($"[KlothoEngine][FullStateResync] applied with hash mismatch at tick={tick}; OnResyncCompleted suppressed, mid-match desync path will re-attempt");
                    RegisterDesyncForEscalation(tick, SelfDesyncPeerKey);
                }
            }

            // Corrective reset path: emit OnMatchReset on successful state restoration.
            if (isCorrectiveReset && hashMatched)
            {
                _logger?.KWarning($"[KlothoEngine][CorrectiveReset] state restored at tick={tick}, firing OnMatchReset");
                try { OnMatchReset?.Invoke(ResetReason.StateDivergence); }
                catch (Exception ex) { _logger?.KError($"[KlothoEngine][CorrectiveReset] an OnMatchReset subscriber threw at tick={tick} — ignored: {ex}"); }
            }

            if (isResync && hashMatched)
                _resyncState = ResyncState.None;
        }

        // Serves a spectator the state at the first tick within the rollback window that holds an unsealed empty command, or
        // at the end of the verified ticks when there is none. A late real command replaces such an empty one, and the
        // spectator is sent that tick again but runs none before the state it was served. False when the simulation holds no
        // such state.
        private bool TryServeSpectator(int peerId)
        {
            if (!(_simulation is IFullStateHistory history))
                return false;
            int verifiedEnd = _lastVerifiedTick + 1;
            int tick = Math.Max(Math.Min(verifiedEnd, CurrentTick - _simConfig.MaxRollbackTicks), Math.Max(_inputBuffer.OldestTick, 0));
            while (tick < verifiedEnd && !HoldsUnsealedEmpty(tick))
                tick++;
            if (!history.TrySerializeFullStateAt(tick, out byte[] data, out long hash))
                return false;
            LastServedFullStateTick = tick;
            _networkService.SendFullStateResponse(peerId, tick, data, hash);
            _logger?.KWarning($"[KlothoEngine][FullStateResync] FullState sent: spectator={peerId}, servedTick={tick}, currentTick={CurrentTick}, size={data.Length}");
            return true;
        }

        // Whether the engine has the player in the match.
        internal bool HasPlayer(int playerId) => _activePlayerIds.Contains(playerId);

        private bool HoldsUnsealedEmpty(int tick)
        {
            var commands = _inputBuffer.GetCommandList(tick);
            for (int i = 0; i < commands.Count; i++)
            {
                if (commands[i] is EmptyCommand && !_inputBuffer.IsSealed(tick, commands[i].PlayerId))
                    return true;
            }
            return false;
        }

        // The tick of the state a peer-to-peer host serves this guest (HandleFullStateRequested): the end of its verified
        // ticks, or its current tick when that end lies more than half the rollback window back and the host holds a real
        // command of every other player from there on. A command it does not hold yet would replace what the state at its
        // current tick was run with.
        private int ResyncAnswerTick(int peerId)
        {
            int verifiedEnd = _lastVerifiedTick + 1;
            if (verifiedEnd >= CurrentTick)
                return CurrentTick;
            return CurrentTick - verifiedEnd <= _simConfig.MaxRollbackTicks / 2
                || !HoldsOthersCommands(peerId, verifiedEnd, CurrentTick - 1, real: true)
                ? verifiedEnd : CurrentTick;
        }

        // Whether this host holds, at each tick of the range, a command of every player but the one at peerId. An unsealed
        // empty command counts for none when `real` is set: the player's own replaces it. A player has none before its join
        // tick, and no peer waits for one there.
        private bool HoldsOthersCommands(int peerId, int fromTick, int toTick, bool real)
        {
            int peerPlayerId = (_networkService as KlothoNetworkService)?.PlayerOfPeer(peerId) ?? -1;
            for (int i = 0; i < _activePlayerIds.Count; i++)
            {
                int playerId = _activePlayerIds[i];
                if (playerId == peerPlayerId)
                    continue;
                for (int t = fromTick; t <= toTick; t++)
                {
                    if (IsBeforeJoinTick(t, playerId))
                        continue;
                    if (!_inputBuffer.HasCommandForTick(t, playerId) || real && HoldsUnsealedEmpty(t, playerId))
                        return false;
                }
            }
            return true;
        }

        // Host: whether the state it would serve a guest now lies at a tick the guest may have verified, which the guest
        // passes over (ApplyFullState). The guest runs no tick while it waits, so it has verified none from its current
        // tick on, and none at which the host holds no command of another player, not even an empty one it stood in with:
        // every command comes to the guest by way of the host.
        internal bool GuestMayPassOverAnswer(int peerId, int requestTick)
        {
            if (_simConfig.Mode != NetworkMode.P2P)
                return false;
            int answerTick = ResyncAnswerTick(peerId);
            return answerTick < requestTick && HoldsOthersCommands(peerId, _lastVerifiedTick + 1, answerTick, real: false);
        }

        private void HandleFullStateRequested(int peerId, int requestTick)
        {
            if (!_networkService.IsHost) return;

            LastServedFullStateAtTick = CurrentTick;

            // A pending rollback to a tick before the end of the verified ticks changes the state there — a reliable
            // command stored for such a tick, say — so it runs first. One to that end or later leaves that state as it is.
            if (_hasPendingRollback && _pendingRollbackTick < _lastVerifiedTick + 1)
                FlushPendingRollback();

            if (_networkService is KlothoNetworkService hostService && hostService.IsSpectator(peerId) && TryServeSpectator(peerId))
                return;

            // A P2P host's ticks past its verified tick ran on predicted inputs — of the requester above all, whose
            // commands reach it a link late. It serves the state at the end of its verified ticks when the simulation
            // still holds it and it lies within half the rollback window — the requester's commands from that tick on
            // then reach every peer within its rollback window — or when another player's commands are missing past it
            // (ResyncAnswerTick).
            int verifiedEnd = _lastVerifiedTick + 1;
            if (_simConfig.Mode == NetworkMode.P2P
                && ResyncAnswerTick(peerId) == verifiedEnd && verifiedEnd < CurrentTick
                && _simulation is IFullStateHistory history
                && history.TrySerializeFullStateAt(verifiedEnd, out byte[] verifiedData, out long verifiedHash))
            {
                LastServedFullStateTick = verifiedEnd;
                // Further back than half the window, the requester's commands for the ticks up to this one could reach
                // the others past their rollback window: those it has not sent are confirmed as below.
                if (CurrentTick - verifiedEnd > _simConfig.MaxRollbackTicks / 2)
                    (_networkService as KlothoNetworkService)?.ConfirmUnsentTicksBelow(peerId, CurrentTick);
                _networkService.SendFullStateResponse(peerId, verifiedEnd, verifiedData, verifiedHash);
                _logger?.KWarning($"[KlothoEngine][FullStateResync] FullState sent: peer={peerId}, servedTick={verifiedEnd}, currentTick={CurrentTick}, requestTick={requestTick}, size={verifiedData.Length}");
                return;
            }

            // A command taken this tick rolls back at the end of the frame (RequestRollback), after this response. The
            // state at the current tick is served with that rollback run first; the rollback drops the cached state.
            FlushPendingRollback();

            // Reuse the serialized result for the same tick (caching)
            if (_cachedFullStateTick != CurrentTick)
            {
                var (data, hash) = _simulation.SerializeFullStateWithHash();
                _cachedFullState = data;
                _cachedFullStateHash = hash;
                _cachedFullStateTick = CurrentTick;
            }

            LastServedFullStateTick = CurrentTick;
            // The ticks of the requester below this one that it has not sent ran here on predictions of it, which the
            // state holds: every peer confirms them with those, and the requester sends none there.
            if (_simConfig.Mode == NetworkMode.P2P && _networkService is KlothoNetworkService p2pService)
                p2pService.ConfirmUnsentTicksBelow(peerId, CurrentTick);
            _networkService.SendFullStateResponse(peerId, CurrentTick, _cachedFullState, _cachedFullStateHash);

            // requestTick does not choose the tick served: the state is served from the host's own ticks (provider
            // invariant — the requester's catchup is computed from the served tick, not the asked-for one). A P2P host
            // holds the request until that state lies where the requester takes it (GuestMayPassOverAnswer). Its
            // meaning varies by caller, so it is not a "divergence tick": an SD desync sends the diverged tick, a
            // retry sends the verified frontier, a P2P guest sends its own CurrentTick. servedTick - requestTick
            // shows how far behind the requester was.
            _logger?.KWarning($"[KlothoEngine][FullStateResync] FullState sent: peer={peerId}, servedTick={CurrentTick}, requestTick={requestTick}, size={_cachedFullState.Length}");
        }

        #endregion

        /// <summary>
        /// Event-based promotion of the last-matched sync anchor (replaces the old grace-window
        /// machinery): a matched comparison promotes the anchor monotonically and clears that
        /// peer's desync counter; a tick that ever mismatched is vetoed so a host seeing both a
        /// match (peer A) and a mismatch (peer B) for the same tick never anchors on it. Anchor
        /// integrity is order-independent: a mismatch demotes a poisoned anchor here, when it is
        /// seen, and again in HandleNetworkDesync, when it is reported. Absence of comparisons
        /// (dropped hashes) skips promotion.
        /// </summary>
        private void HandleSyncHashCompared(int tick, int remotePlayerId, bool matched)
        {
            if (!matched)
            {
                if (tick > _lastMismatchedSyncTick)
                    _lastMismatchedSyncTick = tick; // global veto
                // The network service reports a mismatch only if it still holds a few ticks later, and a match with
                // another peer may promote the anchor past this tick meanwhile. Demote now, as HandleNetworkDesync does,
                // so the rung-1 rollback of a report targets a tick before the divergence.
                if (_lastMatchedSyncTick > 0 && _lastMatchedSyncTick >= tick)
                    _lastMatchedSyncTick = _prevMatchedSyncTick;
                return;
            }

            NoteMatchedTick(remotePlayerId, tick);

            // Forward-confirmed match with this peer: clear ITS counter only (per-peer).
            // Gate on the peer's own MAX mismatched tick — NOT the global veto — so another peer's
            // divergence cannot block this peer's recovery from clearing its accumulation.
            if (!_lastMismatchedTickByPeer.TryGetValue(remotePlayerId, out int peerLastMismatch) || tick > peerLastMismatch)
                _desyncCountByPeer.Remove(remotePlayerId);

            if (tick <= _lastMismatchedSyncTick)
                return;

            if (tick > _lastMatchedSyncTick)
            {
                _prevMatchedSyncTick = _lastMatchedSyncTick; // 1-step history for order-independent demotion
                _lastMatchedSyncTick = tick;
            }
        }

        private void NoteMatchedTick(int playerId, int tick)
        {
            if (playerId < 0)
                return;
            if (playerId >= _newestMatchedTickByPlayer.Length)
            {
                int length = _newestMatchedTickByPlayer.Length;
                Array.Resize(ref _newestMatchedTickByPlayer, Math.Max(playerId, _sessionConfig?.MaxPlayers ?? 0) + 1);
                for (int i = length; i < _newestMatchedTickByPlayer.Length; i++)
                    _newestMatchedTickByPlayer[i] = int.MinValue;
            }
            if (tick > _newestMatchedTickByPlayer[playerId])
                _newestMatchedTickByPlayer[playerId] = tick;
        }

        // Whether a peer other than playerId matched this peer's sync hash at tick or later.
        private bool AnotherPeerMatchedAtOrAfter(int playerId, int tick)
        {
            for (int i = 0; i < _newestMatchedTickByPlayer.Length; i++)
            {
                if (i != playerId && _newestMatchedTickByPlayer[i] >= tick)
                    return true;
            }
            return false;
        }

        private enum DesyncRegistration { Suppressed, Counted, Escalated }

        // Clears all per-peer desync escalation state. Called when a full state is applied clean
        // (resync / corrective reset / late join) — the prior accumulation described the
        // now-discarded pre-apply divergence.
        private void ClearPerPeerDesyncState()
        {
            _desyncCountByPeer.Clear();
            _lastCountedDesyncTickByPeer.Clear();
            _lastMismatchedTickByPeer.Clear();
        }

        /// <summary>
        /// Counts a desync occurrence per (peer, sync tick) and escalates to a full-state resync
        /// when ANY peer reaches the threshold. Shared by the network mismatch path
        /// (HandleNetworkDesync — which additionally attempts a rung-1 rollback) and the post-apply
        /// hash-mismatch bridge (which uses SelfDesyncPeerKey and must not roll back).
        /// Per-peer dedup: the same peer reporting one diverged
        /// tick counts once, so a single tick cannot skip rung 1 straight to resync.
        /// </summary>
        private DesyncRegistration RegisterDesyncForEscalation(int tick, int remotePlayerId)
        {
            // Suppress while a resync is already in flight.
            if (_resyncState != ResyncState.None)
                return DesyncRegistration.Suppressed;

            // Per-peer dedup — LAST counted tick (exact-tick suppression).
            if (_lastCountedDesyncTickByPeer.TryGetValue(remotePlayerId, out int lastCounted) && tick == lastCounted)
                return DesyncRegistration.Suppressed;
            _lastCountedDesyncTickByPeer[remotePlayerId] = tick;

            // Per-peer MAX mismatched tick — the forward-progress gate used by HandleSyncHashCompared.
            if (!_lastMismatchedTickByPeer.TryGetValue(remotePlayerId, out int lastMismatched) || tick > lastMismatched)
                _lastMismatchedTickByPeer[remotePlayerId] = tick;

            int peerCount = (_desyncCountByPeer.TryGetValue(remotePlayerId, out int c) ? c : 0) + 1;
            _desyncCountByPeer[remotePlayerId] = peerCount;
            if (peerCount > _consecutiveDesyncPeak)
                _consecutiveDesyncPeak = peerCount;
            if (_hasCompletedResync)
                _postResyncDesyncCount++;
            _logger?.KWarning($"[KlothoEngine][FullStateResync] Desync peer={remotePlayerId} count={peerCount}/{_simConfig.DesyncThresholdForResync}, lastMatchedSyncTick={_lastMatchedSyncTick}, currentTick={CurrentTick}");

            if (peerCount >= _simConfig.DesyncThresholdForResync)
            {
                // Resync is whole-engine recovery — clear every peer so a sibling peer's residual
                // accumulation does not re-trip the threshold immediately after the resync applies.
                ClearPerPeerDesyncState();
                if (remotePlayerId == SelfDesyncPeerKey)
                    _asksNextUpdate = true;
                else
                    RequestFullStateResync();
                return DesyncRegistration.Escalated;
            }
            return DesyncRegistration.Counted;
        }

        private void HandleNetworkDesync(int playerId, int tick, long localHash, long remoteHash)
        {
            _logger?.KError($"[KlothoEngine][FullStateResync] Desync detected at tick {tick}! Player {playerId}: local={localHash}, remote={remoteHash}");
            OnDesyncDetected?.Invoke(localHash, remoteHash);

            // Capture the ring HERE, first, while it still describes the divergence. The rung-1
            // rollback below re-sims over those same slots, and the probe's answer arrives an RTT later,
            // long after that — so the diff runs against this capture, not against the live ring. Gated
            // inside (one episode per peer, budget of 3) so the re-fires that follow a desync up the
            // ladder do not each allocate a ring-sized copy.
            TryBeginDesyncProbe(playerId, tick, localHash, remoteHash);

            // Dump the diagnostic hash history BEFORE any recovery trigger. The ring holds the
            // layered breakdown around the diverged tick; a rung-1 rollback below re-sims and overwrites
            // those slots, so flushing first is the only way P2P surfaces the diverging
            // component/system layer from a local log. Dumps once per diverged tick and leaves
            // the ring intact — the peer on the other side of this desync is about to probe it.
            _diagHistorySim?.FlushHashHistory(_logger, tick);

            // A mismatch at/before the current anchor means the anchor was a tick some
            // peer flags as diverged — promoted before this mismatch arrived (order dependency).
            // Demote to the prior matched tick UNCONDITIONALLY (before the escalation guard) so anchor
            // integrity is a local invariant, independent of Counted/Suppressed/Escalated bookkeeping.
            // Co-located with the rollback-target read below → demotion precedes it regardless of
            // OnDesyncDetected vs OnSyncHashCompared firing order.
            if (_lastMatchedSyncTick > 0 && _lastMatchedSyncTick >= tick)
                _lastMatchedSyncTick = _prevMatchedSyncTick;

            if (RegisterDesyncForEscalation(tick, playerId) != DesyncRegistration.Counted)
                return; // suppressed (in-flight resync / per-peer duplicate) or already escalated

            // The host: another peer matched the host at this tick or later, so it is this peer that diverged and the
            // host's own ticks stand. The rung-1 rollback is skipped; the count above still escalates.
            if (_networkService.IsHost && AnotherPeerMatchedAtOrAfter(playerId, tick))
            {
                _logger?.KTrace($"[KlothoEngine][FullStateResync] rung-1 skipped: another peer matched at or after tick {tick} — player {playerId} diverged");
                return;
            }

            int rollbackTarget = _lastMatchedSyncTick > 0 ? _lastMatchedSyncTick : tick;

            // No known-good tick strictly before the divergence (1-step history exhausted on
            // consecutive/out-of-order mismatches, or a future anchor). A rollback to >= tick is
            // futile (re-sims the divergence) or silently ignored. Skip rung-1 and let the
            // per-peer counter escalate to resync — the divergence is recorded, just not rolled.
            if (rollbackTarget >= tick)
            {
                _logger?.KTrace($"[KlothoEngine][FullStateResync] rung-1 skipped: no known-good tick < {tick} (anchor={_lastMatchedSyncTick}, prev={_prevMatchedSyncTick}) — deferring to per-peer escalation");
                return;
            }

            _logger?.KWarning($"[KlothoEngine][FullStateResync] Desync recovery: rolling back to lastMatchedSyncTick={_lastMatchedSyncTick} (desync tick={tick})");
            RequestRollback(rollbackTarget);
        }
    }
}
