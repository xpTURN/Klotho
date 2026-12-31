using System;
using xpTURN.Klotho.Logging;
using System.Buffers;
using System.Collections.Generic;
using System.Security.Cryptography;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network
{
    /// <summary>
    /// Player info implementation.
    /// </summary>
    public class PlayerInfo : IPlayerInfo
    {
        public int PlayerId { get; set; }
        public string DisplayName { get; set; } = "";
        public string Account { get; set; } = "";
        public bool IsReady { get; set; }
        public int Ping { get; set; }
        public PlayerConnectionState ConnectionState { get; set; }

        // Server-only opaque entitlement blob: not on IPlayerInfo, so it never leaks onto the roster wire.
        // Set at join (authoritative redeem outcome), rides the PlayerInfo lifetime (so it is preserved
        // across disconnect and cleared with the player on evict — no separate bookkeeping). Null when no
        // entitlement is used. Read by the player-config entitlement guard and the tick-0 seed path.
        public byte[] Entitlement { get; set; }

        // P2P host-only: the player's ORIGINAL lobby-signed ticket (the opaque string the peer presented),
        // captured at join. Propagated to all peers so each guest can
        // independently re-verify the signature instead of trusting the host-relayed Account/DisplayName.
        // Like Entitlement it is not on IPlayerInfo (never on the roster wire) and rides the PlayerInfo
        // lifetime (preserved across disconnect for reconnect re-propagation). Empty when the P2P
        // original-ticket propagation gate is off. Host-side only — guests rebuild their roster from the
        // wire and re-verify each receipt, so they do not retain this.
        public string OriginalTicket { get; set; } = "";
    }

    /// <summary>
    /// Per-spectator connection state.
    /// </summary>
    internal sealed class SpectatorInfo
    {
        public int SpectatorId;
        public int PeerId;
        public int LastSentTick = -1;
    }

    /// <summary>
    /// Disconnected-player info (supports reconnect, pooled).
    /// </summary>
    internal sealed class DisconnectedPlayerInfo
    {
        public int PlayerId;
        public int PeerId;
        public long DisconnectTimeMs;
        public int LastConfirmedTick;
        public int PredictedTickCount;
        public string DeviceId;
        // RTT sample captured at disconnect time. Used by SD Reconnect path
        // (ServerNetworkService.HandleReconnectRequest) to seed RecommendedExtraDelay computation
        // when no fresh handshake samples are available — the new connection's peerId differs from
        // the disconnected one, so PeerSyncStates lookup misses. P2P does not consume this field;
        // KlothoNetworkService's Reconnect path does not currently set RecommendedExtraDelay.
        public int LastAvgRtt;
        // True when this entry was added by the quorum-miss watchdog or the stand-in limit (PresumeDropped) before
        // transport-level detection. Cleared once transport disconnect confirms or real input arrival rolls back.
        public bool IsPresumedDrop;
        // True from a transport-reported drop until the first fill of the player's slots has been sent: the
        // Disconnected notification goes out after it (InjectDisconnectedPlayerInputs).
        public bool AnnouncePending;

        public bool IsActive => PlayerId != 0;

        public void Reset()
        {
            PlayerId = 0;
            PeerId = 0;
            DisconnectTimeMs = 0;
            LastConfirmedTick = 0;
            PredictedTickCount = 0;
            DeviceId = null;
            LastAvgRtt = 0;
            IsPresumedDrop = false;
            AnnouncePending = false;
        }
    }

    internal class LateJoinCatchupInfo
    {
        public int PeerId;
        public int PlayerId;
        public int LastSentTick;
        public int JoinTick;

        /// <summary>
        /// Reconnect or resync: the tick of the full state the peer was served, which it goes on from. Until its
        /// CatchupCompleteMessage arrives the host does not take its commands for an earlier tick, which it sent before.
        /// 0 for a late joiner.
        /// </summary>
        public int ServedTick;

        /// <summary>
        /// The catch-up is complete once the host has sent the peer its verified input through this tick. Never
        /// before JoinTick; a reconnect or a late join ends at the newest tick the host held a command for when
        /// it served the full state.
        /// </summary>
        public int CatchupEndTick;

        /// <summary>
        /// Cold-start Reconnect uses the same catchup mechanism as LateJoin, but with two differences —
        /// (a) PlayerJoinCommand is NOT inserted (existing PlayerId), (b) JoinTick = _engine.CurrentTick (immediate).
        /// </summary>
        public bool IsReconnect;

        /// <summary>
        /// An in-session resync. The peer sends its own commands from <see cref="JoinTick"/> on, so the host stands in
        /// for it below that tick only. Not set for a peer that asked for the state before its catch-up had ended: it has
        /// sent none, and the host goes on standing in for it.
        /// </summary>
        public bool IsInSessionResync;

        /// <summary>
        /// The full state answers a request of the peer. The host holds a further request until the peer's
        /// CatchupCompleteMessage has arrived.
        /// </summary>
        public bool AnswersRequest;

        /// <summary>
        /// The peer's CatchupCompleteMessage has arrived. The catch-up does not complete before it, and
        /// <see cref="FirstOwnTick"/> holds the first tick of the peer's own commands. The host stops standing in for the
        /// player from then on, and the quorum-miss watchdog no longer passes the player by.
        /// </summary>
        public bool CompletionReceived;
        public int FirstOwnTick;

        /// <summary>
        /// The newest tick at which a stand-in pass found the player presumed dropped.
        /// </summary>
        public int LastPresumedTick;
    }

    /// <summary>
    /// Per-peer handshake state.
    /// </summary>
    internal class PeerSyncState
    {
        public int PeerId;
        public int SyncPacketsSent;
        public long[] RttSamples;
        public long[] ClockOffsetSamples;
        public long LastSyncSentTime;
        public int Attempt;
        public bool Completed;
        public bool IsLateJoin;
        // SD identity validation: set while a pending async validation is in flight (sync done, slot not
        // yet reserved, Completed still false). The handshake-timeout sweep and SyncReply handler skip an
        // AwaitingValidation state, while CountPendingHandshakes still counts it toward capacity. P2P
        // leaves it false (validation there is synchronous, so it never parks).
        public bool AwaitingValidation;
        // A late join whose handshake ended before the match ran, or on a server one whose validation ended later than its
        // handshake. The host or server completes it once the match runs (CompleteHeldLateJoins); until then CountPendingHandshakes counts it toward capacity.
        public bool HeldForStart;
        // The Attempt of the first notice (HELD_JOIN_NOTICE_MS) that went to a held peer once the match ran, 0 before, and
        // whether the peer has answered that one or a later one. One whose link or app is gone does not, and takes no id.
        public int StartNotice;
        public bool AnsweredStartNotice;
        // What the validator answered for a late join.
        public bool ValidatorRan;
        public string Account;
        public string DisplayName;
        public byte[] Entitlement;

        public void GetBestSample(out int rtt, out long offset)
        {
            int minIdx = 0;
            for (int i = 1; i < SyncPacketsSent; i++)
            {
                if (RttSamples[i] < RttSamples[minIdx])
                    minIdx = i;
            }
            rtt = (int)RttSamples[minIdx];
            offset = ClockOffsetSamples[minIdx];
        }
    }

    /// <summary>
    /// Lockstep network service implementation.
    /// </summary>
    public partial class KlothoNetworkService : IKlothoNetworkService, IOwnCommandLimit
    {
        internal const int NUM_SYNC_PACKETS = 5;
        private const int SYNC_TIMEOUT_MS = 5000;
        // How often the host or server tells a peer that it holds its join. Each time restarts the peer's own wait
        // (KlothoConnection.HandleSyncRequest), so a connect timeout longer than this outlasts any countdown.
        internal const int HELD_JOIN_NOTICE_MS = 2000;
        // The sequence of the request that tells it so. The one between it and the samples is what a host, or a server of an
        // earlier version, repeats after a join has failed on it: that one restarts no wait.
        internal const int HELD_JOIN_SEQUENCE = NUM_SYNC_PACKETS + 1;
        // How long after the start a held join waits for the guests that have not started.
        private const int GUEST_START_WAIT_MS = 1000;
        // How long the start waits for a peer, counted from its connection, and for all of them, counted from when every
        // player is ready. A handshake takes about seven round trips.
        private const int START_HANDSHAKE_WAIT_MS = 10000;
        private const int PING_INTERVAL_MS = 1000;

        private IKLogger _logger;
        private INetworkTransport _transport;
        private ICommandFactory _commandFactory;
        private MessageSerializer _messageSerializer;

        private readonly List<PlayerInfo> _players = new List<PlayerInfo>();
        private readonly Dictionary<int, int> _peerToPlayer = new Dictionary<int, int>();
        // Value = (state hash, command digest). The command digest lets CompareAndReportSyncHash
        // classify a mismatch as input vs state divergence without any recovery-path involvement.
        private readonly Dictionary<(int tick, int playerId), (long state, long cmd)> _syncHashes = new Dictionary<(int tick, int playerId), (long, long)>();
        private readonly Dictionary<int, PeerSyncState> _peerSyncStates = new Dictionary<int, PeerSyncState>();
        private readonly HashSet<int> _pendingPeers = new HashSet<int>();
        private readonly HashSet<int> _forgedReadyWarnedPeers = new HashSet<int>();
        private readonly HashSet<int> _futureCommandWarnedPeers = new HashSet<int>();
        private readonly HashSet<int> _pastReliableWarnedPeers = new HashSet<int>();
        private readonly Dictionary<int, int> _maxCommandTickByPeer = new Dictionary<int, int>();
        // Player id -> the tick the host last moved a reliable command of that guest to (MovesReliableCommand).
        private readonly Dictionary<int, int> _movedReliableTickByPlayer = new Dictionary<int, int>();
        private readonly HashSet<int> _inboundDropWarnedPeers = new HashSet<int>();
        private readonly HashSet<int> _guardDisconnectedPeers = new HashSet<int>();
        private readonly Dictionary<int, long> _peerConnectedAtMs = new Dictionary<int, long>();
        // Host: since when every player is ready and there are enough of them, or 0 (StartGameWhenReady).
        private long _allReadySinceMs;
        private readonly List<int> _zombieScanSnapshot = new List<int>();
        private readonly List<SpectatorInfo> _spectators = new List<SpectatorInfo>();
        private int _nextSpectatorId = -1;
        private int _nextPlayerId;

        // Phase-branched player count accounting
        private bool _gameStarted;
        private int _assignedPlayerIdCount;

        private IKlothoEngine _engine;
        private ISessionConfig _sessionConfig;
        private ISimulationConfig _simConfig;
        private IReconnectCredentialsStore _reconnectCredentialsStore;
        private string _appVersion;
        private IDeviceIdProvider _deviceIdProvider;
        // Authority-side ticket validator (P2P host). null = no validation (behaviour unchanged).
        // P2P validation is offline and synchronous — the returned handle must be immediately complete;
        // the P2P host keeps no pending-validation queue or drain.
        private IPlayerIdentityValidator _identityValidator;
        // Optional guest-side signature-only re-verifier of propagated original tickets.
        // Companion to _identityValidator, NOT a method on it (SD never re-verifies). The same P2P
        // validator object typically implements both. null = no re-verification capability.
        private IPropagatedTicketVerifier _propagatedTicketVerifier;
        // The SINGLE gate for original-ticket propagation + per-peer re-verification. When
        // false (default), host does NOT populate OriginalTicket/RosterTickets and guests skip
        // re-verification, i.e. semi-trust. This is enabled when the P2P entitlement
        // hook is configured (the entitlement hook is itself the gate), with a fail-closed guard that a
        // _propagatedTicketVerifier is present (else host-relay entitlement would be blindly trusted —
        // an entitlement-forgery cheat). Read identically by host populate, guest re-verify, and GameStart-cache paths.
        private bool _propagateOriginalTickets;
        // Optional cross-check that clamps a client's PlayerConfig selection against the player's verified
        // entitlement. In P2P every peer runs it independently, clamping the relayed config with its own
        // verified entitlement; because every peer holds the same signed bytes the result is deterministic.
        // Unset leaves selections untouched. The dedicated server uses the same seam, but P2P never rewrites
        // the relayed message — it relays the raw config (see HandlePlayerConfigMessage).
        private IPlayerConfigEntitlementGuard _entitlementGuard;
        // The host's own lobby ticket, self-validated when the host adds itself in CreateRoom. Empty when no lobby.
        private string _localIdentityTicket = string.Empty;
        private readonly Dictionary<int, string> _peerDeviceIds = new Dictionary<int, string>();
        // Per-peer claimed display name captured at PlayerJoinMessage receipt and read later by
        // CompletePeerSync. Same lifecycle as _peerDeviceIds (removed on disconnect).
        private readonly Dictionary<int, string> _peerClaimedDisplayNames = new Dictionary<int, string>();
        // Per-peer lobby ticket captured at PlayerJoinMessage receipt and read later by the validation
        // hook. Same lifecycle as _peerClaimedDisplayNames (removed on disconnect).
        private readonly Dictionary<int, string> _peerTickets = new Dictionary<int, string>();

        // Pending extra-delay seed buffered between InitializeFromConnection and SubscribeEngine.
        // Guest path: _engine is wired only at SubscribeEngine, so the seed value forwarded by
        // KlothoConnection (Sync scalar / LateJoin+Reconnect Payload.AcceptMessage) must be held here
        // until the engine is available, then flushed exactly once via ApplyExtraDelay.
        private int? _pendingExtraDelayValue;
        private ExtraDelaySource _pendingExtraDelaySource;

        // Guest: what reached the transport between the connection's completion and this service.
        private List<(int peerId, byte[] data)> _heldByConnection;
        // Guest: how the link was lost before this service was made. The first Update handles it.
        private DisconnectReason? _linkLostByConnection;

        // Cached list (GC avoidance)
        private readonly List<(int tick, int playerId)> _hashKeysToRemoveCache = new List<(int tick, int playerId)>();

        // Cached scratch for preserving DisplayName across the GameStart roster rebuild — one-shot per match, reused.
        private readonly List<string> _gameStartNameCache = new List<string>();
        // Parallel cache preserving Account across the GameStart roster rebuild.
        private readonly List<string> _gameStartAccountCache = new List<string>();
        // Parallel cache preserving host-only PlayerInfo.OriginalTicket across the
        // GameStart roster rebuild (_players.Clear()+rebuild drops it otherwise → post-GameStart
        // late-join/reconnect would propagate empty tickets). Snapshots ALL players incl. host-self.
        private readonly List<string> _gameStartTicketCache = new List<string>();
        // Parallel cache preserving PlayerInfo.Entitlement across the GameStart roster rebuild, mirroring the
        // ticket cache. Without it the rebuild would drop each peer's entitlement, so a post-GameStart
        // late-join or reconnect would carry an empty entitlement, the joining guest's seed would be missing,
        // and the match would desync. It snapshots every player including the host, holding the byte[] by
        // reference (no copy).
        private readonly List<byte[]> _gameStartEntitlementCache = new List<byte[]>();

        // Cached message objects (GC avoidance)
        private readonly CommandMessage _commandMessageCache = new CommandMessage();
        private readonly SyncHashMessage _syncHashMessageCache = new SyncHashMessage();
        private readonly PingMessage _pingMessageCache = new PingMessage();
        private readonly PongMessage _pongMessageCache = new PongMessage();
        private readonly PlayerJoinMessage _playerJoinMessageCache = new PlayerJoinMessage();
        private readonly SpectatorInputMessage _spectatorInputMessageCache = new SpectatorInputMessage();
        private readonly CatchupCompleteMessage _catchupCompleteMessageCache = new CatchupCompleteMessage();

        // Host: the newest tick filled for each player by any fill of the host's (a proxy-timing broadcast).
        private readonly Dictionary<int, int> _newestFillTicks = new Dictionary<int, int>();

        // Guest: the newest tick of this peer's own slot commands, kept across the full states that clear its inputs.
        private int _newestOwnSentTick = int.MinValue;
        private readonly ReconnectRequestMessage _reconnectRequestCache = new ReconnectRequestMessage();
        private readonly ReconnectAcceptMessage _reconnectAcceptCache = new ReconnectAcceptMessage();
        private readonly ReconnectRejectMessage _reconnectRejectCache = new ReconnectRejectMessage();
        private readonly RecommendedExtraDelayUpdateMessage _recommendedExtraDelayCache = new RecommendedExtraDelayUpdateMessage();
        private readonly ReactiveExtraDelayReportMessage _reactiveExtraDelayCache = new ReactiveExtraDelayReportMessage();

        private long _sessionMagic;
        private long _reconnectToken;
        private readonly Dictionary<int, long> _reconnectTokens = new Dictionary<int, long>();
        private long IssueReconnectToken(int playerId)
        {
            long token = SessionMagicFactory.Generate();
            _reconnectTokens[playerId] = token;
            return token;
        }
        private SharedTimeClock _sharedClock;
        public SharedTimeClock SharedClock => _sharedClock;
        private SessionPhase _phase;
        private long _gameStartTime; // Absolute game start time on the SharedNow timeline
        private long _lastPingTime;
        private int _pingSequence;
        // The sequence and send time of the last SENT_PING_SLOTS pings, at sequence % SENT_PING_SLOTS.
        private const int SENT_PING_SLOTS = 8;
        private readonly int[] _sentPingSequences = new int[SENT_PING_SLOTS];
        private readonly long[] _sentPingTimes = new long[SENT_PING_SLOTS];
        // The nonce each of those pings carried as its timestamp, which a peer echoes: drawn from a cryptographic source, so
        // a peer cannot answer a ping before it went out.
        private readonly long[] _sentPingNonces = new long[SENT_PING_SLOTS];
        // The latest ping sequence each peer answered.
        private readonly Dictionary<int, int> _lastAnsweredPingSequences = new Dictionary<int, int>();
        // A guest's round trip to the host, from the host's answers to the guest's own pings.
        private PlayerRttSmoother _hostRttSmoother;

        public int MaxPlayers { get; private set; }
        public int MaxPlayerCapacity => MaxPlayers;
        public string RoomName { get; private set; }
        public int PlayerCount => _players.Count;
        public int SpectatorCount => _spectators.Count;
        public int PendingLateJoinCatchupCount => _lateJoinCatchups.Count;
        public bool AllPlayersReady => _players.TrueForAll(p => p.IsReady);
        public int LocalPlayerId { get; private set; }
        public bool IsHost { get; private set; }
        public int RandomSeed { get; private set; }
        public IReadOnlyList<IPlayerInfo> Players => _players;

        /// <summary>Default for <see cref="FutureInputSlackTicks"/>.</summary>
        public const int DefaultFutureInputSlackTicks = 256;

        private int _futureInputSlackTicks = DefaultFutureInputSlackTicks;

        /// <summary>
        /// Ticks of slack the host allows past the furthest an honest guest is ahead. The host drops a guest's
        /// command for a tick more than <c>MaxRollbackTicks + MaxRollbackTicks / 2 + InputDelayTicks + FutureInputSlackTicks</c>
        /// <c>+ LateJoinDelayTicks</c> past its own current tick — not stored, not relayed; the guest stays connected. It
        /// is the window a server-driven server uses (<c>ServerNetworkService.FutureInputSlackTicks</c>) plus the
        /// session's late-join delay, which a late joiner's first commands lead the host by. The slack covers a host
        /// that stops updating for a while: a guest that is sending input does not wait for it, so it moves one tick
        /// further ahead for each tick the host misses. A command's own extra delay
        /// (<c>InputCommand(command, extraDelay)</c>) does not count: a peer-to-peer engine ignores it. Raise the slack
        /// if a host may stop for longer. Negative values count as 0.
        /// </summary>
        public int FutureInputSlackTicks
        {
            get => _futureInputSlackTicks;
            set => _futureInputSlackTicks = value > 0 ? value : 0;
        }

        /// <summary>Default for <see cref="MaxReliableCommandsPerTick"/>.</summary>
        public const int DefaultMaxReliableCommandsPerTick = 64;

        private int _maxReliableCommandsPerTick = DefaultMaxReliableCommandsPerTick;

        /// <summary>
        /// The most reliable commands (<c>IReliableCommand</c>, issued with <c>IssueOnce</c>) the host keeps from a
        /// guest for one tick. A guest that sends past the cap is disconnected; the commands already kept stay. An
        /// honest guest sends one per <c>IssueOnce</c> call and moves a reliable command that finds its tick
        /// holding this many of its own to the next tick, by its own value of this property, so set the same value
        /// on every peer. Values below 1 count as 1.
        /// </summary>
        public int MaxReliableCommandsPerTick
        {
            get => _maxReliableCommandsPerTick;
            set => _maxReliableCommandsPerTick = value > 0 ? value : 1;
        }

        /// <summary>Default for <see cref="MaxPeerMessageBytes"/>.</summary>
        public const int DefaultMaxPeerMessageBytes = PeerMessageLimit.Default;

        private int _maxPeerMessageBytes = DefaultMaxPeerMessageBytes;

        /// <summary>
        /// The largest message, in bytes, the host takes from a peer. A peer that sends a larger one is disconnected
        /// and the message is neither decoded nor relayed. A guest does not send a command or a player config past its
        /// own value of this property, and logs an error instead, so set the same value on every peer. The host's own
        /// messages are not limited. 0 or below is no limit; values below 4,096 count as 4,096, the most a first
        /// message may take.
        /// </summary>
        public int MaxPeerMessageBytes
        {
            get => _maxPeerMessageBytes;
            set
            {
                _maxPeerMessageBytes = PeerMessageLimit.Normalize(value);
                LimitTransport();
            }
        }

        int IOwnCommandLimit.MaxOwnCommandBytes
            => IsHost || _maxPeerMessageBytes == 0 ? int.MaxValue : _maxPeerMessageBytes - CommandMessage.HeaderBytes;

        // Host: a transport that can refuse a message by its size does so before it puts the message together.
        private void LimitTransport()
        {
            if (IsHost && _transport is IInboundSizeLimitedTransport limited)
                limited.MaxInboundMessageBytes = _maxPeerMessageBytes;
        }

        private int _droppedFutureCommandCount;

        internal int DroppedFutureCommandCount => _droppedFutureCommandCount;

        private int _droppedDuplicateReliableCount;

        internal int DroppedDuplicateReliableCount => _droppedDuplicateReliableCount;

        private int _droppedPastReliableCount;

        internal int DroppedPastReliableCount => _droppedPastReliableCount;

        private int _movedReliableCount;

        internal int MovedReliableCount => _movedReliableCount;

        // Past the host's current tick by more than the window of FutureInputSlackTicks.
        internal bool IsPastFutureCommandWindow(int tick)
        {
            if (_engine == null || _simConfig == null)
                return false;
            int maxRollback = Math.Max(1, _simConfig.MaxRollbackTicks);
            int inputDelay = Math.Max(0, _simConfig.InputDelayTicks);
            int lateJoinDelay = Math.Max(0, _sessionConfig?.LateJoinDelayTicks ?? 0);
            long window = (long)maxRollback + maxRollback / 2 + inputDelay + _futureInputSlackTicks + lateJoinDelay;
            return tick > _engine.CurrentTick + window;
        }

        private int _droppedInboundMessageCount;

        internal int DroppedInboundMessageCount => _droppedInboundMessageCount;

        // Types only a host sends. One arriving at a peer-to-peer host came from a guest.
        private static bool IsHostToGuestOnly(NetworkMessageType type)
        {
            switch (type)
            {
                case NetworkMessageType.SyncRequest:
                case NetworkMessageType.SyncComplete:
                case NetworkMessageType.RecommendedExtraDelayUpdate:
                case NetworkMessageType.GameStart:
                case NetworkMessageType.MatchAbort:
                case NetworkMessageType.PlayerJoinNotification:
                case NetworkMessageType.PlayerLeaveNotification:
                case NetworkMessageType.PlayerStateNotification:
                case NetworkMessageType.LateJoinNotification:
                case NetworkMessageType.FullState:
                case NetworkMessageType.ReconnectAccept:
                case NetworkMessageType.ReconnectReject:
                case NetworkMessageType.LateJoinAccept:
                case NetworkMessageType.SpectatorInput:
                    return true;
                default:
                    return false;
            }
        }

        // Disconnects a peer that broke a host guard and ignores its later commands until the disconnect arrives:
        // the transport keeps handing over what it already received from that peer in the meantime.
        private void GuardDisconnect(int peerId)
        {
            _guardDisconnectedPeers.Add(peerId);
            _transport.DisconnectPeer(peerId);
        }

        // Counts a message the host drops from a peer; true for the first from that peer, the one that is logged.
        private bool CountInboundDrop(int peerId)
        {
            _droppedInboundMessageCount++;
            return _inboundDropWarnedPeers.Add(peerId);
        }

        /// <summary>
        /// The independently-verified entitlement bytes this peer extracted and re-verified from the player's
        /// propagated ticket, or null. It is deliberately not on <see cref="IPlayerInfo"/> so it never leaks
        /// onto the roster wire; the engine reaches it through a concrete cast to read the P2P seed. The bytes
        /// are used directly with no re-derivation, and they are identical on every peer, so a seed computed
        /// from them locally is deterministic.
        /// </summary>
        public byte[] GetPlayerEntitlement(int playerId) => FindPlayerById(playerId)?.Entitlement;

        // Capture-free equivalent of _players.Find(p => p.PlayerId == id) (no closure allocation).
        private PlayerInfo FindPlayerById(int playerId)
        {
            for (int i = 0; i < _players.Count; i++)
                if (_players[i].PlayerId == playerId)
                    return _players[i];
            return null;
        }

        public SessionPhase Phase
        {
            get
            {
                return _phase;
            }

            set
            {
                var prev = _phase;
                _phase = value;
                if (value == SessionPhase.Disconnected || value == SessionPhase.Lobby)
                {
                    // Disconnected = teardown signal, Lobby = fresh session entry.
                    // Guests do not use these counters (host-only) but the reset is harmless and keeps
                    // setter semantics symmetric with the SD ServerNetworkService.
                    _gameStarted = false;
                    _allReadySinceMs = 0;
                    _assignedPlayerIdCount = 0;
                    _nextPlayerId = 1;

                    // Emit PresumedDrop summary on match end transition (Playing → end).
                    if (prev == SessionPhase.Playing)
                    {
                        EmitPresumedDropMetrics(IsHost ? "host" : "guest", LocalPlayerId);
                    }
                }
                _logger?.KInformation($"[KlothoNetworkService] Session phase: {_phase}, SharedClock: {SharedClock.SharedNow}ms");

                if (prev != value)
                    OnPhaseChanged?.Invoke(value);
            }
        }

        private int _localTick;

        // Sender's measured frame-advantage (round(CalculateLocalAdvantage)), pushed
        // each tick from the engine and stamped into CommandMessage.SenderAdvantage.
        private int _localAdvantage;

        // Set immediately before a proxy-fill BroadcastCommand (host filling for a
        // disconnected / catching-up player) so the broadcast carries IsProxyTiming and receivers
        // skip the timing vote. Consumed (cleared) inside BroadcastCommand.
        private bool _proxyTimingPending;

        // CommandMessage.TimingFlags bit0.
        private const byte TIMING_FLAG_PROXY = 1;

        // CommandMessage.TimingFlags bit1: the host did not take a command of the player the message names as it was sent,
        // and this is what every other peer runs instead. That player's guest runs it in place of its own; to any other peer
        // it is a command like the rest.
        private const byte TIMING_FLAG_HOST_DECIDED = 2;

        public event Action OnGameStart;
        public event Action<long> OnCountdownStarted;
        public event Action<IPlayerInfo> OnPlayerJoined;
        public event Action<IPlayerInfo> OnPlayerLeft;
        public event Action<ICommand> OnCommandReceived;
        public event Action<int, int, long, long> OnDesyncDetected;
        public event Action<int, int, bool> OnSyncHashCompared;
        public event Action<int, int> OnResyncFailureReported;
        public event Action<int> OnMatchAbortReceived;
        public event Action<int, int, int> OnFrameAdvantageReceived;
        public event Action<int> OnLocalPlayerIdAssigned;
        public event Action<int, int> OnFullStateRequested;
        public event Action<int, byte[], long, FullStateKind> OnFullStateReceived;
        public event Action<IPlayerInfo> OnPlayerDisconnected;
        public event Action<IPlayerInfo> OnPlayerReconnected;
        public event Action OnReconnecting;
        public event Action<ReconnectRejectReason> OnReconnectFailed;
        public event Action OnReconnected;
        public event Action<int, int> OnLateJoinPlayerAdded;

        // State-change events (fired on transition only).
        public event Action<SessionPhase> OnPhaseChanged;
        public event Action<int> OnPlayerCountChanged;
        public event Action<bool> OnAllPlayersReadyChanged;

        private void RaisePlayerCountIfChanged(int prevCount)
        {
            int newCount = _players.Count;
            if (prevCount != newCount)
                OnPlayerCountChanged?.Invoke(newCount);
        }

        private void RaiseAllPlayersReadyIfChanged(bool prevValue)
        {
            bool newValue = AllPlayersReady;
            if (prevValue != newValue)
                OnAllPlayersReadyChanged?.Invoke(newValue);
        }

        public void SetLocalTick(int tick)
        {
            _localTick = tick;
            if (_heldSyncHashMismatches.Count > 0)
                ReportHeldSyncHashMismatches(tick);
        }

        public void SetLocalAdvantage(int advantage) { _localAdvantage = advantage; }

        public void SubscribeEngine(IKlothoEngine engine)
        {
            _engine = engine;
            _sessionConfig = engine.SessionConfig;
            _simConfig = engine.SimulationConfig;
            engine.OnVerifiedInputBatchReady += HandleVerifiedInputBatchReady;
            engine.OnRollbackExecuted += HandleRollbackExecuted;
            engine.OnDisconnectedInputNeeded += HandleDisconnectedInputNeeded;
            engine.OnCatchupComplete += HandleCatchupComplete;
            engine.OnExtraDelayChanged += HandleEngineExtraDelayChanged;

            // Flush any extra-delay seed buffered during InitializeFromConnection (guest path).
            // Single-slot — re-entry (e.g. warm reconnect re-running InitializeFromConnection) refills with the new value.
            if (_pendingExtraDelayValue.HasValue)
            {
                _engine.ApplyExtraDelay(_pendingExtraDelayValue.Value, _pendingExtraDelaySource);
                _pendingExtraDelayValue = null;
            }

            // Flush the joinTick reconstructed in SeedLateJoinPlayers (called before the engine exists)
            // as the engine's cmd.Tick floor: the late-joiner's own commands must not target a tick
            // before the PlayerJoinCommand that seeds its join-time state. Concrete-cast like
            // GetLocalStaticFingerprint — keeps the floor off the canonical IKlothoEngine surface.
            if (_lateJoinJoinTick > 0)
                (_engine as KlothoEngine)?.SetLateJoinCommandFloor(_lateJoinJoinTick);
        }

        public void Initialize(INetworkTransport transport, ICommandFactory commandFactory, IKLogger logger)
        {
            _logger = logger;
            _transport = transport;
            _commandFactory = commandFactory;
            _messageSerializer = new MessageSerializer();
            _emptyCommandCache = _commandFactory.CreateEmptyCommand();
            _sessionConfig = new SessionConfig();  // Default. Replaced in SubscribeEngine().
            _simConfig = new SimulationConfig();   // Default. Replaced in SubscribeEngine().

            // Wire up network events
            _transport.OnDataReceived += HandleDataReceived;
            _transport.OnPeerConnected += HandlePeerConnected;
            _transport.OnPeerDisconnected += HandlePeerDisconnected;
            _transport.OnConnected += HandleConnected;
            _transport.OnDisconnected += HandleDisconnected;
        }

        /// <summary>
        /// Inject the cold-start Reconnect credentials store. Optional — when null, cold-start
        /// credentials are not persisted. Game boot wires this with PlayerPrefsReconnectCredentialsStore.
        /// </summary>
        public void SetReconnectCredentialsStore(IReconnectCredentialsStore store, string appVersion, IDeviceIdProvider deviceIdProvider = null)
        {
            _reconnectCredentialsStore = store;
            _appVersion = appVersion;
            _deviceIdProvider = deviceIdProvider;
        }

        private string GetDeviceId() => _deviceIdProvider?.GetDeviceId() ?? string.Empty;

        /// <summary>
        /// Inject the authority-side ticket validator (P2P host). null = no validation (behaviour unchanged).
        /// </summary>
        public void SetIdentityValidator(IPlayerIdentityValidator validator)
        {
            _identityValidator = validator;
        }

        /// <summary>
        /// Injects the optional guest-side propagated-ticket re-verifier. Typically the
        /// same object as the identity validator. null = no re-verification capability.
        /// </summary>
        public void SetPropagatedTicketVerifier(IPropagatedTicketVerifier verifier)
        {
            _propagatedTicketVerifier = verifier;
        }

        /// <summary>
        /// Injects the optional player-config entitlement guard that cross-checks and clamps a client's
        /// selection. A null guard leaves behaviour unchanged. In P2P every peer holds the guard and clamps
        /// the relayed config locally, which is deterministic because every peer shares the same signed bytes.
        /// </summary>
        public void SetPlayerConfigEntitlementGuard(IPlayerConfigEntitlementGuard guard)
        {
            _entitlementGuard = guard;
        }

        /// <summary>
        /// Enables original-ticket propagation + per-peer re-verification (the single gate).
        /// Off by default, i.e. semi-trust. Enabled when the P2P entitlement hook
        /// is configured. Fail-closed: enabling without a re-verifier would let the
        /// host-relay entitlement be trusted blindly (an entitlement-forgery cheat), so it is refused (gate stays off + log).
        /// </summary>
        public void SetOriginalTicketPropagation(bool enabled)
        {
            if (enabled && _propagatedTicketVerifier == null)
            {
                _logger?.KError($"[KlothoNetworkService] Original-ticket propagation requested without an IPropagatedTicketVerifier — refused (host-relay entitlement would be trusted blindly). Gate stays off.");
                _propagateOriginalTickets = false;
                return;
            }
            _propagateOriginalTickets = enabled;
        }

        /// <summary>
        /// Guest-side independent re-verification of a propagated original ticket.
        /// When the gate is on and a non-empty ticket is present, re-verify signature-only and ADOPT
        /// the ticket-derived Account/DisplayName (replace — the host-relayed roster value is untrusted);
        /// on a host-relay mismatch, log (host-forge detection). On signature failure the identity
        /// is host-forged: surface it (log) and KEEP the host-relayed values — do NOT silently drop the
        /// player (a roster drop itself diverges). When entitlement is in play the rejected trusted data leaves
        /// the seed missing → desync abort; without entitlement there is no seed path.
        /// No-op (host-relayed values unchanged) when the gate is off / no verifier / empty ticket.
        /// Caller skips its OWN entry (the guest already knows its own ticket).
        /// </summary>
        private void ReverifyAndAdoptIdentity(int playerId, string originalTicket, ref string account, ref string displayName, ref byte[] entitlement)
        {
            if (!_propagateOriginalTickets || _propagatedTicketVerifier == null || string.IsNullOrEmpty(originalTicket))
                return;
            if (!TryReverifyTicket(originalTicket, out var outcome))
                return;
            if (!outcome.Accepted)
            {
                _logger?.KError($"[KlothoNetworkService] Propagated ticket re-verification FAILED for playerId={playerId} — host-forged identity (match integrity violated). Keeping host-relayed value; trusted entitlement data rejected.");
                return;
            }
            if (account != outcome.Account || displayName != outcome.DisplayName)
                _logger?.KWarning($"[KlothoNetworkService] Host-relayed identity for playerId={playerId} differs from re-verified ticket — adopting ticket value (host may have tampered the roster).");
            account = outcome.Account ?? string.Empty;
            displayName = outcome.DisplayName ?? string.Empty;
            // Adopt the entitlement extracted from the same signature-verified ticket. Every peer derives
            // identical bytes from the same propagated ticket via signature-only re-verification, so peers
            // agree on a player's entitlement without trusting the host's relay. This stays null when the
            // signature check above fails: there is no trusted entitlement to fall back to, and the missing
            // seed surfaces as a desync rather than a silent default.
            entitlement = outcome.Entitlement;
        }

        // A throw is taken as a ticket that does not verify: out of the transport's poll it would cost this peer the messages
        // behind the one with the ticket.
        private bool TryReverifyTicket(string ticket, out IdentityValidationOutcome outcome)
        {
            try
            {
                outcome = _propagatedTicketVerifier.ReverifyPropagatedTicket(ticket);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.KError($"[KlothoNetworkService] The ticket verifier threw — the ticket is taken as one that does not verify: {ex}");
                outcome = default;
                return false;
            }
        }

        /// <summary>
        /// The host's own lobby ticket, validated when the host adds itself to the roster. Empty when no lobby.
        /// </summary>
        public void SetLocalIdentityTicket(string ticket)
        {
            _localIdentityTicket = ticket ?? string.Empty;
        }

        // Validates the host's own ticket as it adds itself to the roster. Synchronous (P2P is offline).
        // The host is NEVER rejected: on reject, a contract-violating pending handle, or an empty result,
        // keep the "Host" fallback and log. Validated values overlay the defaults.
        private void ResolveHostSelfIdentity(ref string displayName, ref string account, ref byte[] entitlement)
        {
            // The host's own entitlement is extracted with a signature-only re-verification — the same path
            // guests use on the propagated host ticket — rather than from the enforcing Evaluate below. That
            // matters because Evaluate early-returns on an expiry, nonce, or sessionId reject (keeping the
            // "Host" fallback), which would leave the host's entitlement empty locally while guests still
            // extract it from the same propagated ticket. The host's tick-0 seed would then disagree with the
            // guests' view and desync. Extracting it independently here keeps them consistent.
            entitlement = null;
            if (_propagateOriginalTickets && _propagatedTicketVerifier != null && !string.IsNullOrEmpty(_localIdentityTicket))
            {
                if (TryReverifyTicket(_localIdentityTicket, out var entOutcome) && entOutcome.Accepted)
                    entitlement = entOutcome.Entitlement;
            }

            var request = new IdentityValidationRequest(_localIdentityTicket, string.Empty, _sessionMagic,
                LocalPlayerId, GetDeviceId(), isLateJoin: false, isHostSelf: true, roomId: -1);
            using (var handle = _identityValidator.BeginValidate(request))
            {
                if (!handle.IsComplete)
                {
                    _logger?.KWarning($"[KlothoNetworkService] Host self-validation returned a pending handle (must be synchronous) — keeping \"Host\" fallback");
                    return;
                }
                var outcome = handle.Outcome;
                if (!outcome.Accepted)
                {
                    // The host cannot be kicked from its own session — log and keep the fallback.
                    _logger?.KWarning($"[KlothoNetworkService] Host self-validation rejected (code={outcome.RejectWireCode}) — keeping \"Host\" fallback");
                    return;
                }
                if (!string.IsNullOrEmpty(outcome.DisplayName)) displayName = outcome.DisplayName;
                // An over-bound account (>62B) would truncate in the roster field → identity collision. The
                // host cannot be rejected, so drop it to the fallback (empty) instead of propagating it.
                if (RosterEntry.IsAccountOverBound(outcome.Account))
                {
                    _logger?.KWarning($"[KlothoNetworkService] Host self-validation account exceeds 62B — dropping to empty");
                    account = string.Empty;
                }
                else
                {
                    account = outcome.Account ?? string.Empty;
                }
            }
        }

        // A throw of the game's validator refuses the join: out of the transport's poll it would cost the host the messages
        // behind this one, and with them everyone the match.
        private bool TryValidateIdentityP2P(int peerId, bool isLateJoin, out bool validatorRan, out string account, out string displayName, out byte[] entitlement)
        {
            try
            {
                return ValidateIdentityP2P(peerId, isLateJoin, out validatorRan, out account, out displayName, out entitlement);
            }
            catch (Exception ex)
            {
                _logger?.KError($"[KlothoNetworkService] The identity validator threw: peer={peerId}, rejecting: {ex}");
                DisconnectWithReason(peerId, JoinFailReason.IdentityValidationFailed.ToWireCode());
                _peerSyncStates.Remove(peerId);
                validatorRan = true;
                account = displayName = string.Empty;
                entitlement = null;
                return false;
            }
        }

        // Runs the validation hook for an incoming P2P guest. P2P is offline and synchronous, so there is
        // no pending queue or drain. Returns true to proceed (validatorRan + resolved validated identity
        // out-params); false if the peer was rejected (disconnect sent, sync state removed) and the caller
        // must return.
        private bool ValidateIdentityP2P(int peerId, bool isLateJoin, out bool validatorRan, out string account, out string displayName, out byte[] entitlement)
        {
            validatorRan = false;
            account = string.Empty;
            displayName = string.Empty;
            entitlement = null; // remains null on every reject and on the no-validator path
            if (_identityValidator == null)
                return true; // no validator: skip validation and proceed with the fallback identity

            validatorRan = true;
            string ticket = _peerTickets.TryGetValue(peerId, out var t) ? t : string.Empty;
            string claimed = _peerClaimedDisplayNames.TryGetValue(peerId, out var c) ? c : string.Empty;
            string deviceId = _peerDeviceIds.TryGetValue(peerId, out var d) ? d : string.Empty;
            var request = new IdentityValidationRequest(ticket, claimed, _sessionMagic, peerId, deviceId, isLateJoin, isHostSelf: false, roomId: -1);
            using (var handle = _identityValidator.BeginValidate(request))
            {
                if (!handle.IsComplete)
                {
                    // P2P validators must complete synchronously (offline). A pending handle is misuse;
                    // the P2P host has no drain to wait on, so reject and log.
                    _logger?.KError($"[KlothoNetworkService] P2P validator returned a pending handle (must be synchronous): peer={peerId}, rejecting");
                    DisconnectWithReason(peerId, JoinFailReason.IdentityValidationFailed.ToWireCode());
                    _peerSyncStates.Remove(peerId);
                    return false;
                }
                var outcome = handle.Outcome;
                // Reject on a validator reject, OR an accepted-but-over-bound account (>62B would truncate in
                // the roster field → identity collision). Empty account is allowed (Accept contract permits empty).
                if (!outcome.Accepted || RosterEntry.IsAccountOverBound(outcome.Account))
                {
                    byte code = outcome.Accepted
                        ? JoinFailReason.IdentityInvalid.ToWireCode()
                        : JoinFailReasonExtensions.ClampIdentityWireCode(outcome.RejectWireCode);
                    if (outcome.Accepted)
                        // Accepted-but-over-bound: validator OK'd the identity but its account would truncate in
                        // the 62-byte roster field (→ identity collision), so the join is refused. Log it —
                        // otherwise a consumer whose validator emits long accounts without its own length guard
                        // sees only an opaque code-6 disconnect for peers that previously joined (truncated).
                        _logger?.KWarning($"[KlothoNetworkService] Join rejected: validator-accepted account exceeds the 62 UTF-8 byte roster bound (peer={peerId}) — refused to avoid identity-collision truncation.");
                    DisconnectWithReason(peerId, code);
                    _peerSyncStates.Remove(peerId);
                    return false;
                }
                account = outcome.Account;
                displayName = outcome.DisplayName;
                // The stored entitlement must be byte-identical to what every guest independently derives for
                // this player — both feed the deterministic config clamp and the tick-0 seed, so any divergence
                // desyncs. When original-ticket propagation is on, guests derive it via signature-only
                // ReverifyPropagatedTicket (ReverifyAndAdoptIdentity), so the host derives from the SAME path
                // here rather than from the enforcing BeginValidate outcome — mirrors ResolveHostSelfIdentity.
                // A validator that normalizes/augments entitlement on Accept, or re-verifies non-signature-only,
                // would otherwise make the host-stored bytes differ from the guest-derived bytes. Falls back to
                // the validator outcome when propagation is off (host is the sole authority; no guest re-derivation)
                // or if the re-verify unexpectedly rejects a ticket BeginValidate just accepted. Null when
                // entitlements are off or the ticket is identity-only.
                if (_propagateOriginalTickets && _propagatedTicketVerifier != null && !string.IsNullOrEmpty(ticket))
                {
                    entitlement = TryReverifyTicket(ticket, out var entOutcome) && entOutcome.Accepted ? entOutcome.Entitlement : outcome.Entitlement;
                }
                else
                {
                    entitlement = outcome.Entitlement;
                }
                return true;
            }
        }

        // Resolves the display name by priority: validated value > claimed name (only when no validator
        // ran) > fabricated default. The fabricated default needs the reserved playerId, so this runs
        // after slot reservation.
        private string ResolveJoinDisplayName(int peerId, int newPlayerId, bool validatorRan, string validatedDisplayName)
        {
            if (validatorRan)
                return string.IsNullOrEmpty(validatedDisplayName) ? $"Player{newPlayerId}" : validatedDisplayName; // claimed name ignored once verified
            var claimed = _peerClaimedDisplayNames.TryGetValue(peerId, out var c) ? c : string.Empty;
            return !string.IsNullOrEmpty(claimed) ? claimed : $"Player{newPlayerId}";
        }

        /// <summary>
        /// Persist cold-start Reconnect credentials at Phase = Playing entry.
        /// No-op for host (host is not a cold-start target) or when no store is injected.
        /// </summary>
        private void SaveReconnectCredentialsIfApplicable()
        {
            if (IsHost || _reconnectCredentialsStore == null || _transport == null)
                return;

            // The match does not depend on the credentials: a throw of the game's store, or of its device id provider, is contained.
            try
            {
                var creds = new PersistedReconnectCredentials
                {
                    RemoteAddress = _transport.RemoteAddress,
                    RemotePort = _transport.RemotePort,
                    SessionMagic = _sessionMagic,
                    ReconnectToken = _reconnectToken,
                    LocalPlayerId = LocalPlayerId,
                    SavedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ReconnectTimeoutMs = _sessionConfig.ReconnectTimeoutMs,
                    RoomName = RoomName,
                    AppVersion = _appVersion,
                    DeviceId = GetDeviceId(),
                };
                _reconnectCredentialsStore.Save(creds);
                _credentialsAreAnothers = false;
            }
            catch (Exception ex)
            {
                _logger?.KError($"[KlothoNetworkService] The credentials were not saved — a restarted app may not be able to reconnect: {ex}");
            }
        }

        private void ClearReconnectCredentials()
        {
            try { _reconnectCredentialsStore?.Clear(); }
            catch (Exception ex) { _logger?.KError($"[KlothoNetworkService] The credentials were not cleared: {ex}"); }
        }

        /// <summary>
        /// Guest-only initialization — takes over a state where the handshake has already
        /// completed via KlothoConnection, skipping JoinRoom + handshake and starting in Synchronized.
        /// </summary>
        public void InitializeFromConnection(ConnectionResult result, ICommandFactory commandFactory, IKLogger logger)
        {
            _logger = logger;
            _transport = result.Transport;
            _commandFactory = commandFactory;
            _messageSerializer = new MessageSerializer();
            _emptyCommandCache = _commandFactory.CreateEmptyCommand();
            _sessionConfig = new SessionConfig();  // Default. Replaced in SubscribeEngine().
            _simConfig = new SimulationConfig();   // Default. Replaced in SubscribeEngine().

            // Apply the handshake result directly (replaces the Initialize + JoinRoom + handshake path)
            IsHost = false;
            LocalPlayerId = result.LocalPlayerId;
            _sessionMagic = result.SessionMagic;
            _reconnectToken = result.ReconnectToken;
            _sharedClock = new SharedTimeClock(result.SharedEpoch, result.ClockOffset);

            // Build the lobby roster from the SyncComplete snapshot forwarded via ConnectionResult on a
            // normal join. Without this the joining guest's player list stays empty until GameStartMessage.
            // LateJoin and Reconnect carry their roster separately, so this is guarded on the normal join.
            if (result.Kind == JoinKind.Normal && result.Roster != null && result.Roster.Count > 0)
            {
                RebuildPlayerList(result.Roster, useReady: true, useNames: true, rosterTickets: result.RosterTickets);
            }

            Phase = SessionPhase.Synchronized;

            // Buffer the server-recommended extra delay until SubscribeEngine wires the engine.
            // Source differs per JoinKind:
            //   - LateJoin / Reconnect: payload's AcceptMessage (KlothoConnection preserves the entire msg).
            //   - Normal (Sync): scalar forwarded via ConnectionResult.RecommendedExtraDelay.
            // Defensive ?. + ?? 0 guards a Kind/Payload invariant breach (theoretical) with graceful fallback.
            int seedValue = result.Kind switch
            {
                JoinKind.LateJoin  => result.LateJoinPayload?.AcceptMessage?.RecommendedExtraDelay ?? 0,
                JoinKind.Reconnect => result.ReconnectPayload?.AcceptMessage?.RecommendedExtraDelay ?? 0,
                _                  => result.RecommendedExtraDelay,
            };
            if (seedValue > 0)
            {
                _pendingExtraDelayValue = seedValue;
                _pendingExtraDelaySource = ResolveExtraDelaySource(result.Kind);
            }

            _heldByConnection = result.TakeHeld();
            _linkLostByConnection = result.LostLink;

            // Wire up network events (same as Initialize)
            _transport.OnDataReceived += HandleDataReceived;
            _transport.OnPeerConnected += HandlePeerConnected;
            _transport.OnPeerDisconnected += HandlePeerDisconnected;
            _transport.OnConnected += HandleConnected;
            _transport.OnDisconnected += HandleDisconnected;
        }

        // The first Update, or a message that comes before it, runs these first: they are older.
        private void HandleHeldByConnection()
        {
            var held = _heldByConnection;
            if (held == null)
                return;
            _heldByConnection = null;
            // The game may leave the room from a callback of one of them.
            for (int i = 0; i < held.Count && Phase != SessionPhase.Disconnected; i++)
                HandleDataReceived(held[i].peerId, held[i].data, held[i].data.Length);
        }

        private static ExtraDelaySource ResolveExtraDelaySource(JoinKind kind) => kind switch
        {
            JoinKind.LateJoin  => ExtraDelaySource.LateJoin,
            JoinKind.Reconnect => ExtraDelaySource.Reconnect,
            _                  => ExtraDelaySource.Sync,
        };

        public void CreateRoom(string roomName, int maxPlayers)
        {
            IsHost = true;
            LimitTransport();
            RoomName = roomName;
            MaxPlayers = maxPlayers;
            LocalPlayerId = 0;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sessionMagic = SessionMagicFactory.Generate();
            _reconnectTokens.Clear();
            _sharedClock = new SharedTimeClock(now, 0);

            // Explicit reset before Phase = Synchronized (the Phase setter does NOT reset on Synchronized,
            // so this is the only init point for a new host session).
            _gameStarted = false;
            _assignedPlayerIdCount = 0;
            _nextPlayerId = 1;

            Phase = SessionPhase.Synchronized; // Host bypasses handshake — no handshaking needed

            InitDisconnectedPlayerPool(maxPlayers);

            // Add the host as a player. With a lobby validator, the host self-validates its own ticket
            // and overlays the authoritative DisplayName/Account; otherwise it keeps "Host". This is
            // synchronous (P2P is offline) — no pending-validation drain is running yet at this point.
            string hostDisplayName = "Host";
            string hostAccount = string.Empty;
            byte[] hostEntitlement = null; // the host's own entitlement, extracted signature-only below
            if (_identityValidator != null)
                ResolveHostSelfIdentity(ref hostDisplayName, ref hostAccount, ref hostEntitlement);
            var hostPlayer = new PlayerInfo
            {
                PlayerId = LocalPlayerId,
                DisplayName = hostDisplayName,
                Account = hostAccount,
                // Host-self OriginalTicket source = the durable _localIdentityTicket
                // field (NOT _peerTickets — the host has no peer entry). Propagated like any peer's so
                // guests re-verify the host (the guest is the real verifier). "" when no lobby / gate off.
                OriginalTicket = _propagateOriginalTickets ? _localIdentityTicket : string.Empty,
                // The host's own entitlement — the same bytes guests derive from the propagated host ticket
                // via signature-only re-verification, so the host's tick-0 seed agrees with every guest's view.
                Entitlement = hostEntitlement,
                IsReady = false
            };
            int prevCount = _players.Count;
            bool prevReady = AllPlayersReady;
            _players.Add(hostPlayer);
            if (hostPlayer.Entitlement != null && hostPlayer.Entitlement.Length > 0)
                _logger?.KInformation($"[KlothoNetworkService][Entitlement] loaded via HostSelf: playerId={LocalPlayerId}, bytes={hostPlayer.Entitlement.Length}");
            RaisePlayerCountIfChanged(prevCount);
            RaiseAllPlayersReadyIfChanged(prevReady);
        }

        public void JoinRoom(string roomName)
        {
            IsHost = false;
            if (_reconnectState == ReconnectState.Failed)
                _reconnectState = ReconnectState.None;
            _sharedClock = new SharedTimeClock(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
            Phase = SessionPhase.Lobby;
        }

        public void LeaveRoom(bool keepReconnectCredentials = false)
        {
            if (_transport != null)
            {
                _transport.OnDataReceived -= HandleDataReceived;
                _transport.OnPeerConnected -= HandlePeerConnected;
                _transport.OnPeerDisconnected -= HandlePeerDisconnected;
                _transport.OnConnected -= HandleConnected;
                _transport.OnDisconnected -= HandleDisconnected;
                // The host would take a request to reconnect that is on its way, or that it holds, for a guest that is gone.
                if (IsReconnecting)
                    _transport.Disconnect();
            }

            // Discard cold-start Reconnect credentials on graceful session end.
            // Process-shutdown paths pass keepReconnectCredentials=true so a relaunch can Reconnect.
            if (!keepReconnectCredentials && !_credentialsAreAnothers)
                ClearReconnectCredentials();

            int prevCount = _players.Count;
            bool prevReady = AllPlayersReady;
            _players.Clear();
            RaisePlayerCountIfChanged(prevCount);
            RaiseAllPlayersReadyIfChanged(prevReady);
            _spectators.Clear();
            _peerToPlayer.Clear();
            _deferredFullStateRequests.Clear();
            _forgedReadyWarnedPeers.Clear();
            _futureCommandWarnedPeers.Clear();
            _pastReliableWarnedPeers.Clear();
            _maxCommandTickByPeer.Clear();
            _movedReliableTickByPlayer.Clear();
            _newestFillTicks.Clear();
            _newestOwnSentTick = int.MinValue;
            EndStandInEndWaitOnLinkLoss();
            _inboundDropWarnedPeers.Clear();
            _guardDisconnectedPeers.Clear();
            // Dynamic-delay state, so a service reused for another room measures and pushes its delay anew.
            _extraDelayLimitedPeers.Clear();
            _extraDelayLimitWarnings.Clear();
            _rttSmoothers.Clear();
            _hostRttSmoother = null;
            _peerTargetBaseline.Clear();
            _reportedEffective.Clear();
            _reportRaises.Clear();
            _reportDecays.Clear();
            _lastAnsweredPingSequences.Clear();
            _lastBroadcastBaseline = 0;
            _lastBroadcastTimeMs = 0;
            _lastReportedEffective = -1;
            _peerDeviceIds.Clear();
            _peerClaimedDisplayNames.Clear();
            _peerTickets.Clear();
            _peerSyncStates.Clear();
            _pendingPeers.Clear();
            _peerConnectedAtMs.Clear();
            _lateJoinCatchups.Clear();
            _syncHashes.Clear();
            _heldSyncHashMismatches.Clear();
            _syncHashFloorByPlayer.Clear();
            _ignoreRemoteSyncHashesThroughTick = -1;
            _sessionMagic = 0;
            _reconnectToken = 0;
            _reconnectTokens.Clear();
            _heldReconnectCount = 0;
            _reconnectState = ReconnectState.None;
            _expectingResyncFullState = false;
            (_engine as KlothoEngine)?.EndResyncWait();
            _heldByConnection = null;
            _linkLostByConnection = null;
            _gameStartTime = 0;

            // Explicit reset (the Phase setter also handles Disconnected — kept as defensive redundancy).
            _gameStarted = false;
            _assignedPlayerIdCount = 0;
            _nextPlayerId = 1;

            Phase = SessionPhase.Disconnected;
            _sharedClock = default;
        }

        public void SetReady(bool ready)
        {
            // The host is in its room whatever the handshakes of others do: its ready counts, and the start waits for them
            // (StartGameWhenReady).
            if (Phase != SessionPhase.Synchronized && !(IsHost && Phase == SessionPhase.Syncing))
            {
                // Once the match starts a press changes nothing and is not worth a line.
                if (Phase != SessionPhase.Countdown && Phase != SessionPhase.Playing)
                    _logger?.KWarning($"[KlothoNetworkService][SetReady] Ignored in this phase: ready={ready}, phase={Phase}");
                return;
            }

            // Broadcast ready state
            var engineForFp = _engine as KlothoEngine;
            var msg = new PlayerReadyMessage
            {
                PlayerId = LocalPlayerId,
                IsReady = ready,
                // Setup fingerprints ride the ready exchange: it is the one pre-first-tick message every
                // peer sends, and the host relays it with these fingerprints unchanged (its PlayerId bound to the
                // sender), so a cold-start P2P match compares full mesh.
                LayoutFingerprint = engineForFp?.GetLocalLayoutFingerprint() ?? 0,
                EnvironmentFingerprint = engineForFp?.GetLocalEnvironmentFingerprint() ?? 0,
            };
            BroadcastMessagePooled(msg, DeliveryMethod.Reliable);

            // Apply locally for the local player too — our own broadcast is not echoed back to us
            // (the host relays a player's ready to other peers only). The relay/start-game logic
            // inside is gated by IsHost + fromPeerId, so this is safe for a guest as well.
            HandlePlayerReadyMessage(msg);
        }

        private void SendSimulationConfig(int peerId)
        {
            var simConfig = _engine?.SimulationConfig;
            if (simConfig == null) return;

            var msg = new SimulationConfigMessage();
            msg.CopyFrom(simConfig);
            using (var serialized = _messageSerializer.SerializePooled(msg))
            {
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
            }
        }

        public void SendPlayerConfig(int playerId, Core.PlayerConfigBase playerConfig)
        {
            int size = playerConfig.GetSerializedSize();
            byte[] configData = new byte[size];
            var writer = new Serialization.SpanWriter(configData);
            playerConfig.Serialize(ref writer);

            var msg = new PlayerConfigMessage
            {
                PlayerId = playerId,
                ConfigData = configData,
            };

            if (IsHost)
            {
                // Host: HandlePlayerConfigMessage handles local storage (Deserialize) + relay to all peers
                HandlePlayerConfigMessage(msg);
            }
            else
            {
                // Guest: send to host — the host echo-broadcasts to every peer including the sender
                using (var serialized = _messageSerializer.SerializePooled(msg))
                {
                    if (_maxPeerMessageBytes > 0 && serialized.Length > _maxPeerMessageBytes)
                    {
                        _logger?.KError($"[KlothoNetworkService][SendPlayerConfig] {playerConfig.GetType().Name} not sent: its message is {serialized.Length}B, past the {_maxPeerMessageBytes}B the host takes (MaxPeerMessageBytes)");
                        return;
                    }
                    _transport.Send(0, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                }
            }
        }

        // What the entitlement guard leaves of a player's selection. False: this peer drops it.
        internal bool PassesEntitlementGuard(int playerId, ref Core.PlayerConfigBase config)
        {
            if (_entitlementGuard == null)
                return true;

            // A throw drops the config, as a reject does.
            PlayerConfigVerdict verdict;
            try { verdict = _entitlementGuard.Check(playerId, FindPlayerById(playerId)?.Entitlement, config); }
            catch (Exception ex)
            {
                _logger?.KError($"[KlothoNetworkService] The entitlement guard threw for playerId={playerId} — its PlayerConfig is dropped (no apply/relay): {ex}");
                return false;
            }
            if (verdict.Kind == PlayerConfigVerdictKind.Reject)
            {
                // Post-join reject (strict-policy-only): drop locally and DO NOT relay — no peer
                // receives it, so every peer falls back to the default for this player (consistent).
                _logger?.KWarning($"[KlothoNetworkService] PlayerConfig rejected by entitlement guard: playerId={playerId} — dropped (no apply/relay).");
                return false;
            }
            if (verdict.Kind == PlayerConfigVerdictKind.Clamp && verdict.Replacement == null)
            {
                // Fail-closed: a Clamp verdict with no replacement cannot be applied. Drop locally and
                // DO NOT relay (mirrors Reject) instead of relaying the un-clamped client original, so a
                // guard meant to restrict an over-privileged selection never fails open. Every peer runs
                // the same deterministic guard and reaches the same drop, so all fall back to the default.
                _logger?.KWarning($"[KlothoNetworkService] PlayerConfig clamp with null replacement: playerId={playerId} — dropped (no apply/relay).");
                return false;
            }
            if (verdict.Kind == PlayerConfigVerdictKind.Clamp)
                config = verdict.Replacement; // applied to the engine only; msg stays raw for relay
            return true;
        }

        // peerId is the sender's peer when the message arrived over the wire, or -1 for the host's own
        // config sent through SendPlayerConfig. It drives the per-peer entitlement clamp and the anti-spoof
        // binding below.
        private void HandlePlayerConfigMessage(PlayerConfigMessage msg, int peerId = -1)
        {
            // Deserialize ConfigData into a PlayerConfigBase
            var configMsg = _messageSerializer.Deserialize(msg.ConfigData, msg.ConfigData.Length) as Core.PlayerConfigBase;
            // A config whose ConfigData does not deserialize would skip the spoof-binding and entitlement
            // guards below — drop it WITHOUT relaying. Otherwise the host forwards a message carrying an
            // attacker-chosen msg.PlayerId to every peer, bypassing the unmapped-peer / spoof-id drop. Mirrors
            // the SD server's null-selection drop. A legitimate config always deserializes non-null; and in
            // lockstep every peer must share the config type, so a config the host cannot parse (thus cannot
            // clamp) must not be relayed unchecked.
            if (configMsg == null)
            {
                _logger?.KWarning($"[KlothoNetworkService] PlayerConfig ConfigData did not deserialize (peer={peerId}) — dropped (no apply/relay).");
                return;
            }

            // When the host receives a config directly from a guest, bind msg.PlayerId to the
            // authenticated sender and drop a spoofed id before relaying, so a cheating guest cannot
            // submit a config for another player. The host's own config (peerId below zero) and a config
            // relayed to a guest (peerId is the host) trust msg.PlayerId, since the host already bound it
            // on direct receipt.
            int resolvedPlayerId = msg.PlayerId;
            if (IsHost && peerId >= 0)
            {
                // The sender MUST be a joined player. A config from an unmapped peer — a spectator, or a
                // peer still mid-handshake before CompletePeerSync registers it — is dropped (no apply/
                // relay) so it cannot inject or overwrite another player's config. Mirrors the SD server's
                // unmapped-peer drop; without it the wire-claimed msg.PlayerId would be trusted verbatim.
                if (!_peerToPlayer.TryGetValue(peerId, out int boundPlayerId))
                {
                    _logger?.KWarning($"[KlothoNetworkService] PlayerConfig from unmapped peer={peerId} (not a joined player) — dropped (no apply/relay).");
                    return;
                }
                if (msg.PlayerId != boundPlayerId)
                {
                    _logger?.KWarning($"[KlothoNetworkService] PlayerConfig PlayerId spoof: peer={peerId} claimed playerId={msg.PlayerId} != bound {boundPlayerId} — dropped (no apply/relay).");
                    return;
                }
                resolvedPlayerId = boundPlayerId;
            }

            // Cross-check and clamp the selection. This runs on every peer and is deterministic: each
            // peer applies the same guard with the same verified entitlement bytes for this player, so
            // they reach an identical verdict. An unset guard leaves the selection untouched. Unlike the
            // dedicated server, which rewrites msg.ConfigData for an authoritative broadcast, P2P leaves
            // msg untouched: the host relays the raw config and each peer clamps locally. Clamping before
            // relay would make the seed host-authored and clamp it twice on guests.
            var effective = configMsg;
            if (!PassesEntitlementGuard(resolvedPlayerId, ref effective))
                return;
            (_engine as KlothoEngine)?.HandlePlayerConfigReceived(resolvedPlayerId, effective);

            // If we are the host, relay the RAW message to every peer (including the sender — it also stores
            // via the MessageSerializer path; each peer clamps the raw config locally).
            if (IsHost)
            {
                foreach (var kv in _peerToPlayer)
                {
                    using (var serialized = _messageSerializer.SerializePooled(msg))
                        _transport.Send(kv.Key, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                }
            }
        }

        // A peer whose handshake runs as the match starts comes in as a late joiner, or not at all.
        private void StartGameWhenReady()
        {
            if (!AllPlayersReady || _players.Count < _sessionConfig.MinPlayers)
            {
                _allReadySinceMs = 0;
                return;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_allReadySinceMs == 0)
                _allReadySinceMs = now;
            if (now - _allReadySinceMs >= START_HANDSHAKE_WAIT_MS || !IsPlayerComingIn())
                StartGame();
        }

        // Whether the handshake of a peer that connected less than START_HANDSHAKE_WAIT_MS ago runs, and the room has a
        // place left.
        private bool IsPlayerComingIn()
        {
            if (_players.Count >= MaxPlayerCapacity)
                return false;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var kvp in _peerConnectedAtMs)
            {
                if (now - kvp.Value < START_HANDSHAKE_WAIT_MS
                    && (_pendingPeers.Contains(kvp.Key) || _peerSyncStates.TryGetValue(kvp.Key, out var sync) && !sync.Completed))
                    return true;
            }
            return false;
        }

        private void StartGame()
        {
            // Duplicate-call guard. Re-entry would re-snapshot and disrupt
            // any LateJoin already absorbed past the first call.
            if (_gameStarted)
            {
                _logger?.KWarning($"[KlothoNetworkService] StartGame called twice — ignoring (snapshot already done)");
                return;
            }

            // GameStart snapshot — must run before Phase change so the EffectivePlayerCount
            // post-branch sees consistent state from the moment _gameStarted flips.
            _assignedPlayerIdCount = _players.Count;
            int maxId = 0;
            for (int i = 0; i < _players.Count; i++)
            {
                if (_players[i].PlayerId > maxId) maxId = _players[i].PlayerId;
            }
            _nextPlayerId = maxId + 1;
            _gameStarted = true;

            long startTime = _sharedClock.SharedNow + _sessionConfig.CountdownDurationMs;
            _gameStartTime = startTime;

            // SessionConfig.RandomSeed is the AUTHORED request, not an effective value: 0 means
            // "pick one", anything else is honoured. The substitution lives here rather than at
            // session build time so the field never turns into the last match's seed — otherwise a
            // second CreateRoom on this service would read it back and replay the first seed.
            int effectiveSeed = _sessionConfig.RandomSeed != 0
                ? _sessionConfig.RandomSeed
                : Environment.TickCount;

            var msg = new GameStartMessage
            {
                StartTime = startTime,
                RandomSeed = effectiveSeed,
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

            foreach (var player in _players)
            {
                msg.PlayerIds.Add(player.PlayerId);
            }

            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered);
            HandleGameStartMessage(msg); // The server itself also processes it directly

            // Game start: send GameStartMessage to waiting spectators
            if (_spectators.Count > 0)
            {
                using (var serialized = _messageSerializer.SerializePooled(msg))
                {
                    for (int i = 0; i < _spectators.Count; i++)
                    {
                        if (_spectators[i].LastSentTick == -1)
                            _transport.Send(_spectators[i].PeerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);
                    }
                }
            }
        }

        public void SendCommand(ICommand command)
        {
            BroadcastCommand(command);
            // Serialized and self-processed into a fresh copy: the instance is no longer read here.
            CommandPool.Return(command);
        }

        // Sends a command the engine's input buffer holds; the instance stays the buffer's.
        internal void SendHeldCommand(ICommand command) => BroadcastCommand(command);

        // Sends without returning the instance — for the service's own reused cache and
        // buffer-held predictions.
        private void BroadcastCommand(ICommand command)
        {
            int cmdSize = command.GetSerializedSize();
            var cmdBuf = StreamPool.GetBuffer(cmdSize);
            var cmdWriter = new SpanWriter(cmdBuf.AsSpan(0, cmdBuf.Length));
            command.Serialize(ref cmdWriter);

            var msg = _commandMessageCache;
            msg.Tick = command.Tick;
            msg.PlayerId = command.PlayerId;
            msg.SenderTick = _localTick;
            // Stamp the measured advantage + proxy-timing flag. Both are set on every
            // send (the cache is reused) so a stale flag/value never leaks across calls.
            msg.SenderAdvantage = _localAdvantage;
            msg.TimingFlags = _proxyTimingPending ? TIMING_FLAG_PROXY : (byte)0;
            if (IsHost)
            {
                if (_proxyTimingPending && (!_newestFillTicks.TryGetValue(command.PlayerId, out int newestFill) || command.Tick > newestFill))
                    _newestFillTicks[command.PlayerId] = command.Tick;
            }
            else if (command.PlayerId == LocalPlayerId && command.Tick > _newestOwnSentTick && !(command is ISystemCommand))
                _newestOwnSentTick = command.Tick;
            _proxyTimingPending = false; // one-shot — consumed by this send
            msg.CommandData = cmdBuf;
            msg.CommandDataLength = cmdWriter.Position;

            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered);

            // The sender processes its own command locally right away (common to host/client)
            HandleCommandMessage(msg);

            StreamPool.ReturnBuffer(cmdBuf);
        }

        // Host: sends one command as its decision for the player the command names (TIMING_FLAG_HOST_DECIDED), to one peer or,
        // with peerId -1, to every guest. It carries host timing, as a proxy fill does.
        private void SendHostDecision(ICommand command, int peerId)
        {
            var cmdBuf = StreamPool.GetBuffer(command.GetSerializedSize());
            var cmdWriter = new SpanWriter(cmdBuf.AsSpan(0, cmdBuf.Length));
            command.Serialize(ref cmdWriter);

            var msg = _commandMessageCache;
            msg.Tick = command.Tick;
            msg.PlayerId = command.PlayerId;
            msg.SenderTick = _localTick;
            msg.SenderAdvantage = _localAdvantage;
            msg.TimingFlags = TIMING_FLAG_PROXY | TIMING_FLAG_HOST_DECIDED;
            msg.CommandData = cmdBuf;
            msg.CommandDataLength = cmdWriter.Position;

            if (peerId == -1)
                RelayMessage(msg, -1, DeliveryMethod.ReliableOrdered);
            else
                using (var serialized = _messageSerializer.SerializePooled(msg))
                    _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.ReliableOrdered);

            StreamPool.ReturnBuffer(cmdBuf);
        }

        // Host: it does not take a guest's command for a slot. The guest runs its own there and drops every command that
        // names it, so it is sent the one the host holds at the slot, when that is another.
        private void AnswerRefusedCommand(ICommand refused, int peerId)
        {
            var held = (_engine as KlothoEngine)?.HeldCommandOtherThan(refused);
            if (held != null)
                SendHostDecision(held, peerId);
        }

        // Host: whether a guest's reliable command runs at a later tick than the one it was sent for, and which. It does
        // where the host has stood in for the guest, which it verified without the command, and more than MaxRollbackTicks
        // behind the host's current tick, which it can no longer roll back to. It goes to the tick the host's own next
        // system command would. A command for a tick before the last one the guest's were moved to goes to that tick, so
        // they run in the order the guest issued them, and one that finds its tick full goes to the next with room.
        private bool MovesReliableCommand(KlothoEngine engine, ICommand command, int playerId, int tick, out int laterTick)
        {
            if (!_movedReliableTickByPlayer.TryGetValue(playerId, out laterTick))
                laterTick = int.MinValue;
            if (tick >= engine.CurrentTick - _simConfig.MaxRollbackTicks && !engine.IsCommandSealed(tick, playerId)
                && tick >= engine.LastCorrectiveResetTick
                && (tick > laterTick
                    || tick == laterTick && engine.CountSystemCommands(tick, playerId) < _maxReliableCommandsPerTick
                        && !engine.HoldsReliableCommandAfter(command, tick)))
                return false;
            laterTick = Math.Max(Math.Max(tick, laterTick), engine.NextOwnSystemCommandTick);
            int orderedUntil = engine.NextOwnSystemCommandTick + _simConfig.MaxRollbackTicks / 2;
            while (engine.CountSystemCommands(laterTick, playerId) >= _maxReliableCommandsPerTick
                || laterTick < orderedUntil && engine.HoldsReliableCommandAfter(command, laterTick))
                laterTick++;
            return true;
        }

        // Reliable command submit — tick-less, reliably-ordered. Guest → host (star topology: a guest's
        // broadcast reaches peerId 0). The host would assign the execution tick and re-broadcast a
        // tick-confirmed command.
        // Currently unused: peer-to-peer keeps the legacy reliable path (the engine's reliable submit
        // returns false for peer-to-peer, so the command tracker uses the slot/retry path), so nothing
        // calls this. Retained as the host-placement entry point should the channel later be enabled
        // for peer-to-peer.
        public void SendReliableCommand(ICommand command)
        {
            int cmdSize = command.GetSerializedSize();
            var cmdBuf = StreamPool.GetBuffer(cmdSize);
            var cmdWriter = new SpanWriter(cmdBuf.AsSpan(0, cmdBuf.Length));
            command.Serialize(ref cmdWriter);

            var msg = new ReliableCommandSubmitMessage
            {
                PlayerId = command.PlayerId,
                CommandData = cmdBuf,
                CommandDataLength = cmdWriter.Position,
                _sourceBuffer = null,
            };

            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered);

            StreamPool.ReturnBuffer(cmdBuf);
        }

        // Reliable submit receive — the host (authority) would sequence it: assign a lead commit tick,
        // dedup by (playerId, sequence), and re-broadcast a tick-confirmed command.
        // Currently unused: peer-to-peer keeps the legacy reliable path, so no guest submits a
        // ReliableCommandSubmitMessage and this handler never fires in peer-to-peer. The
        // deserialize-then-drop below is a defensive no-op for any stray message.
        private void HandleReliableCommandSubmit(ReliableCommandSubmitMessage msg, int fromPeerId = -1)
        {
            if (!IsHost) return;   // only the authority sequences reliable commands

            var cmdSpan = msg.CommandDataSpan;
            if (cmdSpan.Length < 4)
            {
                _logger?.KWarning($"[KlothoNetworkService] Malformed command payload (ReliableCommandSubmit) from peerId={fromPeerId}: length {cmdSpan.Length} — disconnect");
                if (fromPeerId != -1) _transport.DisconnectPeer(fromPeerId);
                return;
            }
            var reader = new SpanReader(cmdSpan);
            if (!_commandFactory.TryDeserializeCommandRaw(ref reader, out var command, out var error))
            {
                _logger?.KWarning($"[KlothoNetworkService] Malformed command payload (ReliableCommandSubmit) from peerId={fromPeerId}: {error.GetType().Name}: {error.Message} — disconnect");
                if (fromPeerId != -1) _transport.DisconnectPeer(fromPeerId);
                return;
            }
            if (command == null)
            {
                _logger?.KWarning($"[KlothoNetworkService] Malformed command payload (ReliableCommandSubmit) from peerId={fromPeerId}: unknown command type {System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(cmdSpan)} — disconnect");
                if (fromPeerId != -1) _transport.DisconnectPeer(fromPeerId);
                return;
            }
            if (command is ISystemCommand && !(command is IReliableCommand))
            {
                _logger?.KWarning($"[KlothoNetworkService] Authority-only command (ReliableCommandSubmit) from peerId={fromPeerId}: {command.GetType().Name} — disconnect");
                CommandPool.Return(command);
                if (fromPeerId != -1) _transport.DisconnectPeer(fromPeerId);
                return;
            }

            // Dormant: a host would do commit-tick placement + (playerId, sequence) dedup +
            // tick-confirmed re-broadcast here. Until then, drop (unreachable in peer-to-peer — see
            // the method summary above).
            CommandPool.Return(command);
        }

        public void RequestCommandsForTick(int tick)
        {
            // Implement resend requests as needed
        }

        public void SendSyncHash(int tick, long hash, long cmdHash)
        {
            // Store our own hash so arriving remote hashes can be compared against it —
            // the transport does not loop back and SyncHashMessage is not relayed.
            var local = (hash, cmdHash);
            _syncHashes[(tick, LocalPlayerId)] = local;

            // Compare against remote hashes that arrived before ours was computed
            // (faster peers, or our deferred send after speculative execution).
            foreach (var kvp in _syncHashes)
            {
                if (kvp.Key.tick != tick || kvp.Key.playerId == LocalPlayerId)
                    continue;
                CompareAndReportSyncHash(tick, kvp.Key.playerId, local, kvp.Value);
            }

            var msg = _syncHashMessageCache;
            msg.Tick = tick;
            msg.Hash = hash;
            msg.PlayerId = LocalPlayerId;
            msg.CommandHash = cmdHash;

            BroadcastMessagePooled(msg, DeliveryMethod.Unreliable);
        }

        public void SendResyncFailureReport(int tick, ResyncFailureReason reason, long localHash, long remoteHash)
        {
            if (IsHost) return; // host handles its own state locally — reports are guest → host
            // The engine gave up the resync this guest awaited: the host's catch-up for it ends with the marker, as on
            // an applied state, and the wait ends. A concurrent late join's catch-up sends its own when it ends.
            if (reason == ResyncFailureReason.RetryExhausted && _expectingResyncFullState)
            {
                _expectingResyncFullState = false;
                if (_lateJoinState != LateJoinState.CatchingUp)
                    SendCatchupComplete(_engine.CurrentTick);
            }
            var msg = new ResyncFailureReportMessage
            {
                PlayerId = LocalPlayerId,
                Tick = tick,
                Reason = (byte)reason,
                LocalHash = localHash,
                RemoteHash = remoteHash,
            };
            _logger?.KWarning($"[KlothoNetworkService][ResyncFailure] report → host: tick={tick}, reason={reason}");
            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered); // star topology — reaches the host only
        }

        public void BroadcastMatchAbort(byte reason)
        {
            if (!IsHost) return;
            var msg = new MatchAbortMessage { Reason = reason };
            _logger?.KWarning($"[KlothoNetworkService][MatchAbort] broadcast: reason={reason}");
            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered);
        }

        private void HandleResyncFailureReportMessage(ResyncFailureReportMessage msg, int peerId)
        {
            if (!IsHost) return;
            // A report counts only for the sender's own player.
            if (!_peerToPlayer.TryGetValue(peerId, out int senderPlayerId) || msg.PlayerId != senderPlayerId)
            {
                if (CountInboundDrop(peerId))
                    _logger?.KWarning($"[KlothoNetworkService][HandleResyncFailureReportMessage] Dropped ResyncFailureReport naming playerId={msg.PlayerId} from peerId={peerId} — not the sender's player; further drops from this peer are counted, not logged");
                return;
            }
            _logger?.KWarning($"[KlothoNetworkService][ResyncFailure] received: playerId={msg.PlayerId}, tick={msg.Tick}, reason={(ResyncFailureReason)msg.Reason}, local=0x{msg.LocalHash:X16}, remote=0x{msg.RemoteHash:X16}");
            OnResyncFailureReported?.Invoke(msg.PlayerId, msg.Tick);
        }

        // A guest's catch-up has ended: the host completes the catch-up once it has also sent the guest its input
        // through CatchupEndTick (HandleFrameVerifiedForCatchup). It stops standing in for the guest here and answers with
        // the last tick it filled for it (SendStandInEnd).
        private void HandleCatchupCompleteMessage(CatchupCompleteMessage msg, int peerId)
        {
            if (!IsHost)
            {
                HandleStandInEnd(msg);
                return;
            }
            // Counts only for the sender's own player, and only while the host runs a catch-up for that peer.
            if (!_peerToPlayer.TryGetValue(peerId, out int senderPlayerId) || msg.PlayerId != senderPlayerId)
            {
                if (CountInboundDrop(peerId))
                    _logger?.KWarning($"[KlothoNetworkService][HandleCatchupCompleteMessage] Dropped CatchupComplete naming playerId={msg.PlayerId} from peerId={peerId} — not the sender's player; further drops from this peer are counted, not logged");
                return;
            }
            if (!_lateJoinCatchups.TryGetValue(peerId, out var info))
            {
                if (CountInboundDrop(peerId))
                    _logger?.KWarning($"[KlothoNetworkService][HandleCatchupCompleteMessage] Dropped CatchupComplete from peerId={peerId} — no catch-up runs for it; further drops from this peer are counted, not logged");
                SendStandInEnd(peerId, msg.PlayerId);
                return;
            }
            info.CompletionReceived = true;
            info.FirstOwnTick = msg.FirstOwnTick;
            // A request still held was sent before the answer this marker ends had reached the guest.
            _deferredFullStateRequests.Remove(peerId);
            _logger?.KInformation($"[KlothoNetworkService][LateJoinCatchup] Guest catch-up ended: peerId={peerId}, playerId={msg.PlayerId}, firstOwnTick={msg.FirstOwnTick}, hostTick={_engine?.CurrentTick}, lastSentTick={info.LastSentTick}, catchupEndTick={info.CatchupEndTick}");
            SendStandInEnd(peerId, msg.PlayerId);
        }

        private void HandleMatchAbortMessage(MatchAbortMessage msg)
        {
            if (IsHost) return;
            _logger?.KWarning($"[KlothoNetworkService][MatchAbort] received: reason={msg.Reason}");
            OnMatchAbortReceived?.Invoke(msg.Reason);
        }

        public void InvalidateLocalSyncHashes(int fromTick)
        {
            _hashKeysToRemoveCache.Clear();
            foreach (var key in _syncHashes.Keys)
            {
                if (key.playerId == LocalPlayerId && key.tick >= fromTick)
                    _hashKeysToRemoveCache.Add(key);
            }
            for (int i = 0; i < _hashKeysToRemoveCache.Count; i++)
                _syncHashes.Remove(_hashKeysToRemoveCache[i]);
        }

        // Remote hashes for this tick and earlier are neither kept nor compared. -1 keeps them all.
        private int _ignoreRemoteSyncHashesThroughTick = -1;

        /// <summary>
        /// Called when a corrective reset or a resync has been applied. A remote hash for <paramref name="tick"/> or
        /// earlier may have been computed before the full state, which has settled those ticks, so from here on such a
        /// hash is dropped on arrival. The next corrective reset or resync sets a new tick.
        /// </summary>
        internal void IgnoreRemoteSyncHashesThrough(int tick)
        {
            _ignoreRemoteSyncHashesThroughTick = tick;
        }

        // Host: per player, the tick of the last full state served to that player's peer. The player's hashes for
        // earlier ticks were computed before it took that state, so they are neither kept nor compared.
        private readonly Dictionary<int, int> _syncHashFloorByPlayer = new Dictionary<int, int>();

        // Called by the host as it serves a full state for `tick` to the player's peer.
        private void SetSyncHashFloor(int playerId, int tick)
        {
            _syncHashFloorByPlayer[playerId] = tick;
            for (int i = _heldSyncHashMismatches.Count - 1; i >= 0; i--)
            {
                var held = _heldSyncHashMismatches[i];
                if (held.RemotePlayerId == playerId && held.Tick < tick)
                    _heldSyncHashMismatches.RemoveAt(i);
            }
            _hashKeysToRemoveCache.Clear();
            foreach (var key in _syncHashes.Keys)
            {
                if (key.playerId == playerId && key.tick < tick)
                    _hashKeysToRemoveCache.Add(key);
            }
            for (int i = 0; i < _hashKeysToRemoveCache.Count; i++)
                _syncHashes.Remove(_hashKeysToRemoveCache[i]);
        }

        /// <summary>
        /// Drops every sync hash mismatch held for a later report. Called as a full state is applied, before the tick
        /// moves: the state replaces what they describe, and moving the tick would report them all at once.
        /// </summary>
        internal void DropHeldSyncHashMismatches()
        {
            _heldSyncHashMismatches.Clear();
        }

        public void InvalidateSyncHashes(int fromTick)
        {
            // Drop ALL peers' entries (local + remote) >= fromTick so a post-apply
            // recompute is not compared against a pre-reset remote hash across the reset boundary.
            // The mismatches held for a later report go too: the applied state replaces what they describe.
            _heldSyncHashMismatches.Clear();
            _hashKeysToRemoveCache.Clear();
            foreach (var key in _syncHashes.Keys)
            {
                if (key.tick >= fromTick)
                    _hashKeysToRemoveCache.Add(key);
            }
            for (int i = 0; i < _hashKeysToRemoveCache.Count; i++)
                _syncHashes.Remove(_hashKeysToRemoveCache[i]);
        }

        public void Update()
        {
            HandleHeldReconnectRequests();
            HandleHeldByConnection();
            if (_linkLostByConnection is DisconnectReason lost)
            {
                _linkLostByConnection = null;
                HandleDisconnected(lost);
            }
            _transport?.PollEvents();
            if (_inSessionReconnectCompletionPending)
                CompleteInSessionReconnect();

            // The start may have waited for a handshake that has failed since, or that takes too long, and a not-ready
            // player that left may have been the last one missing.
            if (IsHost && !_gameStarted && (Phase == SessionPhase.Syncing || Phase == SessionPhase.Synchronized))
                StartGameWhenReady();

            // Check countdown completion (common to host/client)
            if (Phase == SessionPhase.Countdown && _sharedClock.IsValid)
            {
                if (_sharedClock.SharedNow >= _gameStartTime)
                    StartPlaying();
            }
            if (IsHost && Phase == SessionPhase.Playing)
                CompleteHeldLateJoins();

            // Reconnect / chain watchdogs — mixed host-only and peer-local; each method gates internally
            CheckQuorumMissPresumedDrop();
            CheckDisconnectedPlayerTimeout();
            CheckChainStallTimeout();
            InjectDisconnectedPlayerInputs();
            InjectCatchupPlayerInputs();
            UpdateReconnect();

            if (!IsHost)
            {
                // Not while reconnecting: the host takes only a reconnect request as the reconnected link's first message.
                if (_reconnectState == ReconnectState.None)
                    SendPingWhenDue(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return;
            }

            ServeDeferredFullStateRequests();

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // Check handshake timeout
            foreach (var kvp in _peerSyncStates)
            {
                var state = kvp.Value;
                int timeout = state.HeldForStart ? HELD_JOIN_NOTICE_MS : state.IsLateJoin ? LATE_JOIN_HANDSHAKE_TIMEOUT_MS : SYNC_TIMEOUT_MS;
                if (!state.Completed && now - state.LastSyncSentTime > timeout)
                {
                    state.Attempt++;
                    SendSyncRequest(kvp.Key, state);
                }
            }

            SendPingWhenDue(now);
        }

        private void StartPlaying()
        {
            Phase = SessionPhase.Playing;
            SaveReconnectCredentialsIfApplicable();
            OnGameStart?.Invoke();
        }

        // Periodic ping (after game start): the host pings every peer it holds, a guest pings the host.
        private void SendPingWhenDue(long now)
        {
            if (Phase == SessionPhase.Playing && now - _lastPingTime >= PING_INTERVAL_MS)
            {
                _lastPingTime = now;
                _pingSequence++;
                Span<byte> nonceBytes = stackalloc byte[8];
                RandomNumberGenerator.Fill(nonceBytes);
                long nonce = BitConverter.ToInt64(nonceBytes);
                var ping = _pingMessageCache;
                ping.Timestamp = nonce;
                ping.Sequence = _pingSequence;
                _sentPingSequences[_pingSequence % SENT_PING_SLOTS] = _pingSequence;
                _sentPingTimes[_pingSequence % SENT_PING_SLOTS] = now;
                _sentPingNonces[_pingSequence % SENT_PING_SLOTS] = nonce;
                using (var serialized = _messageSerializer.SerializePooled(ping))
                {
                    if (!IsHost)
                        _transport.Send(0, serialized.Data, serialized.Length, DeliveryMethod.Unreliable);
                    foreach (var kvp in _peerToPlayer)
                    {
                        _transport.Send(kvp.Key, serialized.Data, serialized.Length, DeliveryMethod.Unreliable);
                    }
                }
            }
        }

        // A guest's round trip to the host, once it has the samples the smoother needs: the smoothed one, or the newest
        // sample when that is shorter. The smoothed one trails a link that got faster by two samples or three, and a guest
        // that reads its link longer than it is runs ahead of the host.
        internal bool TryGetHostRoundTripMs(out int rttMs)
            => TryGetHostRoundTripMs(out rttMs, out _);

        // `longerMs` is the longer of the two: a link that got slower shows in the newest sample first, and a guest that reads
        // its link shorter than it is reads itself ahead of the host.
        internal bool TryGetHostRoundTripMs(out int rttMs, out int longerMs)
        {
            rttMs = longerMs = 0;
            if (_hostRttSmoother == null || !_hostRttSmoother.TryGetSmoothedRtt(out int smoothedMs))
                return false;
            rttMs = Math.Min(smoothedMs, _hostRttSmoother.LatestRtt);
            longerMs = Math.Max(smoothedMs, _hostRttSmoother.LatestRtt);
            return true;
        }

        // Whether the oldest ping this guest sent after the last one the host answered has gone without an answer for longer
        // than the longer round trip; one no longer kept has. Pings and answers go unreliable, so a lost packet that holds
        // the commands up does not hold them up. A lost ping reads as late until the next one is answered.
        internal bool IsHostAnswerLate()
        {
            _lastAnsweredPingSequences.TryGetValue(0, out int answered);
            int oldest = answered + 1;
            if (oldest > _pingSequence || !TryGetHostRoundTripMs(out _, out int rttMs))
                return false;
            int slot = oldest % SENT_PING_SLOTS;
            return _sentPingSequences[slot] != oldest
                || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _sentPingTimes[slot] > rttMs;
        }

        public void FlushSendQueue()
        {
            _transport?.FlushSendQueue();
        }

        private static bool IsPreAuthFirstMessageType(byte[] data, int length)
        {
            if (length < 1) return false;
            var type = (NetworkMessageType)data[0];
            return type == NetworkMessageType.PlayerJoin
                || type == NetworkMessageType.ReconnectRequest
                || type == NetworkMessageType.SpectatorJoin;
        }

        private void HandleDataReceived(int peerId, byte[] data, int length)
        {
            if (_heldByConnection != null)
            {
                HandleHeldByConnection();
                // The game left the room from a callback of one of them.
                if (Phase == SessionPhase.Disconnected)
                    return;
            }
            if (_pendingPeers.Contains(peerId))
            {
                // Pre-auth memory-amplification guard: reject an oversized first message before
                // Deserialize allocates per-field strings or the Ticket is retained pre-validation.
                if (length > PlayerJoinMessage.MaxPreAuthMessageBytes)
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleDataReceived] Oversized pre-auth message from peer {peerId}: {length}B > {PlayerJoinMessage.MaxPreAuthMessageBytes}B");
                    _pendingPeers.Remove(peerId);
                    DisconnectWithReason(peerId, JoinFailReason.IdentityInvalid.ToWireCode());
                    return;
                }
                // Pre-auth: decode only the three first-message types; anything else takes the
                // malformed/unknown branch below without being deserialized.
                var firstMsg = IsPreAuthFirstMessageType(data, length) ? _messageSerializer.Deserialize(data, length) : null;
                _pendingPeers.Remove(peerId);
                if (firstMsg is PlayerJoinMessage playerJoin)
                {
                    _peerDeviceIds[peerId] = playerJoin.DeviceId ?? string.Empty;
                    // Capture now: the deserialized message is a reused singleton (the next message
                    // overwrites it), and CompletePeerSync (which reads this) runs later.
                    _peerClaimedDisplayNames[peerId] = RosterEntry.ClampClaimedName(playerJoin.ClaimedDisplayName);
                    _peerTickets[peerId] = playerJoin.Ticket ?? string.Empty; // captured now; read by the validation hook later
                    // Dispatch on _gameStarted (not Phase == Playing).
                    //   Countdown peers go to LateJoin too: no GameStartMessage goes to a new peer. A standard
                    //   handshake that ends after StartGame becomes a late join in CompletePeerSync.
                    if (_gameStarted)
                    {
                        HandleLateJoin(peerId);
                    }
                    else
                    {
                        // Pending-aware capacity gate — closes the Lobby join race when concurrent peers approach the cap.
                        if (EffectivePlayerCount >= MaxPlayerCapacity)
                        {
                            _logger?.KWarning($"[KlothoNetworkService][HandleDataReceived] Room full, peer {peerId} rejected: gameStarted={_gameStarted}, players={_players.Count}, assigned={_assignedPlayerIdCount}, pending={CountPendingHandshakes()}, max={MaxPlayerCapacity}");
                            DisconnectWithReason(peerId, JoinFailReason.RoomFull.ToWireCode());
                            return;
                        }
                        StartHandshake(peerId);
                    }
                }
                else if (firstMsg is SpectatorJoinMessage spectatorJoin)
                    HandleSpectatorJoin(peerId, spectatorJoin);
                else if (firstMsg is ReconnectRequestMessage reconnectReq)
                    HandleReconnectRequest(peerId, reconnectReq);
                else
                {
                    _logger?.KWarning($"[KlothoNetworkService] Malformed/unknown first message — peerId={peerId} disconnected");
                    _transport.DisconnectPeer(peerId);
                }
                return;
            }

            if (IsHost && _maxPeerMessageBytes > 0 && length > _maxPeerMessageBytes)
            {
                if (_guardDisconnectedPeers.Contains(peerId))
                    return;
                _logger?.KWarning($"[KlothoNetworkService][HandleDataReceived] Oversized {(NetworkMessageType)data[0]} from peerId={peerId}: {length}B > {_maxPeerMessageBytes}B (MaxPeerMessageBytes) — disconnect; further commands from this peer are ignored until it is gone");
                GuardDisconnect(peerId);
                return;
            }

            var message = _messageSerializer.Deserialize(data, length);
            if (message == null)
            {
                _logger?.KWarning($"[KlothoNetworkService] Malformed payload from peerId={peerId} — disconnect");
                _transport.DisconnectPeer(peerId);
                return;
            }

            // Spectator peers: FullStateRequest is served here, not on the player path, under the same per-peer
            // cooldown. A spectator asks once, when it is accepted; a request inside the cooldown is dropped.
            if (message is FullStateRequestMessage spectatorFullReq)
            {
                for (int i = 0; i < _spectators.Count; i++)
                {
                    if (_spectators[i].PeerId == peerId)
                    {
                        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (_lastResyncResponseTime.TryGetValue(peerId, out long lastMs)
                            && nowMs - lastMs < ResyncPolicy.RESYNC_RESPONSE_COOLDOWN_MS)
                            return;
                        _lastResyncResponseTime[peerId] = nowMs;
                        OnFullStateRequested?.Invoke(peerId, spectatorFullReq.RequestTick);
                        return;
                    }
                }
            }

            // The host applies what it sends itself directly, not through this switch, so a host-to-guest type
            // arriving here came from a guest. Dropped, and the guest stays connected.
            if (IsHost && IsHostToGuestOnly(message.MessageTypeId))
            {
                if (CountInboundDrop(peerId))
                    _logger?.KWarning($"[KlothoNetworkService][HandleDataReceived] Dropped {message.MessageTypeId} from peerId={peerId} — only a host sends it; further drops from this peer are counted, not logged");
                return;
            }

            switch (message)
            {
                case CommandMessage cmdMsg:
                    HandleCommandMessage(cmdMsg, peerId);
                    break;

                case ReliableCommandSubmitMessage submitMsg:
                    HandleReliableCommandSubmit(submitMsg, peerId);
                    break;

                case SyncHashMessage hashMsg:
                    HandleSyncHashMessage(hashMsg, peerId);
                    break;

                case ResyncFailureReportMessage resyncFailMsg:
                    HandleResyncFailureReportMessage(resyncFailMsg, peerId);
                    break;

                case CatchupCompleteMessage catchupCompleteMsg:
                    HandleCatchupCompleteMessage(catchupCompleteMsg, peerId);
                    break;

                case MatchAbortMessage matchAbortMsg:
                    HandleMatchAbortMessage(matchAbortMsg);
                    break;

                case GameStartMessage startMsg:
                    // Only the host starts a match: it applies its own GameStart directly in StartGame, so one
                    // arriving over the wire at the host came from a guest and would rewrite the host's session
                    // config and roster. Ignored here, as HandleMatchAbortMessage and HandleFullStateResponse
                    // ignore theirs.
                    if (!IsHost)
                        HandleGameStartMessage(startMsg);
                    break;

                case PlayerConfigMessage playerConfigMsg:
                    HandlePlayerConfigMessage(playerConfigMsg, peerId); // pass the sender peer for id binding
                    break;

                case PlayerReadyMessage readyMsg:
                    HandlePlayerReadyMessage(readyMsg, peerId);
                    break;

                case PingMessage pingMsg:
                    HandlePingMessage(peerId, pingMsg);
                    break;

                case PongMessage pongMsg:
                    HandlePongMessage(peerId, pongMsg);
                    break;

                case SyncRequestMessage syncReqMsg:
                    HandleSyncRequest(peerId, syncReqMsg);
                    break;

                case SyncReplyMessage syncRepMsg:
                    HandleSyncReply(peerId, syncRepMsg);
                    break;

                case SyncCompleteMessage syncCompMsg:
                    HandleSyncComplete(peerId, syncCompMsg);
                    break;

                case FullStateRequestMessage fullReqMsg:
                    HandleFullStateRequest(peerId, fullReqMsg);
                    break;

                case FullStateResponseMessage fullResMsg:
                    HandleFullStateResponse(fullResMsg);
                    break;

                case ReconnectAcceptMessage reconnectAcceptMsg:
                    HandleReconnectAccept(reconnectAcceptMsg);
                    break;

                case ReconnectRejectMessage reconnectRejectMsg:
                    HandleReconnectReject(reconnectRejectMsg);
                    break;

                case LateJoinAcceptMessage lateJoinAcceptMsg:
                    HandleLateJoinAccept(lateJoinAcceptMsg);
                    break;

                case LateJoinNotificationMessage lateJoinNotification:
                    HandleLateJoinNotification(lateJoinNotification);
                    break;

                case PlayerStateNotificationMessage playerStateMsg:
                    HandlePlayerStateNotification(playerStateMsg);
                    break;

                case PlayerJoinNotificationMessage joinNotification:
                    HandlePlayerJoinNotification(joinNotification);
                    break;

                case PlayerLeaveNotificationMessage leaveNotification:
                    HandlePlayerLeaveNotification(leaveNotification);
                    break;

                case SpectatorInputMessage catchupMsg:
                    HandleCatchupInputMessage(catchupMsg);
                    break;

                case RecommendedExtraDelayUpdateMessage extraDelayMsg:
                    HandleRecommendedExtraDelayUpdate(extraDelayMsg);
                    break;

                case ReactiveExtraDelayReportMessage reactiveReport:
                    HandleReactiveExtraDelayReport(peerId, reactiveReport);
                    break;

                case DesyncProbeRequestMessage probeReq:
                    HandleDesyncProbeRequest(peerId, probeReq);
                    break;

                case DesyncProbeResponseMessage probeRes:
                    HandleDesyncProbeResponse(peerId, probeRes);
                    break;
            }
        }

        // Guest reports its effective extra-delay to the host so the host folds
        // the locally-observed reactive correction (rollback-burst) into the broadcast baseline. Host is
        // excluded (no reactive). Star topology: BroadcastMessagePooled from a guest reaches only peerId 0
        // (the host). Changes are sparse (escalate cooldown / decay dwell) — dedupe on unchanged value.
        private int _lastReportedEffective = -1;
        private void HandleEngineExtraDelayChanged(int effective)
        {
            if (IsHost) return;
            if (effective == _lastReportedEffective) return;
            _lastReportedEffective = effective;
            _reactiveExtraDelayCache.EffectiveExtraDelay = effective;
            BroadcastMessagePooled(_reactiveExtraDelayCache, DeliveryMethod.ReliableOrdered);
            _logger?.KInformation($"[Metrics][ReactiveReport] {{\"role\":\"p2p-guest\",\"dir\":\"send\",\"effective\":{effective}}}");
        }

        // Guest reports its effective extra-delay; the host folds it into the
        // per-peer target baseline and re-evaluates the max-over-peers broadcast. Host-only.
        private void HandleReactiveExtraDelayReport(int peerId, ReactiveExtraDelayReportMessage msg)
        {
            if (!IsHost) return;
            int reported = msg.EffectiveExtraDelay < 0 ? 0 : msg.EffectiveExtraDelay;
            int tick = _engine != null ? _engine.CurrentTick : 0;
            int before = _reportRaises.TryGetValue(peerId, out var used) ? used.Value : 0;
            _reportedEffective[peerId] = reported;
            int after = TakeReportedEffective(peerId, reported, tick);
            if (after != before)
                _logger?.KInformation($"[Metrics][ReactiveReport] {{\"role\":\"p2p-host\",\"dir\":\"absorb\",\"peerId\":{peerId},\"reportedEffective\":{after}}}");
            if (_peerToPlayer.TryGetValue(peerId, out int playerId))
                MaybePushExtraDelayUpdate(playerId, peerId);
        }

        // ── Gameplay messages ────────────────────

        private void HandleCommandMessage(CommandMessage msg, int fromPeerId = -1)
        {
            // A guest a guard has disconnected is ignored until its disconnect arrives (GuardDisconnect).
            if (IsHost && fromPeerId != -1 && _guardDisconnectedPeers.Contains(fromPeerId))
                return;
            // Nor is a command a guest's game sends while its request to reconnect waits: the peer has no player yet.
            if (IsHost && fromPeerId != -1 && IsReconnectRequestHeld(fromPeerId))
                return;

            var cmdSpan = msg.CommandDataSpan;
            if (cmdSpan.Length < 4)
            {
                if (IsHost && fromPeerId != -1)
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Command data too short from peerId={fromPeerId}: length={cmdSpan.Length}, playerId={msg.PlayerId}, tick={msg.Tick} — disconnect; further commands from this peer are ignored until it is gone");
                    GuardDisconnect(fromPeerId);
                }
                else
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Command data too short: length={cmdSpan.Length}, playerId={msg.PlayerId}, tick={msg.Tick}");
                return;
            }

            // Decode before anything else so a malformed payload is neither relayed nor executed.
            // The authority disconnects a sender whose payload yields no command (too short, a throw,
            // or an unknown type), as it does for any malformed message; a guest only logs.
            var reader = new SpanReader(cmdSpan);
            if (!_commandFactory.TryDeserializeCommandRaw(ref reader, out var command, out var error))
            {
                if (IsHost && fromPeerId != -1)
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Malformed command payload from peerId={fromPeerId} (dataLen={cmdSpan.Length}): {error.GetType().Name}: {error.Message} — disconnect; further commands from this peer are ignored until it is gone");
                    GuardDisconnect(fromPeerId);
                }
                else
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Malformed command payload from peerId={fromPeerId} (dataLen={cmdSpan.Length}): {error.GetType().Name}: {error.Message}");
                return;
            }

            // Guest >> Host >> other guests
            bool pastRollbackWindow = false;
            if (IsHost && fromPeerId != -1)
            {
                if (command == null)
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Malformed command payload from peerId={fromPeerId}: unknown command type {System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(cmdSpan)} — disconnect; further commands from this peer are ignored until it is gone");
                    GuardDisconnect(fromPeerId);
                    return;
                }

                // The host's peer↔player binding is authoritative. A guest sends only its own player's
                // commands, with the header copied from the command (SendCommand), so a sender without a
                // binding, a header naming another player, or a payload that disagrees with its header is
                // forged. The relay forwards the payload bytes as received, so the command cannot be
                // corrected here — the sender is disconnected, as for a malformed payload.
                if (!_peerToPlayer.TryGetValue(fromPeerId, out int senderPlayerId)
                    || msg.PlayerId != senderPlayerId
                    || (command != null && (command.PlayerId != msg.PlayerId || command.Tick != msg.Tick)))
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Command not from the player it names: peerId={fromPeerId}, header=(tick={msg.Tick}, playerId={msg.PlayerId}), payload=(tick={(command != null ? command.Tick : -1)}, playerId={(command != null ? command.PlayerId : -1)}) — disconnect; further commands from this peer are ignored until it is gone");
                    if (command != null) CommandPool.Return(command);
                    GuardDisconnect(fromPeerId);
                    return;
                }

                // A framework system command (PlayerJoin) is authored by the host only, so one from a guest is
                // forged. A ghost join would put a player whose input never comes into every roster and stall
                // every node's verified chain. A reliable command is a system command a guest does send.
                if (command is ISystemCommand && !(command is IReliableCommand))
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Authority-only command from peerId={fromPeerId}: {command.GetType().Name} — disconnect; further commands from this peer are ignored until it is gone");
                    CommandPool.Return(command);
                    GuardDisconnect(fromPeerId);
                    return;
                }

                // A command further ahead than an honest guest can be is neither stored nor relayed. The guest
                // stays connected: a host that stops updating lets an honest guest's commands get that far.
                if (IsPastFutureCommandWindow(msg.Tick))
                {
                    _droppedFutureCommandCount++;
                    if (_futureCommandWarnedPeers.Add(fromPeerId))
                        _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Dropped (future tick): tick={msg.Tick}, hostTick={_engine.CurrentTick}, peerId={fromPeerId}, playerId={msg.PlayerId} — past the future window; further drops from this peer are counted, not logged");
                    CommandPool.Return(command);
                    return;
                }

                // A reliable command at or below the sender's high-water sequence is one every buffer that has
                // seen the original drops, so it is neither stored nor relayed: a peer that joined late has no
                // high-water for the sender and would run it alone. An honest retry lands here, so the guest
                // stays connected and nothing is logged.
                if (command is IReliableCommand duplicateCandidate && _engine is KlothoEngine dedupEngine
                    && dedupEngine.IsReliableDuplicate(msg.PlayerId, duplicateCandidate.SequenceNumber))
                {
                    _droppedDuplicateReliableCount++;
                    CommandPool.Return(command);
                    return;
                }

                // A guest's command ticks never decrease, so a reliable command below the highest tick the host has
                // had from that guest is forged: it would make every peer roll back. It is neither stored nor relayed,
                // and the guest stays connected, as for the future window.
                if (_maxCommandTickByPeer.TryGetValue(fromPeerId, out int maxCommandTick))
                {
                    if (command is IReliableCommand && msg.Tick < maxCommandTick)
                    {
                        _droppedPastReliableCount++;
                        if (_pastReliableWarnedPeers.Add(fromPeerId))
                            _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Dropped (past reliable): tick={msg.Tick}, maxTick={maxCommandTick}, peerId={fromPeerId}, playerId={msg.PlayerId} — below a tick this guest already sent; further drops from this peer are counted, not logged");
                        CommandPool.Return(command);
                        return;
                    }
                    if (msg.Tick > maxCommandTick)
                        _maxCommandTickByPeer[fromPeerId] = msg.Tick;
                }
                else
                    _maxCommandTickByPeer[fromPeerId] = msg.Tick;

                // A reliable command that cannot run at its tick any more runs at a later one, on every peer, its guest
                // included. That tick is never more than MaxRollbackTicks past the one the host's own would go to: a guest
                // whose commands fill that many ticks sends past the cap.
                int movedTick = 0;
                bool moved = command is IReliableCommand && command is CommandBase && _engine is KlothoEngine movingEngine
                    && MovesReliableCommand(movingEngine, command, msg.PlayerId, msg.Tick, out movedTick);

                // Reliable commands are kept by sequence number, not by slot, so each one a guest sends for a
                // tick is held and relayed. An honest guest sends one per IssueOnce call.
                if (command is IReliableCommand && _engine is KlothoEngine reliableEngine
                    && (moved ? movedTick > reliableEngine.NextOwnSystemCommandTick + _simConfig.MaxRollbackTicks
                        : reliableEngine.CountSystemCommands(msg.Tick, msg.PlayerId) >= _maxReliableCommandsPerTick))
                {
                    _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] Too many reliable commands for tick={msg.Tick} from peerId={fromPeerId} (limit {_maxReliableCommandsPerTick}) — disconnect; further commands from this peer are ignored until it is gone");
                    CommandPool.Return(command);
                    GuardDisconnect(fromPeerId);
                    return;
                }

                if (moved)
                {
                    _movedReliableCount++;
                    _movedReliableTickByPlayer[msg.PlayerId] = movedTick;
                    NoteCommandHeard(command.PlayerId);
                    OnRealCommandReceivedDuringPresumedDrop(command);
                    ((CommandBase)command).Tick = movedTick;
                    SendHostDecision(command, -1);
                    OnCommandReceived?.Invoke(command);
                    return;
                }

                // A guest the host has served a full state goes on from the served tick, and until its CatchupComplete
                // arrives its commands for an earlier one were sent before it took that state. One that took the place
                // of the empty command the host holds there would leave the state served behind the host's own. The host
                // still hears from the guest.
                if (!(command is ISystemCommand) && _lateJoinCatchups.TryGetValue(fromPeerId, out var servedCatchup)
                    && !servedCatchup.CompletionReceived && msg.Tick < servedCatchup.ServedTick)
                {
                    NoteCommandHeard(command.PlayerId);
                    CommandPool.Return(command);
                    return;
                }

                // If the (tick, playerId) slot is sealed locally (host has already filled with
                // an empty placeholder and chain advanced past it), suppress relay so other peers
                // keep the same empty placeholder. Without this guard, a late real packet from
                // the source peer reaches guests un-sealed and overwrites their empty → host vs
                // guest InputBuffer divergence (silent desync, no fallback at this stage).
                bool isSealedHere = _engine != null && _engine.IsCommandSealed(msg.Tick, msg.PlayerId);
                if (isSealedHere)
                {
                    _relaySealDropCount++;
                    AnswerRefusedCommand(command, fromPeerId);
                    if (command != null) CommandPool.Return(command);
                    return;
                }
                // A command that reaches the host MaxRollbackTicks or more behind its current tick is neither stored nor
                // relayed: its rollback would run on the next tick, past the rollback window, and leave the host on what
                // it ran there while a peer that took the command runs that command. A tick above the verified tick the
                // host holds no command of the player at is confirmed with the prediction the host ran there
                // (ConfirmRanPredictionAt). At or below the verified tick such a slot was dropped by the cleanup or settled
                // by a reset, and is not confirmed again. The command still counts as heard from the player below.
                pastRollbackWindow = !(command is ISystemCommand) && _engine != null
                    && msg.Tick <= _engine.CurrentTick - _simConfig.MaxRollbackTicks;
                if (pastRollbackWindow && msg.Tick > _engine.LastVerifiedTick && !_engine.HasCommand(msg.Tick, msg.PlayerId)
                    && msg.Tick >= JoinTickOf(msg.PlayerId))
                    ConfirmRanPredictionAt(msg.PlayerId, msg.Tick);
                // A command for a slot where the host holds another command of that player is dropped when stored
                // (keep-first) and is not relayed either: a peer that missed the held one, away while it went out,
                // would take this one and run another command than every other peer. One with the same content is
                // relayed — to such a peer it can be the only copy until the catch-up brings the tick.
                bool holdsOtherCommand = !(command is ISystemCommand) && _engine is KlothoEngine heldEngine
                    && heldEngine.HoldsOtherCommandThan(command);
                if (!holdsOtherCommand && !pastRollbackWindow)
                    RelayMessage(msg, fromPeerId, DeliveryMethod.ReliableOrdered);
                else
                    AnswerRefusedCommand(command, fromPeerId);
            }

            // DO NOT remove _lateJoinCatchups on first command receipt. Guest's first command
            // (Spawn at JoinTick) arrives within ~ms, well before guest has caught up via input
            // batches. Removal is now done in HandleFrameVerifiedForCatchup once
            // info.LastSentTick >= info.CatchupEndTick — i.e., once host has actually delivered enough
            // input for guest to self-sustain.

            // Our own command received via the network has already been processed locally — avoid duplicates. One the host
            // decided on differs from it.
            if (fromPeerId != -1 && msg.PlayerId == LocalPlayerId)
            {
                if (!IsHost && command != null && (msg.TimingFlags & TIMING_FLAG_HOST_DECIDED) != 0 && _engine is KlothoEngine ownEngine)
                    ownEngine.TakeHostDecision(command);
                else if (command != null)
                    CommandPool.Return(command);
                return;
            }

            if (command == null)
            {
                _logger?.KWarning($"[KlothoNetworkService][HandleCommandMessage] DeserializeCommandRaw returned null (dataLen={cmdSpan.Length})");
                return;
            }

            // Quorum-miss watchdog false-positive: real input arrived for a player that was
            // presumed-dropped → remove from pool + rollback to restore real command path.
            // Network arrivals only — the watchdog's own activation fill echoes back here
            // synchronously (SendCommand self-dispatch, fromPeerId == -1) with PlayerId=X, and
            // the echo at the chain-stop tick lands exactly on the dynamic stall tick — the
            // presumed-drop would self-release in the very call stack that armed it. Path B's
            // per-tick fill echo matches the stall tick too, so every fill source must be
            // excluded here.
            if (fromPeerId != -1)
            {
                if (IsHost && (msg.TimingFlags & TIMING_FLAG_PROXY) == 0)
                {
                    NoteCommandHeard(command.PlayerId);
                }
                OnRealCommandReceivedDuringPresumedDrop(command);
            }

            if (pastRollbackWindow)
            {
                CommandPool.Return(command);
                return;
            }

            OnCommandReceived?.Invoke(command);

            // Frame advantage is remote timing info — local echoes (SendCommand self-dispatch,
            // fromPeerId == -1) must not feed this machine's tick into the remote-tick median.
            // Guarding on PlayerId is NOT equivalent: host proxy-fills (Reconnect/Catchup) echo
            // with another player's PlayerId but our own SenderTick.
            // A proxy-timing broadcast (host filling for a disconnected/catching-up
            // player) carries the SENDING machine's tick/advantage, not the slot owner's — skip
            // the vote so it does not pollute _remoteTicks[that player] (wire-side bias source).
            if (fromPeerId != -1 && (msg.TimingFlags & TIMING_FLAG_PROXY) == 0)
                OnFrameAdvantageReceived?.Invoke(msg.PlayerId, msg.SenderTick, msg.SenderAdvantage);
        }

        private void HandleSyncHashMessage(SyncHashMessage msg, int peerId)
        {
            // The host keeps a guest's hash only for the sender's own player, and none for a tick past the future
            // window: an honest guest hashes verified ticks, which are well inside it.
            if (IsHost)
            {
                if (!_peerToPlayer.TryGetValue(peerId, out int senderPlayerId) || msg.PlayerId != senderPlayerId)
                {
                    if (CountInboundDrop(peerId))
                        _logger?.KWarning($"[KlothoNetworkService][HandleSyncHashMessage] Dropped SyncHash naming playerId={msg.PlayerId} from peerId={peerId} — not the sender's player; further drops from this peer are counted, not logged");
                    return;
                }
                if (IsPastFutureCommandWindow(msg.Tick))
                {
                    if (CountInboundDrop(peerId))
                        _logger?.KWarning($"[KlothoNetworkService][HandleSyncHashMessage] Dropped SyncHash for tick={msg.Tick}, hostTick={_engine.CurrentTick}, peerId={peerId} — past the future window; further drops from this peer are counted, not logged");
                    return;
                }
            }

            // The last corrective reset or resync settled this tick, and the hash may be from before it.
            if (msg.Tick <= _ignoreRemoteSyncHashesThroughTick)
                return;

            // The host served this player a full state for a later tick, and the hash is from before it.
            if (_syncHashFloorByPlayer.TryGetValue(msg.PlayerId, out int floorTick) && msg.Tick < floorTick)
                return;

            _syncHashes[(msg.Tick, msg.PlayerId)] = (msg.Hash, msg.CommandHash);

            // Compare when the local hash for this tick has already been computed;
            // otherwise SendSyncHash performs the comparison once it is (deferred send path).
            if (_syncHashes.TryGetValue((msg.Tick, LocalPlayerId), out var local))
                CompareAndReportSyncHash(msg.Tick, msg.PlayerId, local, (msg.Hash, msg.CommandHash));
        }

        /// <summary>
        /// Single comparison point for local vs remote sync hashes. Always fires OnSyncHashCompared — the
        /// engine promotes its last-matched sync anchor on matched comparisons (event-based promotion, no
        /// grace window) and vetoes the tick on a mismatch. A mismatch is not reported yet: it is held for
        /// <see cref="SyncHashMismatchConfirmTicks"/> ticks, then reported through OnDesyncDetected only if
        /// the two hashes stored for its tick still differ (<see cref="ReportHeldSyncHashMismatches"/>). Each
        /// later comparison of that tick that differs holds it for as many ticks anew.
        /// A rollback across a check tick that was already compared sends that tick's hash again, while
        /// the other side's older hash for it may still be stored or on its way; the newer hash replaces it
        /// within that time.
        /// </summary>
        private void CompareAndReportSyncHash(int tick, int remotePlayerId,
            (long state, long cmd) local, (long state, long cmd) remote)
        {
            bool matched = local.state == remote.state;
            if (!matched)
                HoldSyncHashMismatch(tick, remotePlayerId, local, remote);
            OnSyncHashCompared?.Invoke(tick, remotePlayerId, matched);
        }

        /// <summary>Ticks a sync hash mismatch is held before it is compared again and reported.</summary>
        internal const int SyncHashMismatchConfirmTicks = 16;

        // A mismatch held for a later report: its tick, the remote player, and the tick at which it is compared again.
        private struct HeldSyncHashMismatch
        {
            public int Tick;
            public int RemotePlayerId;
            public int ReportTick;
        }

        // Room for a mismatch with three other peers at every tick held, with a sync check every tick.
        private readonly List<HeldSyncHashMismatch> _heldSyncHashMismatches = new List<HeldSyncHashMismatch>(SyncHashMismatchConfirmTicks * 3);

        private void HoldSyncHashMismatch(int tick, int remotePlayerId,
            (long state, long cmd) local, (long state, long cmd) remote)
        {
            int reportTick = (_engine?.CurrentTick ?? tick) + SyncHashMismatchConfirmTicks;
            for (int i = 0; i < _heldSyncHashMismatches.Count; i++)
            {
                var held = _heldSyncHashMismatches[i];
                if (held.Tick == tick && held.RemotePlayerId == remotePlayerId)
                {
                    // A hash sent again for the tick: a rollback still runs over it, and the other side's may be a step
                    // behind.
                    held.ReportTick = reportTick;
                    _heldSyncHashMismatches[i] = held;
                    return;
                }
            }
            _heldSyncHashMismatches.Add(new HeldSyncHashMismatch { Tick = tick, RemotePlayerId = remotePlayerId, ReportTick = reportTick });
            _logger?.KDebug(
                $"[Desync][Diag] tick={tick} held until tick {reportTick} remotePlayer={remotePlayerId} " +
                $"local.state=0x{local.state:X16} remote.state=0x{remote.state:X16}");
        }

        // Compares again each held mismatch whose report tick has come, and reports it if the two hashes stored for its
        // tick still differ. One whose hash a rollback or a cleanup dropped is dropped: a hash sent again is compared
        // when it arrives.
        private void ReportHeldSyncHashMismatches(int currentTick)
        {
            for (int i = _heldSyncHashMismatches.Count - 1; i >= 0; i--)
            {
                if (i >= _heldSyncHashMismatches.Count)
                    continue; // a report's handlers shortened the list
                var held = _heldSyncHashMismatches[i];
                if (held.ReportTick > currentTick)
                    continue;
                _heldSyncHashMismatches.RemoveAt(i);
                if (_syncHashes.TryGetValue((held.Tick, LocalPlayerId), out var local)
                    && _syncHashes.TryGetValue((held.Tick, held.RemotePlayerId), out var remote)
                    && local.state != remote.state)
                    ReportSyncHashMismatch(held.Tick, held.RemotePlayerId, local, remote);
            }
        }

        // Emits the classification line: differing command digests ⇒ input divergence (engine-side), equal digests ⇒
        // state divergence (game-logic determinism). The classification is diagnostic logging only — it does not alter
        // OnDesyncDetected.
        private void ReportSyncHashMismatch(int tick, int remotePlayerId,
            (long state, long cmd) local, (long state, long cmd) remote)
        {
            string cls = local.cmd != remote.cmd ? "InputDivergence" : "StateDivergence";
            _logger?.KWarning(
                $"[Desync][Diag] tick={tick} class={cls} remotePlayer={remotePlayerId} " +
                $"local.state=0x{local.state:X16} remote.state=0x{remote.state:X16} " +
                $"local.cmd=0x{local.cmd:X16} remote.cmd=0x{remote.cmd:X16}");
            OnDesyncDetected?.Invoke(remotePlayerId, tick, local.state, remote.state);
        }

        private void HandleGameStartMessage(GameStartMessage msg)
        {
            _logger?.KInformation($"[KlothoNetworkService][HandleGameStartMessage] Game start: seed={msg.RandomSeed}, startTime={msg.StartTime}, players={msg.PlayerIds.Count}");

            // Apply server-authoritative SessionConfig fields in place. Engine and NetworkService
            // share the same SessionConfig reference, so mutating the instance propagates to both
            // readers automatically. Match-start one-shot; SessionConfig stays immutable afterward.
            // These are EFFECTIVE values, not the authored ones. Two consequences worth knowing:
            //   • RandomSeed is deliberately absent. The config field is the authored request and
            //     must stay that way — StartGame reads it, so writing the effective seed back would
            //     make the next match on this service repeat this one's seed. Effective seed lives
            //     on this service's RandomSeed property and on Engine.RandomSeed.
            //   • MaxPlayers narrows to the confirmed roster (msg carries _players.Count, not the
            //     authored cap), and OnInitializeWorld spawns that many tick-0 entities — so this
            //     write feeds the state hash. It is NOT a no-op on the host either.
            if (_sessionConfig is SessionConfig cfg)
            {
                cfg.MaxPlayers = msg.MaxPlayers;
                cfg.MinPlayers = msg.MinPlayers;
                cfg.MaxSpectators = msg.MaxSpectators;
                cfg.AllowLateJoin = msg.AllowLateJoin;
                cfg.LateJoinDelayTicks = msg.LateJoinDelayTicks;
                cfg.ReconnectTimeoutMs = msg.ReconnectTimeoutMs;
                cfg.ReconnectMaxRetries = msg.ReconnectMaxRetries;
                cfg.LateJoinDelaySafety = msg.LateJoinDelaySafety;
                cfg.RttSanityMaxMs = msg.RttSanityMaxMs;
                cfg.MinStallAbortTicks = msg.MinStallAbortTicks;
                cfg.CountdownDurationMs = msg.CountdownDurationMs;
                cfg.AbortGraceMs = msg.AbortGraceMs;
                cfg.EndGracePolicy = (EndGracePolicy)msg.EndGracePolicy;
                cfg.EndGraceMs = msg.EndGraceMs;
                cfg.ClientShutdownGraceMs = msg.ClientShutdownGraceMs;
            }

            // Update the player list, preserving each existing DisplayName by PlayerId across the
            // Clear+rebuild. FindPlayerById reads the pre-clear list, so the names are captured before
            // Clear; otherwise the host's own names would be wiped to null at GameStart.
            int prevCount = _players.Count;
            bool prevReady = AllPlayersReady;
            for (int i = 0; i < msg.PlayerIds.Count; i++)
            {
                var existing = FindPlayerById(msg.PlayerIds[i]);
                _gameStartNameCache.Add(existing?.DisplayName);
                _gameStartAccountCache.Add(existing?.Account);  // preserve Account too
                // Preserve host-only OriginalTicket across the rebuild for ALL players
                // incl. host-self — else post-GameStart late-join/reconnect propagates empty tickets
                // and guests can't re-verify. Harmlessly "" when the propagation gate is off.
                _gameStartTicketCache.Add(existing?.OriginalTicket);
                // Preserve each peer's entitlement across the rebuild for every player including the host;
                // otherwise a post-GameStart late-join or reconnect carries an empty entitlement and desyncs.
                _gameStartEntitlementCache.Add(existing?.Entitlement);
            }
            _players.Clear();
            for (int i = 0; i < msg.PlayerIds.Count; i++)
            {
                var player = new PlayerInfo
                {
                    PlayerId = msg.PlayerIds[i],
                    DisplayName = _gameStartNameCache[i] ?? string.Empty,
                    Account = _gameStartAccountCache[i] ?? string.Empty,
                    OriginalTicket = _gameStartTicketCache[i] ?? string.Empty,
                    Entitlement = _gameStartEntitlementCache[i], // null is fine and means no entitlement
                    IsReady = true
                };
                _players.Add(player);
                if (player.Entitlement != null && player.Entitlement.Length > 0)
                    _logger?.KInformation($"[KlothoNetworkService][Entitlement] loaded via GameStartRebuild: playerId={player.PlayerId}, bytes={player.Entitlement.Length}");
            }
            _gameStartNameCache.Clear();
            _gameStartAccountCache.Clear();
            _gameStartTicketCache.Clear();
            _gameStartEntitlementCache.Clear();
            RaisePlayerCountIfChanged(prevCount);
            RaiseAllPlayersReadyIfChanged(prevReady);

            RandomSeed = msg.RandomSeed;
            _gameStartTime = msg.StartTime;
            Phase = SessionPhase.Countdown;
            OnCountdownStarted?.Invoke(msg.StartTime);
        }

        private void HandlePlayerReadyMessage(PlayerReadyMessage msg, int fromPeerId = -1)
        {
            // Security: when the host receives a ready directly from a guest, the ready is that guest's own —
            // bind it to the authenticated sender before anything reads it (fingerprint check, start gate, relay),
            // so a guest cannot ready or un-ready another player. A peer bound to no player (a spectator, a peer
            // still in the handshake) cannot ready anyone. A guest trusts the readies the host relays to it
            // (the host bound them on receipt), and the local SetReady call (-1) is the caller's own.
            // A guest's first ready naming another player in the room is logged as a warning, in every build; the
            // rest stay at Debug — a peer can send this at will.
            if (IsHost && fromPeerId != -1)
            {
                if (!_peerToPlayer.TryGetValue(fromPeerId, out int boundPlayerId))
                {
                    _logger?.KDebug($"[KlothoNetworkService][HandlePlayerReadyMessage] From unbound peer={fromPeerId} dropped");
                    return;
                }
                if (msg.PlayerId != boundPlayerId)
                {
                    if (FindPlayerById(msg.PlayerId) != null && _forgedReadyWarnedPeers.Add(fromPeerId))
                        _logger?.KWarning($"[KlothoNetworkService][HandlePlayerReadyMessage] Claimed playerId={msg.PlayerId}, bound to {boundPlayerId} (peer={fromPeerId}) — further forged readies from this peer are not logged");
                    else
                        _logger?.KDebug($"[KlothoNetworkService][HandlePlayerReadyMessage] Claimed playerId={msg.PlayerId}, bound to {boundPlayerId} (peer={fromPeerId})");
                }
                msg.PlayerId = boundPlayerId;
            }

            bool afterStart = IsHost && fromPeerId != -1 && _gameStarted;
            if (afterStart)
                _logger?.KDebug($"[KlothoNetworkService][HandlePlayerReadyMessage] Player ready after the match started: playerId={msg.PlayerId}, isReady={msg.IsReady}, fromPeerId={fromPeerId}");
            else
                _logger?.KInformation($"[KlothoNetworkService][HandlePlayerReadyMessage] Player ready: playerId={msg.PlayerId}, isReady={msg.IsReady}, fromPeerId={fromPeerId}");

            // Setup check before anything else: a layout difference means the registered component-type
            // set differs, which is state-hash input — these peers cannot share a match. Environment is
            // only comparable before the match runs (runtime rebakes move it), hence the phase gate.
            if (fromPeerId != -1 && !HandleReadySetupFingerprints(msg, fromPeerId))
                return;

            // Once the match has started, a guest's ready changes nothing past the fingerprint check: no player
            // state, no relay, no second StartGame.
            if (afterStart)
                return;

            var player = FindPlayerById(msg.PlayerId);
            if (player != null)
            {
                bool prevReady = AllPlayersReady;
                player.IsReady = msg.IsReady;
                RaiseAllPlayersReadyIfChanged(prevReady);
            }

            // BroadcastMessagePooled → _transport.Broadcast reaches all connected peers, including
            // spectators (so their ready display stays consistent — SpectatorService handles PlayerReadyMessage).
            if (IsHost && fromPeerId != -1)
                BroadcastMessagePooled(msg, DeliveryMethod.Reliable);

            // Host: start the game once every player is ready
            if (IsHost)
                StartGameWhenReady();
        }

        // Receiver for a new player that completed the normal-join (lobby) handshake on the host. Adds it
        // to this guest's player list so the roster stays consistent before StartGame. The host owns its
        // own roster (added in CompletePeerSync), so a host instance rejects this to keep a forged guest
        // notification from slipping past the duplicate guard. A duplicate (reliable retry) is a no-op.
        private void HandlePlayerJoinNotification(PlayerJoinNotificationMessage msg)
        {
            if (IsHost)
                return;

            if (FindPlayerById(msg.PlayerId) != null)
            {
                _logger?.KDebug($"[KlothoNetworkService][HandlePlayerJoinNotification] Duplicate ignored: playerId={msg.PlayerId}");
                return;
            }

            // Use the authority-propagated identity instead of locally fabricating a name.
            // Re-verify the propagated original ticket and adopt the ticket-derived
            // identity (replace host-relayed) before adding — no-op when the gate is off.
            string pjDisplayName = msg.DisplayName ?? string.Empty;
            string pjAccount = msg.Account ?? string.Empty;
            byte[] pjEntitlement = null; // adopted from the re-verified ticket
            ReverifyAndAdoptIdentity(msg.PlayerId, msg.OriginalTicket, ref pjAccount, ref pjDisplayName, ref pjEntitlement);
            var newPlayer = new PlayerInfo
            {
                PlayerId = msg.PlayerId,
                DisplayName = pjDisplayName,
                Account = pjAccount,
                Entitlement = pjEntitlement,
                IsReady = msg.IsReady,
                ConnectionState = (PlayerConnectionState)msg.ConnectionState,
            };
            int prevPlayerCount = _players.Count;
            bool prevAllReady = AllPlayersReady;
            _players.Add(newPlayer);
            RaisePlayerCountIfChanged(prevPlayerCount);
            RaiseAllPlayersReadyIfChanged(prevAllReady);
            if (newPlayer.Entitlement != null && newPlayer.Entitlement.Length > 0)
                _logger?.KInformation($"[KlothoNetworkService][Entitlement] loaded via JoinNotification: playerId={msg.PlayerId}, bytes={newPlayer.Entitlement.Length}");

            OnPlayerJoined?.Invoke(newPlayer);
            _logger?.KInformation($"[KlothoNetworkService][HandlePlayerJoinNotification] Lobby player added: playerId={msg.PlayerId}");
        }

        // Receiver for a player that left during the lobby. Removes it from this guest's player list.
        // The host owns its own roster, so a host instance rejects this. An unknown PlayerId is a no-op.
        private void HandlePlayerLeaveNotification(PlayerLeaveNotificationMessage msg)
        {
            if (IsHost)
                return;

            var player = FindPlayerById(msg.PlayerId);
            if (player == null)
                return;

            int prevPlayerCount = _players.Count;
            bool prevAllReady = AllPlayersReady;
            _players.Remove(player);
            OnPlayerLeft?.Invoke(player);
            RaisePlayerCountIfChanged(prevPlayerCount);
            RaiseAllPlayersReadyIfChanged(prevAllReady);
            _logger?.KInformation($"[KlothoNetworkService][HandlePlayerLeaveNotification] Lobby player removed: playerId={msg.PlayerId}");
        }

        // ── Periodic RTT measurement ──────────────────────

        private void HandlePingMessage(int peerId, PingMessage msg)
        {
            var pong = _pongMessageCache;
            pong.Timestamp = msg.Timestamp;
            pong.Sequence = msg.Sequence;
            using (var serialized = _messageSerializer.SerializePooled(pong))
            {
                _transport.Send(peerId, serialized.Data, serialized.Length, DeliveryMethod.Unreliable);
            }
        }

        private void HandlePongMessage(int peerId, PongMessage msg)
        {
            // A pong counts once, for one of the last pings this peer sent and echoing the nonce that ping carried, and
            // its round trip runs from when that ping went out, not from anything the pong carries.
            int sequence = msg.Sequence;
            int slot = sequence > 0 ? sequence % SENT_PING_SLOTS : 0;
            if (sequence <= 0 || _sentPingSequences[slot] != sequence)
                return;
            if (msg.Timestamp != _sentPingNonces[slot])
                return;
            long rtt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _sentPingTimes[slot];

            if (_peerToPlayer.TryGetValue(peerId, out int playerId))
            {
                if (_lastAnsweredPingSequences.TryGetValue(peerId, out int answered) && sequence <= answered)
                    return;
                _lastAnsweredPingSequences[peerId] = sequence;
                var player = FindPlayerById(playerId);
                if (player != null)
                {
                    player.Ping = (int)rtt;

                    if (Phase == SessionPhase.Playing)
                    {
                        if (!_rttSmoothers.TryGetValue(playerId, out var smoother))
                        {
                            smoother = new PlayerRttSmoother();
                            _rttSmoothers[playerId] = smoother;
                        }
                        smoother.OnSample((int)rtt);
                        MaybePushExtraDelayUpdate(playerId, peerId);
                    }
                }
            }
            else if (!IsHost && peerId == 0)
            {
                if (_lastAnsweredPingSequences.TryGetValue(peerId, out int answered) && sequence <= answered)
                    return;
                _lastAnsweredPingSequences[peerId] = sequence;
                if (Phase == SessionPhase.Playing)
                {
                    if (_hostRttSmoother == null)
                        _hostRttSmoother = new PlayerRttSmoother();
                    _hostRttSmoother.OnSample((int)rtt);
                }
            }
        }

        private void RelayMessage(INetworkMessage message, int excludePeerId, DeliveryMethod deliveryMethod)
        {
            using (var serialized = _messageSerializer.SerializePooled(message))
            {
                foreach (var kvp in _peerToPlayer)
                {
                    if (kvp.Key != excludePeerId)
                        _transport.Send(kvp.Key, serialized.Data, serialized.Length, deliveryMethod);
                }
            }
        }

        private void BroadcastMessagePooled(INetworkMessage message, DeliveryMethod deliveryMethod)
        {
            using (var serialized = _messageSerializer.SerializePooled(message))
            {
                if (IsHost)
                    _transport?.Broadcast(serialized.Data, serialized.Length, deliveryMethod);
                else
                    _transport?.Send(0, serialized.Data, serialized.Length, deliveryMethod);
            }
        }

        // ── Player count accounting helpers ─────────────────────────

        // Phase-branched effective slot count.
        //   Pre-GameStart: _players.Count (slot reuse on leave) + pending handshakes.
        //   Post-GameStart: Math.Max(_assignedPlayerIdCount, _nextPlayerId-1) enforces both
        //     the capacity invariant and the bot-ID invariant — covers sparse distributions
        //     where _nextPlayerId outpaces the slot count after a Pre-GameStart leave.
        //   Host-only (guests do not maintain _gameStarted / _assignedPlayerIdCount).
        private int EffectivePlayerCount
        {
            get
            {
                int pending = CountPendingHandshakes();
                if (!_gameStarted)
                    return _players.Count + pending;

                int occupiedSlots = Math.Max(_assignedPlayerIdCount, _nextPlayerId - 1);
                return occupiedSlots + pending;
            }
        }

        // Pre-GameStart slot reuse — smallest unused PlayerId in [1, upper].
        //   P2P (LocalPlayerId == 0): host occupies slot 0, guests use [1, MaxPlayerCapacity - 1].
        //   Returns -1 only if all slots are full (callers' gate must prevent this; -1 = regression).
        private int FindSmallestUnusedPlayerId()
        {
            int upper = (LocalPlayerId == 0) ? MaxPlayerCapacity - 1 : MaxPlayerCapacity;
            for (int id = 1; id <= upper; id++)
            {
                bool used = false;
                for (int i = 0; i < _players.Count; i++)
                {
                    if (_players[i].PlayerId == id) { used = true; break; }
                }
                if (!used) return id;
            }
            return -1;
        }

        private readonly byte[] _disconnectReasonBuf = new byte[1];

        // Reject a peer by disconnecting with the reason carried on the disconnect packet. The client
        // reads it via the transport's last-disconnect payload alongside the disconnect notification.
        /// <summary>
        /// Ready-path setup comparison. Returns false when the sender must be dropped (and this peer has
        /// the transport control to do it) so the caller stops processing that ready. A guest cannot drop
        /// anyone, so it leaves the match itself — ignoring the mismatch would mean desyncing from tick 0.
        /// </summary>
        private bool HandleReadySetupFingerprints(PlayerReadyMessage msg, int fromPeerId)
        {
            var engine = _engine as KlothoEngine;
            if (engine == null) return true;

            var verdict = engine.CheckReadyFingerprints(
                msg.PlayerId, msg.LayoutFingerprint, msg.EnvironmentFingerprint,
                compareEnvironment: Phase < SessionPhase.Playing);

            if (verdict != ReadyFingerprintVerdict.LayoutMismatch || engine.AllowLayoutMismatch)
                return true;

            if (IsHost)
            {
                DisconnectWithReason(fromPeerId, JoinFailReason.LayoutMismatch.ToWireCode());
                return false;
            }

            engine.AbortMatch(AbortReason.LayoutMismatch);
            return false;
        }

        private void DisconnectWithReason(int peerId, byte reason)
        {
            _disconnectReasonBuf[0] = reason;
            _transport.DisconnectPeer(peerId, _disconnectReasonBuf);
        }

        // Phase-branched slot reservation + reject action capsule.
        //   Pre-GameStart: smallest unused ID (slot reuse).
        //   Post-GameStart: monotonic _nextPlayerId++ (permanent occupation).
        //   On reject: DisconnectWithReason + immediate _peerSyncStates.Remove — the transport disconnect
        //   is async; without explicit removal, the stale entry keeps counting in CountPendingHandshakes.
        //   The reject reason rides the disconnect packet payload; the client maps it to a JoinFailReason.
        private bool TryReservePlayerSlot(int peerId, out int newPlayerId)
        {
            if (!_gameStarted)
            {
                newPlayerId = FindSmallestUnusedPlayerId();
                if (newPlayerId < 0)
                {
                    _logger?.KError($"[KlothoNetworkService] FindSmallestUnusedPlayerId returned -1: peer={peerId}, players={_players.Count}, pending={CountPendingHandshakes()}, max={MaxPlayerCapacity}");
                    DisconnectWithReason(peerId, JoinFailReason.RoomFull.ToWireCode());
                    _peerSyncStates.Remove(peerId);
                    return false;
                }
            }
            else
            {
                if (Math.Max(_assignedPlayerIdCount, _nextPlayerId - 1) >= MaxPlayerCapacity)
                {
                    _logger?.KError($"[KlothoNetworkService] Post-GameStart slot overflow: assigned={_assignedPlayerIdCount}, nextId={_nextPlayerId}, max={MaxPlayerCapacity}, peer={peerId}");
                    DisconnectWithReason(peerId, JoinFailReason.RoomFull.ToWireCode());
                    _peerSyncStates.Remove(peerId);
                    newPlayerId = -1;
                    return false;
                }
                newPlayerId = _nextPlayerId++;
                _assignedPlayerIdCount++;
            }
            return true;
        }

    }
}
