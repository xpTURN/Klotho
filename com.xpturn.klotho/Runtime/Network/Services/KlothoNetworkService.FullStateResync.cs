using System;
using xpTURN.Klotho.Logging;
using System.Collections.Generic;
using xpTURN.Klotho.Core;

namespace xpTURN.Klotho.Network
{
    public partial class KlothoNetworkService
    {
        // Full state resync rate limit (host side)
        private readonly Dictionary<int, long> _lastResyncResponseTime = new Dictionary<int, long>();

        // A peer's request the host does not answer yet (HoldsRequest), the newest per peer: answered in the frame it no
        // longer waits (ServeDeferredFullStateRequests), so the guest, which stops its ticks while it waits, is not left
        // to its own retry timeout. Dropped with the peer, with the marker of the answer before it, and with every peer's
        // when a corrective reset goes out: a guest that applies it stops waiting, and an answer it no longer waits for
        // would register a catch-up for it.
        private readonly Dictionary<int, int> _deferredFullStateRequests = new Dictionary<int, int>();
        private readonly List<int> _deferredFullStateRequestPeers = new List<int>();
        private readonly FullStateRequestMessage _deferredFullStateRequestMessage = new FullStateRequestMessage();

        // Set when this guest sends a FullStateRequest (desync-resync, or a reconnect too far behind), consumed in
        // HandleFullStateResponse to flip _lateJoinState to Active. Without it, the resync path
        // leaves _lateJoinState unchanged and HandleCatchupInputMessage silent-drops the host's
        // catchup batch for the resync tick — verified chain stalls permanently.
        private bool _expectingResyncFullState;

        // NewestHeldTick of the last full state this guest received. The engine reads it while it applies that full
        // state and clears its inputs.
        internal int FullStateNewestHeldTick { get; private set; }

        // NewestReliableSequence of that full state, which the engine reads then too.
        internal int FullStateNewestReliableSequence { get; private set; } = -1;

        // Set when this guest applies a full state to end an in-session reconnect, consumed in Update once the messages
        // that came with it are in (CompleteInSessionReconnect).
        private bool _inSessionReconnectCompletionPending;

        // How far past MaxRollbackTicks the first own tick of an in-session reconnect may lie ahead of the current tick
        // (CompleteInSessionReconnect).
        private const int InSessionReconnectLeadMarginTicks = 10;

        // The margin past the newest tick at which this peer holds another player's command up to which a guest that
        // reconnected in session prefills (CompleteInSessionReconnect · EstimateStandInEnd).
        private const int InSessionReconnectStandInMarginTicks = 2;

        // ── Full state resync ─────────────────────────────────────

        public void SendFullStateRequest(int currentTick)
        {
            _logger?.KInformation($"[KlothoNetworkService][SendFullStateRequest] Full state request: currentTick={currentTick}");

            _expectingResyncFullState = true;
            var msg = new FullStateRequestMessage { RequestTick = currentTick };
            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered);
        }

        public void BroadcastFullState(int tick, byte[] stateData, long stateHash, FullStateKind kind = FullStateKind.Unicast)
        {
            if (!IsHost)
            {
                _logger?.KWarning($"[KlothoNetworkService][BroadcastFullState] Ignored — guest cannot broadcast (tick={tick})");
                return;
            }
            _logger?.KInformation($"[KlothoNetworkService][BroadcastFullState] tick={tick}, stateSize={stateData?.Length ?? 0}, stateHash=0x{stateHash:X16}");
            if (kind == FullStateKind.CorrectiveReset)
                _deferredFullStateRequests.Clear();

            var msg = new FullStateResponseMessage
            {
                Tick = tick,
                StateHash = stateHash,
                StateData = stateData,
                KindEnum = kind,
                StaticFingerprint = (_engine as KlothoEngine)?.GetLocalStaticFingerprint() ?? 0,
                NewestHeldTick = tick - 1,
            };
            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered);

