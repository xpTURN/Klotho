using System;

namespace xpTURN.Klotho.Network
{
    /// <summary>
    /// Frame-advantage based clock sync.
    /// </summary>
    public class TimeSyncService : ITimeSyncService
    {
        // ── Constants ──
        public const int FRAME_WINDOW_SIZE = 40;
        public const int MIN_UNIQUE_FRAMES = 10;
        public const int MIN_FRAME_ADVANTAGE = 3;
        public const int MAX_FRAME_ADVANTAGE = 9;
        private const int IDLE_INPUT_WINDOW = 10;
        internal const int HOST_LEAD_WINDOW = 2 * FRAME_WINDOW_SIZE;

        // ── Frame advantage history (ring buffer) ──
        private readonly float[] _localAdvantage = new float[FRAME_WINDOW_SIZE];
        private readonly float[] _remoteAdvantage = new float[FRAME_WINDOW_SIZE];
        private int _head;
        private int _count;

        // ── The host's lead over this peer (ring buffer; a P2P guest's) ──
        private readonly float[] _hostLead = new float[HOST_LEAD_WINDOW];
        private int _hostHead;
        private int _hostCount;

        // ── Idle input detection ──
        private readonly bool[] _recentInputIdle = new bool[IDLE_INPUT_WINDOW];
        private int _inputHead;
        private int _inputCount;

        public float LocalAdvantageMean { get; private set; }
        public float RemoteAdvantageMean { get; private set; }

        public void AdvanceFrame(float localAdvantage, float remoteAdvantage)
        {
            _localAdvantage[_head] = localAdvantage;
            _remoteAdvantage[_head] = remoteAdvantage;
            _head = (_head + 1) % FRAME_WINDOW_SIZE;
            if (_count < FRAME_WINDOW_SIZE)
                _count++;

            LocalAdvantageMean = CalculateMean(_localAdvantage, _count);
            RemoteAdvantageMean = CalculateMean(_remoteAdvantage, _count);
        }

        public void RecordInput(bool isIdle)
        {
            _recentInputIdle[_inputHead] = isIdle;
            _inputHead = (_inputHead + 1) % IDLE_INPUT_WINDOW;
            if (_inputCount < IDLE_INPUT_WINDOW)
                _inputCount++;
        }

        public int RecommendWaitFrames(bool requireIdleInput)
        {
            if (_count < MIN_UNIQUE_FRAMES)
                return 0;

            float advantage = LocalAdvantageMean;
            float radvantage = RemoteAdvantageMean;

            // local is behind or equal → no wait needed
            if (advantage >= radvantage)
                return 0;

            // wait for half of the difference
            float sleep = (radvantage - advantage) / 2.0f;

            // below minimum threshold → ignore
            if (sleep < MIN_FRAME_ADVANTAGE)
                return 0;

            // active input → skip wait (preserve responsiveness)
            if (requireIdleInput && !IsInputIdle())
                return 0;

            // apply maximum cap
            int waitFrames = (int)sleep;
            if (waitFrames > MAX_FRAME_ADVANTAGE)
                waitFrames = MAX_FRAME_ADVANTAGE;

            return waitFrames;
        }

        // Advantage samples in the window (input samples not counted).
        internal int SampleCount => _count;

        // The host's lead over this peer: its samples in the window and the lead the newest FRAME_WINDOW_SIZE of them read,
        // positive when this peer is behind.
        internal int HostSampleCount => _hostCount;
        internal float HostLead { get; private set; }

        internal void AdvanceHostFrame(float hostLead)
        {
            _hostLead[_hostHead] = hostLead;
            _hostHead = (_hostHead + 1) % HOST_LEAD_WINDOW;
            if (_hostCount < HOST_LEAD_WINDOW)
                _hostCount++;

            HostLead = ReadHostLead();
        }

        // A sample of a host's tick held up on its way reads less than the host's lead, never more. So the larger of the
        // mean and the upper median is read: the median passes over up to half of the samples held up, and the mean answers
        // a lead that jumps before half of the samples have it.
        private float ReadHostLead()
        {
            int count = Math.Min(_hostCount, FRAME_WINDOW_SIZE);
            Span<float> sorted = stackalloc float[FRAME_WINDOW_SIZE];
            float sum = 0;
            for (int i = 0; i < count; i++)
            {
                float lead = _hostLead[(_hostHead - 1 - i + HOST_LEAD_WINDOW) % HOST_LEAD_WINDOW];
                sum += lead;
                // Insertion sort (one window of samples).
                int j = i;
                while (j > 0 && sorted[j - 1] > lead)
                {
                    sorted[j] = sorted[j - 1];
                    j--;
                }
                sorted[j] = lead;
            }
            return Math.Max(sum / count, sorted[count / 2]);
        }

        // The most the host leads by in any of the newest `samples` samples: when that says this peer is ahead, every one of
        // them does. False until there are that many.
        internal bool TryGetMostHostLead(int samples, out float lead)
        {
            lead = float.MinValue;
            if (_hostCount < samples)
                return false;
            for (int i = 0; i < samples; i++)
                lead = Math.Max(lead, _hostLead[(_hostHead - 1 - i + HOST_LEAD_WINDOW) % HOST_LEAD_WINDOW]);
            return true;
        }

        private void ResetHostSamples()
        {
            _hostHead = 0;
            _hostCount = 0;
            HostLead = 0;
        }

        // Clears the advantage samples, the host's among them; the input-idle window is kept.
        internal void ResetAdvantageSamples()
        {
            ResetHostSamples();
            ResetExchangedSamples();
        }

        // Clears the samples of the advantages the peers exchange; the host's and the input-idle window are kept.
        internal void ResetExchangedSamples()
        {
            _head = 0;
            _count = 0;
            LocalAdvantageMean = 0;
            RemoteAdvantageMean = 0;

            for (int i = 0; i < FRAME_WINDOW_SIZE; i++)
            {
                _localAdvantage[i] = 0;
                _remoteAdvantage[i] = 0;
            }
        }

        public void Reset()
        {
            ResetHostSamples();
            _head = 0;
            _count = 0;
            _inputHead = 0;
            _inputCount = 0;
            LocalAdvantageMean = 0;
            RemoteAdvantageMean = 0;

            for (int i = 0; i < FRAME_WINDOW_SIZE; i++)
            {
                _localAdvantage[i] = 0;
                _remoteAdvantage[i] = 0;
            }
            for (int i = 0; i < IDLE_INPUT_WINDOW; i++)
                _recentInputIdle[i] = true;
        }

        private bool IsInputIdle()
        {
            if (_inputCount < IDLE_INPUT_WINDOW)
                return true;

            for (int i = 0; i < IDLE_INPUT_WINDOW; i++)
            {
                if (!_recentInputIdle[i])
                    return false;
            }
            return true;
        }

        private static float CalculateMean(float[] buffer, int count)
        {
            if (count == 0) return 0;
            float sum = 0;
            for (int i = 0; i < count; i++)
                sum += buffer[i];
            return sum / count;
        }
    }
}
