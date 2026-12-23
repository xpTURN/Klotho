using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// The common extra delay a peer-to-peer host pushed up for a guest's report — a raise the guest's rollbacks set off,
    /// or the push for a round trip that has since fallen, which every guest reports back — comes down: a report above the
    /// report no new raise has renewed for ReactiveDeEscalateStableTicks host ticks falls by ReactiveStep, and the push takes
    /// the larger of it and the round-trip-based delay, so the common delay steps down to what the round trips need. A new
    /// raise is pushed at once and starts the interval again. The first raise within 400 host ticks of a step down doubles
    /// that guest's next interval, up to eight stable intervals; a first raise later than that puts it back. A raise is a
    /// report above the delay the host last pushed, so a guest reporting back a push raises nothing.
    /// </summary>
    [TestFixture]
    public class P2PCommonDelayComesDownTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo SmoothersField = typeof(KlothoNetworkService).GetField("_rttSmoothers", Priv);
        static readonly FieldInfo LastBroadcastTimeField = typeof(KlothoNetworkService).GetField("_lastBroadcastTimeMs", Priv);
        static readonly FieldInfo LastPingTimeField = typeof(KlothoNetworkService).GetField("_lastPingTime", Priv);
        static readonly FieldInfo PingSequenceField = typeof(KlothoNetworkService).GetField("_pingSequence", Priv);
        static readonly FieldInfo SentPingTimesField = typeof(KlothoNetworkService).GetField("_sentPingTimes", Priv);
        static readonly FieldInfo SentPingNoncesField = typeof(KlothoNetworkService).GetField("_sentPingNonces", Priv);
        static readonly FieldInfo ExtraDelayChangedField = typeof(KlothoEngine).GetField("OnExtraDelayChanged", Priv);
        static readonly FieldInfo ReportDecaysField = typeof(KlothoNetworkService).GetField("_reportDecays", Priv);
        static readonly MethodInfo PushMethod = typeof(KlothoNetworkService).GetMethod("MaybePushExtraDelayUpdate", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly MessageSerializer Serializer = new MessageSerializer();

        const string PushTag = "\"tag\":\"DynamicDelayPush\"";
        const string NewDelayKey = "\"newDelay\":";

        KlothoTestHarness _h;
        LogCapture _log;
        Action<int, int> _push;
        int _stable, _step;

        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        KlothoNetworkService Host => _h.Host.NetworkService;
        int HostTick => _h.Host.Engine.CurrentTick;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { SmoothersField, LastBroadcastTimeField, LastPingTimeField, PingSequenceField, SentPingTimesField,
                         SentPingNoncesField, ExtraDelayChangedField, ReportDecaysField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(PushMethod, "MaybePushExtraDelayUpdate is missing");
            Assert.IsNotNull(HandleDataReceivedMethod, "HandleDataReceived is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
        }

        void Start()
        {
            TestTransport.Reset();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig { MaxRollbackTicks = 50 };
            _stable = config.ReactiveDeEscalateStableTicks;
            _step = config.ReactiveStep;
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { RttSanityMaxMs = 240 });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
            _push = (Action<int, int>)PushMethod.CreateDelegate(typeof(Action<int, int>), Host);
        }

        void Deliver(int fromPeer, NetworkMessageBase msg)
        {
            byte[] data;
            int length;
            using (var serialized = Serializer.SerializePooled(msg))
            {
                length = serialized.Length;
                data = new byte[length];
                Buffer.BlockCopy(serialized.Data, 0, data, 0, length);
            }
            HandleDataReceivedMethod.Invoke(Host, new object[] { fromPeer, data, length });
        }

        // The host sends a ping now, and each guest answers it honestly `ms` after it went out (its nonce echoed).
        void Pongs(long ms)
        {
            LastPingTimeField.SetValue(Host, 0L);
            Host.Update();
            int sequence = (int)PingSequenceField.GetValue(Host);
            var times = (long[])SentPingTimesField.GetValue(Host);
            long nonce = ((long[])SentPingNoncesField.GetValue(Host))[sequence % times.Length];
            long sent = times[sequence % times.Length];
            foreach (var guest in _h.Guests)
            {
                times[sequence % times.Length] = sent - ms;
                LastBroadcastTimeField.SetValue(Host, 0L);
                Deliver(guest.Transport.LocalPeerId, new PongMessage { Timestamp = nonce, Sequence = sequence });
            }
        }

        // A smoother for the guest's player on the host, filled with three 50 ms samples so its pushes run.
        void FillTheSmoother(TestPeer guest)
        {
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < 3; i++)
                smoother.OnSample(50);
            ((Dictionary<int, PlayerRttSmoother>)SmoothersField.GetValue(Host))[guest.LocalPlayerId] = smoother;
        }

        List<int> PushedDelays()
            => _log.Entries.Where(e => e.Message.Contains(PushTag)).Select(e =>
            {
                int from = e.Message.IndexOf(NewDelayKey) + NewDelayKey.Length;
                return int.Parse(e.Message.Substring(from, e.Message.IndexOf(',', from) - from));
            }).ToList();

        void Report(TestPeer guest, int value)
        {
            LastBroadcastTimeField.SetValue(Host, 0L);
            Deliver(guest.Transport.LocalPeerId, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = value });
        }

        void Reevaluate()
        {
            foreach (var guest in _h.Guests)
            {
                LastBroadcastTimeField.SetValue(Host, 0L);
                _push(guest.LocalPlayerId, guest.Transport.LocalPeerId);
            }
        }

        void MuteTheGuestsReports()
        {
            foreach (var guest in _h.Guests)
                ExtraDelayChangedField.SetValue(guest.Engine, null);
        }

        void TickUntil(int hostTick)
        {
            while (HostTick < hostTick)
                _h.Tick();
        }

        // g1 at `value` from host tick `raisedAt`, the guests' reports muted: the host keeps it one host tick short of
        // `interval` and pushes a step down at it.
        void AssertStepsDownAfter(int raisedAt, int interval, int value, string what)
        {
            int pushes = PushedDelays().Count;
            TickUntil(raisedAt + interval - 1);
            Reevaluate();
            Assert.AreEqual(pushes, PushedDelays().Count, $"{what}: pushes one host tick short of {interval}");
            TickUntil(raisedAt + interval);
            Reevaluate();
            Assert.AreEqual(pushes + 1, PushedDelays().Count, $"{what}: pushes at {interval}");
            Assert.AreEqual(value - _step, PushedDelays().Last(), $"{what}: the push at {interval}");
        }

        // The host's pings wait, so no pong evaluates a push between the ticks a test evaluates at.
        void HoldTheHostsPings() => LastPingTimeField.SetValue(Host, long.MaxValue / 4);

        // T6 — g1 reports 12 over a round-trip-based 4 (50 ms), the guests' reports muted: the host keeps 12 one host tick
        // short of the stable interval after the raise, pushes 8 at it and 4 an interval later, and nothing below 4.
        [Test]
        public void ARaiseNoReportRenews_StepsDownOnceAStableInterval_ToTheRoundTripBasedDelay()
        {
            Start();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            FillTheSmoother(G2);
            int pushes = PushedDelays().Count;
            Report(G1, 12);
            int raisedAt = HostTick;
            Assert.AreEqual(new[] { 12 }, PushedDelays().Skip(pushes).ToArray(), "precondition: the raise is pushed at once");

            TickUntil(raisedAt + _stable - 1);
            Reevaluate();
            Assert.AreEqual(new[] { 12 }, PushedDelays().Skip(pushes).ToArray(), "pushes one host tick short of the interval");
            TickUntil(raisedAt + _stable);
            Reevaluate();
            Assert.AreEqual(new[] { 12, 12 - _step }, PushedDelays().Skip(pushes).ToArray(), "pushes at the interval");
            TickUntil(raisedAt + 2 * _stable);
            Reevaluate();
            TickUntil(raisedAt + 4 * _stable);
            Reevaluate();
            Assert.AreEqual(new[] { 12, 12 - _step, 4 }, PushedDelays().Skip(pushes).ToArray(), "pushes down to the round-trip-based delay");
        }

        // T7 — the same raise with the guests reporting: g2 reports the 12 pushed to it, g1 its own. With an evaluation
        // every 20 host ticks the common delay is back at 4 on every peer within three stable intervals.
        [Test]
        public void ARaiseEveryGuestReportsBack_ComesDownOnEveryPeer()
        {
            Start();
            FillTheSmoother(G1);
            FillTheSmoother(G2);
            Report(G1, 12);
            int raisedAt = HostTick;
            _h.Tick();
            _h.Tick();
            Assert.AreEqual(12, G2.Engine.RecommendedExtraDelay, "precondition: g2 runs on the 12 pushed");
            while (HostTick < raisedAt + 3 * _stable)
            {
                TickUntil(HostTick + 20);
                Reevaluate();
            }
            TickUntil(HostTick + 4);
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(4, peer.Engine.RecommendedExtraDelay, $"p{peer.LocalPlayerId}'s extra delay");
        }

        // T8 — honest pongs: both guests at 400 ms push 12; their round trips fall to 50 ms and every guest reports the 12
        // pushed to it. With a pong every 20 host ticks the common delay is back at 4 on every peer within three stable
        // intervals of the fall.
        [Test]
        public void APushForARoundTripThatFell_ComesDownOnEveryPeer()
        {
            Start();
            for (int i = 0; i < 3; i++)
            {
                Pongs(400);
                TickUntil(HostTick + 5);
            }
            Assert.AreEqual(12, _h.Host.Engine.RecommendedExtraDelay, "precondition: 400 ms pushes 12");
            Assert.AreEqual(12, G2.Engine.RecommendedExtraDelay, "precondition: g2 runs on the 12 pushed");
            int fellAt = HostTick;
            while (HostTick < fellAt + 3 * _stable)
            {
                Pongs(50);
                TickUntil(HostTick + 20);
            }
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(4, peer.Engine.RecommendedExtraDelay, $"p{peer.LocalPlayerId}'s extra delay");
        }

        // T9 — a new raise is pushed at once and starts the interval again: g1 reports 12, the host steps down to 8 at the
        // interval, g1 reports 12 ten host ticks later — soon after the step down, so its next interval is two stable
        // intervals — and the host keeps 12 one host tick short of that interval after the report and steps down at it.
        [Test]
        public void ANewRaise_IsPushedAtOnce_AndStartsTheIntervalAgain()
        {
            Start();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            FillTheSmoother(G2);
            int pushes = PushedDelays().Count;
            Report(G1, 12);
            int raisedAt = HostTick;
            TickUntil(raisedAt + _stable);
            Reevaluate();
            Assert.AreEqual(new[] { 12, 12 - _step }, PushedDelays().Skip(pushes).ToArray(), "precondition: a step down at the interval");
            TickUntil(raisedAt + _stable + 10);
            Report(G1, 12);
            int raisedAgainAt = HostTick;
            Assert.AreEqual(new[] { 12, 12 - _step, 12 }, PushedDelays().Skip(pushes).ToArray(), "the new raise is pushed at once");
            TickUntil(raisedAgainAt + 2 * _stable - 1);
            Reevaluate();
            Assert.AreEqual(new[] { 12, 12 - _step, 12 }, PushedDelays().Skip(pushes).ToArray(), "pushes one host tick short of the new interval");
            TickUntil(raisedAgainAt + 2 * _stable);
            Reevaluate();
            Assert.AreEqual(new[] { 12, 12 - _step, 12, 12 - _step }, PushedDelays().Skip(pushes).ToArray(), "pushes at the new interval");
        }

        // T10 — the step down stops at the round-trip-based delay: both guests at 400 ms (12), g1 reports 20; the host
        // pushes 20, steps down to 16 and then to 12, and stays at 12.
        [Test]
        public void TheStepDown_StopsAtTheRoundTripBasedDelay()
        {
            Start();
            MuteTheGuestsReports();
            for (int i = 0; i < 3; i++)
                Pongs(400);
            int pushes = PushedDelays().Count;
            Report(G1, 20);
            int raisedAt = HostTick;
            for (int k = 1; k <= 4; k++)
            {
                TickUntil(raisedAt + k * _stable);
                Pongs(400);
            }
            Assert.AreEqual(new[] { 20, 20 - _step, 12 }, PushedDelays().Skip(pushes).ToArray(), "pushes");
        }

        // T11 — a report the round trip covered goes on stepping down under it: both guests at 400 ms for four stable
        // intervals, every guest reporting the 12 pushed to it, then at 40 ms — the common delay is 4 on every peer within
        // ten host ticks of the fall.
        [Test]
        public void AReportTheRoundTripCovered_StepsDownUnderIt_SoAFallIsPushedAtOnce()
        {
            Start();
            int start = HostTick;
            while (HostTick < start + 4 * _stable)
            {
                Pongs(400);
                TickUntil(HostTick + 20);
            }
            Assert.AreEqual(12, _h.Host.Engine.RecommendedExtraDelay, "precondition: 400 ms holds 12");
            Assert.AreEqual(12, G2.Engine.RecommendedExtraDelay, "precondition: g2 runs on the 12 pushed");
            int fellAt = HostTick;
            while (HostTick < fellAt + 10)
            {
                Pongs(40);
                TickUntil(HostTick + 2);
            }
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(4, peer.Engine.RecommendedExtraDelay, $"p{peer.LocalPlayerId}'s extra delay");
        }

        // T37 — a reactive part a push down leaves reaches the host: g1 reports 12 (its reports muted after) and the host
        // pushes it; g2's reactive part rises by two ReactiveSteps while its report is muted, so the host does not hold it. At
        // the stable interval the host pushes 8; g2 runs on 8 and its reactive part, reports that, and the host pushes it.
        [Test]
        public void AReactivePartAPushDownLeaves_IsReportedAndPushedBack()
        {
            Start();
            ExtraDelayChangedField.SetValue(G1.Engine, null);
            FillTheSmoother(G1);
            FillTheSmoother(G2);
            int pushes = PushedDelays().Count;
            Report(G1, 12);
            int raisedAt = HostTick;
            for (int i = 0; i < 4; i++)
                _h.Tick();
            Assert.AreEqual(12, G2.Engine.RecommendedExtraDelay, "precondition: g2 runs on the 12 pushed");
            var g2Reports = ExtraDelayChangedField.GetValue(G2.Engine);
            ExtraDelayChangedField.SetValue(G2.Engine, null);
            G2.Engine.EscalateExtraDelay(2 * _step, 40);
            ExtraDelayChangedField.SetValue(G2.Engine, g2Reports);
            Assert.AreEqual(12 + 2 * _step, G2.Engine.RecommendedExtraDelay, "precondition: g2's reactive part rises");

            TickUntil(raisedAt + _stable + 10);
            Reevaluate();
            Assert.AreEqual(new[] { 12, 12 - _step }, PushedDelays().Skip(pushes).ToArray(), "precondition: the host steps down");
            for (int i = 0; i < 4; i++)
                _h.Tick();
            Assert.AreEqual(12 + _step, G2.Engine.RecommendedExtraDelay, "precondition: g2 runs on 8 and its reactive part");
            Reevaluate();
            Assert.AreEqual(new[] { 12, 12 - _step, 12 + _step }, PushedDelays().Skip(pushes).ToArray(), "pushes");
        }

        // T42 — the first raise ten host ticks after each step down doubles g1's next interval: 160, 320, 640, 1,280 and
        // 1,280 again, the most; a raise 401 host ticks after a step down puts it back at 160.
        [Test]
        public void ARaiseSoonAfterAStepDown_DoublesTheNextInterval_UpToEightTimes()
        {
            Start();
            HoldTheHostsPings();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            FillTheSmoother(G2);
            Report(G1, 12);
            AssertStepsDownAfter(HostTick, _stable, 12, "the first raise");
            foreach (int factor in new[] { 2, 4, 8, 8 })
            {
                TickUntil(HostTick + 10);
                Report(G1, 12);
                AssertStepsDownAfter(HostTick, factor * _stable, 12, $"a raise soon after a step down ({factor})");
            }
            TickUntil(HostTick + 401);
            Report(G1, 12);
            AssertStepsDownAfter(HostTick, _stable, 12, "a raise long after a step down");
        }

        // T42b — only the first raise after a step down sets the next interval: g1 reports 12 ten host ticks after a step
        // down and 16 ten host ticks after that; the host steps 16 down two stable intervals after the second raise.
        [Test]
        public void OnlyTheFirstRaiseAfterAStepDown_SetsTheNextInterval()
        {
            Start();
            HoldTheHostsPings();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            FillTheSmoother(G2);
            Report(G1, 12);
            AssertStepsDownAfter(HostTick, _stable, 12, "precondition: the first raise");
            TickUntil(HostTick + 10);
            Report(G1, 12);
            TickUntil(HostTick + 10);
            Report(G1, 16);
            AssertStepsDownAfter(HostTick, 2 * _stable, 16, "the second raise");
        }

        // T42c — a guest that leaves takes its decay interval with it.
        [Test]
        public void ALeavingGuest_TakesItsDecayInterval()
        {
            Start();
            HoldTheHostsPings();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            FillTheSmoother(G2);
            Report(G1, 12);
            AssertStepsDownAfter(HostTick, _stable, 12, "precondition: the first raise");
            TickUntil(HostTick + 10);
            Report(G1, 12);
            var decays = (System.Collections.IDictionary)ReportDecaysField.GetValue(Host);
            int id1 = G1.Transport.LocalPeerId;
            Assert.IsTrue(decays.Contains(id1), "precondition: g1's decay interval");
            _h.DisconnectPeer(G1);
            _h.PumpMessages();
            Assert.IsFalse(decays.Contains(id1), "g1's decay interval after it leaves");
        }

        // The host sends a ping now, and g1 and g2 answer it honestly `g1Ms` and `g2Ms` after it went out.
        void PongsEach(long g1Ms, long g2Ms)
        {
            LastPingTimeField.SetValue(Host, 0L);
            Host.Update();
            int sequence = (int)PingSequenceField.GetValue(Host);
            var times = (long[])SentPingTimesField.GetValue(Host);
            long nonce = ((long[])SentPingNoncesField.GetValue(Host))[sequence % times.Length];
            long sent = times[sequence % times.Length];
            for (int i = 0; i < _h.Guests.Count; i++)
            {
                times[sequence % times.Length] = sent - (i == 0 ? g1Ms : g2Ms);
                LastBroadcastTimeField.SetValue(Host, 0L);
                Deliver(_h.Guests[i].Transport.LocalPeerId, new PongMessage { Timestamp = nonce, Sequence = sequence });
            }
        }

        // `ticks` host ticks with a ping every 20, which g1 and g2 answer `g1Ms` and `g2Ms` after it went out.
        void RunPongs(int ticks, long g1Ms, long g2Ms)
        {
            int end = HostTick + ticks;
            while (HostTick < end)
            {
                PongsEach(g1Ms, g2Ms);
                TickUntil(HostTick + 20);
            }
        }

        int Common => _h.Host.Engine.RecommendedExtraDelay;

        int DecayIntervalOf(TestPeer guest)
        {
            var decays = (System.Collections.IDictionary)ReportDecaysField.GetValue(Host);
            int id = guest.Transport.LocalPeerId;
            return decays.Contains(id) ? (((int Interval, int DecayTick))decays[id]).Interval : _stable;
        }

        // T46 — g2's round trip falls in two steps, 400 ms → 140 → 40, with g1's at 40 and the guests reporting back what
        // the host pushes: their report of the middle push down (8) raises nothing, so g1's and g2's decay intervals stay
        // one stable interval and the common delay is 4 within one stable interval of the last fall.
        [Test]
        public void ARoundTripFallingInTwoSteps_TheReportOfTheMiddlePushRaisesNothing()
        {
            Start();
            RunPongs(4 * _stable, 40, 400);
            Assert.AreEqual(12, Common, "precondition: the common delay for g2's 400 ms");
            RunPongs(100, 40, 140);
            Assert.AreEqual(8, Common, "precondition: the common delay for g2's 140 ms");
            int fell = HostTick, at4 = -1;
            while (at4 < 0 && HostTick < fell + 1500)
            {
                PongsEach(40, 40);
                TickUntil(HostTick + 2);
                if (Common == 4)
                    at4 = HostTick - fell;
            }
            Assert.That(at4, Is.InRange(0, _stable), "host ticks after the last fall until the common delay is 4");
            Assert.AreEqual(_stable, DecayIntervalOf(G1), "g1's decay interval");
            Assert.AreEqual(_stable, DecayIntervalOf(G2), "g2's decay interval");
        }

        // T47 — g2's round trip spikes to 400 ms for 80 host ticks and calms to 40 for 320, five times, with g1's at 40 and
        // the guests reporting back what the host pushes: their report of each push up raises nothing, so at the end of each
        // calm the common delay is 4 and g1's and g2's decay intervals are one stable interval.
        [Test]
        public void AnotherGuestsRepeatedSpikes_TheReportsOfThePushesRaiseNothing()
        {
            Start();
            RunPongs(100, 40, 40);
            for (int k = 1; k <= 5; k++)
            {
                RunPongs(80, 40, 400);
                Assert.AreEqual(12, Common, $"precondition: the common delay in spike {k}");
                RunPongs(320, 40, 40);
                Assert.AreEqual(4, Common, $"the common delay at the end of calm {k}");
                Assert.AreEqual(_stable, DecayIntervalOf(G1), $"g1's decay interval at the end of calm {k}");
                Assert.AreEqual(_stable, DecayIntervalOf(G2), $"g2's decay interval at the end of calm {k}");
            }
        }
    }
}
