#pragma warning disable CS0067
using System;
using System.Collections.Generic;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;

namespace xpTURN.Klotho.Helper.Tests
{
    internal class TestSimulation : ISimulation, IParticipantSource, IFullStateHistory
    {
        private int _playerCount;
        public int CurrentTick { get; private set; }
        public long StateHash { get; set; } = 12345L;
        public int TickCallCount { get; private set; }

        /// <summary>Number of FullState serialization calls — lets tests detect cache re-serialization.</summary>
        public int SerializeCallCount { get; private set; }

        /// <summary>
        /// Optional hook invoked at the end of each Tick(commands) call. The engine sets up its
        /// internal event collector before Tick; tests can wire it into <see cref="EventRaiser"/>
        /// via reflection and raise events here for dispatch through the engine's event pipeline.
        /// </summary>
        public ISimulationEventRaiser EventRaiser { get; set; }
        public Action<int, ISimulationEventRaiser> OnAfterTickRaise { get; set; }

        /// <summary>
        /// When true, computes an input-based hash that differs per command type and player.
        /// When false (default), returns a fixed StateHash.
        /// </summary>
        public bool UseDeterministicHash { get; set; }

        // Input-based hash state (deterministic accumulation)
        private long _deterministicState;

        // Rollback support: per-tick state snapshots
        private readonly Dictionary<int, long> _stateSnapshots = new Dictionary<int, long>();

        // Controllable match-end state mirroring EcsSimulation's MatchEndStateComponent.
        // Round-trips through serialize/restore and rolls back per-tick so tests can drive the backstop
        // and the Pause-grace gate release.
        public bool MatchEnded;
        public int MatchWinnerId = -1;
        private readonly Dictionary<int, (bool ended, int winner)> _matchEndSnapshots
            = new Dictionary<int, (bool, int)>();
        private readonly TestMatchEndPayload _matchEndPayload = new TestMatchEndPayload();

        /// <summary>
        /// When true, the state holds the players that have taken part, as EcsSimulation's participant slots do: the
        /// ones seeded at the start plus every join that has run. They ride in the full state, roll back per tick and
        /// stay when a player leaves. When false (default), the state and its size are as before.
        /// </summary>
        public bool TrackParticipants { get; set; }

        private readonly List<int> _participants = new List<int>();
        private readonly Dictionary<int, int[]> _participantSnapshots = new Dictionary<int, int[]>();

        public IReadOnlyList<int> Participants => _participants;

        /// <summary>The players at the start. The engine seeds these slots itself only for EcsSimulation.</summary>
        public void SeedParticipants(IEnumerable<int> playerIds)
        {
            _participants.Clear();
            _participants.AddRange(playerIds);
        }

        bool IParticipantSource.TryCollectParticipantIds(List<int> into)
        {
            if (!TrackParticipants)
                return false;
            into.AddRange(_participants);
            return true;
        }

        /// <summary>
        /// Makes this simulation's state differ from its peers', as a real divergence does: the hash moves, stays
        /// moved over the following ticks, and a full state from a peer puts it right. Needs UseDeterministicHash.
        /// </summary>
        public void DivergeState() => _deterministicState ^= 0x5A5A5A5AL;

        public bool IsMatchEndedState => MatchEnded;

        public IMatchEndEvent GetActiveMatchEnd()
        {
            if (!MatchEnded) return null;
            _matchEndPayload.Winner = MatchWinnerId;
            return _matchEndPayload;
        }

        private sealed class TestMatchEndPayload : IMatchEndEvent
        {
            public int Winner;
            public int WinnerPlayerId => Winner;
            public ECS.FixedString32 Reason => default;
        }

        public void Initialize() { CurrentTick = 0; _deterministicState = 0; }

        // The tick this simulation stood at when it last restored a full state, until the next AlignTick.
        private bool _restoredSinceAlign;
        private int _restoredAtTick;

        /// <summary>
        /// The full state here carries no tick, so a fresh simulation that restores one is set to the tick it was
        /// taken at; its snapshots are then keyed as the other peers' are. After a restore, the snapshot saved under
        /// the tick the simulation stood at moves to <paramref name="tick"/>, as the engine saves one right after the
        /// restore: no tick below the restored one stays a rollback target.
        /// </summary>
        public void AlignTick(int tick)
        {
            if (_restoredSinceAlign && tick != _restoredAtTick)
            {
                if (_stateSnapshots.TryGetValue(_restoredAtTick, out long state))
                {
                    _stateSnapshots.Remove(_restoredAtTick);
                    _stateSnapshots[tick] = state;
                }
                if (_participantSnapshots.TryGetValue(_restoredAtTick, out var participants))
                {
                    _participantSnapshots.Remove(_restoredAtTick);
                    _participantSnapshots[tick] = participants;
                }
            }
            _restoredSinceAlign = false;
            CurrentTick = tick;
        }

        /// <summary>Optional hook invoked at the start of each Tick(commands) call with the tick it runs and its commands.</summary>
        public Action<int, List<ICommand>> OnTickCommands { get; set; }

