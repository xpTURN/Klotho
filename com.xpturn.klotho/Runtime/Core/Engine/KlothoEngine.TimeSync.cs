using System;
using System.Collections.Generic;
using xpTURN.Klotho.Logging;

using xpTURN.Klotho.Network;

namespace xpTURN.Klotho.Core
{
    public partial class KlothoEngine
    {
        // Time sync
        private TimeSyncService _timeSync;
        private bool _timeSyncEnabled;
        // Per-remote-peer timing sample. remoteAdvantage is the sender's OWN measured
        // frame-advantage at send time (CommandMessage.SenderAdvantage) — used by
        // CalculateRemoteAdvantage to feed the true (exchanged) remote channel instead of a mirror.
        private readonly Dictionary<int, (int remoteTick, int remoteAdvantage, int receivedAtTick)> _remoteTicks =
            new Dictionary<int, (int remoteTick, int remoteAdvantage, int receivedAtTick)>();

        // One-shot throttle budget in SKIPPED-TICK (tick-time) units. A wait
        // recommendation is consumed one skipped tick at a time; once exhausted, at least
        // one tick MUST execute before the throttle can re-engage. Without this the
        // throttle is a permanent latch: its gate inputs (window means, idle window)
        // update only inside tick execution.
        private int _throttleBudget;     // remaining skipped ticks this wait may consume
        private bool _throttleNeedsTick; // budget exhausted — re-engage only after a tick runs

        // Follow window: a P2P guest that applied a full state mid-match (resync, reconnect, corrective reset) restarts
        // at the state's tick while the host has moved on, and the throttle only ever slows a peer down. Within the
        // window the guest runs one tick more per tick interval of time, at most one a frame, for as long as the
        // advantage estimate reads it as behind. The window counts the frames' delta time (before the DEBUG accumulator
        // clamp) in tick intervals, so it lasts as long and runs as fast at any frame rate.
        // Warm-up: the samples first cover a round trip of the time before the jump, so the estimate starts after a
        // full sample window of intervals, from cleared samples. A guest behind with no full state opens the window too
        // (OpenFollowWindowWhenFarBehind).
        private const int FOLLOW_WINDOW_WARMUP_INTERVALS = xpTURN.Klotho.Network.TimeSyncService.FRAME_WINDOW_SIZE;
        private const int FOLLOW_WINDOW_MAX_INTERVALS = 4 * xpTURN.Klotho.Network.TimeSyncService.FRAME_WINDOW_SIZE;
        private const float FOLLOW_WINDOW_MIN_BEHIND = 1f;
        // How far a P2P guest may trail the others' ticks — the median of the ticks their commands were sent at, as the
        // throttle reads them, plus its own link once it has one (TryGetOwnLinkTicks) — before it opens the follow window
        // with no full state: a guest whose loop stood still comes back behind by the time it lost, and while the others
        // press inputs the throttle never makes it up. A shorter lag opens it on the mean of a full sample window, once this
        // guest has its link (TryReadBehindHost). The ticks the commands are for are not compared: each peer adds its own
        // extra delay to them.
        private const int FOLLOW_WINDOW_FAR_BEHIND_TICKS = 20;
        private const int P2P_HOST_PLAYER_ID = 0;
        private bool _followWindowOpen;
        private bool _followWindowWarm;            // the warm-up has passed and cleared the samples
        private float _followWindowElapsedMs;      // time since the window opened
        private float _followWindowTickCreditMs;   // time toward the next extra tick, at most one interval
        private int _followWindowLeft;             // the lag its first round read, less the ticks taken; negative before that
        private int _followWindowQuota;  // extra ticks left in this round

        #region TimeSync

        private void HandleFrameAdvantage(int playerId, int senderTick, int senderAdvantage)
        {
            // Defense-in-depth: _remoteTicks must never contain the local player —
            // a self entry collapses the 2-peer median to our own tick.
            if (playerId == LocalPlayerId) return;
            // Non-roster senders get no timing vote: a timeout-removed peer
            // whose transport survived keeps sending — every cmd would re-insert a fresh
            // entry (NotifyPlayerLeft's removal is one-shot, no disconnected-set membership,
            // staleness defeated by the per-cmd refresh).
            if (!_activePlayerIds.Contains(playerId)) return;
            // Proxy-timing broadcasts are already filtered at the wire layer (KlothoNetworkService
            // skips the invoke when IsProxyTiming is set), so senderAdvantage here is
            // always the slot owner's own measurement.
            _remoteTicks[playerId] = (senderTick, senderAdvantage, CurrentTick);
        }

