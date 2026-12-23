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
    /// A peer-to-peer host takes a guest's pong once, for one of the last eight pings it sent and only echoing the nonce
    /// that ping carried, and measures its round trip from when that ping went out: a pong for a ping never sent, a second
    /// pong for a ping, a pong for a ping older than one answered and a pong that echoes another timestamp — one sent
    /// before its ping included — move no round trip, sample or push. A guest's reported extra delay that rises is pushed
    /// at once; the value the host uses falls once 80 host ticks have passed since it last changed, at most once in that
    /// many, so a guest swinging its report moves the common delay seldom, and the host logs a report only when the value
    /// it uses changes. A guest that leaves takes its answered pings and held report with it. The harness measures no
    /// round trip, so pongs and reports are serialized and fed to HandleDataReceived, an honest pong echoes the nonce in
    /// the host's record of its ping, that record's send time is moved back for a longer round trip, and the push interval
    /// is cleared before each report. Sending a ping allocates nothing.
    /// </summary>
    [TestFixture]
    public class P2PPongAndReportTrustTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo SmoothersField = typeof(KlothoNetworkService).GetField("_rttSmoothers", Priv);
        static readonly FieldInfo TargetBaselineField = typeof(KlothoNetworkService).GetField("_peerTargetBaseline", Priv);
        static readonly FieldInfo LastBroadcastTimeField = typeof(KlothoNetworkService).GetField("_lastBroadcastTimeMs", Priv);
        static readonly FieldInfo LastPingTimeField = typeof(KlothoNetworkService).GetField("_lastPingTime", Priv);
        static readonly FieldInfo PingSequenceField = typeof(KlothoNetworkService).GetField("_pingSequence", Priv);
        static readonly FieldInfo SentPingTimesField = typeof(KlothoNetworkService).GetField("_sentPingTimes", Priv);
        static readonly FieldInfo SentPingNoncesField = typeof(KlothoNetworkService).GetField("_sentPingNonces", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ExtraDelayChangedField = typeof(KlothoEngine).GetField("OnExtraDelayChanged", Priv);
        static readonly MethodInfo PushMethod = typeof(KlothoNetworkService).GetMethod("MaybePushExtraDelayUpdate", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly MessageSerializer Serializer = new MessageSerializer();

        const string LimitedLine = "[DynamicDelay] Extra delay limited:";
        const string ClearLine = "[DynamicDelay] Extra delay no longer limited:";
        const string PushTag = "\"tag\":\"DynamicDelayPush\"";
        const string NewDelayKey = "\"newDelay\":";
        const string AbsorbLine = "\"dir\":\"absorb\"";
        const int HoldTicks = 80;

        KlothoTestHarness _h;
        LogCapture _log;
        Action<int, int> _push;

        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        KlothoNetworkService Host => _h.Host.NetworkService;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { SmoothersField, TargetBaselineField, LastBroadcastTimeField, LastPingTimeField, PingSequenceField,
                         ExtraDelayChangedField })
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
            _h.WithSimulationConfig(new SimulationConfig { MaxRollbackTicks = 50 });
            _h.WithSessionConfig(() => new SessionConfig { RttSanityMaxMs = 240 });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
            _push = (Action<int, int>)PushMethod.CreateDelegate(typeof(Action<int, int>), Host);
        }

        static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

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

        // The host sends a ping now; its sequence.
        int Ping()
        {
            LastPingTimeField.SetValue(Host, 0L);
            Host.Update();
            return (int)PingSequenceField.GetValue(Host);
        }

        // The host's record of when it sent ping `sequence` moves `ms` back (a host without the record measures from the
        // timestamp the pong echoes).
        void AgePing(int sequence, long ms)
        {
            if (SentPingTimesField == null)
                return;
            var times = (long[])SentPingTimesField.GetValue(Host);
            times[sequence % times.Length] -= ms;
        }

        // The nonce the host's record holds for ping `sequence`, which an honest pong echoes (a host without the record:
        // `otherwise`).
        long NonceOf(int sequence, long otherwise)
        {
            if (SentPingNoncesField == null)
                return otherwise;
            var nonces = (long[])SentPingNoncesField.GetValue(Host);
            return nonces[sequence % nonces.Length];
        }

        // An honest pong for ping `sequence`, `ms` after it went out.
        void Pong(TestPeer guest, int sequence, long ms)
        {
            AgePing(sequence, ms);
            Deliver(guest.Transport.LocalPeerId, new PongMessage { Timestamp = NonceOf(sequence, Now - ms), Sequence = sequence });
        }

        int RoundTripOf(TestPeer guest) => Host.Players.First(p => p.PlayerId == guest.LocalPlayerId).Ping;

        int SamplesOf(TestPeer guest)
            => ((Dictionary<int, PlayerRttSmoother>)SmoothersField.GetValue(Host)).TryGetValue(guest.LocalPlayerId, out var s) ? s.SampleCount : 0;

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

        int Lines(string text) => _log.Entries.Count(e => e.Message.Contains(text));

        // The guest reports `value` as its effective extra delay, the push interval cleared first.
        void Report(TestPeer guest, int value)
        {
            LastBroadcastTimeField.SetValue(Host, 0L);
            Deliver(guest.Transport.LocalPeerId, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = value });
        }

        // The host evaluates its push for the guest again, the push interval cleared first.
        void Reevaluate(TestPeer guest)
        {
            LastBroadcastTimeField.SetValue(Host, 0L);
            _push(guest.LocalPlayerId, guest.Transport.LocalPeerId);
        }

        // The guests no longer report the delay pushed to them, so a push does not come back as a report while ticks run.
        void MuteTheGuestsReports()
        {
            foreach (var guest in _h.Guests)
                ExtraDelayChangedField.SetValue(guest.Engine, null);
        }

        void TickUntil(int hostTick)
        {
            while (_h.Host.Engine.CurrentTick < hostTick)
                _h.Tick();
        }

        // T6 — after an honest pong, pongs for sequences the host never sent (0 and the one past its latest), each echoing
        // the nonce the host's record holds in that sequence's slot, change no round trip, sample, push or limit line.
        [Test]
        public void APongForAPingNeverSent_ChangesNothing()
        {
            Start();
            int id1 = G1.Transport.LocalPeerId;
            int sequence = Ping();
            Pong(G1, sequence, 30);
            Assert.That(RoundTripOf(G1), Is.InRange(30, 230), "precondition: an honest pong sets the round trip");
            int roundTrip = RoundTripOf(G1), samples = SamplesOf(G1), pushes = PushedDelays().Count;
            int lines = Lines(LimitedLine) + Lines(ClearLine);

            for (int i = 0; i < 6; i++)
            {
                LastBroadcastTimeField.SetValue(Host, 0L);
                Deliver(id1, new PongMessage { Timestamp = NonceOf(0, Now - 1000), Sequence = 0 });
                LastBroadcastTimeField.SetValue(Host, 0L);
                Deliver(id1, new PongMessage { Timestamp = NonceOf(sequence + 1, Now - 1000), Sequence = sequence + 1 });
            }

            Assert.AreEqual(roundTrip, RoundTripOf(G1), "round trip");
            Assert.AreEqual(samples, SamplesOf(G1), "smoother samples");
            Assert.AreEqual(pushes, PushedDelays().Count, "pushes");
            Assert.AreEqual(lines, Lines(LimitedLine) + Lines(ClearLine), "limit lines");
        }

        // T7 — a pong for a ping sent 50 ms ago that echoes a timestamp 1000 ms old, not the ping's nonce, changes no round
        // trip or sample; the pong that echoes the nonce is taken, its round trip from when the host sent the ping.
        [Test]
        public void APongsRoundTrip_RunsFromWhenThePingWentOut()
        {
            Start();
            int sequence = Ping();
            AgePing(sequence, 50);
            int roundTrip = RoundTripOf(G1), samples = SamplesOf(G1);
            Deliver(G1.Transport.LocalPeerId, new PongMessage { Timestamp = Now - 1000, Sequence = sequence });
            Assert.AreEqual(roundTrip, RoundTripOf(G1), "round trip after a pong that echoes another timestamp");
            Assert.AreEqual(samples, SamplesOf(G1), "smoother samples after a pong that echoes another timestamp");
            Deliver(G1.Transport.LocalPeerId, new PongMessage { Timestamp = NonceOf(sequence, Now - 1000), Sequence = sequence });
            Assert.That(RoundTripOf(G1), Is.InRange(50, 250), "round trip");
        }

        // T8 — a second pong for a ping, and a pong for a ping older than one answered, are dropped.
        [Test]
        public void ASecondPongOrOneOlderThanAnAnsweredPing_IsDropped()
        {
            Start();
            int first = Ping();
            int second = Ping();
            Pong(G1, second, 50);
            Assert.That(RoundTripOf(G1), Is.InRange(50, 250), "precondition: the pong for the second ping");
            int samples = SamplesOf(G1);

            AgePing(second, 950);
            Deliver(G1.Transport.LocalPeerId, new PongMessage { Timestamp = NonceOf(second, Now - 1000), Sequence = second });
            Assert.That(RoundTripOf(G1), Is.InRange(50, 250), "round trip after a second pong for the second ping");
            AgePing(first, 1000);
            Deliver(G1.Transport.LocalPeerId, new PongMessage { Timestamp = NonceOf(first, Now - 1000), Sequence = first });
            Assert.That(RoundTripOf(G1), Is.InRange(50, 250), "round trip after a pong for the first ping");
            Assert.AreEqual(samples, SamplesOf(G1), "smoother samples");
        }

        // T9 — of eight pings sent a second apart, a pong for the one sent 2,500 ms ago and then for the one 1,700 ms ago
        // are taken, and another guest's pong for the oldest (7,500 ms ago).
        [Test]
        public void APongForAnyOfTheLastEightPings_IsTaken()
        {
            Start();
            var sequences = new List<int>();
            for (int i = 0; i < 8; i++)
                sequences.Add(Ping());
            for (int i = 0; i < 8; i++)
                AgePing(sequences[i], (7 - i) * 1000L + 500);

            Deliver(G1.Transport.LocalPeerId, new PongMessage { Timestamp = NonceOf(sequences[5], Now - 2500), Sequence = sequences[5] });
            Assert.That(RoundTripOf(G1), Is.InRange(2500, 2700), "round trip of the ping sent 2,500 ms ago");
            AgePing(sequences[6], 200);
            Deliver(G1.Transport.LocalPeerId, new PongMessage { Timestamp = NonceOf(sequences[6], Now - 1700), Sequence = sequences[6] });
            Assert.That(RoundTripOf(G1), Is.InRange(1700, 1900), "round trip of the ping sent 1,700 ms ago");
            Deliver(G2.Transport.LocalPeerId, new PongMessage { Timestamp = NonceOf(sequences[0], Now - 7500), Sequence = sequences[0] });
            Assert.That(RoundTripOf(G2), Is.InRange(7500, 7700), "round trip of the oldest of the last eight pings");
        }

        // T17 — a guest's pong for the next ping, sent before that ping went out and again after, echoing the nonce of the
        // ping it answered last, changes no round trip or sample; the honest pong for the next ping, 600 ms after it went
        // out, is taken.
        [Test]
        public void APongSentBeforeItsPing_IsDropped_AndTheHonestOneTaken()
        {
            Start();
            int id1 = G1.Transport.LocalPeerId;
            int sequence = Ping();
            Pong(G1, sequence, 300);
            Assert.That(RoundTripOf(G1), Is.InRange(300, 500), "precondition: an honest pong sets the round trip");
            int samples = SamplesOf(G1);
            long guess = NonceOf(sequence, Now);

            Deliver(id1, new PongMessage { Timestamp = guess, Sequence = sequence + 1 });
            int next = Ping();
            Assert.AreEqual(sequence + 1, next, "precondition: the next ping has the sequence the early pong answered");
            Deliver(id1, new PongMessage { Timestamp = guess, Sequence = next });
            Assert.That(RoundTripOf(G1), Is.InRange(300, 500), "round trip after the pong sent before its ping");
            Assert.AreEqual(samples, SamplesOf(G1), "smoother samples after the pong sent before its ping");

            Pong(G1, next, 600);
            Assert.That(RoundTripOf(G1), Is.InRange(600, 800), "round trip of the honest pong for the next ping");
        }

        // T10 — a guest's reports of 25 and 0, ten times over with no host tick between, push 25 once: the raise at once,
        // each lower report held.
        [Test]
        public void ALowerReportRightAfterARaise_IsHeld()
        {
            Start();
            FillTheSmoother(G1);
            int pushes = PushedDelays().Count;
            Report(G1, 25);
            Assert.AreEqual(new[] { 25 }, PushedDelays().Skip(pushes).ToArray(), "precondition: a raise is pushed at once");

            for (int i = 0; i < 10; i++)
            {
                Report(G1, 0);
                Report(G1, 25);
            }
            Report(G1, 0);

            Assert.AreEqual(new[] { 25 }, PushedDelays().Skip(pushes).ToArray(), "pushes");
        }

        // T10b — reports of 25 and then 0, ten times over with 40 host ticks between, the host evaluating its push after
        // each 40: each report back up to the held value starts the hold again, so 25 is pushed once.
        [Test]
        public void ARaiseToTheHeldValue_StartsTheHoldAgain()
        {
            Start();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            int pushes = PushedDelays().Count;

            for (int i = 0; i < 10; i++)
            {
                Report(G1, 25);
                Report(G1, 0);
                TickUntil(_h.Host.Engine.CurrentTick + HoldTicks / 2);
                Reevaluate(G1);
            }

            Assert.AreEqual(new[] { 25 }, PushedDelays().Skip(pushes).ToArray(), "pushes");
        }

        // T11 — 1,200 reports alternating 0 and 1 log at most two absorb lines.
        [Test]
        public void ReportsAreLogged_OnlyWhenTheValueTheHostUsesChanges()
        {
            Start();
            FillTheSmoother(G1);
            int lines = Lines(AbsorbLine);

            for (int i = 0; i < 1200; i++)
                Deliver(G1.Transport.LocalPeerId, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = i % 2 });

            Assert.LessOrEqual(Lines(AbsorbLine) - lines, 2, "absorb lines");
        }

        // T12 — a report of 4 right after a raise to 25 is not used one host tick short of 80 after the raise, and is used
        // at the evaluation at 80; a report of 4 that comes 80 ticks after a raise is used at once.
        [Test]
        public void ALowerReport_IsUsedOnceEightyHostTicksHavePassedSinceTheRaise()
        {
            Start();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            int pushes = PushedDelays().Count;

            Report(G1, 25);
            int raisedAt = _h.Host.Engine.CurrentTick;
            Report(G1, 4);
            TickUntil(raisedAt + HoldTicks - 1);
            Reevaluate(G1);
            Assert.AreEqual(new[] { 25 }, PushedDelays().Skip(pushes).ToArray(), "pushes one host tick short of the hold's end");
            TickUntil(raisedAt + HoldTicks);
            Reevaluate(G1);
            Assert.AreEqual(new[] { 25, 4 }, PushedDelays().Skip(pushes).ToArray(), "pushes at the hold's end");

            Report(G1, 25);
            int raisedAgainAt = _h.Host.Engine.CurrentTick;
            TickUntil(raisedAgainAt + HoldTicks);
            Report(G1, 4);
            Assert.AreEqual(new[] { 25, 4, 25, 4 }, PushedDelays().Skip(pushes).ToArray(), "pushes for a lower report past the hold");
        }

        // T18 — a guest whose report swings within the hold: the value the host uses falls at most once in 80 host ticks.
        // Steps at host ticks after the first: `value@tick` a report, `eval@tick` the host evaluating its push; the values
        // pushed as `value@tick`. 25, 4, 10, an evaluation at 80 that falls to 10, then 4, 10 and 4: the 4 right after the
        // fall is held, the 10 — the value used — starts the hold again, and 4 comes at the first evaluation 80 ticks after
        // it. And 25, 4, 10 with evaluations at 80 and 140, 4 at 142: 4 comes at the first evaluation 80 ticks after the
        // fall to 10, however often the host evaluated between.
        [TestCase("25@0 4@10 10@60 eval@79 eval@80 4@82 10@84 4@86 eval@163 eval@164", "25@0 10@80 4@164")]
        [TestCase("25@0 4@10 10@60 eval@80 eval@140 4@142 eval@159 eval@160 eval@222", "25@0 10@80 4@160")]
        public void AReportSwingingWithinTheHold_LowersTheValueUsedAtMostOnceAHold(string steps, string pushed)
        {
            Start();
            MuteTheGuestsReports();
            FillTheSmoother(G1);
            int pushes = PushedDelays().Count;
            int start = _h.Host.Engine.CurrentTick;
            var seen = new List<string>();
            foreach (var step in steps.Split(' '))
            {
                var parts = step.Split('@');
                TickUntil(start + int.Parse(parts[1]));
                Assert.AreEqual(start + int.Parse(parts[1]), _h.Host.Engine.CurrentTick, $"precondition: the host tick of {step}");
                if (parts[0] == "eval")
                    Reevaluate(G1);
                else
                    Report(G1, int.Parse(parts[0]));
                foreach (int value in PushedDelays().Skip(pushes + seen.Count).ToList())
                    seen.Add($"{value}@{_h.Host.Engine.CurrentTick - start}");
            }
            Assert.AreEqual(pushed, string.Join(" ", seen), "pushes");
        }

        // T13c — a guest that reported 25 leaves, and a guest under the same peer id reports 4 within 80 host ticks: its
        // delay is 4, not the 25 held before the leave.
        [Test]
        public void AGuestUnderAPeerIdThatLeft_StartsWithNoHeldReport()
        {
            Start();
            int id1 = G1.Transport.LocalPeerId;
            FillTheSmoother(G1);
            Report(G1, 25);
            var baselines = (Dictionary<int, int>)TargetBaselineField.GetValue(Host);
            Assert.AreEqual(25, baselines[id1], "precondition: 25 for g1");

            _h.DisconnectPeer(G1);
            _h.PumpMessages();
            FillTheSmoother(G1);
            Deliver(id1, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = 4 });
            Reevaluate(G1);

            Assert.AreEqual(4, baselines[id1], "the delay of the guest under the peer id that left");
        }

        sealed class DiscardingTransport : INetworkTransport
        {
            public bool IsConnected => true;
            public int LocalPeerId => 0;
            public bool Listen(string address, int port, int maxConnections) => true;
            public bool Connect(string address, int port) => true;
            public void Disconnect() { }
            public void DisconnectPeer(int peerId) { }
            public void DisconnectPeer(int peerId, byte[] data) { }
            public IEnumerable<int> GetConnectedPeerIds() => Array.Empty<int>();
            public void Send(int peerId, byte[] data, DeliveryMethod deliveryMethod) { }
            public void Send(int peerId, byte[] data, int length, DeliveryMethod deliveryMethod) { }
            public void Broadcast(byte[] data, DeliveryMethod deliveryMethod) { }
            public void Broadcast(byte[] data, int length, DeliveryMethod deliveryMethod) { }
            public void PollEvents() { }
            public void FlushSendQueue() { }
#pragma warning disable CS0067
            public event Action<int, byte[], int> OnDataReceived;
            public event Action<int> OnPeerConnected;
            public event Action<int> OnPeerDisconnected;
            public event Action OnConnected;
            public event Action<DisconnectReason> OnDisconnected;
#pragma warning restore CS0067
            public int LastDisconnectPayload => -1;
            public string RemoteAddress => null;
            public int RemotePort => 0;
        }

        // T20 — the host sending a ping — its nonce, its record and the message to each guest — allocates nothing. The
        // host's transport discards what it is given for the window, as the harness's copies each message.
        [Test]
        public void SendingAPing_AllocatesNothing()
        {
            Assert.IsNotNull(TransportField, "_transport is missing");
            Start();
            Ping();
            object due = 0L;
            var transport = TransportField.GetValue(Host);
            TransportField.SetValue(Host, new DiscardingTransport());
            try
            {
                int before = (int)PingSequenceField.GetValue(Host);
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 20; i++)
                    {
                        LastPingTimeField.SetValue(Host, due);
                        Host.Update();
                    }
                });
                Assert.GreaterOrEqual((int)PingSequenceField.GetValue(Host) - before, 20, "precondition: the window sent pings");
                Assert.AreEqual(0, bytes, "bytes allocated sending pings");
            }
            finally
            {
                TransportField.SetValue(Host, transport);
            }
        }
    }
}