        public void Tick(List<ICommand> commands)
        {
            OnTickCommands?.Invoke(CurrentTick, commands);
            // Save state before Tick for rollback restoration
            if (UseDeterministicHash)
                _stateSnapshots[CurrentTick] = _deterministicState;
            _matchEndSnapshots[CurrentTick] = (MatchEnded, MatchWinnerId);
            if (TrackParticipants)
                _participantSnapshots[CurrentTick] = _participants.ToArray();

            CurrentTick++;
            TickCallCount++;

            if (UseDeterministicHash)
            {
                // Accumulate deterministic hash from inputs (command order, type, and player; CurrentTick not used)
                for (int i = 0; i < commands.Count; i++)
                {
                    long cmdHash = (long)commands[i].CommandTypeId * 31 + commands[i].PlayerId * 97;
                    _deterministicState = _deterministicState * 6364136223846793005L + cmdHash + 1442695040888963407L;
                }
            }

            for (int i = 0; i < commands.Count; i++)
            {
                if (TrackReliableCommands && TrackParticipants && commands[i] is IReliableCommand reliableCmd)
                    _participants.Add(ReliableCommandParticipant(commands[i].PlayerId, reliableCmd.SequenceNumber));
                if (commands[i] is PlayerJoinCommand joinCmd)
                {
                    _playerCount++;
                    if (TrackParticipants && !_participants.Contains(joinCmd.JoinedPlayerId))
                        _participants.Add(joinCmd.JoinedPlayerId);
                    OnPlayerJoined(joinCmd.JoinedPlayerId, CurrentTick);
                }
            }

            OnAfterTickRaise?.Invoke(CurrentTick, EventRaiser);
        }

        public int GetNearestRollbackTick(int targetTick)
        {
            if (targetTick < 0)
                return -1;
            // Stateless mode: Rollback only rewinds CurrentTick — any tick is restorable.
            if (!UseDeterministicHash)
                return targetTick;
            int best = -1;
            foreach (var kvp in _stateSnapshots)
            {
                if (kvp.Key <= targetTick && kvp.Key > best)
                    best = kvp.Key;
            }
            return best;
        }

        public void Rollback(int targetTick)
        {
            CurrentTick = targetTick;
            if (UseDeterministicHash)
            {
                if (_stateSnapshots.TryGetValue(targetTick, out long state))
                    _deterministicState = state;
                else
                    _deterministicState = 0; // Fallback to initial state (no snapshot exists for tick -1, etc.)
            }
            // Restore match-end state at the rollback target (pre-end tick → not ended again).
            if (_matchEndSnapshots.TryGetValue(targetTick, out var me))
                (MatchEnded, MatchWinnerId) = me;
            else
                (MatchEnded, MatchWinnerId) = (false, -1);
            if (TrackParticipants && _participantSnapshots.TryGetValue(targetTick, out var participants))
            {
                _participants.Clear();
                _participants.AddRange(participants);
            }
        }

        /// <summary>
        /// With <see cref="TrackParticipants"/>, the state hash is the sorted participants', as a game whose
        /// state a join changes.
        /// </summary>
        public bool HashParticipants { get; set; }

        /// <summary>
        /// With <see cref="TrackParticipants"/>, every reliable command that runs also goes into the participants, as
        /// <see cref="ReliableCommandParticipant"/>, as a game whose state a reliable command changes.
        /// </summary>
        public bool TrackReliableCommands { get; set; }

        /// <summary>The participant entry a run reliable command adds with <see cref="TrackReliableCommands"/>.</summary>
        public static int ReliableCommandParticipant(int playerId, int sequenceNumber) => 10000 + playerId * 1000 + sequenceNumber % 1000;

        public long GetStateHash()
        {
            if (HashParticipants && TrackParticipants)
            {
                var sorted = new List<int>(_participants);
                sorted.Sort();
                long hash = 17;
                foreach (var id in sorted)
                    hash = hash * 31 + id + 1;
                return hash;
            }
            return UseDeterministicHash ? _deterministicState : StateHash;
        }

        /// <summary>
        /// Number of engine-triggered <see cref="SaveSnapshot"/> calls — distinguishes the
        /// engine save trigger from the Tick-internal auto-save in tests.
        /// </summary>
        public int EngineSaveSnapshotCallCount { get; private set; }

        /// <summary>
        /// ISimulation per-tick save trigger — the engine calls this every tick.
        /// Stateless mode saves nothing (Rollback rewinds CurrentTick only, so any tick is restorable).
        /// </summary>
        public void SaveSnapshot()
        {
            EngineSaveSnapshotCallCount++;
            SaveStateSnapshot();
        }

        /// <summary>
        /// Saves the current state as a snapshot (for rollback restoration).
        /// Also auto-saved inside Tick so tests driving Tick directly keep their history;
        /// the engine-triggered SaveSnapshot writes the same key/value — idempotent.
        /// </summary>
        public void SaveStateSnapshot()
        {
            if (UseDeterministicHash)
                _stateSnapshots[CurrentTick] = _deterministicState;
            if (TrackParticipants)
                _participantSnapshots[CurrentTick] = _participants.ToArray();
        }