        // Median tick across live remote peers -> CurrentTick - median = how far LOCAL is ahead.
        private float CalculateLocalAdvantage()
        {
            Span<int> valid = _remoteTicks.Count > 0 ? stackalloc int[_remoteTicks.Count] : default;
            int validCount = CollectLiveRemote(valid, useAdvantage: false);
            if (validCount == 0) return 0;
            return CurrentTick - Median(valid, validCount);
        }

        // Median of the remote peers' OWN measured advantage (received over the
        // wire). Returns false when no live remote advantage is available — the caller then falls
        // back to the legacy mirror (+localAdv). The caller negates this value for the remote
        // channel: a remote that is behind us reports a negative advantage, and the remote channel
        // needs `our - their` = +localAdv, so AdvanceFrame gets -CalculateRemoteAdvantage.
        private bool TryCalculateRemoteAdvantage(out float remoteAdvantage)
        {
            Span<int> valid = _remoteTicks.Count > 0 ? stackalloc int[_remoteTicks.Count] : default;
            int validCount = CollectLiveRemote(valid, useAdvantage: true);
            if (validCount == 0)
            {
                remoteAdvantage = 0;
                return false;
            }
            remoteAdvantage = Median(valid, validCount);
            return true;
        }

        // The number of live remote peers — those CollectLiveRemote collects.
        private int CountLiveRemote()
        {
            Span<int> live = _remoteTicks.Count > 0 ? stackalloc int[_remoteTicks.Count] : default;
            return CollectLiveRemote(live, useAdvantage: false);
        }

        // Collects (sorted, insertion) the remote tick OR advantage of every live remote peer —
        // disconnected peers and stale samples excluded — into `dst`. Returns the count.
        private int CollectLiveRemote(Span<int> dst, bool useAdvantage)
        {
            if (_remoteTicks.Count == 0) return 0;
            int staleThreshold = _simConfig.MaxRollbackTicks;
            int validCount = 0;
            foreach (var kvp in _remoteTicks)
            {
                // Disconnected peers' ticks are frozen. The staleness gate below cannot
                // expire them on its own: a frozen remote throttles CurrentTick, which keeps
                // (CurrentTick - receivedAtTick) under the threshold — a self-reinforcing
                // stall (this surfaced once the local self-entry stopped masking it).
                if (_disconnectedPlayerIds.Contains(kvp.Key))
                    continue;
                var (remoteTick, remoteAdvantage, receivedAtTick) = kvp.Value;
                if (CurrentTick - receivedAtTick > staleThreshold)
                    continue;
                int value = useAdvantage ? remoteAdvantage : remoteTick;
                // Insertion sort (player count is small).
                int i = validCount;
                while (i > 0 && dst[i - 1] > value)
                {
                    dst[i] = dst[i - 1];
                    i--;
                }
                dst[i] = value;
                validCount++;
            }
            return validCount;
        }

        // Even-count median averages the two middle values (no upper-value bias that
        // under-throttled a 3-player match — always an even remote set). Returned as float; only
        // the wire SenderAdvantage rounds, the local window mean keeps the fraction.
        private static float Median(Span<int> sorted, int count)
        {
            if ((count & 1) == 1)
                return sorted[count / 2];
            return (sorted[count / 2 - 1] + sorted[count / 2]) / 2f;
        }

        // Shared advantage sampler: feeds the window with the local advantage and the true
        // (exchanged) remote advantage, falling back to the legacy mirror when no remote sample
        // has arrived yet (gradual, regression-safe transition). A P2P guest also samples how far the host's
        // newest tick is ahead of the tick this frame ends at (TryReadBehindHost).
        private void SampleAdvantageFrame()
        {
            float localAdv = CalculateLocalAdvantage();
            float remoteAdv = TryCalculateRemoteAdvantage(out float r) ? -r : localAdv;
            _timeSync.AdvanceFrame(-localAdv, remoteAdv);
            if (IsP2PGuest() && _remoteTicks.TryGetValue(P2P_HOST_PLAYER_ID, out var host))
                _timeSync.AdvanceHostFrame(host.remoteTick - CurrentTick - (int)(_accumulator / _simConfig.TickIntervalMs));
        }

