using System;
using xpTURN.Klotho.Logging;
using System.Buffers;
using System.Collections.Generic;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    public partial class KlothoNetworkService
    {
        // ── Spectator management ──────────────────────────────────

        private void HandleSpectatorJoin(int peerId, SpectatorJoinMessage msg)
        {
            if (!IsHost) return;

            if (_spectators.Count >= _sessionConfig.MaxSpectators)
            {
                _logger?.KWarning($"[KlothoNetworkService][HandleSpectatorJoin] Spectator rejected: peerId={peerId}, count={_spectators.Count}, SessionConfig.MaxSpectators={_sessionConfig.MaxSpectators}");
                DisconnectWithReason(peerId, JoinFailReason.RoomFull.ToWireCode());
                return;
            }

            var spectator = new SpectatorInfo { SpectatorId = _nextSpectatorId--, PeerId = peerId };

            int snapshotTick = _engine?.LastVerifiedTick ?? -1;

            if (snapshotTick >= 0)
            {
                // Validate that the input range can be serialized
                if (!_engine.TrySerializeVerifiedInputRange(snapshotTick + 1, _engine.LastVerifiedTick, out byte[] verifyData, out _))
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleSpectatorJoin] Cannot serialize input range for spectator peer {peerId}");
                    return;
                }
                if (verifyData != null)
                    ArrayPool<byte>.Shared.Return(verifyData);
            }

            _spectators.Add(spectator);

            var accept = new SpectatorAcceptMessage
            {
                SpectatorId = spectator.SpectatorId,
                RandomSeed = RandomSeed,
                LastVerifiedTick = snapshotTick,
                CurrentTick = _engine?.CurrentTick ?? 0,
            };
            if (_engine?.SimulationConfig != null)
                accept.CopySimulationConfigFrom(_engine.SimulationConfig);
            if (_engine?.SessionConfig != null)
                accept.CopySessionConfigFrom(_engine.SessionConfig);
            for (int i = 0; i < _players.Count; i++)
            {
                accept.Roster.Add(RosterEntry.FromPlayer(
                    _players[i], _logger, (byte)_players[i].ConnectionState,
                    _players[i].IsReady ? (byte)1 : (byte)0));
            }

            using (var serialized = _messageSerializer.SerializePooled(accept))
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);

            // If a spectator join caused Syncing, return to Synchronized
            if (Phase == SessionPhase.Syncing || Phase == SessionPhase.Synchronized)
            {
                Phase = SessionPhase.Synchronized;
            }

            // Game running: send GameStartMessage to spectators with LastSentTick == -1
            if (Phase == SessionPhase.Playing || Phase == SessionPhase.Countdown)
            {
                var startMsg = new GameStartMessage
                {
                    StartTime = _gameStartTime,
                    RandomSeed = RandomSeed,
                    MaxPlayers = _players.Count,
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
                };
                for (int i = 0; i < _players.Count; i++)
                    startMsg.PlayerIds.Add(_players[i].PlayerId);

                using (var serialized = _messageSerializer.SerializePooled(startMsg))
                {
                    for (int i = 0; i < _spectators.Count; i++)
                    {
                        if (_spectators[i].LastSentTick == -1)
                            _transport.Send(_spectators[i].PeerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                    }
                }
            }
        }

        internal bool IsSpectator(int peerId)
        {
            for (int i = 0; i < _spectators.Count; i++)
            {
                if (_spectators[i].PeerId == peerId)
                    return true;
            }
            return false;
        }

        private void HandleSpectatorLeave(int peerId)
        {
            for (int i = _spectators.Count - 1; i >= 0; i--)
            {
                if (_spectators[i].PeerId == peerId)
                {
                    _spectators.RemoveAt(i);
                    break;
                }
            }
        }

        private void HandleFrameVerifiedForCatchup(int verifiedTick)
        {
            if (!IsHost || _lateJoinCatchups.Count == 0)
                return;

            _completedLateJoinCatchups.Clear();

            foreach (var kvp in _lateJoinCatchups)
            {
                var info = kvp.Value;
                int fromTick = info.LastSentTick + 1;
                int toTick = verifiedTick;

                if (fromTick > toTick)
                    continue;

                if (!_engine.TrySerializeVerifiedInputRange(fromTick, toTick, out byte[] rangeData, out int len))
                {
                    // Host's _inputBuffer cleanup (CleanupOldData) may have advanced OldestTick
                    // past fromTick → permanent serialize failure → guest input gap unrecoverable
                    // via this path. Log warning so the failure is visible; full FullState-resync
                    // fallback is deferred.
                    _failedSerializeCount.TryGetValue(info.PeerId, out int failCount);
                    failCount++;
                    _failedSerializeCount[info.PeerId] = failCount;
                    if (failCount == 1 || failCount % 60 == 0)
                    {
                        _logger?.KWarning($"[KlothoNetworkService][LateJoinCatchup] Serialize failed: peer={info.PeerId}, fromTick={fromTick}, toTick={toTick}, failCount={failCount} — possible OldestTick race; guest may need FullState resync");
                    }
                    continue;
                }

                // Reset failure counter on success.
                if (_failedSerializeCount.ContainsKey(info.PeerId))
                    _failedSerializeCount.Remove(info.PeerId);

                var msg = _spectatorInputMessageCache;
                msg.StartTick = fromTick;
                msg.TickCount = toTick - fromTick + 1;
                msg.InputData = rangeData;
                msg.InputDataLength = len;

                using (var serialized = _messageSerializer.SerializePooled(msg))
                {
                    _transport.Send(info.PeerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                }

                System.Buffers.ArrayPool<byte>.Shared.Return(rangeData);
                info.LastSentTick = toTick;

                // Catchup completes when host has delivered input up to CatchupEndTick. Beyond this
                // point the host held nothing when it served the full state, so guest's own command
                // stream + normal P2P broadcast suffices. It also waits for the guest's CatchupComplete: a guest
                // whose loop stopped after the full state is still running confirmed ticks only, and takes the
                // host's verified input until it has caught up.
                if (info.LastSentTick >= info.CatchupEndTick && info.CompletionReceived)
                    _completedLateJoinCatchups.Add(info.PeerId);
            }

            // Remove completed catchups outside the foreach to avoid mutation during iteration.
            for (int i = 0; i < _completedLateJoinCatchups.Count; i++)
            {
                int peerId = _completedLateJoinCatchups[i];
                _lateJoinCatchups.Remove(peerId);
                _logger?.KInformation($"[KlothoNetworkService][LateJoinCatchup] Catchup complete: peerId={peerId}, verifiedTick={verifiedTick}");
            }
            _completedLateJoinCatchups.Clear();
        }

        // The last tick a catch-up has to carry. The host has already sent out or relayed every command its
        // input buffer holds, and a peer that takes a full state holds none of them: a player whose lead is
        // longer than the host's, a late joiner's pre-join empty input, a pending PlayerJoinCommand.
        private int CatchupEndTickFor(int minimumEndTick)
        {
            int newestHeldTick = (_engine as KlothoEngine)?.NewestBufferedTick ?? minimumEndTick;
            return newestHeldTick > minimumEndTick ? newestHeldTick : minimumEndTick;
        }

        // Sends the peer every command the host holds from fromTick on, verified or not, as one input batch.
        private void SendHeldInputs(int peerId, int fromTick)
        {
            int toTick = (_engine as KlothoEngine)?.NewestBufferedTick ?? fromTick - 1;
            if (toTick < fromTick)
                return;

            if (!_engine.TrySerializeVerifiedInputRange(fromTick, toTick, out byte[] rangeData, out int len))
                return;

            var msg = _spectatorInputMessageCache;
            msg.StartTick = fromTick;
            msg.TickCount = toTick - fromTick + 1;
            msg.InputData = rangeData;
            msg.InputDataLength = len;

            using (var serialized = _messageSerializer.SerializePooled(msg))
            {
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
            }

            System.Buffers.ArrayPool<byte>.Shared.Return(rangeData);
        }

        // Sends a peer that has just taken a full state the system commands the host holds from fromTick on, starting no
        // earlier than the tick of the host's last own slot: the host may send that slot again. The peer verifies those
        // ticks from the slots sent to it from here on, which may be there before a catch-up batch brings the commands;
        // before that tick it verifies from the batches, which carry them.
        private void SendHeldSystemCommands(int peerId, int fromTick)
        {
            if (!(_engine is KlothoEngine engine))
                return;

            for (int tick = Math.Max(fromTick, engine.LastOwnSlotTick); tick <= engine.NewestBufferedTick; tick++)
            {
                var held = engine.SystemCommandsAt(tick);
                if (held == null)
                    continue;

                for (int i = 0; i < held.Count; i++)
                {
                    var command = held[i];
                    var cmdBuf = StreamPool.GetBuffer(command.GetSerializedSize());
                    var cmdWriter = new SpanWriter(cmdBuf.AsSpan(0, cmdBuf.Length));
                    command.Serialize(ref cmdWriter);

                    var msg = _commandMessageCache;
                    msg.Tick = tick;
                    msg.PlayerId = command.PlayerId;
                    msg.SenderTick = _localTick;
                    msg.SenderAdvantage = _localAdvantage;
                    // Carries host timing, must not vote for the command's player.
                    msg.TimingFlags = TIMING_FLAG_PROXY;
                    msg.CommandData = cmdBuf;
                    msg.CommandDataLength = cmdWriter.Position;

                    using (var serialized = _messageSerializer.SerializePooled(msg))
                    {
                        _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                    }

                    StreamPool.ReturnBuffer(cmdBuf);
                }
            }
        }

        // Track repeated serialize failures per LateJoin peer to surface OldestTick races.
        // Cleared on success.
        private readonly System.Collections.Generic.Dictionary<int, int> _failedSerializeCount = new();

        // Reusable buffer for marking catchups completed during HandleFrameVerifiedForCatchup.
        private readonly System.Collections.Generic.List<int> _completedLateJoinCatchups = new();

        private void HandleVerifiedInputBatchReady(int startTick, int tickCount, byte[] data, int dataLength)
        {
            HandleFrameVerifiedForCatchup(startTick + tickCount - 1);

            if (_spectators.Count == 0) return;

            int batchEnd = startTick + tickCount - 1;
            //_logger?.KInformation($"[KlothoNetworkService][BatchReady] startTick={startTick}, tickCount={tickCount}, batchEnd={batchEnd}, spectators={_spectators.Count}");

            var msg = _spectatorInputMessageCache;
            msg.StartTick = startTick;
            msg.TickCount = tickCount;
            msg.InputData = data;
            msg.InputDataLength = dataLength;

            using (var serialized = _messageSerializer.SerializePooled(msg))
            {
                for (int i = 0; i < _spectators.Count; i++)
                {
                    var spectator = _spectators[i];
                    if (spectator.LastSentTick >= batchEnd)
                    {
                        _logger?.KInformation($"[KlothoNetworkService][BatchReady] Spectator {spectator.PeerId} skipped: LastSentTick={spectator.LastSentTick} >= batchEnd={batchEnd}");
                        continue;
                    }
                    if (spectator.LastSentTick + 1 == startTick)
                    {
                        //_logger?.KInformation($"[KlothoNetworkService][BatchReady] SEND direct to {spectator.PeerId}: ticks {startTick}-{batchEnd}, serializedLen={serialized.Length}");
                        _transport.Send(spectator.PeerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                        spectator.LastSentTick = batchEnd;
                    }
                    else
                    {
                        _logger?.KInformation($"[KlothoNetworkService][BatchReady] Spectator {spectator.PeerId} gap detected: LastSentTick={spectator.LastSentTick}, startTick={startTick} → catchup");
                        // Gap detected after FullState — send the missing range via catchup
                        SendSpectatorCatchupInputs(spectator);
                    }
                }
            }
        }

        // A rollback re-ran ticks a spectator was already sent, and a command stored late is in them only now: the range
        // from the rolled-back tick is resent at once, while the input buffer still holds it. -1 marks a spectator not yet
        // started.
        private void HandleRollbackExecuted(int fromTick, int resolvedTick)
        {
            if (resolvedTick <= 0)
                return;
            for (int i = 0; i < _spectators.Count; i++)
            {
                if (_spectators[i].LastSentTick >= resolvedTick)
                {
                    _spectators[i].LastSentTick = resolvedTick - 1;
                    SendSpectatorCatchupInputs(_spectators[i]);
                }
            }
        }

        private void SendSpectatorCatchupInputs(SpectatorInfo spectator)
        {
            if (_engine == null) return;
            int fromTick = spectator.LastSentTick + 1;
            int toTick = _engine.LastVerifiedTick;
            if (fromTick > toTick)
            {
                _logger?.KInformation($"[KlothoNetworkService][Catchup] Skipped: fromTick={fromTick} > toTick={toTick}");
                return;
            }

            if (!_engine.TrySerializeVerifiedInputRange(fromTick, toTick, out byte[] inputData, out int dataLen))
            {
                _logger?.KWarning($"[KlothoNetworkService][Catchup] Serialization failed: fromTick={fromTick}, toTick={toTick}");
                return;
            }

            var msg = _spectatorInputMessageCache;
            msg.StartTick = fromTick;
            msg.TickCount = toTick - fromTick + 1;
            msg.InputData = inputData;
            msg.InputDataLength = dataLen;

            _logger?.KInformation($"[KlothoNetworkService][Catchup] Sent: {spectator.PeerId}, ticks {fromTick}-{toTick}, bytes={dataLen}");
            using (var serialized = _messageSerializer.SerializePooled(msg))
                _transport.Send(spectator.PeerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);

            spectator.LastSentTick = toTick;
            ArrayPool<byte>.Shared.Return(inputData);
        }
    }
}
