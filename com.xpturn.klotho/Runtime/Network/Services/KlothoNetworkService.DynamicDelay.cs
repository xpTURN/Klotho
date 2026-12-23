using System;
using xpTURN.Klotho.Logging;
using System.Collections.Generic;
using xpTURN.Klotho.Core;

namespace xpTURN.Klotho.Network
{
    public partial class KlothoNetworkService
    {
        // ── Mid-match dynamic InputDelay push ─────────────────────

        private readonly Dictionary<int, PlayerRttSmoother> _rttSmoothers = new Dictionary<int, PlayerRttSmoother>();
        // Per-peer target baseline = min(max(rttBased, reportedEffective), clampMax).
        // The broadcast value is the MAX over all peers (P2P uses one common delay = worst-case peer,
        // not the last-measured peer). _reportedEffective absorbs each guest's reactive report.
        private readonly Dictionary<int, int> _peerTargetBaseline = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _reportedEffective = new Dictionary<int, int>();
        // Each guest's report as the push uses it, and the host tick the push took that value at.
        private readonly Dictionary<int, (int Value, int Tick)> _reportRaises = new Dictionary<int, (int Value, int Tick)>();
        // Host ticks a guest's lower report waits after the value the push uses last changed before the push uses it.
        private const int REPORT_DECREASE_HOLD_TICKS = 80;
        // Each guest's decay interval, once it has stepped down, and the host tick of that step (-1 once a raise has
        // answered it). A raise is a report above both the value used and the value last pushed, so a guest echoing a
        // push is not one.
        private readonly Dictionary<int, (int Interval, int DecayTick)> _reportDecays = new Dictionary<int, (int Interval, int DecayTick)>();
        // The first raise within this many host ticks of a step down doubles that guest's decay interval, up to
        // REPORT_DECAY_MAX_FACTOR times ReactiveDeEscalateStableTicks; a later first raise puts it back.
        private const int REPORT_DECAY_BACKOFF_TICKS = 400;
        private const int REPORT_DECAY_MAX_FACTOR = 8;
        // Peers whose extra delay does not cover their round trip — warned of on entry, logged again on leaving.
        private readonly HashSet<int> _extraDelayLimitedPeers = new HashSet<int>();
        // Limit warnings given to each connected peer, up to EXTRA_DELAY_LIMIT_WARNINGS.
        private readonly Dictionary<int, int> _extraDelayLimitWarnings = new Dictionary<int, int>();
        private int _lastBroadcastBaseline = 0;
        private long _lastBroadcastTimeMs = 0;

        private const int EXTRA_DELAY_PUSH_THRESHOLD_UP = 2;
        private const int EXTRA_DELAY_PUSH_THRESHOLD_DOWN = 4;
        private const long MIN_PUSH_INTERVAL_MS = 500;
        private const int EXTRA_DELAY_LIMIT_WARNINGS = 3;