        private bool IsP2PGuest()
            => _simConfig.Mode == NetworkMode.P2P && _networkService != null && !_networkService.IsHost;

        public void EnableTimeSync()
        {
            _timeSyncEnabled = true;
            _timeSync.Reset();
            _remoteTicks.Clear();
            _throttleBudget = 0;
            _throttleNeedsTick = false;
        }

        public void DisableTimeSync()
        {
            _timeSyncEnabled = false;
        }

        private void OpenFollowWindow()
        {
            if (!_timeSyncEnabled)
                return;
            _followWindowOpen = true;
            _followWindowWarm = false;
            _followWindowElapsedMs = 0f;
            _followWindowTickCreditMs = 0f;
            _followWindowQuota = 0;
            _followWindowLeft = -1;
        }

        // Once per frame, after the follow window's tick: a P2P guest far behind the others opens the window as after a
        // full state (FOLLOW_WINDOW_FAR_BEHIND_TICKS), and one that a full window of samples reads as behind the host by the
        // throttle's least lead opens it past its warm-up, from cleared samples: the warm-up waits out a full state's jump,
        // and here there is none. The window's own estimate then decides how far it follows. With no live remote peer there
        // is no one to be behind, and the link alone does not open it.
        private void OpenFollowWindowWhenFarBehind()
        {
            if (_followWindowOpen || !_timeSyncEnabled || !IsP2PGuest() || State != KlothoState.Running)
                return;
            if (CountLiveRemote() == 0)
                return;
            TryGetOwnLinkTicks(out int link);
            if (-CalculateLocalAdvantage() + link > FOLLOW_WINDOW_FAR_BEHIND_TICKS)
            {
                OpenFollowWindow();
                return;
            }
            if (!TryReadBehindHost(xpTURN.Klotho.Network.TimeSyncService.FRAME_WINDOW_SIZE, out float behind)
                || behind < xpTURN.Klotho.Network.TimeSyncService.MIN_FRAME_ADVANTAGE)
                return;
            OpenFollowWindow();
            _followWindowWarm = true;
            _followWindowElapsedMs = FOLLOW_WINDOW_WARMUP_INTERVALS * _simConfig.TickIntervalMs;
            _timeSync.ResetAdvantageSamples();
        }

        // How far this guest is behind the host: the mean of the host's lead, which reads this guest's link as lead of its
        // own, plus that link. False until the guest has its link and `samples` samples of the host. A guest without its link
        // reads its own commands held up on the way to the host as a lag, so nothing is opened for it here.
        private bool TryReadBehindHost(int samples, out float behind)
        {
            behind = 0f;
            if (_timeSync.HostSampleCount < samples || !TryGetOwnLinkTicks(out int link))
                return false;
            behind = _timeSync.HostLeadMean + link;
            return true;
        }

        // Whether the throttle may slow this peer down. A P2P guest that reads its lag from the host is slowed only for a
        // lead over the host: the others' means read part of its link as lead, and would hold it back while it follows.
        private bool MayThrottle()
            => !IsP2PGuest() || !TryReadBehindHost(xpTURN.Klotho.Network.TimeSyncService.MIN_UNIQUE_FRAMES, out float behind)
                || behind <= -xpTURN.Klotho.Network.TimeSyncService.MIN_FRAME_ADVANTAGE;

        // This guest's one-way link to the host in ticks, once it has a round trip to the host: half that round trip,
        // rounded down, and one more, as a link read short leaves this guest behind and one read long does not.
        // The others' send ticks reach it that much late, so the local channel reads it that much less behind.
        private bool TryGetOwnLinkTicks(out int ticks)
        {
            ticks = 0;
            if (!(_networkService is KlothoNetworkService p2p) || !p2p.TryGetHostRoundTripMs(out int rttMs))
                return false;
            ticks = rttMs / (2 * _simConfig.TickIntervalMs) + 1;
            return true;
        }

        private void CloseFollowWindow()
        {
            _followWindowOpen = false;
            _followWindowQuota = 0;
        }

