using System;
using xpTURN.Klotho.Logging;
using System.Collections.Generic;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    public partial class KlothoNetworkService
    {
        // Late join
        private const int LATE_JOIN_HANDSHAKE_TIMEOUT_MS = 10000;
        private readonly Dictionary<int, LateJoinCatchupInfo> _lateJoinCatchups = new Dictionary<int, LateJoinCatchupInfo>();

        // Late join: guest state machine
        private enum LateJoinState { None, WaitingForAccept, WaitingForFullState, CatchingUp, Active }
        private LateJoinState _lateJoinState;

        // This guest's own joinTick (the tick the host schedules our PlayerJoinCommand at),
        // read from the host-computed accept field in SeedLateJoinPlayers, or in SeedReconnectPlayers for an app
        // restarted to reconnect after it joined late. Flushed to the engine as a
        // cmd.Tick floor in SubscribeEngine — the joiner's spawn must not execute before the join
        // command that seeds its join-time state — and used by HandleCatchupComplete to size the
        // prefill and start it. 0 = not a late-join guest.
        private int _lateJoinJoinTick;

        // An app restarted to reconnect: the newest tick at which the host holds this player's command, from the full
        // state response, read in SeedReconnectPlayers. HandleCatchupComplete prefills after it and clears it.
        // int.MinValue otherwise.
        private int _coldReconnectNewestHeldTick = int.MinValue;

        // The margin past the newest tick at which this peer holds another player's command up to which a late joiner,
        // or an app restarted to reconnect, prefills when its catch-up ends (EstimateStandInEnd).
        private const int LateJoinStandInMarginTicks = 6;

        // ── Late Join (Guest) ──────────────────────

        /// <summary>
        /// Restores _players / RandomSeed from a LateJoinAcceptMessage received via KlothoConnection on the Late Join path.
        /// Must be called by KlothoSession.Create before engine.Initialize so that the _activePlayerIds copy loop
        /// inside Engine.Initialize is populated correctly. Mirrors ServerDrivenClientService.SeedLateJoinPlayers.
        /// _sessionMagic / LocalPlayerId / _sharedClock are already set by InitializeFromConnection.
        /// </summary>
        public void SeedLateJoinPlayers(LateJoinPayload payload)
        {
            var msg = payload.AcceptMessage;
            // Host-computed joinTick carried in the accept — single-sourced, so a host-side formula
            // change can never silently diverge from a guest-side re-derivation.
            _lateJoinJoinTick = msg.JoinTick;
            SeedPlayersFromCatchupPayload(msg.RandomSeed, msg.Roster, msg.RosterTickets);
        }

        /// <summary>
        /// Cold-start Reconnect counterpart of SeedLateJoinPlayers. The host echoes the existing
        /// PlayerId via ReconnectAcceptMessage.PlayerId rather than allocating a new one. _sessionMagic is
        /// restored from persisted credentials at InitializeFromConnection.
        /// </summary>
        public void SeedReconnectPlayers(ReconnectPayload payload)
        {
            _coldReconnectNewestHeldTick = payload.FullStateNewestHeldTick;
            if (payload.JoinTick != int.MinValue)
                _lateJoinJoinTick = payload.JoinTick;
            var msg = payload.AcceptMessage;
            SeedPlayersFromCatchupPayload(msg.RandomSeed, msg.Roster, msg.RosterTickets);
        }

        /// <summary>
        /// Common seed helper shared by Late Join and cold-start Reconnect.
        /// Restores _players / RandomSeed, sets Phase = Playing, and switches to CatchingUp so subsequent
        /// catchup input batches flow into _inputBuffer. rosterTickets: per-player
        /// original tickets index-parallel to roster; when present (gate on) each entry is re-verified and
        /// its ticket-derived identity/entitlement adopted (mirrors RebuildPlayerList) — otherwise a no-op.
        /// </summary>
        private void SeedPlayersFromCatchupPayload(int randomSeed, List<RosterEntry> roster, List<string> rosterTickets)
        {
            RandomSeed = randomSeed;
            int prevPlayerCount = _players.Count;
            bool prevAllReady = AllPlayersReady;
            _players.Clear();
            for (int i = 0; i < roster.Count; i++)
            {
                var e = roster[i];
                // roster-init (mirrors RebuildPlayerList useNames:true): start from the host-relayed roster
                // name so the re-verify below can detect a host-forged roster (name != ticket) and adopt the
                // ticket value. IsReady hardcoded true on this catchup-seed path (preserves prior behavior).
                string account = e.Account.ToString();
                string displayName = e.DisplayName.ToString();
                byte[] entitlement = null;
                // Re-verify the propagated ticket and adopt its identity/entitlement. No-op when the
                // gate is off (no/empty tickets) → names stay at the host-relayed roster values (aligned with
                // warm reconnect). Bound-checked against a short RosterTickets list.
                if (rosterTickets != null)
                {
                    string ticket = i < rosterTickets.Count ? rosterTickets[i] : null;
                    ResolveRosterEntryIdentity(e.PlayerId, ticket, ref account, ref displayName, ref entitlement);
                }
                _players.Add(new PlayerInfo
                {
                    PlayerId = e.PlayerId,
                    Entitlement = entitlement,
                    IsReady = true,
                    ConnectionState = (PlayerConnectionState)e.ConnectionState,
                    DisplayName = displayName,
                    Account = account,
                });
                if (entitlement != null && entitlement.Length > 0)
                    _logger?.KInformation($"[KlothoNetworkService][Entitlement] loaded via CatchupRebuild: playerId={e.PlayerId}, bytes={entitlement.Length}");
            }
            RaisePlayerCountIfChanged(prevPlayerCount);
            RaiseAllPlayersReadyIfChanged(prevAllReady);
            Phase = SessionPhase.Playing;
            SaveReconnectCredentialsIfApplicable();

            // KlothoConnection path bypasses the standard handshake message flow
            // (WaitingForAccept → WaitingForFullState → CatchingUp). The Accept + FullState are
            // pre-delivered via the payload, so jump straight to CatchingUp. Without this,
            // _lateJoinState stays at None and HandleCatchupComplete / HandleCatchupInputMessage
            // guards drop all subsequent input batches.
            _lateJoinState = LateJoinState.CatchingUp;
        }

        private void HandleCatchupComplete()
        {
            if (_lateJoinState != LateJoinState.CatchingUp)
                return;

            _lateJoinState = LateJoinState.Active;

            // Prefill (InputDelay + RecommendedExtraDelay) ticks worth of empty inputs.
            // RecommendedExtraDelay shifts the guest's first real cmd.Tick to currentTick + InputDelay + extraDelay,
            // so without extended prefill the local chain has a permanent gap at [currentTick + InputDelay, ...)
            // until the first real cmd arrives. Host side is unaffected because its roster activates this player
            // only at joinTick; the gap only manifests on the guest's own chain, from joinTick on — below it no
            // peer requires the guest, and no peer takes a command of its there.
            int inputDelay = _engine.InputDelay;
            int extraDelay = _engine.RecommendedExtraDelay;
            int totalPrefill = inputDelay + extraDelay;
            int currentTick = _engine.CurrentTick;
            // The engine floors real cmd.Tick at joinTick (SetLateJoinCommandFloor), so when catchup
            // ends more than (InputDelay + extraDelay) ticks before joinTick, the prefill ends at joinTick − 1:
            // its end marks the ticks the first real cmd goes past. The prefill starts at joinTick at the
            // earliest — no peer takes a command of this player before it.
            if (_lateJoinJoinTick - currentTick > totalPrefill)
                totalPrefill = _lateJoinJoinTick - currentTick;
            int prefillEnd = currentTick + totalPrefill - 1;
            // An app restarted to reconnect skips the ticks at which the host holds its command: the host keeps those,
            // and an empty command there would stand in for the host's on this peer until the catchup brought it. Nothing
            // goes below the current tick.
            int prefillStart = currentTick;
            if (_coldReconnectNewestHeldTick != int.MinValue && _coldReconnectNewestHeldTick >= currentTick)
                prefillStart = _coldReconnectNewestHeldTick + 1;
            if (_lateJoinJoinTick > prefillStart)
                prefillStart = _lateJoinJoinTick;
            // The catch-up brought the host's stand-in empty commands for this player, up to the newest tick it holds one
            // at: those ticks are the host's. This peer's own commands start after them, and the prefill covers the ticks
            // up to its first real command from there.
            int newestHeldOwnTick = (_engine as KlothoEngine)?.NewestBufferedTickOf(LocalPlayerId) ?? int.MinValue;
            if (newestHeldOwnTick != int.MinValue && newestHeldOwnTick >= prefillStart)
            {
                prefillStart = newestHeldOwnTick + 1;
                if (prefillStart + inputDelay + extraDelay - 1 > prefillEnd)
                    prefillEnd = prefillStart + inputDelay + extraDelay - 1;
            }
            // The host goes on standing in for this player up to its own current tick until the marker reaches it, past the
            // ticks the catch-up brought: the prefill reaches past those stand-ins too (EstimateStandInEnd).
            int standInEnd = EstimateStandInEnd(LateJoinStandInMarginTicks);
            if (standInEnd > prefillEnd)
                prefillEnd = standInEnd;
            // Ahead of the first command of this peer's: the host keeps the catch-up going until it has this.
            SendCatchupComplete(prefillStart);
            for (int tick = prefillStart; tick <= prefillEnd; tick++)
            {
                _commandFactory.PopulateEmpty(_emptyCommandCache, LocalPlayerId, tick);
                // Service-internal cache pattern — BroadcastCommand serializes the instance to
                // bytes synchronously and does not pool-return it (SendCommand would).
                BroadcastCommand(_emptyCommandCache);
            }
            (_engine as KlothoEngine)?.SetLateJoinPrefillEnd(Math.Max(prefillEnd, _coldReconnectNewestHeldTick));
            _coldReconnectNewestHeldTick = int.MinValue;

            _logger?.KInformation($"[KlothoNetworkService][LateJoin] Transition to active: tick={currentTick}, prefilled {Math.Max(0, prefillEnd - prefillStart + 1)} empty commands from tick {prefillStart} (InputDelay={inputDelay}, extraDelay={extraDelay}, joinTick={_lateJoinJoinTick})");
        }

        // How far the host's stand-ins for this player may run while this peer's catch-up end marker travels to the host:
        // the newest tick at which this peer holds another player's command, + marginTicks, or int.MinValue if it holds
        // none. A command carries its sender's current tick + InputDelay + RecommendedExtraDelay, and the host stands in
        // up to its own current tick, so with an extra delay that covers the round trip the stand-ins lie below it. A command
        // more than MaxRollbackTicks + InSessionReconnectLeadMarginTicks − marginTicks past the current tick tells nothing
        // of the stand-ins: for each player the newest tick up to there counts, and the estimate stays within
        // MaxRollbackTicks + InSessionReconnectLeadMarginTicks of the current tick. GC-free.
        private int EstimateStandInEnd(int marginTicks)
        {
            var engine = _engine as KlothoEngine;
            if (engine == null)
                return int.MinValue;
            int currentTick = engine.CurrentTick;
            int bound = currentTick + _simConfig.MaxRollbackTicks + InSessionReconnectLeadMarginTicks - marginTicks;
            int newest = int.MinValue;
            for (int i = 0; i < _players.Count; i++)
            {
                int playerId = _players[i].PlayerId;
                if (playerId == LocalPlayerId)
                    continue;
                int tick = engine.NewestBufferedTickOf(playerId);
                if (tick > bound)
                {
                    tick = bound;
                    while (tick >= currentTick && !engine.HasCommand(tick, playerId))
                        tick--;
                    if (tick < currentTick)
                        tick = int.MinValue;
                }
                if (tick > newest)
                    newest = tick;
            }
            return newest == int.MinValue ? int.MinValue : newest + marginTicks;
        }

        // Tells the host this guest's catch-up has ended and its own commands start at firstOwnTick, and waits for the
        // host's answer (HandleStandInEnd).
        private void SendCatchupComplete(int firstOwnTick)
        {
            _standInEndsToSkip = _standInEndsOutstanding;
            _standInEndsOutstanding++;
            if (_engine is KlothoEngine engine)
            {
                int lastOwnSlotTick = engine.LastOwnSlotTick;
                _standInFillFrom = lastOwnSlotTick >= firstOwnTick ? lastOwnSlotTick + 1 : firstOwnTick;
                _standInFillEnd = _standInFillFrom - 1;
                _standInEndWaitMs = 0f;
                _standInEndWaitTotalMs = 0f;
                _standInEndFarAhead = false;
                _awaitsStandInEnd = true;
                engine.BeginStandInEndWait();
            }
            _catchupCompleteMessageCache.PlayerId = LocalPlayerId;
            _catchupCompleteMessageCache.FirstOwnTick = firstOwnTick;
            BroadcastMessagePooled(_catchupCompleteMessageCache, DeliveryMethod.ReliableOrdered); // star topology — reaches the host only
        }

        // How long this guest waits for the end of the host's stand-ins before it goes on with its own estimate, not
        // counting the frames in which it awaits the answer to a resync request — the host's answer queues behind that
        // full state — or follows an end far ahead (_standInEndFarAhead), and at most in all: the host may leave a
        // repeated request unanswered. A frame counts for one tick interval at most, so that a hitch does not use up the
        // wait.
        private const float StandInEndWaitMs = 2500f;
        private const float StandInEndWaitMaxMs = 15000f;

        // Guest: waiting for the host's last stand-in tick. The host answers each CatchupComplete in order;
        // _standInEndsOutstanding counts the answers to come and _standInEndsToSkip those of them to pass over: only the
        // answer to the newest one covers every tick the host filled.
        private bool _awaitsStandInEnd;

        // The host's stand-ins end further ahead than this guest may lead. Until its commands reach the host in time, the
        // guest goes on filling the slots they would come too late for, so that the host does not wait for it there.
        private bool _standInEndFarAhead;
        private int _standInEndsOutstanding;
        private int _standInEndsToSkip;
        private float _standInEndWaitMs;
        private float _standInEndWaitTotalMs;

        // The guest's own slots it fills with empty commands while it waits: from here on, and as far as it has.
        private int _standInFillFrom;
        private int _standInFillEnd;

        // Host: stops every fill for the player — the stand-ins stop with CompletionReceived, and a player presumed
        // dropped is back — and tells the guest the last tick filled.
        private void SendStandInEnd(int peerId, int playerId)
        {
            var dropped = FindDisconnectedInfo(playerId);
            if (dropped != null && dropped.IsPresumedDrop)
                ReleasePresumedDrop(dropped, "the guest's catch-up ended");

            _catchupCompleteMessageCache.PlayerId = playerId;
            _catchupCompleteMessageCache.FirstOwnTick = _newestFillTicks.TryGetValue(playerId, out int tick) ? tick : int.MinValue;
            using (var serialized = _messageSerializer.SerializePooled(_catchupCompleteMessageCache))
            {
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
            }
        }

        // Guest: the host has stopped standing in for this player, and msg names the last tick it filled. This peer's
        // slots up to it hold empty commands, and its own commands start after them and after every command it has sent.
        // An answer that comes after the wait ran out moves the start of its own commands in the same way.
        // An end further ahead of the newest tick the host is known to have reached than a first own tick may lie ahead
        // (CompleteInSessionReconnect) is not taken, and the wait runs out. One that far ahead of this peer's own tick is
        // taken, and the wait goes on (_standInEndFarAhead): every command of this peer's would go to the tick after it
        // until this peer's own ticks reach it, and the host's verified tick would stand there meanwhile.
        private void HandleStandInEnd(CatchupCompleteMessage msg)
        {
            if (msg.PlayerId != LocalPlayerId)
                return;
            if (_standInEndsOutstanding == 0)
                return;
            _standInEndsOutstanding--;
            if (_standInEndsToSkip > 0)
            {
                _standInEndsToSkip--;
                return;
            }
            if (msg.FirstOwnTick > NewestKnownHostTick() + _simConfig.MaxRollbackTicks + InSessionReconnectLeadMarginTicks)
            {
                _logger?.KWarning($"[KlothoNetworkService][LateJoin] Dropped the host's stand-in end: tick={_engine.CurrentTick}, standInEnd={msg.FirstOwnTick}");
                return;
            }
            if (_awaitsStandInEnd && msg.FirstOwnTick > _engine.CurrentTick + _simConfig.MaxRollbackTicks + InSessionReconnectLeadMarginTicks)
            {
                _standInEndFarAhead = true;
                FillOwnSlotsThrough(msg.FirstOwnTick);
                _logger?.KInformation($"[KlothoNetworkService][LateJoin] Host's stand-ins ended far ahead: tick={_engine.CurrentTick}, standInEnd={msg.FirstOwnTick}");
                return;
            }
            EndStandInEndWait(msg.FirstOwnTick);
            _logger?.KInformation($"[KlothoNetworkService][LateJoin] Host's stand-ins ended: tick={_engine.CurrentTick}, standInEnd={msg.FirstOwnTick}, prefillEnd={_standInFillEnd}");
        }

        // Guest: the newest tick the host is known to have reached — this peer's current tick, or the newest one at which
        // it holds another player's command when it is behind the host. GC-free.
        private int NewestKnownHostTick()
        {
            var engine = (KlothoEngine)_engine;
            int newest = engine.CurrentTick;
            for (int i = 0; i < _players.Count; i++)
            {
                int playerId = _players[i].PlayerId;
                if (playerId != LocalPlayerId)
                    newest = Math.Max(newest, engine.NewestBufferedTickOf(playerId));
            }
            return newest;
        }

        // Guest, once per engine update while it runs: keeps its slots up to its input frontier filled with empty
        // commands while it waits, and ends a wait the host does not answer, or one behind an end far ahead once its own
        // commands reach the host in time.
        internal void UpdateStandInEndWait(float deltaTime)
        {
            if (!_awaitsStandInEnd)
                return;
            float frameMs = Math.Min(deltaTime * 1000f, _simConfig.TickIntervalMs);
            _standInEndWaitTotalMs += frameMs;
            if (!((KlothoEngine)_engine).AwaitsResyncAnswer && !_standInEndFarAhead)
                _standInEndWaitMs += frameMs;
            if (_standInEndFarAhead && NewestTickTooLateForTheHost() <= InputFrontier())
            {
                EndStandInEndWait(int.MinValue);
                return;
            }
            if (_standInEndWaitMs > StandInEndWaitMs || _standInEndWaitTotalMs > StandInEndWaitMaxMs)
            {
                EndStandInEndWait(int.MinValue);
                _logger?.KWarning($"[KlothoNetworkService][LateJoin] No answer from the host on its stand-ins: tick={_engine.CurrentTick}, prefillEnd={_standInFillEnd}");
                return;
            }
            FillWaitingSlots();
        }

        // Guest: keeps its slots filled up to its input frontier while it waits, and behind an end far ahead up to the
        // newest tick its commands would come too late for. The engine calls it for each tick it runs.
        internal void FillWaitingSlots()
            => FillOwnSlotsThrough(_standInEndFarAhead ? Math.Max(InputFrontier(), NewestTickTooLateForTheHost()) : InputFrontier());

        private int InputFrontier() => _engine.CurrentTick + _engine.InputDelay + _engine.RecommendedExtraDelay;

        internal int NewestTickTooLateForTheHost() => NewestKnownHostTick() - _simConfig.MaxRollbackTicks / 2;

        private void EndStandInEndWait(int standInEnd)
        {
            FillOwnSlotsThrough(Math.Max(standInEnd, _newestOwnSentTick));
            _awaitsStandInEnd = false;
            ((KlothoEngine)_engine).EndStandInEndWait(_standInFillEnd);
        }

        private void FillOwnSlotsThrough(int end)
        {
            var engine = (KlothoEngine)_engine;
            for (int tick = Math.Max(_standInFillFrom, engine.LastVerifiedTick + 1); tick <= end; tick++)
            {
                if (engine.HasCommand(tick, LocalPlayerId))
                    continue;
                _commandFactory.PopulateEmpty(_emptyCommandCache, LocalPlayerId, tick);
                // _emptyCommandCache reuse: sent through BroadcastCommand, which does not pool-return it.
                BroadcastCommand(_emptyCommandCache);
            }
            if (end > _standInFillEnd)
                _standInFillEnd = end;
            engine.SetLateJoinPrefillEnd(Math.Max(_standInFillEnd, _newestOwnSentTick));
        }

        // The answers to the markers sent on the lost link do not come, and a reconnect the link was lost behind sends no
        // marker of its own.
        private void EndStandInEndWaitOnLinkLoss()
        {
            _awaitsStandInEnd = false;
            _standInEndsOutstanding = 0;
            _standInEndsToSkip = 0;
            _inSessionReconnectCompletionPending = false;
            (_engine as KlothoEngine)?.CancelStandInEndWait();
        }

        private void HandleCatchupInputMessage(SpectatorInputMessage msg)
        {
            // Accept input batches in BOTH CatchingUp and Active states. With ticksAdvanced=0
            // catchup (host CurrentTick already at _catchupLastConfirmedTick + 1), state
            // transitions to Active immediately, but the gap-tick input batches still need to
            // flow into _inputBuffer for chain advance to proceed past the LateJoin gap.
            // ConfirmCatchupTick advances the chain, in both states.
            if (_lateJoinState != LateJoinState.CatchingUp && _lateJoinState != LateJoinState.Active)
                return;

            var reader = new SpanReader(msg.InputData, 0, msg.InputDataLength);
            for (int tick = msg.StartTick; tick < msg.StartTick + msg.TickCount; tick++)
            {
                int commandCount = reader.ReadInt32();
                for (int i = 0; i < commandCount; i++)
                {
                    var cmd = _commandFactory.DeserializeCommandRaw(ref reader);
                    _engine.ReceiveConfirmedCommand(cmd);
                }
                _engine.ConfirmCatchupTick(tick);
            }
#if DEBUG || UNITY_EDITOR
            _logger?.KTrace($"[KlothoNetworkService][CatchupInput] state={_lateJoinState}, ticks=[{msg.StartTick}..{msg.StartTick + msg.TickCount - 1}], dataLen={msg.InputDataLength}");
#endif
        }

        // DEAD in the current P2P flow: KlothoConnection bypass jumps _lateJoinState directly to CatchingUp
        // via SeedPlayersFromCatchupPayload (see line 64-69 of this file), so the WaitingForAccept guard
        // below is always taken. RecommendedExtraDelay application is handled by the pending buffer in
        // KlothoNetworkService.InitializeFromConnection + SubscribeEngine. Retained for future
        // non-Connection path scenarios.
        private void HandleLateJoinAccept(LateJoinAcceptMessage msg)
        {
            if (_lateJoinState != LateJoinState.WaitingForAccept)
                return;

            LocalPlayerId = msg.PlayerId;
            _reconnectToken = msg.ReconnectToken;
            _sharedClock = new SharedTimeClock(msg.SharedEpoch, msg.ClockOffset);
            // P2P carries identity via a separate Notification, so the LateJoin handler ignores roster
            // names and IsReady stays false (preserves prior behavior). Pass the
            // propagated tickets so the late-joiner re-verifies existing players independently when the
            // gate is on (empty/no-op when off — prior behavior unchanged).
            RebuildPlayerList(msg.Roster, rosterTickets: msg.RosterTickets);
            RandomSeed = msg.RandomSeed;

            _lateJoinState = LateJoinState.WaitingForFullState;
            _engine.ExpectFullState();
            _logger?.KInformation($"[KlothoNetworkService][HandleLateJoinAccept] playerId={msg.PlayerId}, playerCount={msg.PlayerCount}, waiting for FullState");
        }

        /// <summary>
        /// Guest receiver for the host's LateJoinNotificationMessage broadcast. Adds the new player
        /// to _players + fires PlayerCount / AllPlayersReady / OnPlayerJoined surfaces so UI on
        /// existing peers reflects the same roster state as the host.
        /// </summary>
        private void HandleLateJoinNotification(LateJoinNotificationMessage msg)
        {
            // Host's _players is owned by CompleteLateJoinSync. Reject so a forged PlayerId from a
            // misbehaving guest cannot slip past the duplicate-PlayerId guard below.
            if (IsHost)
                return;

            // Duplicate notification (e.g. reliable retry path race) must not double-add.
            for (int i = 0; i < _players.Count; i++)
            {
                if (_players[i].PlayerId == msg.PlayerId)
                {
                    _logger?.KDebug($"[KlothoNetworkService][HandleLateJoinNotification] Duplicate ignored: playerId={msg.PlayerId}");
                    return;
                }
            }

            // DisplayName mirrors the host's CompleteLateJoinSync construction (empty string in P2P)
            // so the same PlayerId reads identically across peers. Ping is unmeasurable on guests
            // and stays at default 0.
            // Use the authority-propagated identity instead of an empty name.
            // Re-verify the propagated original ticket and adopt its identity before
            // adding (no-op when the gate is off).
            string ljnDisplayName = msg.DisplayName ?? string.Empty;
            string ljnAccount = msg.Account ?? string.Empty;
            byte[] ljnEntitlement = null; // adopted from the re-verified ticket
            ReverifyAndAdoptIdentity(msg.PlayerId, msg.OriginalTicket, ref ljnAccount, ref ljnDisplayName, ref ljnEntitlement);
            var newPlayer = new PlayerInfo
            {
                PlayerId = msg.PlayerId,
                DisplayName = ljnDisplayName,
                Account = ljnAccount,
                Entitlement = ljnEntitlement,
                IsReady = true,
                ConnectionState = PlayerConnectionState.Connected,
            };
            int prevPlayerCount = _players.Count;
            bool prevAllReady = AllPlayersReady;
            _players.Add(newPlayer);
            if (ljnEntitlement != null && ljnEntitlement.Length > 0)
                _logger?.KInformation($"[KlothoNetworkService][Entitlement] loaded via LateJoinNotification: playerId={msg.PlayerId}, bytes={ljnEntitlement.Length}");

            // A throw is contained, as on the host (CompleteLateJoinSync): it would cost this peer the messages behind this one,
            // the new player's join command among them.
            try
            {
                try { RaisePlayerCountIfChanged(prevPlayerCount); }
                finally
                {
                    try { RaiseAllPlayersReadyIfChanged(prevAllReady); }
                    finally { OnPlayerJoined?.Invoke(newPlayer); }
                }
            }
            catch (Exception ex)
            {
                _logger?.KError($"[KlothoNetworkService][HandleLateJoinNotification] A subscriber threw as player {msg.PlayerId} joined — ignored: {ex}");
            }

            _logger?.KInformation($"[KlothoNetworkService][HandleLateJoinNotification] Late join player added: playerId={msg.PlayerId}, joinTick={msg.JoinTick}");
        }

        // ── Late Join (Host) ──────────────────────

        // Completes the late joins whose handshake ended during the countdown, once the engine has started and broadcast the
        // tick-0 state: they join a running match, and no peer counts them among the players it started with. Update calls it
        // on every frame of the match. A join waits for its peer's answer to a notice of the running match, and for every
        // guest to have started: a guest of an earlier version, which starts on its own clock, would count the newcomer among
        // the players of the start.
        private void CompleteHeldLateJoins()
        {
            List<int> heldPeers = null;
            foreach (var kvp in _peerSyncStates)
            {
                var state = kvp.Value;
                if (!state.HeldForStart)
                    continue;
                if (state.StartNotice == 0)
                {
                    state.StartNotice = ++state.Attempt;
                    SendSyncRequest(kvp.Key, state);
                }
                else if (state.AnsweredStartNotice && (EveryGuestHasStarted() || _sharedClock.SharedNow - _gameStartTime > GUEST_START_WAIT_MS))
                    (heldPeers ??= new List<int>()).Add(kvp.Key);
            }
            if (heldPeers == null)
                return;

            for (int i = 0; i < heldPeers.Count; i++)
            {
                // The game may leave the room from a callback of the one before.
                if (_peerSyncStates.TryGetValue(heldPeers[i], out var state))
                    CompleteLateJoinSync(heldPeers[i], state);
            }
        }

        // A guest sends its first command as it starts. A late joiner does not start with the others.
        private bool EveryGuestHasStarted()
        {
            foreach (var kvp in _peerToPlayer)
            {
                if (!_maxCommandTickByPeer.ContainsKey(kvp.Key) && !(_peerSyncStates.TryGetValue(kvp.Key, out var state) && state.IsLateJoin))
                    return false;
            }
            return true;
        }

        private void CompleteLateJoinSync(int peerId, PeerSyncState state)
        {
            // Identity validation gate — before slot reservation. P2P validation is synchronous. A held join passed it before
            // the hold.
            if (!state.HeldForStart
                && !TryValidateIdentityP2P(peerId, isLateJoin: true, out state.ValidatorRan, out state.Account, out state.DisplayName, out state.Entitlement))
                return;
            state.HeldForStart = false;
            bool validatorRan = state.ValidatorRan;
            string vAccount = state.Account, vDisplayName = state.DisplayName;
            byte[] vEntitlement = state.Entitlement;

            // PlayerId allocation goes through TryReservePlayerSlot — the Post-GameStart
            // path bumps _nextPlayerId and _assignedPlayerIdCount; on overflow it rejects + cleans up.
            if (!TryReservePlayerSlot(peerId, out int newPlayerId))
                return;

            state.Completed = true;

            state.GetBestSample(out int avgRtt, out long avgOffset);

            // Identity: validated value when a validator ran (claimed name ignored), else the client-claimed
            // name, else empty (P2P late-join uses no fabricated name — preserved). Account empty unless validated.
            var ljClaimedName = _peerClaimedDisplayNames.TryGetValue(peerId, out var __ljcn) ? __ljcn : string.Empty;
            var newPlayer = new PlayerInfo
            {
                PlayerId = newPlayerId,
                DisplayName = validatorRan ? (vDisplayName ?? string.Empty) : (ljClaimedName ?? string.Empty),
                Account = validatorRan ? (vAccount ?? string.Empty) : string.Empty,
                // Promote the host-validated original ticket. "" when gate off.
                OriginalTicket = _propagateOriginalTickets && _peerTickets.TryGetValue(peerId, out var ljCapturedTicket)
                    ? (ljCapturedTicket ?? string.Empty) : string.Empty,
                // Store the late-joining guest's lobby-signed entitlement (host-side).
                Entitlement = vEntitlement,
                Ping = avgRtt,
                IsReady = true
            };
            int prevPlayerCount = _players.Count;
            bool prevAllReady = AllPlayersReady;
            _players.Add(newPlayer);
            _peerToPlayer[peerId] = newPlayerId;
            if (newPlayer.Entitlement != null && newPlayer.Entitlement.Length > 0)
                _logger?.KInformation($"[KlothoNetworkService][Entitlement] loaded via LateJoinHost: playerId={newPlayerId}, bytes={newPlayer.Entitlement.Length}");

            // 2. Target tick for PlayerJoinCommand
            int joinTick = _engine.CurrentTick + _sessionConfig.LateJoinDelayTicks;
            // The host has already sent its slots up to its last own one, and another guest can verify a tick once it
            // holds every slot there: the join goes after them.
            if (_engine is KlothoEngine ownSlots && ownSlots.LastOwnSlotTick >= joinTick)
                joinTick = ownSlots.LastOwnSlotTick + 1;

            // Send SimulationConfig first so the guest's KlothoConnection can build
            // the Late Join result. Mirrors the SD path order.
            SendSimulationConfig(peerId);

            // 3. Send LateJoinAcceptMessage
            int lateJoinSeedExtraDelay = ComputeRecommendedExtraDelay(avgRtt, newPlayerId, peerId, "LateJoin");
            var accept = new LateJoinAcceptMessage
            {
                PlayerId = newPlayerId,
                CurrentTick = _engine.CurrentTick,
                Magic = _sessionMagic,
                ReconnectToken = IssueReconnectToken(newPlayerId),
                SharedEpoch = _sharedClock.SharedEpoch,
                ClockOffset = avgOffset,
                PlayerCount = _players.Count,
                RandomSeed = RandomSeed,
                MaxPlayers = _sessionConfig.MaxPlayers,
                MinPlayers = _sessionConfig.MinPlayers,
                MaxSpectators = _sessionConfig.MaxSpectators,
                AllowLateJoin = _sessionConfig.AllowLateJoin,
                LateJoinDelayTicks = _sessionConfig.LateJoinDelayTicks,
                ReconnectTimeoutMs = _sessionConfig.ReconnectTimeoutMs,
                ReconnectMaxRetries = _sessionConfig.ReconnectMaxRetries,
                LateJoinDelaySafety = _sessionConfig.LateJoinDelaySafety,
                RttSanityMaxMs = _sessionConfig.RttSanityMaxMs,
                MinStallAbortTicks = _sessionConfig.MinStallAbortTicks,
                CountdownDurationMs = _sessionConfig.CountdownDurationMs,
                AbortGraceMs = _sessionConfig.AbortGraceMs,
                EndGracePolicy = (int)_sessionConfig.EndGracePolicy,
                EndGraceMs = _sessionConfig.EndGraceMs,
                ClientShutdownGraceMs = _sessionConfig.ClientShutdownGraceMs,
                RecommendedExtraDelay = lateJoinSeedExtraDelay,
                JoinTick = joinTick,
            };
            for (int i = 0; i < _players.Count; i++)
            {
                accept.Roster.Add(RosterEntry.FromPlayer(
                    _players[i], _logger, (byte)_players[i].ConnectionState));
                // Index-parallel original tickets so the late-joiner re-verifies every
                // existing player (P2P full-state is host-authored). Only when gate on → empty list otherwise.
                if (_propagateOriginalTickets)
                    accept.RosterTickets.Add(_players[i].OriginalTicket ?? string.Empty);
            }
            AddPlayerConfigs(accept);
            using (var serialized = _messageSerializer.SerializePooled(accept))
            {
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
            }

            // 4. Send FullState
            OnFullStateRequested?.Invoke(peerId, _engine.CurrentTick);

            // 5. Register the catchup target
            _lateJoinCatchups[peerId] = new LateJoinCatchupInfo
            {
                PeerId = peerId,
                PlayerId = newPlayerId,
                // The FullState is served at the tick the engine took (the host's CurrentTick or, on a P2P
                // host, the end of its verified ticks), which is a START-of-tick snapshot (state after
                // servedTick-1, still needs servedTick's input to advance). The joiner
                // restores servedTick and re-executes that tick during catchup, so it needs that tick's
                // other-player inputs replayed — otherwise it runs the tick with empty input and its
                // verified chain diverges/stalls at the served tick. Backfill therefore starts AT the
                // served tick: LastSentTick = servedTick-1 (the send loop uses LastSentTick+1). This
                // matches the reconnect / desync-resync paths (KlothoNetworkService.Reconnect.cs,
                // KlothoNetworkService.FullStateResync.cs) which enforce the same contract.
                LastSentTick = ServedFullStateTickOr(_engine.CurrentTick) - 1,
                JoinTick = joinTick,
                // The existing players' input reaches past the join tick when their lead is longer than
                // LateJoinDelayTicks, and it was sent before the joiner connected.
                CatchupEndTick = CatchupEndTickFor(joinTick),
            };
            SendHeldSystemCommands(peerId, ServedFullStateTickOr(_engine.CurrentTick));

            // 6. Send the LateJoinNotification BEFORE the PlayerJoinCommand. The notification carries the
            // entitlement-bearing OriginalTicket → existing guests set PlayerInfo.Entitlement in
            // HandleLateJoinNotification; the PlayerJoinCommand triggers the deterministic OnPlayerJoinedWorld
            // callback at joinTick. Both go on the same ReliableOrdered channel, so send-order = delivery-order:
            // the command (and thus the callback that reads GetPlayerEntitlement) can only be delivered
            // AFTER the notification → the entitlement is guaranteed set before the callback runs on every peer.
            // Exclude the new joiner — they already received the full roster via LateJoinAcceptMessage.
            var notification = new LateJoinNotificationMessage
            {
                PlayerId = newPlayerId,
                JoinTick = joinTick,
                Account = newPlayer.Account ?? string.Empty,
                DisplayName = newPlayer.DisplayName ?? string.Empty,
                // The late-joiner's original ticket so existing peers re-verify it.
                OriginalTicket = newPlayer.OriginalTicket ?? string.Empty,
            };
            RelayMessage(notification, excludePeerId: peerId, DeliveryMethod.ReliableOrdered);

            // Spectators are tracked in _spectators (disjoint from _peerToPlayer), so RelayMessage
            // does not reach them. Send the same notification separately so spectator UI stays
            // consistent with players.
            if (_spectators.Count > 0)
            {
                using (var serialized = _messageSerializer.SerializePooled(notification))
                {
                    for (int i = 0; i < _spectators.Count; i++)
                    {
                        _transport.Send(_spectators[i].PeerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                    }
                }
            }

            // Insert PlayerJoinCommand + broadcast — AFTER the notification (above), so the deterministic
            // OnPlayerJoinedWorld callback it triggers never precedes the entitlement that callback reads.
            OnLateJoinPlayerAdded?.Invoke(newPlayerId, joinTick);

            // 7. Tell the game, once the join is complete: it may leave the room from a callback, or throw. A throw keeps
            // none of the other callbacks away, and is contained: the transport would drop the messages that came behind the
            // joiner's last one.
            _logger?.KInformation($"[KlothoNetworkService][CompleteLateJoinSync] Late join sync complete: peerId={peerId}, playerId={newPlayerId}, joinTick={joinTick}");
            try
            {
                try { RaisePlayerCountIfChanged(prevPlayerCount); }
                finally
                {
                    try { RaiseAllPlayersReadyIfChanged(prevAllReady); }
                    finally { OnPlayerJoined?.Invoke(newPlayer); }
                }
            }
            catch (Exception ex)
            {
                _logger?.KError($"[KlothoNetworkService][CompleteLateJoinSync] A subscriber threw as player {newPlayerId} joined — ignored: {ex}");
            }
        }

        // The configs the players sent before the joiner came in, index-parallel to the roster.
        private void AddPlayerConfigs(LateJoinAcceptMessage accept)
        {
            var data = new List<byte>();
            for (int i = 0; i < _players.Count; i++)
            {
                byte[] config = _engine.TryGetPlayerConfig<Core.PlayerConfigBase>(_players[i].PlayerId, out var held)
                    ? _messageSerializer.Serialize(held) : Array.Empty<byte>();
                accept.PlayerConfigLengths.Add(config.Length);
                data.AddRange(config);
            }
            accept.PlayerConfigData = data.ToArray();
        }

        private void HandleLateJoin(int peerId)
        {
            if (_sessionConfig != null && !_sessionConfig.AllowLateJoin)
            {
                _logger?.KWarning($"[KlothoNetworkService][HandleLateJoin] Late join not allowed, peer {peerId} rejected");
                DisconnectWithReason(peerId, JoinFailReason.LateJoinDisabled.ToWireCode());
                return;
            }

            // HandleDataReceived dispatches here only when _gameStarted is true,
            // so the previous `Phase != Playing → StartHandshake` self-redirect is unreachable.
            // Kept as a defensive guard against future callers that bypass HandleDataReceived.
            if (!_gameStarted)
            {
                StartHandshake(peerId);
                return;
            }

            // Pending-aware capacity gate. Redundant with the gate in HandleDataReceived,
            // but kept as second-line defense for callers that may not pass through that dispatch.
            if (EffectivePlayerCount >= MaxPlayerCapacity)
            {
                _logger?.KWarning($"[KlothoNetworkService][HandleLateJoin] Room full, peer {peerId} rejected: gameStarted={_gameStarted}, players={_players.Count}, assigned={_assignedPlayerIdCount}, pending={CountPendingHandshakes()}, max={MaxPlayerCapacity}");
                DisconnectWithReason(peerId, JoinFailReason.RoomFull.ToWireCode());
                return;
            }

            _logger?.KInformation($"[KlothoNetworkService][HandleLateJoin] Late join handshake started: peerId={peerId}");
            var state = new PeerSyncState
            {
                PeerId = peerId,
                SyncPacketsSent = 0,
                RttSamples = new long[NUM_SYNC_PACKETS],
                ClockOffsetSamples = new long[NUM_SYNC_PACKETS],
                Attempt = 0,
                Completed = false,
                IsLateJoin = true
            };
            _peerSyncStates[peerId] = state;
            SendSyncRequest(peerId, state);
        }

        // Pending handshake count (LateJoin + general — both use _peerSyncStates).
        private int CountPendingHandshakes()
        {
            int count = 0;
            foreach (var kvp in _peerSyncStates)
            {
                if (!kvp.Value.Completed)
                    count++;
            }
            return count;
        }

        // Instance wrapper — config injection + path-tagged logging + structured metrics emission.
        // playerId = game-level player identifier (reported in metrics JSON for telemetry analysis).
        // peerId = connection-level identifier (kept in operational logs for connection debugging).
        // Pure computation lives in xpTURN.Klotho.Core.RecommendedExtraDelayCalculator (shared with SD path).
        private int ComputeRecommendedExtraDelay(int avgRtt, int playerId, int peerId, string pathTag)
        {
            var (extraDelay, fallback, rttTicks, raw, clamped) = RecommendedExtraDelayCalculator.Compute(
                avgRtt,
                _simConfig.TickIntervalMs,
                _sessionConfig.LateJoinDelaySafety,
                _sessionConfig.RttSanityMaxMs,
                _simConfig.MaxRollbackTicks);

            if (fallback)
                _logger?.KWarning($"[KlothoNetworkService][{pathTag}] FallbackPath: avgRtt={avgRtt}ms invalid, peerId={peerId}, clamped={extraDelay}");
            else
                _logger?.KDebug($"[KlothoNetworkService][{pathTag}] RecommendedExtraDelay computed: peerId={peerId}, avgRtt={avgRtt}ms, clamped={extraDelay}");

            // Structured JSON-line metrics — single source of truth for verification scripts and
            // production telemetry. Bool literals lowercased for JSON validity. Path tag is controlled
            // ("LateJoin" / "Reconnect" / "Sync") so no escaping needed.
            string clampedStr = clamped ? "true" : "false";
            string fallbackStr = fallback ? "true" : "false";
            int safety = _sessionConfig.LateJoinDelaySafety;
            _logger?.KInformation($"[Metrics][{pathTag}] {{\"playerId\":{playerId},\"peerId\":{peerId},\"tag\":\"{pathTag}\",\"avgRtt\":{avgRtt},\"rttTicks\":{rttTicks},\"safety\":{safety},\"raw\":{raw},\"clamped\":{clampedStr},\"extraDelay\":{extraDelay},\"fallback\":{fallbackStr}}}");

            return extraDelay;
        }
    }
}