        private void MaybePushExtraDelayUpdate(int playerId, int peerId)
        {
            if (!IsHost) return;
            if (!_rttSmoothers.TryGetValue(playerId, out var smoother)) return;
            if (!smoother.TryGetSmoothedRtt(out int smoothedRtt)) return;

            // Pure compute — no per-sample log emit. Instance wrapper ComputeRecommendedExtraDelay
            // emits [KlothoNetworkService][{tag}] + [Metrics][{tag}] on every call and is reserved
            // for 1-shot seed events (LateJoin/Reconnect/Sync). Mid-match push calls the static
            // calculator directly so only real push events, and the limit edges below, are logged.
            var (rttBased, _, _, raw, clamped) = RecommendedExtraDelayCalculator.Compute(
                smoothedRtt,
                _simConfig.TickIntervalMs,
                _sessionConfig.LateJoinDelaySafety,
                _sessionConfig.RttSanityMaxMs,
                _simConfig.MaxRollbackTicks);

            // A delay short of the round trip — the round trip past RttSanityMaxMs, or the delay cut to half the
            // rollback window — lets a resync leave the peers on different states. Warned of each time it starts;
            // logged once more when the peer is clear of both limits by a tenth, so a round trip hovering at a limit
            // does not log every sample. A connected peer is warned of three times at most, the third warning saying
            // so, and its limit is not logged after that: a link swinging wide of a limit, or a guest forging its
            // pongs, would otherwise log for as long as it stays.
            if (clamped || smoothedRtt > _sessionConfig.RttSanityMaxMs)
            {
                _extraDelayLimitWarnings.TryGetValue(peerId, out int warned);
                if (warned < EXTRA_DELAY_LIMIT_WARNINGS && _extraDelayLimitedPeers.Add(peerId))
                {
                    _extraDelayLimitWarnings[peerId] = ++warned;
                    _logger?.KWarning($"[KlothoNetworkService][DynamicDelay] Extra delay limited: peerId={peerId}, playerId={playerId}, avgRtt={smoothedRtt}ms, RttSanityMaxMs={_sessionConfig.RttSanityMaxMs}, raw={raw}, delay={rttBased}, MaxRollbackTicks={_simConfig.MaxRollbackTicks} — the delay does not cover this peer's round trip and a resync can leave the peers on different states; raise RttSanityMaxMs and MaxRollbackTicks (MaxRollbackTicks >= 2 x (round-trip ticks + LateJoinDelaySafety)){(warned == EXTRA_DELAY_LIMIT_WARNINGS ? "; further limit changes for this peer are not logged until it reconnects" : "")}");
                }
            }
            else if (smoothedRtt <= _sessionConfig.RttSanityMaxMs * 9 / 10
                     && raw <= _simConfig.MaxRollbackTicks / 2 * 9 / 10
                     && _extraDelayLimitedPeers.Remove(peerId))
            {
                if (_extraDelayLimitWarnings.TryGetValue(peerId, out int warned) && warned < EXTRA_DELAY_LIMIT_WARNINGS)
                    _logger?.KInformation($"[KlothoNetworkService][DynamicDelay] Extra delay no longer limited: peerId={peerId}, playerId={playerId}, avgRtt={smoothedRtt}ms, raw={raw}, delay={rttBased}");
            }

            // Absorb this peer's reported reactive correction and record its target baseline.
            int clampMax = _simConfig.MaxRollbackTicks / 2;
            int tick = _engine != null ? _engine.CurrentTick : 0;
            // A report no raise has renewed for its decay interval steps down by ReactiveStep, so a value the guests
            // report back after a push does not hold the common delay up for the rest of the match. The interval is
            // ReactiveDeEscalateStableTicks host ticks, longer for a guest whose raises keep following its steps down.
            int decayInterval = ReportDecayInterval(peerId);
            if (_reportRaises.TryGetValue(peerId, out var used) && used.Value > 0
                && tick - used.Tick >= decayInterval)
            {
                _reportRaises[peerId] = (System.Math.Max(0, used.Value - _simConfig.ReactiveStep), tick);
                _reportDecays[peerId] = (decayInterval, tick);
            }
            int reported = HeldReportedEffective(peerId, tick);
            _peerTargetBaseline[peerId] = System.Math.Min(System.Math.Max(rttBased, reported), clampMax);

            // Broadcast the MAX over all peers — a low-RTT peer must not drag the common delay down.
            int aggregate = 0;
            foreach (var kv in _peerTargetBaseline)
                if (kv.Value > aggregate) aggregate = kv.Value;

            int diff = aggregate - _lastBroadcastBaseline;
            int absDiff = diff >= 0 ? diff : -diff;
            int threshold = (diff > 0) ? EXTRA_DELAY_PUSH_THRESHOLD_UP : EXTRA_DELAY_PUSH_THRESHOLD_DOWN;
            if (absDiff < threshold) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastBroadcastTimeMs < MIN_PUSH_INTERVAL_MS) return;