        // Once per frame, before the accumulator, with the frame's delta time: whether this frame runs one tick more.
        // An extra tick needs a tick interval of time since the last one; that time banks at most one interval, so a
        // frame of several intervals still takes one. A round's quota is half the estimated lag (the estimate trails the
        // lag by a round trip, so a whole one overshoots); each round restarts from cleared samples. A round that reads this
        // peer as ahead by the throttle's least lead closes the window and keeps the samples, for the throttle to slow it in
        // the same frame; one that reads it as no longer behind but less ahead takes nothing and clears the samples for the
        // next; otherwise the window closes at the cap. Behind the host, the rounds of a window together take no more ticks
        // than the lag the first one read: a link that gets faster meanwhile reads long until the next ping.
        private bool TakeFollowWindowTick(float deltaTime)
        {
            if (!_followWindowOpen || deltaTime <= 0f)
                return false;
            float deltaMs = deltaTime * 1000f;
            float interval = _simConfig.TickIntervalMs;
            _followWindowElapsedMs += deltaMs;
            if (!_followWindowWarm)
            {
                if (_followWindowElapsedMs < FOLLOW_WINDOW_WARMUP_INTERVALS * interval)
                    return false;
                _followWindowWarm = true;
                _timeSync.ResetAdvantageSamples();
                if (_followWindowElapsedMs >= FOLLOW_WINDOW_MAX_INTERVALS * interval)
                    CloseFollowWindow();
                return false;
            }
            _followWindowTickCreditMs = Math.Min(_followWindowTickCreditMs + deltaMs, interval);
            if (_followWindowQuota == 0 && _timeSync.SampleCount >= xpTURN.Klotho.Network.TimeSyncService.MIN_UNIQUE_FRAMES)
            {
                // Positive when this peer is behind: behind the host, once this peer has its link. Without the host's samples,
                // with three live remotes or more the exchanged channel's median hides this peer's link, so the local channel
                // plus the link is read; with fewer, or before this peer has its link, the same means the throttle reads.
                bool fromHost = TryReadBehindHost(xpTURN.Klotho.Network.TimeSyncService.MIN_UNIQUE_FRAMES, out float behind);
                if (!fromHost)
                    behind = CountLiveRemote() >= 3 && TryGetOwnLinkTicks(out int link)
                        ? _timeSync.LocalAdvantageMean + link
                        : (_timeSync.LocalAdvantageMean - _timeSync.RemoteAdvantageMean) / 2f;
                if (behind < FOLLOW_WINDOW_MIN_BEHIND)
                {
                    if (behind <= -xpTURN.Klotho.Network.TimeSyncService.MIN_FRAME_ADVANTAGE)
                    {
                        CloseFollowWindow();
                        return false;
                    }
                    _timeSync.ResetAdvantageSamples();
                    return false;
                }
                _followWindowQuota = Math.Max(1, (int)(behind / 2f));
                if (fromHost)
                {
                    if (_followWindowLeft < 0)
                        _followWindowLeft = (int)behind;
                    if (_followWindowLeft == 0)
                    {
                        CloseFollowWindow();
                        return false;
                    }
                    _followWindowQuota = Math.Min(_followWindowQuota, _followWindowLeft);
                }
            }
            if (_followWindowElapsedMs >= FOLLOW_WINDOW_MAX_INTERVALS * interval)
            {
                CloseFollowWindow();
                return false;
            }
            return _followWindowQuota > 0 && _followWindowTickCreditMs >= interval;
        }

        // After the tick loop of a frame that took a tick: `ran` when the loop ran it (a tick the inputs or the prediction
        // window held back spends neither the quota nor the interval of time).
        private void EndFollowWindowTick(bool ran)
        {
            if (!ran || !_followWindowOpen)
                return;
            _followWindowTickCreditMs -= _simConfig.TickIntervalMs;
            _followWindowQuota--;
            if (_followWindowLeft > 0)
                _followWindowLeft--;
            if (_followWindowQuota == 0)
                _timeSync.ResetAdvantageSamples();
        }

        public bool IsTimeSyncEnabled => _timeSyncEnabled;
        public ITimeSyncService TimeSyncService => _timeSync;

        #endregion
    }
}
