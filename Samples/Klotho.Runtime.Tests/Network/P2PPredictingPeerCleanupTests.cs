using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer peer whose ticks all run on predictions drops old data as one that runs verified ticks does: its input
    /// buffer holds no tick below CurrentTick − MaxRollbackTicks − 10 and its engine no state hash below it, and its network
    /// service holds no sync hash more than 4 × MaxRollbackTicks below that — over a long match too.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class P2PPredictingPeerCleanupTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo CommandsField = typeof(InputBuffer).GetField("_commands", Priv);
        static readonly FieldInfo LocalHashesField = typeof(KlothoEngine).GetField("_localHashes", Priv);
        static readonly FieldInfo SyncHashesField = typeof(KlothoNetworkService).GetField("_syncHashes", Priv);
        static readonly FieldInfo CleanupMarginField = typeof(KlothoEngine).GetField("CLEANUP_MARGIN_TICKS", BindingFlags.NonPublic | BindingFlags.Static);

        const int Warmup = 400;
        const int Frames = 4000;
        const int LongMatchFrames = 20000;
        const int LongMatchSampleFrames = 5000;

        sealed class NullLog : IKLogger
        {
            public bool IsEnabled(KLogLevel level) => false;
            public void Log(KLogLevel level, string message, Exception exception) { }
        }

        KlothoTestHarness _h;
        int _desyncs;
        int _predictedTicks;
        readonly Dictionary<TestPeer, int> _mostVerifiedLag = new Dictionary<TestPeer, int>();

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, CommandsField, LocalHashesField, SyncHashesField, CleanupMarginField })
                Assert.IsNotNull(field, "a reflected field is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            _mostVerifiedLag.Clear();
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static int CleanupMargin => (int)CleanupMarginField.GetRawConstantValue();

        static void Send(KlothoEngine engine, string form, int baseSeq)
        {
            int n = 0;
            engine.OnPreTick += tick =>
            {
                if (form == "oneshot")
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = baseSeq + n++;
                    engine.InputCommand(a);
                }
                else if (form == "const")
                {
                    var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                    c.Seq = baseSeq;
                    engine.InputCommand(c);
                }
            };
        }

        // The host and two guests on `link`-frame links, every peer sending in `form` ("none" sends nothing), a sync
        // check every `syncCheckInterval` ticks.
        void Start(int syncCheckInterval, int link, string form)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(new NullLog());
            _h.WithSimulationConfig(new SimulationConfig { SyncCheckInterval = syncCheckInterval });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
            foreach (var guest in _h.Guests)
                guest.Transport.LinkLatencyFrames = link;
            int seq = 0;
            foreach (var peer in _h.AllPeers)
            {
                Send(peer.Engine, form, ++seq * 100000);
                peer.Engine.OnDesyncDetected += (local, remote) => _desyncs++;
                peer.Engine.OnTickExecutedWithState += (tick, state) => { if (state == FrameState.Predicted) _predictedTicks++; };
                _mostVerifiedLag[peer] = 0;
            }
            for (int i = 0; i < Warmup; i++)
                _h.Tick();
            _desyncs = 0;
            _predictedTicks = 0;
        }

        void Run(int frames)
        {
            for (int f = 0; f < frames; f++)
            {
                _h.Tick();
                foreach (var peer in _h.AllPeers)
                    _mostVerifiedLag[peer] = Math.Max(_mostVerifiedLag[peer], peer.Engine.CurrentTick - peer.Engine.LastVerifiedTick);
            }
        }

        static int OldestBufferedTick(KlothoEngine engine)
        {
            var byTick = (IDictionary)CommandsField.GetValue(InputBufferField.GetValue(engine));
            int oldest = int.MaxValue;
            foreach (int tick in byTick.Keys)
                oldest = Math.Min(oldest, tick);
            return oldest;
        }

        static int CeilDiv(int a, int b) => (a + b - 1) / b;

        // Every peer holds nothing below its cleanup tick, CurrentTick − MaxRollbackTicks − 10 while its verified tick is
        // no further behind (precondition), and its service no sync hash more than 4 × MaxRollbackTicks below it.
        void AssertEveryPeerHoldsNothingBelowItsCleanupTick(string at)
        {
            int players = _h.AllPeers.Count();
            foreach (var peer in _h.AllPeers)
            {
                var engine = peer.Engine;
                var config = engine.SimulationConfig;
                int window = config.MaxRollbackTicks;
                int interval = config.GetEffectiveSyncCheckInterval();
                int cleanupTick = engine.CurrentTick - window - CleanupMargin;
                string name = $"p{peer.LocalPlayerId} {at}";
                Assume.That(_mostVerifiedLag[peer], Is.LessThanOrEqualTo(window + CleanupMargin),
                    $"precondition: {name}'s verified tick stayed within MaxRollbackTicks + {CleanupMargin} of its current tick");

                Assert.GreaterOrEqual(OldestBufferedTick(engine), cleanupTick, $"{name} holds commands below its cleanup tick {cleanupTick}");
                int localHashes = ((ICollection)LocalHashesField.GetValue(engine)).Count;
                Assert.LessOrEqual(localHashes, CeilDiv(window + CleanupMargin + 1, interval), $"{name}'s engine holds {localHashes} state hashes");
                int syncHashes = ((ICollection)SyncHashesField.GetValue(peer.NetworkService)).Count;
                Assert.LessOrEqual(syncHashes, players * CeilDiv(5 * window + CleanupMargin + 1, interval), $"{name}'s service holds {syncHashes} sync hashes");
            }
        }

        // T1 — every peer runs its ticks on predictions on these links, and drops old data all the same.
        [Test]
        public void APeerRunningOnPredictions_HoldsNothingBelowItsCleanupTick(
            [Values(8, 12)] int link,
            [Values("const", "none", "oneshot")] string form)
        {
            Start(syncCheckInterval: 1, link, form);
            int[] verifiedBefore = _h.AllPeers.Select(p => p.Engine.LastVerifiedTick).ToArray();
            Run(Frames);

            Assume.That(_predictedTicks, Is.GreaterThan(Frames), "precondition: the peers ran ticks on predictions");
            int i = 0;
            foreach (var peer in _h.AllPeers)
                Assume.That(peer.Engine.LastVerifiedTick - verifiedBefore[i++], Is.GreaterThan(Frames / 2), $"precondition: p{peer.LocalPlayerId} kept verifying");
            AssertEveryPeerHoldsNothingBelowItsCleanupTick($"after {Frames} frames");
            Assert.AreEqual(0, _desyncs, "desyncs");
        }

        // T1b — a sync check every tick over a long match: what every peer holds stays within the same bounds.
        [Test]
        public void APeerRunningOnPredictions_OverALongMatch_HoldsNothingBelowItsCleanupTick()
        {
            Start(syncCheckInterval: 1, link: 8, "const");
            for (int frames = LongMatchSampleFrames; frames <= LongMatchFrames; frames += LongMatchSampleFrames)
            {
                Run(LongMatchSampleFrames);
                Assume.That(_predictedTicks, Is.GreaterThan(frames), "precondition: the peers ran ticks on predictions");
                AssertEveryPeerHoldsNothingBelowItsCleanupTick($"after {frames} frames");
            }
            Assert.AreEqual(0, _desyncs, "desyncs");
        }
    }
}