            string reason = diff > 0 ? "threshold_up" : "threshold_down";
            PushExtraDelayUpdate(peerId, playerId, aggregate, smoothedRtt, _lastBroadcastBaseline, reason);
            _lastBroadcastBaseline = aggregate;
            _lastBroadcastTimeMs = now;
        }

        private int ReportDecayInterval(int peerId)
            => _reportDecays.TryGetValue(peerId, out var decay) ? decay.Interval : _simConfig.ReactiveDeEscalateStableTicks;

        // The report the push uses for a guest, on its report: a report at or above the value used at once, a lower one
        // only once REPORT_DECREASE_HOLD_TICKS host ticks have passed since that value changed. So the value falls at most
        // once in that many ticks, however the guest's reports swing. The first raise after a step down — a report above
        // the value last pushed as well — sets the guest's next decay interval (REPORT_DECAY_BACKOFF_TICKS).
        private int TakeReportedEffective(int peerId, int reported, int tick)
        {
            bool hasUsed = _reportRaises.TryGetValue(peerId, out var used);
            if (hasUsed && reported > used.Value && reported > _lastBroadcastBaseline
                && _reportDecays.TryGetValue(peerId, out var decay) && decay.DecayTick >= 0)
            {
                int stable = _simConfig.ReactiveDeEscalateStableTicks;
                int interval = tick - decay.DecayTick <= REPORT_DECAY_BACKOFF_TICKS
                    ? System.Math.Min(decay.Interval * 2, stable * REPORT_DECAY_MAX_FACTOR)
                    : stable;
                _reportDecays[peerId] = (interval, -1);
            }
            if (!hasUsed || reported >= used.Value
                || tick - used.Tick >= REPORT_DECREASE_HOLD_TICKS)
            {
                _reportRaises[peerId] = (reported, tick);
                return reported;
            }
            return used.Value;
        }

        // The report the push uses for a guest, at a push: the latest report once it is below the value used and
        // REPORT_DECREASE_HOLD_TICKS host ticks have passed since that value changed. A push moves the value only by
        // that fall, so when pushes run does not move the hold.
        private int HeldReportedEffective(int peerId, int tick)
        {
            int latest = _reportedEffective.TryGetValue(peerId, out int r) ? r : 0;
            if (!_reportRaises.TryGetValue(peerId, out var used))
                return latest;
            if (latest < used.Value && tick - used.Tick >= REPORT_DECREASE_HOLD_TICKS)
            {
                _reportRaises[peerId] = (latest, tick);
                return latest;
            }
            return used.Value;
        }

        private void PushExtraDelayUpdate(int peerId, int playerId, int extraDelay, int avgRttMs, int prevDelay, string reason)
        {
            var msg = _recommendedExtraDelayCache;
            msg.RecommendedExtraDelay = extraDelay;
            msg.AvgRttMs = avgRttMs;
            // Broadcast to all peers and apply locally on the host. Transport.Broadcast does not
            // loop back to the sender, so the host needs the direct handler call to update its
            // own engine — same pattern as StartGame's GameStartMessage path.
            BroadcastMessagePooled(msg, DeliveryMethod.ReliableOrdered);
            HandleRecommendedExtraDelayUpdate(msg);

            _logger?.KDebug(
                $"[KlothoNetworkService][DynamicDelay] Push: targetPlayerId={playerId}, prev={prevDelay}, new={extraDelay}, avgRtt={avgRttMs}ms, reason={reason}");
            _logger?.KInformation(
                $"[Metrics][DynamicDelay] {{\"playerId\":{playerId},\"peerId\":{peerId},\"tag\":\"DynamicDelayPush\",\"avgRtt\":{avgRttMs},\"prevDelay\":{prevDelay},\"newDelay\":{extraDelay},\"reason\":\"{reason}\"}}");
        }

        private void HandleRecommendedExtraDelayUpdate(RecommendedExtraDelayUpdateMessage msg)
        {
            if (_engine == null) return;
            _engine.ApplyExtraDelay(msg.RecommendedExtraDelay, ExtraDelaySource.DynamicPush);
        }
    }
}