            // A corrective reset keeps the inputs at `tick` and later on every peer and drops those before it, whose
            // effect the state holds. A catchup or a spectator already being served resumes at `tick`: the host no
            // longer holds the inputs before it, so a range starting there could never be built.
            if (kind == FullStateKind.CorrectiveReset)
            {
                foreach (var kv in _lateJoinCatchups)
                    kv.Value.LastSentTick = tick - 1;
                for (int i = 0; i < _spectators.Count; i++)
                    _spectators[i].LastSentTick = tick - 1;
            }
        }

        private static int NewestHeldTickOf(KlothoEngine engine, int playerId)
        {
            int verifiedTick = engine.LastVerifiedTick;
            for (int t = engine.NewestBufferedTick; t > verifiedTick; t--)
            {
                if (engine.HasCommand(t, playerId) && !engine.HoldsUnsealedEmpty(t, playerId))
                    return t;
            }
            return verifiedTick;
        }

        private readonly List<int> _unsentTicks = new List<int>();

        // Host, before it serves a peer the state at its current tick: the peer's ticks past the newest one the host holds
        // of it, up to that tick, are ones the peer has not sent, and the host ran them on its prediction of the player or
        // on an empty command it does not seal (a stand-in, or one the player sent). Each one the host holds nothing at
        // is filled with the prediction it ran, and each unsealed empty one is kept (ForceInsertRanPredictions); all are
        // sealed and sent to every peer, so every peer verifies what the served state was run with. A command the peer
        // sent after its request reaches a sealed tick and is dropped from the relay. A late joiner's ticks before its
        // join tick are left alone: no peer takes its commands there. It has no join tick yet as the host serves it the
        // state it joins with, and the engine does not have it in the match: then all of them are.
        internal void ConfirmUnsentTicksBelow(int peerId, int tick)
        {
            if (!(_engine is KlothoEngine engine) || _commandFactory == null || !_peerToPlayer.TryGetValue(peerId, out int playerId))
                return;
            if (JoinTickOf(playerId) == int.MinValue && !engine.HasPlayer(playerId))
                return;
            _unsentTicks.Clear();
            int from = System.Math.Max(NewestHeldTickOf(engine, playerId) + 1, JoinTickOf(playerId));
            for (int t = from; t < tick; t++)
            {
                if (!engine.HasCommand(t, playerId) || engine.HoldsUnsealedEmpty(t, playerId))
                    _unsentTicks.Add(t);
            }
            if (_unsentTicks.Count == 0)
                return;

            engine.ForceInsertRanPredictions(playerId, _unsentTicks, _presumedDropFill);
            for (int i = 0; i < _presumedDropFill.Count; i++)
            {
                var command = _presumedDropFill[i];
                if (command == null)
                {
                    _commandFactory.PopulateEmpty(_emptyCommandCache, playerId, _unsentTicks[i]);
                    command = _emptyCommandCache;
                }
                // Carries host timing, must not vote for playerId (as the presumed-drop fill).
                _proxyTimingPending = true;
                BroadcastCommand(command);
            }
            _presumedDropFill.Clear();
            _unsentTicks.Clear();
        }

        // Host: fills a tick past its rollback window at which it holds no command of playerId and which it ran on its
        // prediction of the player: a command of the player reached it too late there (HandleCommandMessage), or its
        // stand-ins missed it (InjectCatchupPlayerInputs). That prediction is filled in, sealed and
        // sent to every peer, as for the ticks below a served state (ConfirmUnsentTicksBelow), so every peer runs the
        // command the host ran there.
        private void ConfirmRanPredictionAt(int playerId, int tick)
        {
            if (!(_engine is KlothoEngine engine) || _commandFactory == null)
                return;
            _unsentTicks.Clear();
            _unsentTicks.Add(tick);
            engine.ForceInsertRanPredictions(playerId, _unsentTicks, _presumedDropFill);
            for (int i = 0; i < _presumedDropFill.Count; i++)
            {
                var command = _presumedDropFill[i];
                if (command == null)
                {
                    _commandFactory.PopulateEmpty(_emptyCommandCache, playerId, _unsentTicks[i]);
                    command = _emptyCommandCache;
                }
                // Carries host timing, must not vote for playerId (as the presumed-drop fill).
                _proxyTimingPending = true;
                BroadcastCommand(command);
            }
            _presumedDropFill.Clear();
            _unsentTicks.Clear();
        }

        public void SendFullStateResponse(int peerId, int tick, byte[] stateData, long stateHash)
        {
            _logger?.KInformation($"[KlothoNetworkService][SendFullStateResponse] Full state response: peerId={peerId}, tick={tick}, stateSize={stateData?.Length ?? 0}, stateHash=0x{stateHash:X16}");

            // The receiving player's hashes for earlier ticks were computed before it takes this state.
            if (_peerToPlayer.TryGetValue(peerId, out int servedPlayerId))
                SetSyncHashFloor(servedPlayerId, tick);

            // The newest tick past the host's verified tick at which it holds the receiving player's command, or the
            // verified tick when it holds none. An unsealed empty command does not count: it is the host's fill for a
            // player away, or an empty one the player sent, and a real input of that player replaces it on every peer.
            // A peer that asked for the resync itself sent all the host holds of it before the request, so this is no
            // later than that peer's last sent tick and may lie below `tick` — the host has not verified those ticks
            // and needs the peer's commands there. Served at the host's current tick, the ticks it has not sent are
            // confirmed first (ConfirmUnsentTicksBelow), and this is tick - 1. A receiver with no player gets tick - 1.
            int newestHeldTick = tick - 1;
            int newestReliableSequence = -1;
            if (_engine is KlothoEngine engine && _peerToPlayer.TryGetValue(peerId, out int receivingPlayerId))
            {
                newestHeldTick = NewestHeldTickOf(engine, receivingPlayerId);
                newestReliableSequence = engine.NewestReliableSequenceOf(receivingPlayerId);
            }

            var msg = new FullStateResponseMessage
            {
                Tick = tick,
                StateHash = stateHash,
                StateData = stateData,
                StaticFingerprint = (_engine as KlothoEngine)?.GetLocalStaticFingerprint() ?? 0,
                NewestHeldTick = newestHeldTick,
                NewestReliableSequence = newestReliableSequence,
            };
            using (var serialized = _messageSerializer.SerializePooled(msg))
            {
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
            }

            for (int i = 0; i < _spectators.Count; i++)
            {
                if (_spectators[i].PeerId == peerId)
                {
                    _spectators[i].LastSentTick = tick - 1;
                    _logger?.KInformation($"[KlothoNetworkService][SendFullState] Spectator {peerId}: tick={tick}, LastSentTick={tick - 1}, LastVerifiedTick={_engine?.LastVerifiedTick}");
                    SendSpectatorCatchupInputs(_spectators[i]);
                    break;
                }
            }
        }

        // The player at a peer, or -1.
        internal int PlayerOfPeer(int peerId) => _peerToPlayer.TryGetValue(peerId, out int playerId) ? playerId : -1;

        // Host: whether a peer's request waits — through the cooldown, while the answer before it is on its way to the
        // peer (a second would only queue behind it), and while the peer may have verified the tick it would be served.
        private bool HoldsRequest(int peerId, int requestTick, long now)
        {
            if (_lateJoinCatchups.TryGetValue(peerId, out var answer) && answer.AnswersRequest && !answer.CompletionReceived)
                return true;
            if (_lastResyncResponseTime.TryGetValue(peerId, out long lastTime) && now - lastTime < ResyncPolicy.RESYNC_RESPONSE_COOLDOWN_MS)
                return true;
            return (_engine as KlothoEngine)?.GuestMayPassOverAnswer(peerId, requestTick) == true;
        }

        // Host, once per Update: answers each deferred request that no longer waits (HoldsRequest).
        private void ServeDeferredFullStateRequests()
        {
            if (_deferredFullStateRequests.Count == 0)
                return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _deferredFullStateRequestPeers.Clear();
            foreach (var kvp in _deferredFullStateRequests)
            {
                if (!HoldsRequest(kvp.Key, kvp.Value, now))
                    _deferredFullStateRequestPeers.Add(kvp.Key);
            }
            for (int i = 0; i < _deferredFullStateRequestPeers.Count; i++)
            {
                int peerId = _deferredFullStateRequestPeers[i];
                _deferredFullStateRequestMessage.RequestTick = _deferredFullStateRequests[peerId];
                _deferredFullStateRequests.Remove(peerId);
                _logger?.KInformation($"[KlothoNetworkService][HandleFullStateRequest] Answering the held request: peerId={peerId}, requestTick={_deferredFullStateRequestMessage.RequestTick}");
                HandleFullStateRequest(peerId, _deferredFullStateRequestMessage);
            }
        }

        private void HandleFullStateRequest(int peerId, FullStateRequestMessage msg)
        {
            if (!IsHost) return;

            _logger?.KInformation($"[KlothoNetworkService][HandleFullStateRequest] Full state request received: peerId={peerId}, requestTick={msg.RequestTick}");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (HoldsRequest(peerId, msg.RequestTick, now))
            {
                _logger?.KWarning($"[KlothoNetworkService] FullStateRequest from peer {peerId} throttled (cooldown), or held for its last answer or its verified ticks: requestTick={msg.RequestTick}, hostTick={_engine?.CurrentTick}, verifiedTick={_engine?.LastVerifiedTick}");
                _deferredFullStateRequests[peerId] = msg.RequestTick;
                return;
            }

            AnswerFullStateRequest(peerId, msg.RequestTick);
        }

        private void AnswerFullStateRequest(int peerId, int requestTick)
        {
            _lastResyncResponseTime[peerId] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            OnFullStateRequested?.Invoke(peerId, requestTick);

            // Register an input catchup for the resyncing peer, mirroring the reconnect
            // path (HandleReconnectRequest). desync-resync clears the guest's input buffer and seeds
            // _lastVerifiedTick = servedTick-1, so the guest needs servedTick's other-player inputs
            // replayed or its verified chain stalls permanently at servedTick. The snapshot is served
            // at the tick the engine took (above, via OnFullStateRequested) — the host's CurrentTick or,
            // on a P2P host, the end of its verified ticks — NOT msg.RequestTick, so the catchup starts
            // there: LastSentTick = servedTick-1. IsReconnect=true skips the
            // PlayerJoinCommand insertion (the peer is an existing player).
            //
            // The host has also sent out or relayed commands for the served tick and later — a player whose lead is
            // longer than the host's, a late joiner's pre-join empty input, a pending PlayerJoinCommand —
            // and the guest cleared those too. They follow the full state in one batch, so the guest holds
            // them before it predicts those ticks; the verified batches repeat them and the guest keeps
            // the first. A peer whose earlier catchup is still registered may be running confirmed ticks
            // only and would take that batch as confirmed: its catchup runs to the newest held tick instead, and
            // only the system commands go ahead of it, as they do for a late joiner or a reconnected player.
            if (_engine != null && _peerToPlayer.TryGetValue(peerId, out int resyncPlayerId))
            {
                int currentTick = _engine.CurrentTick;
                int joinTick = currentTick + _engine.InputDelay + _engine.RecommendedExtraDelay;
                bool catchupRegistered = _lateJoinCatchups.TryGetValue(peerId, out var registered);
                _lateJoinCatchups[peerId] = new LateJoinCatchupInfo
                {
                    PeerId = peerId,
                    PlayerId = resyncPlayerId,
                    ServedTick = ServedFullStateTickOr(currentTick),
                    LastSentTick = ServedFullStateTickOr(currentTick) - 1,
                    JoinTick = joinTick,
                    CatchupEndTick = catchupRegistered ? CatchupEndTickFor(joinTick) : joinTick,
                    IsReconnect = true,
                    IsInSessionResync = !catchupRegistered || registered.CompletionReceived,
                    AnswersRequest = true,
                };
                if (!catchupRegistered)
                    SendHeldInputs(peerId, ServedFullStateTickOr(currentTick));
                else
                    SendHeldSystemCommands(peerId, ServedFullStateTickOr(currentTick));
            }
        }

        // The tick of the full state the engine served in this call, which a P2P host may take below its current tick
        // (the end of its verified ticks); currentTick when the engine served none at this tick.
        private int ServedFullStateTickOr(int currentTick)
        {
            var engine = _engine as KlothoEngine;
            if (engine == null || engine.LastServedFullStateAtTick != currentTick)
                return currentTick;
            int served = engine.LastServedFullStateTick;
            return served >= 0 && served <= currentTick ? served : currentTick;
        }

        private void HandleFullStateResponse(FullStateResponseMessage msg)
        {
            if (IsHost) return;

            // The host has started the match, so this guest starts too, even if its own clock says not yet. The host
            // announces a player who comes in from here on behind this state, and that player is not one to start with.
            // A throw of the game's is contained: the transport would drop the messages that came behind this state.
            if (msg.KindEnum == FullStateKind.InitialState && Phase == SessionPhase.Countdown)
            {
                try { StartPlaying(); }
                catch (Exception ex) { _logger?.KError($"[KlothoNetworkService] A subscriber threw as the match started — ignored: {ex}"); }
            }

            // The state of a link that was lost: this guest waits for the one it reconnects with.
            if (_reconnectState == ReconnectState.WaitingForTransport || _reconnectState == ReconnectState.SendingRequest)
                return;

            _logger?.KInformation($"[KlothoNetworkService] FullStateResponse received: tick={msg.Tick}, size={msg.StateData?.Length ?? 0}");
            FullStateNewestHeldTick = msg.NewestHeldTick;
            FullStateNewestReliableSequence = msg.NewestReliableSequence;
            OnFullStateReceived?.Invoke(msg.Tick, msg.StateData, msg.StateHash, msg.KindEnum);
            bool applied = (_engine as KlothoEngine)?.LastFullStateApplied ?? true;

            // AFTER the apply — see the same ordering (and the reasoning) in
            // ServerDrivenClientService.HandleFullStateResponse. The invoke above is a plain event
            // and runs the apply synchronously, hook included; comparing before it would pit this
            // peer's PRE-apply navmesh against a fingerprint the sender took POST-rebake.
            (_engine as KlothoEngine)?.CheckStaticGeometryFingerprint(msg.StaticFingerprint);

            // If a reconnect was in progress, transition to completion
            if (_reconnectState == ReconnectState.WaitingForFullState)
            {
                _reconnectState = ReconnectState.None;
                Phase = SessionPhase.Playing;
                // Reconnect path bypasses the cold-start LateJoin transition chain
                // (WaitingForFullState → CatchingUp → Active), leaving _lateJoinState at None.
                // HandleCatchupInputMessage's state guard then silent-drops the host's catchup
                // batch for FullStateTick, leaving _inputBuffer[FullStateTick] empty for other
                // players and stalling chain advance permanently. Set to Active here so the
                // batch passes the guard and normal P2P broadcast also flows in.
                _lateJoinState = LateJoinState.Active;
                // No catch-up runs here. The host keeps the reconnect's catch-up going until it has this peer's
                // CatchupComplete or serves it another full state; the marker, or the request for that state, goes
                // once this update has taken in the messages that came with the full state
                // (CompleteInSessionReconnect). A marker may have gone out while the link was down; its answer does not
                // come.
                EndStandInEndWaitOnLinkLoss();
                _inSessionReconnectCompletionPending = true;
                try { OnReconnected?.Invoke(); }
                catch (Exception ex) { _logger?.KError($"[KlothoNetworkService] An OnReconnected subscriber threw — ignored: {ex}"); }
                _logger?.KInformation($"[KlothoNetworkService][Reconnect] Reconnect complete: tick={msg.Tick}");
            }

            // Late join: FullState received → enter CatchingUp.
            // A CorrectiveReset broadcast is applied via the engine OnFullStateReceived
            // path above but MUST NOT drive the WaitingForFullState -> CatchingUp transition, else catchup
            // bookkeeping anchors on the corrective-reset tick instead of the late-join response tick.
            // Blacklist the known-bad kind (not a Unicast whitelist) so a future revived non-Connection
            // late-join that seeds via InitialState still completes the join. (Latent: the current
            // KlothoConnection flow seeds via SeedPlayersFromCatchupPayload and never sets WaitingForFullState.)
            if (_lateJoinState == LateJoinState.WaitingForFullState
                && msg.KindEnum != FullStateKind.CorrectiveReset)
            {
                _lateJoinState = LateJoinState.CatchingUp;
                Phase = SessionPhase.Playing;
                _engine.StartCatchingUp();
                _logger?.KInformation($"[KlothoNetworkService][LateJoin] Catchup start: tick={msg.Tick}");
            }

            // In-session desync-resync. Unlike reconnect/late-join, this path sets no
            // handshake state, leaving _lateJoinState unchanged (None on a cold-start guest), so
            // HandleCatchupInputMessage silent-drops the host's resync catchup batch. Flip to Active
            // here — mirroring the reconnect branch above — so the batch passes the ingest guard.
            // Recovery itself proceeds via the engine's normal predict/verify loop (no StartCatchingUp).
            // Guarded so a concurrent late-join (CatchingUp) is not downgraded.
            if (_expectingResyncFullState)
            {
                if (_lateJoinState != LateJoinState.CatchingUp && _lateJoinState != LateJoinState.Active)
                    _lateJoinState = LateJoinState.Active;
                // A state the engine did not apply (the retreat guard skipped it) is not the one awaited: the wait
                // goes on.
                if (applied)
                {
                    _expectingResyncFullState = false;
                    // As after a reconnect. A concurrent late join's catch-up sends its own when it ends.
                    if (_lateJoinState == LateJoinState.Active)
                        SendCatchupComplete(_engine.CurrentTick);
                }
                // The host registered a catch-up with the skipped one too, and answers no other request until it ends.
                else if (_lateJoinState == LateJoinState.Active)
                    EndSkippedCatchup();
            }
            // A later answer of the same resync, applied after the first one: the host registered this guest's catch-up
            // anew when it answered, and that catch-up ends with its own marker.
            else if (applied && (_engine as KlothoEngine)?.LastFullStateWasLaterResyncAnswer == true
                     && _lateJoinState == LateJoinState.Active)
                SendCatchupComplete(_engine.CurrentTick);
            // One this guest does not apply registers a catch-up as well, and it ends here.
            else if (!applied && _lateJoinState == LateJoinState.Active)
                EndSkippedCatchup();
        }

        // Ends the catch-up of a full state this guest did not apply. The guest goes on with its own commands, or waits on
        // for the state it asked for, so it does not wait for the end of the host's stand-ins. A marker the host has not
        // answered yet ends this catch-up too: the host had not heard it when it served the state.
        private void EndSkippedCatchup()
        {
            if (_standInEndsOutstanding > 0)
                return;
            _standInEndsOutstanding = 1;
            _standInEndsToSkip = 1;
            _catchupCompleteMessageCache.PlayerId = LocalPlayerId;
            _catchupCompleteMessageCache.FirstOwnTick = _engine.CurrentTick;
            BroadcastMessagePooled(_catchupCompleteMessageCache, DeliveryMethod.ReliableOrdered);
        }

        // The CatchupComplete of a guest that reconnected in session. The catch-up batch that came with the full state
        // holds the host's stand-in empty commands for this player, up to the newest tick it holds one at, and the host
        // goes on standing in for it up to its own current tick until this marker reaches it — stand-ins this peer never
        // holds. Those ticks are the host's. This peer's own commands start past the stand-ins it holds and past the last
        // slot it filled, behind a prefill of empty commands that covers the ticks up to its first real command; an empty
        // command meeting the host's empty one changes nothing. When the stand-ins it holds reach the join tick (the
        // current tick + InputDelay + RecommendedExtraDelay), the prefill covers InputDelay + RecommendedExtraDelay ticks,
        // as after a late join (HandleCatchupComplete). It reaches past the stand-ins still in flight (EstimateStandInEnd)
        // when their estimated end lies within MaxRollbackTicks + InSessionReconnectLeadMarginTicks of the current tick.
        // A first own tick further ahead than that is not taken: the other peers would run those ticks on a prediction of
        // this player while it runs up to them, and its commands would reach them past their rollback window. The guest
        // asks for a fresh full state instead and runs no tick before it has applied that one, when its marker goes. A
        // reliable command the game issues meanwhile is held until then; any other is dropped. The host goes on standing
        // in for it until that marker arrives.
        private void CompleteInSessionReconnect()
        {
            _inSessionReconnectCompletionPending = false;
            var engine = _engine as KlothoEngine;
            int currentTick = _engine.CurrentTick;
            int delay = _engine.InputDelay + _engine.RecommendedExtraDelay;
            int joinTick = currentTick + delay;
            int leadCap = _simConfig.MaxRollbackTicks + InSessionReconnectLeadMarginTicks;
            int newestHeldOwnTick = engine?.NewestBufferedTickOf(LocalPlayerId) ?? int.MinValue;
            int lastOwnSlotTick = engine?.LastOwnSlotTick ?? int.MinValue;
            int firstOwnTick = newestHeldOwnTick != int.MinValue && newestHeldOwnTick >= currentTick ? newestHeldOwnTick + 1 : currentTick;
            if (lastOwnSlotTick != int.MinValue && lastOwnSlotTick >= firstOwnTick)
                firstOwnTick = lastOwnSlotTick + 1;
            if (engine != null && firstOwnTick - currentTick > leadCap)
            {
                engine.RequestFullStateResync();
                return;
            }
            int prefillEnd = newestHeldOwnTick != int.MinValue && newestHeldOwnTick >= joinTick ? firstOwnTick + delay - 1 : firstOwnTick - 1;
            int standInEnd = EstimateStandInEnd(InSessionReconnectStandInMarginTicks);
            if (standInEnd > prefillEnd && standInEnd - currentTick <= leadCap)
                prefillEnd = standInEnd;
            if (prefillEnd < firstOwnTick)
            {
                SendCatchupComplete(currentTick);
                return;
            }

            SendCatchupComplete(firstOwnTick);
            for (int tick = firstOwnTick; tick <= prefillEnd; tick++)
            {
                _commandFactory.PopulateEmpty(_emptyCommandCache, LocalPlayerId, tick);
                // _emptyCommandCache reuse: sent through BroadcastCommand, which does not pool-return it.
                BroadcastCommand(_emptyCommandCache);
            }
            engine?.SetLateJoinPrefillEnd(prefillEnd);
            _logger?.KInformation($"[KlothoNetworkService][Reconnect] Own commands start past the host's stand-in: tick={currentTick}, joinTick={joinTick}, firstOwnTick={firstOwnTick}, prefillEnd={prefillEnd}, standInEnd={standInEnd}");
        }

        /// <summary>
        /// Clear data older than the specified tick. Sync hashes and held mismatches are kept
        /// 4 × MaxRollbackTicks further back: on a link longer than MaxRollbackTicks covers, a remote
        /// hash reaches this peer more than 2 × MaxRollbackTicks after its tick, and its mismatch is
        /// reported some ticks after that. A peer whose ticks all run on predictions cleans every tick.
        /// </summary>
        public void ClearOldData(int tick)
        {
            int hashTick = tick - 4 * _simConfig.MaxRollbackTicks;

            // Remove stale hashes (uses a cached list to avoid GC)
            _hashKeysToRemoveCache.Clear();
            foreach (var key in _syncHashes.Keys)
            {
                if (key.tick < hashTick)
                    _hashKeysToRemoveCache.Add(key);
            }
            for (int i = 0; i < _hashKeysToRemoveCache.Count; i++)
            {
                _syncHashes.Remove(_hashKeysToRemoveCache[i]);
            }
            for (int i = _heldSyncHashMismatches.Count - 1; i >= 0; i--)
            {
                if (_heldSyncHashMismatches[i].Tick < hashTick)
                    _heldSyncHashMismatches.RemoveAt(i);
            }
        }
    }
}
