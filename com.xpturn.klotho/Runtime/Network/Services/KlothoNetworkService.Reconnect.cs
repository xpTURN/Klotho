using System;
using xpTURN.Klotho.Logging;
using System.Collections.Generic;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    public partial class KlothoNetworkService
    {
        // Reconnect: disconnected-player pool + empty-command cache
        private const int DISCONNECT_INPUT_PREDICTION_LIMIT = 0; // 0 = unlimited until timeout
        private const int TRANSPORT_RECONNECT_INTERVAL_MS = 1000;
        private const int RECONNECT_REQUEST_TIMEOUT_MS = 5000;
        // Commands a player sent before its link failed can reach the host this long after its reconnect request.
        private const int RECONNECT_LATE_COMMAND_MS = 1000;
        // The host stands in for a late joiner or a reconnecting player for this long past its join tick, in ticks it has
        // run. One that has not finished its catch-up by then, and has sent no command for as long, counts as presumed
        // dropped (PresumeDropped).
        private const int CATCHUP_STAND_IN_LIMIT_MS = 5000;
        // The disconnect packet to an app that loses its player's place carries this plus a ReconnectRejectReason. The codes
        // of a refused join (JoinFailReasonExtensions), which come the same way, are all below it.
        internal const int PLACE_LOST_CODE = 128;
        private DisconnectedPlayerInfo[] _disconnectedPlayerInfoPool;
        private int _disconnectedPlayerCount;
        private ICommand _emptyCommandCache;

        // Reconnect: requests the host holds (HoldReconnectRequest), one slot per player, allocated with the pool
        private int[] _heldReconnectPeerIds;
        private int[] _heldReconnectSinceTicks;
        private ReconnectRequestMessage[] _heldReconnectRequests;
        private int _heldReconnectCount;

        // Host: the host's tick at which a command of each player last arrived from that player (int.MinValue before the
        // first), by player id, allocated with the pool. The quorum-miss watchdog reads it (CheckQuorumMissPresumedDrop).
        private int[] _lastCommandHeardTick;

        // Reconnect: guest reconnect state
        private enum ReconnectState { None, WaitingForTransport, SendingRequest, WaitingForFullState, Failed }
        private ReconnectState _reconnectState;

        // Guest: from the link loss until the reconnect's full state has arrived or the reconnect has failed.
        internal bool IsReconnecting => _reconnectState != ReconnectState.None && _reconnectState != ReconnectState.Failed;

        // Reconnecting, or with the state of the reconnect applied and its CatchupComplete still to go.
        internal bool IsComingBack => IsReconnecting || _inSessionReconnectCompletionPending;

        private long _reconnectStartTimeMs;
        private long _reconnectRequestSentTime;
        private int _reconnectRetryCount;
        // Another app has the player's place, with the credentials this one stored.
        private bool _credentialsAreAnothers;
        private long _lastTransportReconnectTime;

        #region Reconnect: DisconnectedPlayerInfo pool

        private void InitDisconnectedPlayerPool(int maxPlayers)
        {
            _disconnectedPlayerInfoPool = new DisconnectedPlayerInfo[maxPlayers];
            for (int i = 0; i < maxPlayers; i++)
                _disconnectedPlayerInfoPool[i] = new DisconnectedPlayerInfo();
            _disconnectedPlayerCount = 0;

            _heldReconnectPeerIds = new int[maxPlayers];
            _heldReconnectRequests = new ReconnectRequestMessage[maxPlayers];
            for (int i = 0; i < maxPlayers; i++)
                _heldReconnectRequests[i] = new ReconnectRequestMessage();
            _heldReconnectSinceTicks = new int[maxPlayers];
            _heldReconnectCount = 0;

            // Player ids run up to maxPlayers (TryReservePlayerSlot).
            _lastCommandHeardTick = new int[maxPlayers + 1];
            for (int i = 0; i < _lastCommandHeardTick.Length; i++)
                _lastCommandHeardTick[i] = int.MinValue;
        }

        private void NoteCommandHeard(int playerId)
        {
            if (_lastCommandHeardTick != null && _engine != null && playerId >= 0 && playerId < _lastCommandHeardTick.Length)
                _lastCommandHeardTick[playerId] = _engine.CurrentTick;
        }

        // Host ticks since a command of the player last arrived from it; int.MaxValue before the first.
        private int TicksSinceCommandHeard(int playerId, int currentTick)
        {
            if (_lastCommandHeardTick == null || playerId < 0 || playerId >= _lastCommandHeardTick.Length
                || _lastCommandHeardTick[playerId] == int.MinValue)
                return int.MaxValue;
            return currentTick - _lastCommandHeardTick[playerId];
        }

        private DisconnectedPlayerInfo RentDisconnectedInfo()
        {
            for (int i = 0; i < _disconnectedPlayerInfoPool.Length; i++)
            {
                if (!_disconnectedPlayerInfoPool[i].IsActive)
                    return _disconnectedPlayerInfoPool[i];
            }
            return null;
        }

        private DisconnectedPlayerInfo FindDisconnectedInfo(int playerId)
        {
            for (int i = 0; i < _disconnectedPlayerInfoPool.Length; i++)
            {
                if (_disconnectedPlayerInfoPool[i].IsActive && _disconnectedPlayerInfoPool[i].PlayerId == playerId)
                    return _disconnectedPlayerInfoPool[i];
            }
            return null;
        }

        private bool IsPlayerDisconnected(int playerId)
        {
            return FindDisconnectedInfo(playerId) != null;
        }

        // Returns true ONLY for actively reconnecting peers (IsReconnect=true). Cold-start
        // LateJoin peers (IsReconnect=false) return false — the watchdog may presume one dropped once
        // the stall tick reaches its JoinTick; below it the watchdog passes it by (JoinTickOf).
        // A reconnect whose CatchupComplete has arrived returns false too: the stand-in has stopped for it,
        // and no peer fills a tick it leaves empty. So does an
        // in-session resync whose CatchupComplete has not arrived once a stall at its JoinTick reaches the end
        // of the rollback window: _localTick is the tick last run and the verified tick stops one below the
        // join tick, so the host's verified tick is then MaxRollbackTicks behind its current tick. The stand-in
        // stops at the join tick, so a guest held up before it applies the full state would stop every peer's
        // verified ticks; a guest whose first command reaches the host within the window rolls every peer back
        // to it and is not taken, and the watchdog's fill is what every peer predicted for a guest that has
        // sent nothing from the join tick.
        private bool IsPlayerInActiveCatchup(int playerId)
        {
            foreach (var kvp in _lateJoinCatchups)
            {
                var info = kvp.Value;
                if (info.PlayerId == playerId && info.IsReconnect && !info.CompletionReceived
                    && !(info.IsInSessionResync && _localTick >= info.JoinTick + _simConfig.MaxRollbackTicks - 2))
                    return true;
            }
            return false;
        }

        // The tick of a late joiner's join command, int.MinValue for any other player. The player is in the roster
        // from that tick on, so the fills from the verified frontier and the quorum-miss watchdog leave its earlier
        // ticks alone: nobody predicts it there, and a peer that ran such a tick before the fill reached it would
        // never take the fill. Concrete-cast like SetLateJoinCommandFloor — keeps it off the IKlothoEngine surface.
        private int JoinTickOf(int playerId)
        {
            return (_engine as KlothoEngine)?.JoinTickOf(playerId) ?? int.MinValue;
        }

        #endregion

        #region Reconnect: empty input injection

        /// <summary>
        /// Path A: pre-insertion — invoked once per frame from Update().
        /// Proactively fills each disconnected player's still-empty slots
        /// up to the input frontier (currentTick + InputDelay + RecommendedExtraDelay) — the same
        /// lead the local player's own input lands at — and broadcasts them via BroadcastCommand().
        /// Previously this filled only the current tick, so the proxy fill trailed the verified
        /// frontier by `lead`: the guest verified chain sat one tick behind and ChainBreak spammed
        /// ("host proactive-fill is ~1 tick behind"). Filling ahead lets CanAdvanceTick pass without
        /// the reactive OnDisconnectedInputNeeded callback.
        /// Before that it fills the player's still-empty slots below the current tick, from the verified frontier
        /// (FillBelowTheCurrentTick).
        /// </summary>
        private void InjectDisconnectedPlayerInputs()
        {
            if (!IsHost || _disconnectedPlayerCount == 0)
                return;

            // Same frontier the engine targets for the local player's own input
            // (CurrentTick + InputDelayTicks, KlothoEngine.cs) and the reconnect catchup JoinTick.
            int currentTick = _engine?.CurrentTick ?? _localTick;
            int frontier = currentTick
                + (_engine?.InputDelay ?? 0)
                + (_engine?.RecommendedExtraDelay ?? 0);

            for (int i = 0; i < _disconnectedPlayerInfoPool.Length; i++)
            {
                var info = _disconnectedPlayerInfoPool[i];
                if (!info.IsActive)
                    continue;

                if (DISCONNECT_INPUT_PREDICTION_LIMIT > 0
                    && info.PredictedTickCount >= DISCONNECT_INPUT_PREDICTION_LIMIT)
                    continue;

                FillBelowTheCurrentTick(info.PlayerId, currentTick, info.LastConfirmedTick);

                // Fill every still-empty slot in [currentTick, frontier]. dedup via the public
                // HasCommand wrapper — proactive fills are NOT sealed (unlike Path B's
                // ForceInsertEmptyCommandsRange), so IsSealed would never short-circuit and we
                // would re-broadcast the whole window every frame (O(lead)). In steady state only
                // the newly-exposed frontier tick is unfilled -> one broadcast/frame/player.
                // Leaving them unsealed keeps the slot overwritable — a NECESSARY precondition for
                // the reconnect real-input override, but not sufficient on its own: the host receive
                // path (HandleCommandReceived) must request the overwrite, which it does for
                // real-over-unsealed-empty. A sealed slot would hard-block the real even
                // with overwrite=true (AddCommandChecked seal guard precedes the overwrite branch).
                // A late joiner is filled from its join tick (JoinTickOf): no peer takes its commands before it.
                for (int t = System.Math.Max(currentTick, JoinTickOf(info.PlayerId)); t <= frontier; t++)
                {
                    if (_engine != null && _engine.HasCommand(t, info.PlayerId))
                        continue;
                    _commandFactory.PopulateEmpty(_emptyCommandCache, info.PlayerId, t);
                    // _emptyCommandCache reuse: sent through BroadcastCommand, which does not pool-return it.
                    // proxy fill — carries host timing, must not vote for info.PlayerId.
                    _proxyTimingPending = true;
                    BroadcastCommand(_emptyCommandCache);
                }

                // The Disconnected notification follows the first fill on the same ordered channel: a guest holds the
                // player's commands up to the frontier before it predicts the player empty, so a rollback in between
                // does not run the slots below the drop on the empty command.
                if (info.AnnouncePending)
                {
                    info.AnnouncePending = false;
                    BroadcastPlayerState(info.PlayerId, PlayerStateChange.Disconnected);
                }

                // PredictedTickCount drives the disconnect timeout and counts FRAMES of proxy fill,
                // not ticks filled — increment once per frame (not inside the tick loop) so the
                // wider range fill does not falsely accelerate the timeout.
                info.PredictedTickCount++;
            }
        }

        // The slots the window ahead never reaches: commands the player sent before its link failed for ticks the host
        // had already passed on a prediction of it, lost with the link. Neither the reactive fill (the current tick is
        // filled) nor the watchdog (it passes disconnected players by) fills them, and a peer that does not come back
        // never sends them again — every peer's verified chain would stop there. Each run of empty slots in
        // [max(verified + 1, join tick), currentTick - 1] is filled and sealed like the reactive fill: a slot the host
        // has passed is confirmed with the fill, and a late real for it must not replace that on one peer only. In the
        // steady state there is no such slot, and the scan asks HasCommand at most lag times per frame.
        // Below predictedThrough — the host's current tick when it learned of the drop, before which no peer knew of
        // it — every peer ran these slots on its prediction of the player, so they are filled with that prediction
        // (FillAndBroadcastPresumedDropRange): a fill past a peer's rollback window then changes no tick it ran, and
        // the verified commands are the ones it ran. Past it — and the tick itself when the frontier fill of the frame
        // that learned of the drop reached it first — with the empty command.
        private void FillBelowTheCurrentTick(int playerId, int currentTick, int predictedThrough)
        {
            if (_engine == null)
                return;
            int from = System.Math.Max(_engine.LastVerifiedTick + 1, JoinTickOf(playerId));
            int runStart = int.MinValue;
            for (int t = from; t < currentTick; t++)
            {
                if (!_engine.HasCommand(t, playerId))
                {
                    if (runStart == int.MinValue)
                        runStart = t;
                }
                else if (runStart != int.MinValue)
                {
                    FillRunBelowTheCurrentTick(playerId, runStart, t - 1, predictedThrough);
                    runStart = int.MinValue;
                }
            }
            if (runStart != int.MinValue)
                FillRunBelowTheCurrentTick(playerId, runStart, currentTick - 1, predictedThrough);
        }

        private void FillRunBelowTheCurrentTick(int playerId, int fromTick, int toTick, int predictedThrough)
        {
            int predictedEnd = System.Math.Min(toTick, predictedThrough);
            if (predictedEnd >= fromTick)
            {
                FillAndBroadcastPresumedDropRange(playerId, fromTick, predictedEnd);
                fromTick = predictedEnd + 1;
            }
            FillAndBroadcastDisconnectedRange(playerId, fromTick, toTick);
        }

        // The catch-ups of one InjectCatchupPlayerInputs pass, reused.
        private readonly List<LateJoinCatchupInfo> _catchupsToFill = new List<LateJoinCatchupInfo>();

        private void InjectCatchupPlayerInputs()
        {
            if (!IsHost || _lateJoinCatchups.Count == 0)
                return;

            // A fill can advance the verified tick, which takes the catch-ups it completes out of the dictionary
            // (HandleFrameVerifiedForCatchup).
            _catchupsToFill.Clear();
            foreach (var kvp in _lateJoinCatchups)
                _catchupsToFill.Add(kvp.Value);

            int limitTicks = CATCHUP_STAND_IN_LIMIT_MS / System.Math.Max(1, _simConfig.TickIntervalMs);
            for (int i = 0; i < _catchupsToFill.Count; i++)
            {
                var info = _catchupsToFill[i];
                // Reconnect: inject from the tick following LastSentTick (= reconnect entry tick).
                // Cold-start LateJoin: defer to JoinTick (existing behavior — pre-join input is
                // semantically undefined for a never-joined player).
                int injectStartTick = info.IsReconnect ? info.LastSentTick + 1 : info.JoinTick;
                // A late joiner that reconnects before its join tick: no peer takes its commands before it.
                int joinTick = JoinTickOf(info.PlayerId);
                if (joinTick > injectStartTick)
                    injectStartTick = joinTick;
                // The guest's CatchupComplete has arrived: the host has told it the last tick filled for it
                // (SendStandInEnd), and the guest's own commands start after that tick. The quorum-miss watchdog takes
                // the player as any other (IsPlayerInActiveCatchup).
                if (info.CompletionReceived)
                    continue;
                // Presumed dropped, by the limit below or by the watchdog: the disconnect fill covers the player. A command
                // of its own or its CatchupComplete ends that; after a command the host stands in for it again, up to the
                // limit.
                if (IsPlayerDisconnected(info.PlayerId))
                {
                    info.LastPresumedTick = _localTick;
                    continue;
                }
                // An in-session resync: the guest sends its own commands from the join tick on, so the stand-in stops
                // below it. A stand-in there would be overwritten by the guest's command on every peer after they had
                // run the tick on it. A guest whose CatchupComplete has not arrived by the time a stall at the join tick
                // reaches the end of the rollback window is taken by the quorum-miss watchdog as any other player
                // (IsPlayerInActiveCatchup).
                if (info.IsInSessionResync && _localTick >= info.JoinTick)
                    continue;
                if (_localTick < injectStartTick)
                    continue;
                // Every slot a frame of several ticks left empty is filled too, from the verified frontier. Not for an
                // in-session resync: the guest's own commands for those ticks may be on their way.
                int fromTick = System.Math.Max(injectStartTick,
                    info.IsInSessionResync || _engine == null ? _localTick : _engine.LastVerifiedTick + 1);
                for (int t = fromTick; t <= _localTick; t++)
                {
                    if (t < _localTick)
                    {
                        if (_engine.HasCommand(t, info.PlayerId))
                            continue;
                        // Past its rollback window the host keeps what it ran: the slot takes the prediction it ran there.
                        if (t <= _engine.CurrentTick - _simConfig.MaxRollbackTicks)
                        {
                            ConfirmRanPredictionAt(info.PlayerId, t);
                            continue;
                        }
                    }
                    _commandFactory.PopulateEmpty(_emptyCommandCache, info.PlayerId, t);
                    // _emptyCommandCache reuse: sent through BroadcastCommand, which does not pool-return it.
                    // catchup proxy fill — carries host timing, must not vote for info.PlayerId.
                    _proxyTimingPending = true;
                    BroadcastCommand(_emptyCommandCache);
                }
                // An app that never finishes its catch-up while its link stays up: with the stand-ins the verified tick moves
                // on, so neither the watchdog nor the chain-stall timeout would take the player out of the match.
                if (_engine != null
                    && _localTick - System.Math.Max(info.JoinTick, info.LastPresumedTick) >= limitTicks
                    && TicksSinceCommandHeard(info.PlayerId, _engine.CurrentTick) >= limitTicks
                    && PresumeDropped(info.PlayerId))
                {
                    info.LastPresumedTick = _localTick;
                    _logger?.KInformation($"[KlothoNetworkService][PresumedDrop] Stand-in limit: playerId={info.PlayerId}, joinTick={info.JoinTick}, tick={_localTick}");
                }
            }
            _catchupsToFill.Clear();
        }

        /// <summary>
        /// Path B: reactive insertion — synchronous callback on engine CanAdvanceTick() failure.
        /// Range-fills [_lastVerifiedTick+1, CurrentTick] for each disconnected/presumed-dropped
        /// player so the chain can advance past the stall window in a single pass. Sealing inside
        /// ForceInsertEmptyCommandsRange protects against late real packet overwrites.
        /// </summary>
        private void HandleDisconnectedInputNeeded(int tick)
        {
            // Host-only — pool is host-only managed. Also guards BroadcastCommand inside
            // FillAndBroadcastDisconnectedRange from running on guests.
            if (!IsHost || _engine == null) return;

            int rangeFrom = _engine.LastVerifiedTick + 1;
            int rangeTo = tick; // caller passes CurrentTick — fill the entire stall window
            if (rangeTo < rangeFrom) return;

            for (int i = 0; i < _disconnectedPlayerInfoPool.Length; i++)
            {
                var info = _disconnectedPlayerInfoPool[i];
                if (!info.IsActive)
                    continue;

                // A late joiner is filled from its join tick (JoinTickOf).
                FillAndBroadcastDisconnectedRange(info.PlayerId, System.Math.Max(rangeFrom, JoinTickOf(info.PlayerId)), rangeTo);
                // Range fill increments by 1 per call (not per tick filled) to avoid false
                // timeout trigger when stall window is large.
                info.PredictedTickCount++;
            }
        }

        // Shared by OnRealCommandReceivedDuringPresumedDrop (release-time direct fill) and
        // HandleDisconnectedInputNeeded (reactive fill on CanAdvanceTick failure). Host-only.
        // Performs local fill + seal via ForceInsertEmptyCommandsRange, then broadcasts the
        // same empty cmds so other guests fill their InputBuffer too (P2P star — host is the
        // single source for this player's input during presumed-drop / disconnected state).
        private void FillAndBroadcastDisconnectedRange(int playerId, int fromTick, int toTick)
        {
            if (toTick < fromTick || _engine == null || _commandFactory == null) return;

            _engine.ForceInsertEmptyCommandsRange(playerId, fromTick, toTick);

            for (int t = fromTick; t <= toTick; t++)
            {
                _commandFactory.PopulateEmpty(_emptyCommandCache, playerId, t);
                // _emptyCommandCache reuse: sent through BroadcastCommand, which does not pool-return it.
                // reactive range proxy fill — carries host timing, must not vote for playerId.
                _proxyTimingPending = true;
                BroadcastCommand(_emptyCommandCache);
            }
        }

        // Per-tick commands of the watchdog's activation fill, reused.
        private readonly List<ICommand> _presumedDropFill = new List<ICommand>();

        // The quorum-miss watchdog's activation fill, and the fill of a dropped player's slots below the tick the host
        // learned of the drop (FillBelowTheCurrentTick): inserts the player's predicted commands
        // (KlothoEngine.ForceInsertPredictedCommandsRange) and sends each as FillAndBroadcastDisconnectedRange sends its
        // empty commands, the empty command at a tick where none was inserted. Host-only.
        private void FillAndBroadcastPresumedDropRange(int playerId, int fromTick, int toTick)
        {
            if (!(_engine is KlothoEngine engine))
            {
                FillAndBroadcastDisconnectedRange(playerId, fromTick, toTick);
                return;
            }
            if (toTick < fromTick || _commandFactory == null) return;

            engine.ForceInsertPredictedCommandsRange(playerId, fromTick, toTick, _presumedDropFill);

            for (int i = 0; i < _presumedDropFill.Count; i++)
            {
                var command = _presumedDropFill[i];
                if (command == null)
                {
                    _commandFactory.PopulateEmpty(_emptyCommandCache, playerId, fromTick + i);
                    command = _emptyCommandCache;
                }
                // Carries host timing, must not vote for playerId (as the range fill above).
                _proxyTimingPending = true;
                BroadcastCommand(command);
            }
            _presumedDropFill.Clear();
        }

        #endregion

        #region Reconnect: quorum-miss watchdog

        // Telemetry counters — emitted at match end via EmitPresumedDropMetrics().
        private int _presumedDropFalsePositiveCount;
        private int _presumedDropTrueCount;
        // Counts cmds dropped from relay due to local seal. High count
        // signals frequent late retransmits that would have caused cross-peer divergence
        // without the seal guard.
        private int _relaySealDropCount;

        internal int PresumedDropFalsePositiveCount => _presumedDropFalsePositiveCount;
        internal int PresumedDropTrueCount => _presumedDropTrueCount;
        internal int RelaySealDropCount => _relaySealDropCount;

        // Each frame: if a remote peer's input is missing at _lastVerifiedTick + 1 for >= the
        // adaptive threshold and no command of its has arrived for the silence gate, mark them as
        // presumed-dropped so reactive empty-fill activates before the transport-level
        // DisconnectTimeout fires (~5s).
        private void CheckQuorumMissPresumedDrop()
        {
            if (!IsHost || _engine == null || _simConfig == null)
                return;

            // QuorumMissDropTicks acts as the floor (and the disable switch when <= 0).
            int floor = _simConfig.QuorumMissDropTicks;
            if (floor <= 0)
                return;

            // Adaptive threshold. The fixed 20-tick floor mis-fired at high RTT —
            // normal steady-state lag (InputDelay + RecommendedExtraDelay + jitter) routinely
            // reached it, presuming-dropping merely-delayed players and empty-sealing their real
            // input into a permanent desync. Raise the threshold above the engine's own delay
            // compensation, clamped to MaxRollbackTicks: a fill from a stall tick further back than
            // that reaches every peer past its rollback window, where the rollback it takes is
            // clamped and cannot correct the ticks below it. QuorumMissMarginTicks lifts the low-extraDelay threshold
            // above the normal worst-case transient lag: a FullStateResync rollback (e.g. desync@580
            // → rollback to anchor 560) stalls the chain to lag == rollback distance (~20) while
            // extraDelay is still at its RTT baseline (~7); margin 8 left the threshold AT that lag
            // (floor 20 == lag 20 → fp #1, reproduced across runs), so it is raised to 12 (threshold
            // 23 at extraDelay 7, ~3-tick safety over the measured lag 20).
            const int QuorumMissMarginTicks = 12;
            const int QuorumMissSilenceMarginTicks = 5;
            int adaptive = _engine.InputDelay + _engine.RecommendedExtraDelay + QuorumMissMarginTicks;
            int threshold = System.Math.Max(floor, System.Math.Min(adaptive, _simConfig.MaxRollbackTicks));

            // Window collapse → disable. The useful firing window is
            // [threshold, MaxRollbackTicks): the fill must reach the peers inside their rollback
            // window (above), so a threshold at or above that ceiling cannot fire in time —
            // clamping-and-firing there only mis-fires on resync/rollback churn that drives
            // lag to the ceiling (observed fp #2). When the window has collapsed, do not fire; a real
            // drop falls back to the transport DisconnectTimeout. Gate on the final threshold (not
            // adaptive alone) so a floor misconfigured above the ceiling is also caught.
            if (threshold >= _simConfig.MaxRollbackTicks)
                return;

            int verifiedTick = _engine.LastVerifiedTick;
            int currentTick = _engine.CurrentTick;
            int lag = currentTick - verifiedTick;
            if (lag < threshold)
                return;

            int stallTick = verifiedTick + 1;

            // The silence gate. A player whose commands still arrive is behind, not gone — one that paused without a
            // full state runs that far behind once it resumes — and a fill would only race its commands. The watchdog
            // presumes a drop once none has arrived for this many host ticks; a player that pauses for less runs on as
            // a late one, as it does with the watchdog off.
            int silenceTicks = System.Math.Max(threshold, _simConfig.MaxRollbackTicks - QuorumMissSilenceMarginTicks);

            for (int i = 0; i < _players.Count; i++)
            {
                var player = _players[i];
                int playerId = player.PlayerId;

                // Local player's input is always present (auto-injected empty).
                if (playerId == LocalPlayerId)
                    continue;

                // Already tracked as disconnected (transport-detected or previously presumed).
                if (IsPlayerDisconnected(playerId))
                    continue;

                // A late joiner before its join tick sends nothing for the stall tick and is not in the roster there:
                // the stall is someone else's (JoinTickOf).
                if (stallTick < JoinTickOf(playerId))
                    continue;

                // Peer has provided input at the stall tick — no presumed drop needed.
                if (_engine.HasCommand(stallTick, playerId))
                    continue;

                // Skip activation for players currently in active reconnect-catchup. Host has
                // already initiated the catchup flow (peerId<->playerId remapped in
                // HandleReconnectRequest, catchup batches in transit), and presuming a drop here
                // would emit a false positive every reconnect whose first-real-input latency
                // exceeds QuorumMissDropTicks. Not once its CatchupComplete has arrived:
                // the stand-in has stopped, and no peer fills a tick the player leaves empty. Nor an in-session
                // resync whose CatchupComplete has not arrived once a stall at its JoinTick reaches the end of the
                // rollback window.
                if (IsPlayerInActiveCatchup(playerId))
                    continue;

                if (TicksSinceCommandHeard(playerId, currentTick) < silenceTicks)
                    continue;

                if (PresumeDropped(playerId))
                    _logger?.KInformation($"[KlothoNetworkService][PresumedDrop] Activated quorum-miss watchdog: playerId={playerId}, stallTick={stallTick}, lag={lag}, threshold={threshold}");
            }
        }

        // Counts the player as presumed dropped: its reconnect time starts, its slots are filled from the verified
        // frontier or its join tick on, and a reconnect request for it is taken. False when no entry of the pool is free.
        private bool PresumeDropped(int playerId)
        {
            var info = RentDisconnectedInfo();
            if (info == null)
                return false;

            int verifiedTick = _engine.LastVerifiedTick;
            info.PlayerId = playerId;
            info.PeerId = -1;
            info.DisconnectTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            info.LastConfirmedTick = verifiedTick;
            info.PredictedTickCount = 0;
            info.IsPresumedDrop = true;
            _disconnectedPlayerCount++;

            _engine.NotifyPlayerDisconnected(playerId);

            // Directly fill the stall window. CanAdvanceTick may never fail if peer is
            // sending late inputs at currentTick, so cannot rely on OnDisconnectedInputNeeded
            // callback alone. Fill is host-local + broadcast to keep all peers in sync, with
            // what every peer predicted there.
            FillAndBroadcastPresumedDropRange(playerId, System.Math.Max(verifiedTick + 1, JoinTickOf(playerId)), _engine.CurrentTick);
            return true;
        }

        // Called from HandleCommandMessage when a real command arrives from the network
        // (local echoes excluded by the call-site guard). If the player was
        // previously marked as presumed-dropped by the watchdog AND the cmd is at or beyond
        // the current dynamic stall tick (= _lastVerifiedTick + 1), treat as recovery: fill
        // the [stallTick, cmd.Tick) window so the chain cannot stall once the fill paths
        // deactivate, then clear presumed-drop state. Inputs for ticks before the stall
        // prove nothing fresh and never recover, except one on a tick the host stood in for with
        // an unsealed empty command: the player is still sending, behind.
        // Host-only: the disconnected player pool is managed by host only.
        private void OnRealCommandReceivedDuringPresumedDrop(ICommand command)
        {
            if (!IsHost) return;
            if (command == null) return;
            int playerId = command.PlayerId;
            var info = FindDisconnectedInfo(playerId);
            if (info == null || !info.IsPresumedDrop)
                return;

            // Recovery = any unsealed network real input at or beyond the
            // dynamic stall tick. The old exact-match missed every resync-snap recovery:
            // with InputDelayTicks the recovered peer's sends land ahead of the stall tick
            // and advance in parallel with it — the entry stayed latched while the peer
            // fully participated (keep-first stores its real input), and the wall-clock
            // timeout then kicked an active player.
            int stallTick = (_engine?.LastVerifiedTick ?? info.LastConfirmedTick) + 1;
            // A player that paused without a full state resumes behind the verified chain, on ticks the
            // host stood in for with unsealed empty commands. Its command there replaces the stand-in on
            // every peer, so it recovers too; one on a sealed tick is dropped and proves nothing.
            if (command.Tick < stallTick
                && !((_engine as KlothoEngine)?.HoldsUnsealedEmpty(command.Tick, playerId) ?? false))
                return; // stale input for an already-covered tick proves nothing fresh

            // Sanity bound: reject ticks beyond the prediction window (malicious/skewed
            // peer) — neither release nor fill. MaxRollbackTicks is the natural ceiling:
            // legitimate sends (CurrentTick + InputDelayTicks + _recommendedExtraDelay)
            // always sit far inside it.
            int currentTick = _engine?.CurrentTick ?? stallTick;
            if (_simConfig != null && command.Tick > currentTick + _simConfig.MaxRollbackTicks)
                return;

            ReleasePresumedDrop(info, $"real input arrived at tick {command.Tick}");
        }

        private void ReleasePresumedDrop(DisconnectedPlayerInfo info, string reason)
        {
            int playerId = info.PlayerId;
            int stallTick = (_engine?.LastVerifiedTick ?? info.LastConfirmedTick) + 1;
            int currentTick = _engine?.CurrentTick ?? stallTick;

            // Close the unfilled window BEFORE releasing, so the chain cannot stall once the
            // fill paths deactivate (presumed-drop clear → player "connected" → disconnect-fill
            // stops). Fill the ENTIRE presumed window [stallTick, currentTick],
            // not just [stallTick, command.Tick-1] — command.Tick's own real was DroppedSealed by
            // the watchdog seal and any hole in the window (incl. ticks >= command.Tick) would
            // freeze the chain. Filling empty discards this player's reals in the window (localized,
            // resync-recoverable desync). The Unseal in
            // ForceInsertEmptyCommandsRange lets this fill restore sealed-but-no-command holes.
            // Echoes of this fill are blocked by the call-site guard — no re-entry.
            // A rollback may have taken the stall tick below a late joiner's join tick: fill from the join tick.
            if (currentTick >= stallTick)
                FillAndBroadcastDisconnectedRange(playerId, System.Math.Max(stallTick, JoinTickOf(playerId)), currentTick);

            int presumedDuration = _engine != null ? _engine.CurrentTick - info.LastConfirmedTick : 0;

            info.Reset();
            _disconnectedPlayerCount--;
            _presumedDropFalsePositiveCount++;

            // Sync engine state. Without this, _disconnectedPlayerIds stays populated while
            // the pool entry is gone — next watchdog iteration would re-add via RentDisconnectedInfo.
            _engine?.NotifyPlayerReconnected(playerId);
            BroadcastPlayerState(playerId, PlayerStateChange.Reconnected);

            _logger?.KInformation($"[KlothoNetworkService][PresumedDrop] False positive — {reason} (stallTick={stallTick}): playerId={playerId}, presumedDurationTicks={presumedDuration}");
        }

        // Promote a presumed-drop entry to a confirmed transport disconnect. Called from
        // HandlePeerDisconnected when the entry already exists. Returns true if the entry
        // was a presumed-drop (so caller skips the normal Add path).
        private bool PromotePresumedDropToConfirmed(int playerId, int peerId)
        {
            var info = FindDisconnectedInfo(playerId);
            if (info == null || !info.IsPresumedDrop)
                return false;

            info.IsPresumedDrop = false;
            info.PeerId = peerId;
            _presumedDropTrueCount++;
            return true;
        }

        internal void EmitPresumedDropMetrics(string role, int playerId)
        {
            // Host-only: watchdog and relay seal guard increment counters only on host.
            if (!IsHost) return;
            int total = _presumedDropFalsePositiveCount + _presumedDropTrueCount;
            float ratio = total > 0 ? (float)_presumedDropFalsePositiveCount / total : 0f;
            var engine = _engine as KlothoEngine;
            int unexpectedFullStateDrops = engine?.UnexpectedFullStateDropCount ?? 0;
            int resyncHashMismatches = engine?.ResyncHashMismatchCount ?? 0;
            int consecutiveDesyncPeak = engine?.ConsecutiveDesyncPeak ?? 0;
            int resyncRequestTotal = engine?.ResyncRequestTotalCount ?? 0;
            int postResyncDesync = engine?.PostResyncDesyncCount ?? 0;
            _logger?.KInformation($"[Metrics][PresumedDrop] role={role} playerId={playerId} falsePositive={_presumedDropFalsePositiveCount} truePositive={_presumedDropTrueCount} ratio={ratio:F3} relaySealDrop={_relaySealDropCount} unexpectedFullStateDrop={unexpectedFullStateDrops} resyncHashMismatch={resyncHashMismatches} desyncPeak={consecutiveDesyncPeak} resyncRequestTotal={resyncRequestTotal} postResyncDesync={postResyncDesync}");
        }

        #endregion

        #region Player state notification

        // Host-only: broadcast a host-confirmed roster transition to guests so their engine
        // roster sets (_disconnectedPlayerIds / _activePlayerIds) match the host and a departed
        // peer is excluded from the timing-advantage vote. Presumed-drop guesses are never sent
        // — only confirmed disconnect / reconnect / leave.
        private void BroadcastPlayerState(int playerId, PlayerStateChange state)
        {
            if (!IsHost)
                return;
            BroadcastMessagePooled(
                new PlayerStateNotificationMessage { PlayerId = playerId, State = (byte)state },
                DeliveryMethod.ReliableOrdered);
        }

        // Guest receiver for the host's PlayerStateNotificationMessage. Mirrors the confirmed
        // transition into this guest's engine roster sets (timing-vote exclusion)
        // and into the _players surface (PlayerCount / connection state / events stay consistent
        // with the host, like HandleLateJoinNotification). Host owns its own roster — reject a
        // forged guest notification. Idempotent: set Add/Remove and event re-fires are no-ops.
        private void HandlePlayerStateNotification(PlayerStateNotificationMessage msg)
        {
            if (IsHost)
                return;

            int playerId = msg.PlayerId;
            var player = FindPlayerById(playerId);

            switch ((PlayerStateChange)msg.State)
            {
                case PlayerStateChange.Disconnected:
                    _engine?.NotifyPlayerDisconnected(playerId);
                    if (player != null)
                    {
                        player.ConnectionState = PlayerConnectionState.Disconnected;
                        OnPlayerDisconnected?.Invoke(player);
                    }
                    break;

                case PlayerStateChange.Reconnected:
                    _engine?.NotifyPlayerReconnected(playerId);
                    if (player != null)
                    {
                        player.ConnectionState = PlayerConnectionState.Connected;
                        OnPlayerReconnected?.Invoke(player);
                    }
                    break;

                case PlayerStateChange.Left:
                    _engine?.NotifyPlayerLeft(playerId);
                    if (player != null)
                    {
                        int prevPlayerCount = _players.Count;
                        bool prevAllReady = AllPlayersReady;
                        _players.Remove(player);
                        OnPlayerLeft?.Invoke(player);
                        RaisePlayerCountIfChanged(prevPlayerCount);
                        RaiseAllPlayersReadyIfChanged(prevAllReady);
                    }
                    break;
            }

            _logger?.KInformation($"[KlothoNetworkService][HandlePlayerStateNotification] playerId={playerId}, state={(PlayerStateChange)msg.State}");
        }

        #endregion

        #region Reconnect: timeout

        private void CheckDisconnectedPlayerTimeout()
        {
            if (_disconnectedPlayerCount == 0)
                return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            for (int i = 0; i < _disconnectedPlayerInfoPool.Length; i++)
            {
                var info = _disconnectedPlayerInfoPool[i];
                if (!info.IsActive)
                    continue;

                if (now - info.DisconnectTimeMs <= _sessionConfig.ReconnectTimeoutMs)
                    continue;

                int playerId = info.PlayerId;
                info.Reset();
                _disconnectedPlayerCount--;

                var player = FindPlayerById(playerId);
                if (player != null)
                {
                    int prevPlayerCount = _players.Count;
                    bool prevAllReady = AllPlayersReady;
                    _players.Remove(player);
                    _engine?.NotifyPlayerLeft(playerId);
                    OnPlayerLeft?.Invoke(player);
                    RaisePlayerCountIfChanged(prevPlayerCount);
                    RaiseAllPlayersReadyIfChanged(prevAllReady);
                    BroadcastPlayerState(playerId, PlayerStateChange.Left);

                    // A presumed-drop entry can reach this timeout with its
                    // transport still alive (neither the quorum-miss watchdog nor the stand-in limit saw
                    // transport loss). Cut the peer: otherwise the removed player keeps sending — every
                    // cmd would re-insert a fresh _remoteTicks entry and keep flowing into the
                    // buffer/relay — and the client never learns it was removed (the cut tells
                    // it, with the reason). Removal first, then cut: the re-entrant
                    // HandlePeerDisconnected finds no player and only cleans peer mappings.
                    if (IsHost)
                    {
                        int alivePeerId = -1;
                        foreach (var kvp in _peerToPlayer)
                        {
                            if (kvp.Value == playerId) { alivePeerId = kvp.Key; break; }
                        }
                        if (alivePeerId != -1)
                            DisconnectLosingPlace(alivePeerId, ReconnectRejectReason.TimedOut);
                    }
                }
            }
        }

        internal void CheckChainStallTimeout()
        {
            if (_engine == null || _simConfig == null) return;
            if (_engine.State.IsEnded()) return;
            if (Phase != SessionPhase.Playing) return;
            if (_simConfig.TickIntervalMs <= 0) return;

            int lag = _engine.CurrentTick - _engine.LastVerifiedTick;
            int reconnectTimeoutTicks = _sessionConfig.ReconnectTimeoutMs / _simConfig.TickIntervalMs;
            int threshold = System.Math.Max(reconnectTimeoutTicks + 100, _sessionConfig.MinStallAbortTicks);
            if (lag < threshold) return;

            _logger?.KWarning($"[KlothoNetworkService][ChainStallWatchdog] Aborting match — lag={lag} >= threshold={threshold} " +
                                 $"(ReconnectTimeoutMs={_sessionConfig.ReconnectTimeoutMs}, MinStallAbortTicks={_sessionConfig.MinStallAbortTicks}, " +
                                 $"TickIntervalMs={_simConfig.TickIntervalMs}, CurrentTick={_engine.CurrentTick}, LastVerifiedTick={_engine.LastVerifiedTick})");

            _engine.AbortMatch(AbortReason.ChainStallTimeout);

            if (_reconnectState != ReconnectState.None)
                _reconnectState = ReconnectState.Failed;
            Phase = SessionPhase.Disconnected;
        }

        #endregion

        #region Reconnect: Guest transport reconnect

        /// <summary>
        /// Fault-injection only — forces in-session reconnect arming on a guest, mirroring the
        /// eligible branch of <see cref="HandleDisconnected"/> but without its
        /// Phase==Playing / reason==NetworkFailure gate. The harness severs the guest with
        /// DisconnectPeer (→ LocalDisconnect, not reconnect-eligible), so the natural arm never
        /// fires; calling this drives the same self-reconnect state machine
        /// (<see cref="UpdateReconnect"/> → <see cref="TryReconnectTransport"/>) the production
        /// NetworkFailure path uses. Sets the timer fields too, else UpdateReconnect's elapsed
        /// math would immediately time out.
        /// </summary>
        internal void ArmInSessionReconnectForFaultInjection()
        {
            if (IsHost) return;

            _reconnectState = ReconnectState.WaitingForTransport;
            _reconnectStartTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _reconnectRetryCount = 0;
            OnReconnecting?.Invoke();
            _engine?.PauseForReconnect();
        }

        private void TryReconnectTransport()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastTransportReconnectTime < TRANSPORT_RECONNECT_INTERVAL_MS)
                return;

            _lastTransportReconnectTime = now;
            if (!_transport.Connect(_transport.RemoteAddress, _transport.RemotePort))
            {
                _logger?.KError($"[KlothoNetworkService] Reconnect transport start failed — aborting reconnect");
                _reconnectState = ReconnectState.Failed;
                Phase = SessionPhase.Disconnected;
                OnReconnectFailed?.Invoke(ReconnectRejectReason.TransportStartFailed);
            }
        }

        private void SendReconnectRequest()
        {
            _reconnectRequestCache.SessionMagic = _sessionMagic;
            _reconnectRequestCache.ReconnectToken = _reconnectToken;
            _reconnectRequestCache.PlayerId = LocalPlayerId;
            _reconnectRequestCache.DeviceId = GetDeviceId();
            _logger?.KInformation($"[KlothoNetworkService] Sending ReconnectRequestMessage (playerId={_reconnectRequestCache.PlayerId}, deviceId='{_reconnectRequestCache.DeviceId}')");

            using (var serialized = _messageSerializer.SerializePooled(_reconnectRequestCache))
                _transport.Send(0, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);

            _reconnectRequestSentTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private void UpdateReconnect()
        {
            if (!IsReconnecting)
                return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long elapsed = now - _reconnectStartTimeMs;

            if (elapsed > _sessionConfig.ReconnectTimeoutMs)
            {
                _reconnectState = ReconnectState.Failed;
                Phase = SessionPhase.Disconnected;
                OnReconnectFailed?.Invoke(ReconnectRejectReason.TimedOut);
                return;
            }

            // The answer and the state come on the link the request went out on: without it, connect and ask anew.
            if (!_transport.IsConnected)
                _reconnectState = ReconnectState.WaitingForTransport;

            switch (_reconnectState)
            {
                case ReconnectState.WaitingForTransport:
                    if (_transport.IsConnected)
                    {
                        _reconnectState = ReconnectState.SendingRequest;
                        SendReconnectRequest();
                    }
                    else
                    {
                        TryReconnectTransport();
                    }
                    break;

                case ReconnectState.SendingRequest:
                    if (now - _reconnectRequestSentTime > RECONNECT_REQUEST_TIMEOUT_MS)
                    {
                        _reconnectRetryCount++;
                        if (_reconnectRetryCount > _sessionConfig.ReconnectMaxRetries)
                        {
                            _reconnectState = ReconnectState.Failed;
                            Phase = SessionPhase.Disconnected;
                            OnReconnectFailed?.Invoke(ReconnectRejectReason.MaxRetries);
                            return;
                        }
                        SendReconnectRequest();
                    }
                    break;

                case ReconnectState.WaitingForFullState:
                    // The state follows the accept on the same reliable link: it arrives, or the link is lost.
                    break;
            }
        }

        #endregion

        #region Reconnect: Guest reconnect accept/reject handling

        private void HandleReconnectAccept(ReconnectAcceptMessage msg)
        {
            if (_reconnectState != ReconnectState.SendingRequest)
                return;   // KlothoConnection bypass possible — primary apply via InitializeFromConnection pending buffer.

            LocalPlayerId = msg.PlayerId;
            _sharedClock = new SharedTimeClock(msg.SharedEpoch, msg.ClockOffset);
            // Preserve identity across the reconnect roster rebuild (IsReady stays false).
            // Re-verify every player's propagated ticket (P2P full-state is host-authored).
            RebuildPlayerList(msg.Roster, useReady: false, useNames: true, rosterTickets: msg.RosterTickets);

            _reconnectState = ReconnectState.WaitingForFullState;

            // Defensive — primary application happens via InitializeFromConnection pending buffer.
            // Warm Reconnect (this handler reached): engine reused → overwrites prior value.
            // Caller responsibility: this handler is reached only when engine is wired.
            _engine.ApplyExtraDelay(msg.RecommendedExtraDelay, ExtraDelaySource.Reconnect);
        }

        // useReady lets a normal (lobby) join carry per-player IsReady so a newly joining guest sees the
        // existing Ready flags; LateJoin/Reconnect leave IsReady false (entry.ReadyState meaningful only
        // on normal join). useNames reads the roster's authoritative identity; the LateJoin handler omits
        // it (P2P carries identity via a separate Notification).
        // rosterTickets: per-player original tickets index-parallel to roster, present on the
        // wire only when the propagation gate is on (SyncComplete/LateJoinAccept/ReconnectAccept). When
        // supplied, each entry is re-verified independently and the ticket-derived identity adopted.
        // Re-verification runs inside the build loop, BEFORE the count/ready events below (reverify
        // then publish), so no unverified value is ever observed.
        private void RebuildPlayerList(List<RosterEntry> roster, bool useReady = false, bool useNames = false, List<string> rosterTickets = null)
        {
            int prevPlayerCount = _players.Count;
            bool prevAllReady = AllPlayersReady;
            _players.Clear();
            for (int i = 0; i < roster.Count; i++)
            {
                var e = roster[i];
                string displayName = useNames ? e.DisplayName.ToString() : string.Empty;
                string account = useNames ? e.Account.ToString() : string.Empty;
                byte[] entitlement = null; // adopted from the re-verified ticket below
                // Re-verify the propagated ticket and adopt its identity/entitlement (shared helper).
                // Guard kept so the diff is byte-identical when no tickets are supplied (gate off).
                if (rosterTickets != null)
                {
                    string ticket = i < rosterTickets.Count ? rosterTickets[i] : null;
                    ResolveRosterEntryIdentity(e.PlayerId, ticket, ref account, ref displayName, ref entitlement);
                }
                _players.Add(new PlayerInfo
                {
                    PlayerId = e.PlayerId,
                    Entitlement = entitlement,
                    ConnectionState = (PlayerConnectionState)e.ConnectionState,
                    IsReady = useReady && e.ReadyState != 0,
                    DisplayName = displayName,
                    Account = account,
                });
                if (entitlement != null && entitlement.Length > 0)
                    _logger?.KInformation($"[KlothoNetworkService][Entitlement] loaded via ReconnectRebuild: playerId={e.PlayerId}, bytes={entitlement.Length}");
            }
            RaisePlayerCountIfChanged(prevPlayerCount);
            RaiseAllPlayersReadyIfChanged(prevAllReady);
        }

        // Re-verify a propagated original ticket and adopt its identity/entitlement into the refs.
        // For a peer OTHER than us we adopt the ticket's account/displayName (zero-trust — not the host relay).
        // For our OWN entry we keep the locally-known account/displayName (throwaway refs) but still extract our
        // own entitlement from the propagated, signature-verified ticket — otherwise this peer seeds its own
        // loadout from a null entitlement while every other peer derives the real bytes for us, diverging the
        // tick-0 seed. No-op when the gate is off / the ticket is absent (ReverifyAndAdoptIdentity guards).
        // Shared by RebuildPlayerList (normal join / warm reconnect) and SeedPlayersFromCatchupPayload
        // (late-join / cold-start reconnect) so the per-peer re-verification lives in exactly one place.
        private void ResolveRosterEntryIdentity(int playerId, string ticket, ref string account, ref string displayName, ref byte[] entitlement)
        {
            if (playerId != LocalPlayerId)
            {
                ReverifyAndAdoptIdentity(playerId, ticket, ref account, ref displayName, ref entitlement);
            }
            else
            {
                string ownAccount = account, ownDisplayName = displayName;
                ReverifyAndAdoptIdentity(playerId, ticket, ref ownAccount, ref ownDisplayName, ref entitlement);
            }
        }

        private void HandleReconnectReject(ReconnectRejectMessage msg)
        {
            if (!IsReconnecting)
                return;

            FailReconnect((ReconnectRejectReason)msg.Reason);
        }

        // The host refused the reconnect, or has taken the player's place from this app.
        private void FailReconnect(ReconnectRejectReason reason)
        {
            // The persisted credentials are of no more use — discard. An app that another one has taken the place of
            // leaves them: on one device they are the other's too. Before the phase: the game may leave the room from its
            // callback.
            if (reason == ReconnectRejectReason.AlreadyConnected)
                _credentialsAreAnothers = true;
            else
                ClearReconnectCredentials();

            _reconnectState = ReconnectState.Failed;
            Phase = SessionPhase.Disconnected;

            OnReconnectFailed?.Invoke(reason);
        }

        #endregion

        #region Reconnect: Host reconnect request handling

        // The reason rides the disconnect packet: a message sent just ahead of it is lost with the link. Once the match has
        // ended there is none: the app holds the commands to the end, and its game is to show that.
        private void DisconnectLosingPlace(int peerId, ReconnectRejectReason reason)
        {
            if (_engine != null && _engine.IsMatchEnded)
                _transport.DisconnectPeer(peerId);
            else
                DisconnectWithReason(peerId, (byte)(PLACE_LOST_CODE + (int)reason));
        }

        private void SendReconnectReject(int peerId, byte reason)
        {
            _reconnectRejectCache.Reason = reason;
            using (var serialized = _messageSerializer.SerializePooled(_reconnectRejectCache))
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
        }

        // A request that arrives before the host has run its disconnect fill for the player waits until it has. The
        // player's link may have failed while the host ran on a prediction of it, with its commands for ticks the host had
        // passed lost on the way. The fill seals those slots (FillBelowTheCurrentTick) and the rollback it starts runs at
        // the frame end, so the full state then carries the state the slots give, and its
        // newest held tick is past them. Served now, the slots stay empty — an app restarted to reconnect never sends them
        // — or the peer sends commands for them other than those the host predicted, whose state it was served. The
        // request is copied: the deserialized message is a reused instance. Returns false when every slot is taken.
        // A request of a player the host still counts as connected waits the same way, for as long as the player may have
        // lost its link (MayHaveLostItsLink).
        // One request waits for a player. A later one takes its place, and the peer of the earlier one is refused: an app
        // that started again asks on a new link, and the host may not know yet that the one before is gone.
        private bool HoldReconnectRequest(int peerId, ReconnectRequestMessage msg, int sinceTick)
        {
            if (_heldReconnectRequests == null)
                return false;
            int slot = -1;
            for (int i = 0; i < _heldReconnectCount; i++)
            {
                if (_heldReconnectRequests[i].PlayerId == msg.PlayerId)
                {
                    slot = i;
                    SendReconnectReject(_heldReconnectPeerIds[i], (byte)ReconnectRejectReason.AlreadyConnected);
                    break;
                }
            }
            if (slot < 0)
            {
                if (_heldReconnectCount == _heldReconnectRequests.Length)
                    return false;
                slot = _heldReconnectCount++;
            }
            var held = _heldReconnectRequests[slot];
            _heldReconnectPeerIds[slot] = peerId;
            _heldReconnectSinceTicks[slot] = sinceTick;
            held.SessionMagic = msg.SessionMagic;
            held.PlayerId = msg.PlayerId;
            held.DeviceId = msg.DeviceId;
            held.ReconnectToken = msg.ReconnectToken;
            return true;
        }

        // At the head of Update: each held request is handled again from the start, so a request whose player timed out or
        // left in the meantime is refused.
        private void HandleHeldReconnectRequests()
        {
            if (_heldReconnectCount == 0)
                return;
            // Each is taken out as it is handled, and one that has to wait longer goes behind the others.
            for (int left = _heldReconnectCount; left > 0 && _heldReconnectCount > 0; left--)
            {
                int peerId = _heldReconnectPeerIds[0];
                var request = _heldReconnectRequests[0];
                int sinceTick = _heldReconnectSinceTicks[0];
                DropHeldReconnectRequest(peerId);
                HandleReconnectRequest(peerId, request, sinceTick);
            }
        }

        private bool IsReconnectRequestHeld(int peerId)
        {
            for (int i = 0; i < _heldReconnectCount; i++)
            {
                if (_heldReconnectPeerIds[i] == peerId)
                    return true;
            }
            return false;
        }

        // Whether the link of a player the host counts as connected on another peer may be gone without the host having
        // noticed: no command of the player has arrived since its request but those that can have been on their way. The
        // quorum-miss watchdog or the transport then counts it as disconnected, and the request is accepted. A player whose
        // commands go on arriving has its link, and the request is another instance's, with the same credentials.
        private bool MayHaveLostItsLink(int playerId, int requestTick)
        {
            if (Phase != SessionPhase.Playing || _engine == null || _simConfig == null || _engine.State.IsEnded())
                return false;
            int currentTick = _engine.CurrentTick;
            int heardAfterRequest = currentTick - requestTick - TicksSinceCommandHeard(playerId, currentTick);
            if (heardAfterRequest > RECONNECT_LATE_COMMAND_MS / System.Math.Max(1, _simConfig.TickIntervalMs))
                return false;
            foreach (var kvp in _peerToPlayer)
            {
                if (kvp.Value == playerId)
                    return true;
            }
            return false;
        }

        // A peer whose link fails while its request is held is not accepted.
        private void DropHeldReconnectRequest(int peerId)
        {
            for (int i = 0; i < _heldReconnectCount; i++)
            {
                if (_heldReconnectPeerIds[i] != peerId)
                    continue;
                var dropped = _heldReconnectRequests[i];
                for (int j = i + 1; j < _heldReconnectCount; j++)
                {
                    _heldReconnectPeerIds[j - 1] = _heldReconnectPeerIds[j];
                    _heldReconnectRequests[j - 1] = _heldReconnectRequests[j];
                    _heldReconnectSinceTicks[j - 1] = _heldReconnectSinceTicks[j];
                }
                _heldReconnectCount--;
                _heldReconnectRequests[_heldReconnectCount] = dropped;
                return;
            }
        }

        // `heldSinceTick` is the host tick a held request arrived at, -1 for one that arrives now.
        private void HandleReconnectRequest(int peerId, ReconnectRequestMessage msg, int heldSinceTick = -1)
        {
            int requestTick = heldSinceTick >= 0 ? heldSinceTick : _engine?.CurrentTick ?? 0;

            // 1. Validate magic
            if (msg.SessionMagic != _sessionMagic)
            {
                SendReconnectReject(peerId, 1); // Invalid magic
                return;
            }

            // 1.5. Validate the player's reconnect token, before any player state: a request without it gets the
            // same answer whatever the named slot's state, and changes nothing.
            if (!_reconnectTokens.TryGetValue(msg.PlayerId, out long expectedToken) || msg.ReconnectToken != expectedToken)
            {
                _logger?.KWarning($"[KlothoNetworkService] Reconnect rejected: token mismatch (peerId={peerId}, playerId={msg.PlayerId})");
                SendReconnectReject(peerId, 2); // Invalid player
                return;
            }

            // 2. Validate PlayerId
            var info = FindDisconnectedInfo(msg.PlayerId);
            if (info == null)
            {
                if (MayHaveLostItsLink(msg.PlayerId, requestTick) && HoldReconnectRequest(peerId, msg, requestTick))
                {
                    if (heldSinceTick < 0)
                        _logger?.KInformation($"[KlothoNetworkService] Reconnect request held, the player still counts as connected: peerId={peerId}, playerId={msg.PlayerId}");
                    return;
                }
                SendReconnectReject(peerId, 2); // Invalid player
                return;
            }

            // 3. Validate timeout
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - info.DisconnectTimeMs > _sessionConfig.ReconnectTimeoutMs)
            {
                SendReconnectReject(peerId, 3); // Timed out
                return;
            }

            // 3.5. Validate deviceId (skip when not bound — info or msg empty)
            if (!string.IsNullOrEmpty(info.DeviceId) && info.DeviceId != msg.DeviceId)
            {
                SendReconnectReject(peerId, (byte)ReconnectRejectReason.DeviceMismatch);
                return;
            }

            // 3.7. Before the disconnect fill has run for the player, wait (HoldReconnectRequest). The transport may tell of
            // the drop ahead of Update, and a held request is then handled before the fill of that frame.
            if (info.PredictedTickCount == 0 && HoldReconnectRequest(peerId, msg, requestTick))
            {
                if (heldSinceTick < 0)
                    _logger?.KInformation($"[KlothoNetworkService] Reconnect request held until the disconnect fill: peerId={peerId}, playerId={msg.PlayerId}");
                return;
            }

            // 4. Clean up stale peerId
            int stalePeerId = -1;
            foreach (var kvp in _peerToPlayer)
            {
                if (kvp.Value == msg.PlayerId)
                {
                    stalePeerId = kvp.Key;
                    break;
                }
            }
            if (stalePeerId >= 0)
            {
                _peerToPlayer.Remove(stalePeerId);
                DisconnectLosingPlace(stalePeerId, ReconnectRejectReason.AlreadyConnected);
            }

            // 5. Accept the reconnect
            // Snapshot RTT sample before info.Reset() clears LastAvgRtt — used below to seed RecommendedExtraDelay.
            int reconnectAvgRtt = info.LastAvgRtt;
            _peerToPlayer[peerId] = msg.PlayerId;
            _maxCommandTickByPeer.Remove(peerId);
            info.Reset();
            _disconnectedPlayerCount--;
            _engine?.NotifyPlayerReconnected(msg.PlayerId);
            BroadcastPlayerState(msg.PlayerId, PlayerStateChange.Reconnected);

            // 6. Send SimulationConfig (always sent regardless of cold-start vs warm reconnect).
            SendSimulationConfig(peerId);

            // 7. Send ReconnectAcceptMessage
            // Note: step 5 calls info.Reset() → IsPlayerDisconnected(msg.PlayerId) == false
            //       → the reconnect requester is reported as Connected (intentional)
            _reconnectAcceptCache.PlayerId = msg.PlayerId;
            _reconnectAcceptCache.CurrentTick = _engine?.CurrentTick ?? 0;
            _reconnectAcceptCache.SharedEpoch = _sharedClock.SharedEpoch;
            _reconnectAcceptCache.ClockOffset = 0;
            _reconnectAcceptCache.PlayerCount = _players.Count;
            _reconnectAcceptCache.Roster.Clear();            // reused cache — clear the roster
            _reconnectAcceptCache.RosterTickets.Clear();     // reused cache — clear before repopulate (else stale ticket bleed)
            for (int i = 0; i < _players.Count; i++)
            {
                bool isDisconnected = IsPlayerDisconnected(_players[i].PlayerId);
                _reconnectAcceptCache.Roster.Add(RosterEntry.FromPlayer(
                    _players[i], _logger,
                    isDisconnected ? (byte)PlayerConnectionState.Disconnected : (byte)PlayerConnectionState.Connected));
                // Index-parallel original tickets so the reconnector re-verifies every
                // player (P2P full-state is host-authored). Only when gate on → empty list otherwise.
                if (_propagateOriginalTickets)
                    _reconnectAcceptCache.RosterTickets.Add(_players[i].OriginalTicket ?? string.Empty);
            }

            // SessionConfig block — used by the cold-start guest to rebuild SessionConfig.
            _reconnectAcceptCache.RandomSeed = RandomSeed;
            _reconnectAcceptCache.MaxPlayers = _sessionConfig.MaxPlayers;
            _reconnectAcceptCache.MinPlayers = _sessionConfig.MinPlayers;
            _reconnectAcceptCache.MaxSpectators = _sessionConfig.MaxSpectators;
            _reconnectAcceptCache.AllowLateJoin = _sessionConfig.AllowLateJoin;
            _reconnectAcceptCache.LateJoinDelayTicks = _sessionConfig.LateJoinDelayTicks;
            _reconnectAcceptCache.ReconnectTimeoutMs = _sessionConfig.ReconnectTimeoutMs;
            _reconnectAcceptCache.ReconnectMaxRetries = _sessionConfig.ReconnectMaxRetries;
            _reconnectAcceptCache.LateJoinDelaySafety = _sessionConfig.LateJoinDelaySafety;
            _reconnectAcceptCache.RttSanityMaxMs = _sessionConfig.RttSanityMaxMs;
            _reconnectAcceptCache.MinStallAbortTicks = _sessionConfig.MinStallAbortTicks;
            _reconnectAcceptCache.CountdownDurationMs = _sessionConfig.CountdownDurationMs;
            _reconnectAcceptCache.AbortGraceMs = _sessionConfig.AbortGraceMs;
            _reconnectAcceptCache.EndGracePolicy = (int)_sessionConfig.EndGracePolicy;
            _reconnectAcceptCache.EndGraceMs = _sessionConfig.EndGraceMs;
            _reconnectAcceptCache.ClientShutdownGraceMs = _sessionConfig.ClientShutdownGraceMs;
            _reconnectAcceptCache.RecommendedExtraDelay =
                ComputeRecommendedExtraDelay(reconnectAvgRtt, msg.PlayerId, peerId, "Reconnect");
            _reconnectAcceptCache.JoinTick = JoinTickOf(msg.PlayerId);

            using (var serialized = _messageSerializer.SerializePooled(_reconnectAcceptCache))
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);

            // 8. Send FullState
            OnFullStateRequested?.Invoke(peerId, _engine?.CurrentTick ?? 0);

            // 9. Register cold-start catchup so SpectatorInputMessage batches flow to the reconnecting peer.
            //    JoinTick = CurrentTick (immediate — existing PlayerId, no PlayerJoinCommand).
            //    IsReconnect=true skips OnLateJoinPlayerAdded (= PlayerJoinCommand insertion).
            //    LastSentTick = FullStateTick - 1 so the catchup batch starts at FullStateTick (the
            //    host's currentTick or, on a P2P host, the end of its verified ticks). Reconnect receiver's _lastVerifiedTick lands at FullStateTick - 1,
            //    so it needs FullStateTick's quorum to advance — but the receiver is still in
            //    _activePlayerIds (unlike a brand-new LateJoin player), so without this off-by-one
            //    fix the catchup misses sending FullStateTick's [other-player inputs] entirely and
            //    the receiver's chain stalls permanently at FullStateTick.
            int currentTick = _engine?.CurrentTick ?? 0;
            // JoinTick extends by InputDelay (+ host's RecommendedExtraDelay) to cover the
            // input slots whose P2P broadcasts the reconnect peer missed during disconnect.
            // Other players' input for tick T is broadcast at host tick (T - InputDelay -
            // host_extraDelay); the reconnect peer must catch up that window or its chain
            // stalls at JoinTick + 1 waiting for those inputs.
            // Commands the host holds past that tick were sent before the peer came back too, so the
            // catchup itself ends at the newest held tick (CatchupEndTick).
            int inputDelay = _engine?.InputDelay ?? 0;
            int recommendedExtraDelay = _engine?.RecommendedExtraDelay ?? 0;
            int joinTick = currentTick + inputDelay + recommendedExtraDelay;
            _lateJoinCatchups[peerId] = new LateJoinCatchupInfo
            {
                PeerId = peerId,
                PlayerId = msg.PlayerId,
                ServedTick = ServedFullStateTickOr(currentTick),
                LastSentTick = ServedFullStateTickOr(currentTick) - 1,
                JoinTick = joinTick,
                CatchupEndTick = CatchupEndTickFor(joinTick),
                IsReconnect = true,
            };
            SendHeldSystemCommands(peerId, ServedFullStateTickOr(currentTick));

            // Zombie cleanup: disconnect port-retry sibling sockets from the same reconnecting
            // client. KlothoConnection's reconnect pattern accepts multiple transport sockets;
            // only one carries the ReconnectRequest. Others linger as zombies, polluting
            // _transport.Broadcast delivery to the legit peer.
            //
            // Keep criteria (conservative — wrong cleanup permanently kills legit peers, and
            // client-side does NOT auto-retry):
            //   - _peerToPlayer: registered players (incl. just-reconnected one above)
            //   - _peerSyncStates: mid-handshake peers (cold-start sync / LateJoin sync)
            //   - _spectators: registered spectators (no _peerToPlayer entry by design)
            //   - held reconnect requests: another player's, waiting for its answer
            //
            // NOTE: _pendingPeers is intentionally NOT a keep collection. Zombie port-retry
            // peers also occupy _pendingPeers (they never deliver app data, so the Remove
            // at first-msg never fires). Protecting _pendingPeers would shield zombies and
            // defeat this cleanup. Legit Step 1 cold-start peers are protected only by the
            // bundle window narrowness below.
            //
            // Bundle filter: peer accepted within +/-BUNDLE_WINDOW_MS of reconnect peer's
            // accept time. Tighter than age-based — port-retry burst is ~tens of ms; unrelated
            // cold-start peers virtually never accept within the window of a reconnect event.
            const long BUNDLE_WINDOW_MS = 200;
            if (!_peerConnectedAtMs.TryGetValue(peerId, out var reconnectAcceptedAtMs))
            {
                reconnectAcceptedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            // Snapshot before iterating — DisconnectPeer may trigger synchronous unregister
            // on the transport side, mutating its internal peer collection.
            _zombieScanSnapshot.Clear();
            foreach (var id in _transport.GetConnectedPeerIds())
                _zombieScanSnapshot.Add(id);
            int cleanupCount = 0;
            for (int idx = 0; idx < _zombieScanSnapshot.Count; idx++)
            {
                int connectedPeerId = _zombieScanSnapshot[idx];
                if (connectedPeerId == peerId) continue;
                if (_peerToPlayer.ContainsKey(connectedPeerId)) continue;
                if (_peerSyncStates.ContainsKey(connectedPeerId)) continue;
                if (IsReconnectRequestHeld(connectedPeerId)) continue;
                bool isSpectator = false;
                for (int i = 0; i < _spectators.Count; i++)
                {
                    if (_spectators[i].PeerId == connectedPeerId) { isSpectator = true; break; }
                }
                if (isSpectator) continue;
                if (!_peerConnectedAtMs.TryGetValue(connectedPeerId, out var connAt))
                    continue;
                long deltaMs = System.Math.Abs(connAt - reconnectAcceptedAtMs);
                if (deltaMs > BUNDLE_WINDOW_MS) continue;
                _logger?.KDebug($"[KlothoNetworkService][ZombieCleanup] peerId={connectedPeerId}, reason=bundle, deltaMs={deltaMs}");
                _transport.DisconnectPeer(connectedPeerId);
                cleanupCount++;
            }
            if (cleanupCount > 0)
                _logger?.KDebug($"[KlothoNetworkService][ZombieCleanupSummary] reconnectPeerId={peerId}, disconnected={cleanupCount}, bundleMs={BUNDLE_WINDOW_MS}");

            // 10. Restore player state + raise events
            var player = FindPlayerById(msg.PlayerId);
            if (player != null)
                player.ConnectionState = PlayerConnectionState.Connected;
            OnPlayerReconnected?.Invoke(player);

            _logger?.KInformation($"[KlothoNetworkService][HandleReconnectRequest] Player {msg.PlayerId} reconnected: peerId={peerId}");
        }

        #endregion
    }
}
