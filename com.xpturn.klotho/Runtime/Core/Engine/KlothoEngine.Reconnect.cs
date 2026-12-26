using System;
using xpTURN.Klotho.Logging;
using System.Collections.Generic;

using xpTURN.Klotho.Input;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Core
{
    public partial class KlothoEngine
    {
        // Reconnect: track disconnected players
        private readonly HashSet<int> _disconnectedPlayerIds = new HashSet<int>();
        public event Action<int> OnDisconnectedInputNeeded;

        private const int StackAllocThreshold = 256;

        #region Reconnect

        public void NotifyPlayerDisconnected(int playerId)
        {
            _disconnectedPlayerIds.Add(playerId);
        }

        public void NotifyPlayerReconnected(int playerId)
        {
            _disconnectedPlayerIds.Remove(playerId);
        }

        public void NotifyPlayerLeft(int playerId)
        {
            _activePlayerIds.Remove(playerId);
            _disconnectedPlayerIds.Remove(playerId);
            // A departed player's timing vote is discarded with them — a fresh leftover entry
            // (pool-exhaustion immediate leave) would otherwise vote for up to ~staleThreshold
            // ticks with no disconnected-set exclusion.
            _remoteTicks.Remove(playerId);
            // Drop the departed peer's desync escalation state (permanent leave only;
            // a temporary disconnect freezes the counter and a reconnect resync clears it).
            _desyncCountByPeer.Remove(playerId);
            _lastCountedDesyncTickByPeer.Remove(playerId);
            _lastMismatchedTickByPeer.Remove(playerId);
            if (playerId >= 0 && playerId < _newestMatchedTickByPlayer.Length)
                _newestMatchedTickByPlayer[playerId] = int.MinValue;
            // The requester-side probe de-dup guard is keyed by peerId, and peerIds are recycled. Prune the
            // departed peer so a recycled id does not inherit a stale entry (mirrors the service-side
            // _probeServeState disconnect cleanup). Best-effort: an unresolvable peer leaves its harmless
            // (diagnostic-only) entry behind.
            if (_probeNetwork != null && _probeNetwork.TryResolveProbePeer(playerId, out int probePeerId))
                _lastProbedTickByPeer.Remove(probePeerId);
            _logger?.KTrace($"[KlothoEngine][Roster] PlayerLeft: playerId={playerId}, rosterCount={_activePlayerIds.Count}, CurrentTick={CurrentTick}");
        }

        public void PauseForReconnect()
        {
            _resyncState = ResyncState.Requested;
            _resyncRetryCount = 0;
            _resyncAnswersAwaited = 0;
            _resyncElapsedMs = 0f;
            CloseFollowWindow();
            HoldOwnReliableCommands();
        }

        public void ForceInsertCommand(ICommand cmd)
        {
            int size = cmd.GetSerializedSize();
            Span<byte> buf = size <= StackAllocThreshold ? stackalloc byte[size] : new byte[size];
            var writer = new SpanWriter(buf);
            cmd.Serialize(ref writer);

            var cloned = _commandFactory.CreateCommand(cmd.CommandTypeId);
            var reader = new SpanReader(buf.Slice(0, writer.Position));
            cloned.Deserialize(ref reader);

            _inputBuffer.AddCommand(cloned);
        }

        // Range fill: inserts an empty command at each tick in [fromTick, toTickInclusive] for the
        // same playerId, seals each (tick, playerId) against late real overwrites, and triggers
        // TryAdvanceVerifiedChain once (unless a rollback is pending — then ExecuteRollback
        // re-advances after the flush) so the chain catches up in a single batch instead of
        // waiting for the next HandleCommandReceived. Uses the engine's command factory directly
        // — the caller does not need to manage per-tick empty instances.
        public void ForceInsertEmptyCommandsRange(int playerId, int fromTick, int toTickInclusive)
        {
            if (toTickInclusive < fromTick || _commandFactory == null) return;
            if (_engineEmptyCommandCache == null)
                _engineEmptyCommandCache = _commandFactory.CreateEmptyCommand();

            Span<byte> stackBuf = stackalloc byte[StackAllocThreshold];

            for (int t = fromTick; t <= toTickInclusive; t++)
            {
                if (_inputBuffer.HasCommandForTick(t, playerId))
                    continue;

                _commandFactory.PopulateEmpty(_engineEmptyCommandCache, playerId, t);

                int size = _engineEmptyCommandCache.GetSerializedSize();
                Span<byte> buf = size <= StackAllocThreshold ? stackBuf.Slice(0, size) : new byte[size];
                var writer = new SpanWriter(buf);
                _engineEmptyCommandCache.Serialize(ref writer);

                var cloned = _commandFactory.CreateCommand(_engineEmptyCommandCache.CommandTypeId);
                var reader = new SpanReader(buf.Slice(0, writer.Position));
                cloned.Deserialize(ref reader);

                // A rollback (ClearAfter) can clear the command at a sealed tick
                // while keeping the seal — a sealed-but-no-command hole that AddCommand (even
                // overwrite) is rejected from by the seal guard, freezing the chain. As the seal
                // authority restoring its own empty, drop the stale seal before re-inserting,
                // then re-seal below. Single-iteration + immediate re-seal → no real can intervene.
                _inputBuffer.Unseal(t, playerId);
                _inputBuffer.AddCommand(cloned);
                _inputBuffer.SealEmpty(t, playerId);
            }

            // ForceInsert path does not auto-trigger chain advance — drive it here once after the
            // range is in place so 100+ tick batches catch up in a single while-loop.
            // Same guard as the HandleCommandReceived advance path — advancing during a pending
            // rollback would send deferred hashes and dispatch Verified/Synced for ticks about to
            // be rewound. ExecuteRollback re-advances the chain after the flush.
            if (!_hasPendingRollback)
                TryAdvanceVerifiedChain();
        }

        // Internal cache for ForceInsertEmptyCommandsRange — engine-owned to avoid coupling with
        // the network service's _emptyCommandCache (which is single-use per call).
        private ICommand _engineEmptyCommandCache;

        // Range fill for a player the quorum-miss watchdog presumes dropped. The watchdog tells no other peer, so each
        // ran these ticks on its prediction of the player; at each tick in [fromTick, toTickInclusive] this inserts
        // that prediction, and the verified command is the one the host ran. At a tick below the current tick it is the
        // prediction the host ran there, taken from the pending predictions: a late command of the player that reached
        // the host past its rollback window changes the prediction made now, while the ticks below the window's edge
        // keep the one they ran with. A peer whose rollback window reached further back than the host's ran such a tick
        // again on that late command and keeps what it ran there; its state there already differs from the host's,
        // whatever the fill. No tick or rollback runs between the host marking the player disconnected and its fill of
        // the ticks below the one it marked it at, so each pending prediction taken there was made from the player's
        // commands, never the empty command a disconnected player is predicted with. At the current tick, and at a tick
        // with no pending prediction, the player is predicted now. Every prediction is taken before any is inserted (an
        // inserted one would be read as the player's newest command and repeat it past the end of the prediction); one
        // made now is made on the prediction path, past the disconnected check. A tick already held is skipped, and one
        // predicted empty gets the empty command; every inserted tick is sealed, and the chain advances once, as in
        // ForceInsertEmptyCommandsRange.
        // inserted receives per tick the predicted command inserted there, or null; the buffer owns those commands.
        internal void ForceInsertPredictedCommandsRange(int playerId, int fromTick, int toTickInclusive, List<ICommand> inserted)
        {
            inserted.Clear();
            if (toTickInclusive < fromTick || _commandFactory == null) return;

            for (int t = fromTick; t <= toTickInclusive; t++)
            {
                ICommand predicted = null;
                if (!_inputBuffer.HasCommandForTick(t, playerId))
                {
                    if (t < CurrentTick)
                    {
                        for (int i = 0; i < _pendingCommands.Count; i++)
                        {
                            var pending = _pendingCommands[i];
                            if (pending.Tick == t && pending.PlayerId == playerId)
                            {
                                predicted = pending;
                                _pendingCommands.RemoveAt(i);
                                break;
                            }
                        }
                    }
                    if (predicted == null)
                    {
                        GetPreviousCommands(playerId, PREDICTION_HISTORY_COUNT, t);
                        predicted = _inputPredictor.PredictInput(playerId, t, _previousCommandsCache);
                    }
                    if (predicted is EmptyCommand)
                    {
                        CommandPool.Return(predicted);
                        predicted = null;
                    }
                }
                inserted.Add(predicted);
            }

            for (int i = 0; i < inserted.Count; i++)
            {
                var command = inserted[i];
                if (command == null)
                    continue;
                _inputBuffer.Unseal(command.Tick, playerId);
                _inputBuffer.AddCommand(command);
                _inputBuffer.SealEmpty(command.Tick, playerId);
            }

            ForceInsertEmptyCommandsRange(playerId, fromTick, toTickInclusive);
        }

        // Fill for the ticks a peer asking for a resync has not sent, below a full state the host serves at its current
        // tick. The host ran each of them on its prediction of the player, and the served state holds that; at each tick
        // in `ticks` this inserts the prediction the host ran there, taken from the pending predictions, so every peer
        // verifies the command the state was run with. A tick with no pending prediction, or an empty one, gets the
        // empty command, and one that holds an unsealed empty command keeps it. Every tick is sealed, and the chain
        // advances once, as in ForceInsertEmptyCommandsRange.
        // inserted receives per tick the command inserted there, or null for the empty one; the buffer owns those commands.
        internal void ForceInsertRanPredictions(int playerId, List<int> ticks, List<ICommand> inserted)
        {
            inserted.Clear();
            if (ticks.Count == 0 || _commandFactory == null) return;

            for (int k = 0; k < ticks.Count; k++)
            {
                int t = ticks[k];
                ICommand ran = null;
                for (int i = 0; i < _pendingCommands.Count; i++)
                {
                    var pending = _pendingCommands[i];
                    if (pending.Tick == t && pending.PlayerId == playerId)
                    {
                        ran = pending;
                        _pendingCommands.RemoveAt(i);
                        break;
                    }
                }
                if (ran is EmptyCommand)
                {
                    CommandPool.Return(ran);
                    ran = null;
                }
                inserted.Add(ran);
            }

            for (int i = 0; i < inserted.Count; i++)
            {
                var command = inserted[i];
                if (command == null)
                {
                    if (HoldsUnsealedEmpty(ticks[i], playerId))
                        _inputBuffer.SealEmpty(ticks[i], playerId);
                    continue;
                }
                _inputBuffer.Unseal(command.Tick, playerId);
                _inputBuffer.AddCommand(command);
                _inputBuffer.SealEmpty(command.Tick, playerId);
            }

            ForceInsertEmptyCommandsRange(playerId, ticks[0], ticks[ticks.Count - 1]);
        }

        public bool HasCommand(int tick, int playerId)
        {
            return _inputBuffer.HasCommandForTick(tick, playerId);
        }

        public bool IsCommandSealed(int tick, int playerId)
        {
            return _inputBuffer.IsSealed(tick, playerId);
        }

        /// <summary>
        /// The tick of <paramref name="playerId"/>'s join command, or int.MinValue for a player in the roster from the
        /// start or one that reconnected. The peer-to-peer host's disconnect fills and quorum-miss watchdog read it.
        /// </summary>
        internal int JoinTickOf(int playerId)
        {
            return _inputBuffer.JoinTickOf(playerId);
        }

        #endregion
    }
}