        public void Reset()
        {
            CurrentTick = 0;
            TickCallCount = 0;
            _deterministicState = 0;
            _stateSnapshots.Clear();
            MatchEnded = false;
            MatchWinnerId = -1;
            _matchEndSnapshots.Clear();
            _participants.Clear();
            _participantSnapshots.Clear();
        }

        public void RestoreFromFullState(byte[] stateData)
        {
            _restoredSinceAlign = true;
            _restoredAtTick = CurrentTick;
            if (stateData != null && stateData.Length >= 8 && UseDeterministicHash)
                _deterministicState = BitConverter.ToInt64(stateData, 0);
            // Match-end state round-trips (mirrors MatchEndStateComponent in full state),
            // so a resync into an ended timeline restores Ended=true → drives the fire-forward backstop.
            // Restore is authoritative: an 8-byte (non-ended) snapshot clears any stale flag.
            bool footerPresent = stateData != null && stateData.Length >= 13 && stateData[8] != 0;
            MatchEnded = footerPresent;
            MatchWinnerId = footerPresent ? BitConverter.ToInt32(stateData, 9) : -1;
            // Timeline invariant: drop pre-restore history so stale ticks are not
            // exposed via GetNearestRollbackTick (mirrors EcsSimulation's ring clear on restore).
            _stateSnapshots.Clear();
            _matchEndSnapshots.Clear();
            if (TrackParticipants && stateData != null && stateData.Length >= 17)
            {
                int count = BitConverter.ToInt32(stateData, 13);
                _participants.Clear();
                for (int i = 0; i < count; i++)
                    _participants.Add(BitConverter.ToInt32(stateData, 17 + i * 4));
                _participantSnapshots.Clear();
            }
        }

        public byte[] SerializeFullState()
        {
            SerializeCallCount++;
            long stateWord = UseDeterministicHash ? _deterministicState : StateHash;
            // Default snapshot stays 8 bytes (state hash only). The match-end footer ([8] ended,
            // [9..13) winner) is appended ONLY when ended, so it round-trips into a resync without
            // changing the baseline snapshot size; RestoreFromFullState reads it when present.
            // With participants tracked the layout is fixed: the match-end footer is always there, then
            // [13..17) the participant count and four bytes per participant.
            if (TrackParticipants)
            {
                var tracked = new byte[17 + _participants.Count * 4];
                BitConverter.GetBytes(stateWord).CopyTo(tracked, 0);
                tracked[8] = (byte)(MatchEnded ? 1 : 0);
                BitConverter.GetBytes(MatchWinnerId).CopyTo(tracked, 9);
                BitConverter.GetBytes(_participants.Count).CopyTo(tracked, 13);
                for (int i = 0; i < _participants.Count; i++)
                    BitConverter.GetBytes(_participants[i]).CopyTo(tracked, 17 + i * 4);
                return tracked;
            }
            if (!MatchEnded)
                return BitConverter.GetBytes(stateWord);
            var buf = new byte[13];
            BitConverter.GetBytes(stateWord).CopyTo(buf, 0);
            buf[8] = 1;
            BitConverter.GetBytes(MatchWinnerId).CopyTo(buf, 9);
            return buf;
        }

        public (byte[] data, long hash) SerializeFullStateWithHash()
        {
            long hash = GetStateHash();
            return (SerializeFullState(), hash);
        }

        /// <summary>
        /// When true (default), with the deterministic hash on, the full state of a tick the snapshots still hold is
        /// served from them. When false, the simulation serves none, as one that does not implement
        /// <see cref="IFullStateHistory"/>: a host serves its current tick.
        /// </summary>
        public bool ServesHistory { get; set; } = true;

        public bool TrySerializeFullStateAt(int tick, out byte[] data, out long hash)
        {
            data = null;
            hash = 0;
            if (!ServesHistory || !UseDeterministicHash || !_stateSnapshots.ContainsKey(tick))
                return false;
            int liveTick = CurrentTick;
            long liveState = _deterministicState;
            bool liveEnded = MatchEnded;
            int liveWinner = MatchWinnerId;
            var liveParticipants = _participants.ToArray();
            Rollback(tick);
            (data, hash) = SerializeFullStateWithHash();
            CurrentTick = liveTick;
            _deterministicState = liveState;
            MatchEnded = liveEnded;
            MatchWinnerId = liveWinner;
            _participants.Clear();
            _participants.AddRange(liveParticipants);
            return true;
        }

        public void EmitSyncEvents() { }

        public event Action<int> OnPlayerJoinedNotification;

        public void OnPlayerJoined(int playerId, int tick)
        {
            OnPlayerJoinedNotification?.Invoke(playerId);
        }

        public void SetPlayerCount(int count) { _playerCount = count; }
    }
}
