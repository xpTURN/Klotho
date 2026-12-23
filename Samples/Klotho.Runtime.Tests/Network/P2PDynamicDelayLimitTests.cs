using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer host warns when the extra delay it pushes stops covering a guest's round trip: the guest's
    /// smoothed round trip is past RttSanityMaxMs, or the round trip in ticks plus LateJoinDelaySafety is cut to half of
    /// MaxRollbackTicks. It warns once each time a guest becomes so limited, and logs once more when the guest is clear
    /// of both by a tenth, so a round trip hovering at a limit does not log every sample. A connected guest is warned of
    /// three times at most, the third warning saying so, and is not logged after it. A guest that leaves is forgotten:
    /// one that comes back under the same peer id is warned of again. LeaveRoom empties the host's dynamic-delay state,
    /// so a service reused for another room measures and pushes the delay anew. The harness measures no round trip,
    /// so the tests feed the host's smoother themselves and call its push after each sample; pongs and reports are
    /// serialized and fed to HandleDataReceived.
    /// </summary>
    [TestFixture]
    public class P2PDynamicDelayLimitTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo SmoothersField = typeof(KlothoNetworkService).GetField("_rttSmoothers", Priv);
        static readonly FieldInfo TargetBaselineField = typeof(KlothoNetworkService).GetField("_peerTargetBaseline", Priv);
        static readonly FieldInfo LastBroadcastTimeField = typeof(KlothoNetworkService).GetField("_lastBroadcastTimeMs", Priv);
        static readonly MethodInfo PushMethod = typeof(KlothoNetworkService).GetMethod("MaybePushExtraDelayUpdate", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly MethodInfo ReportEffectiveMethod = typeof(KlothoNetworkService).GetMethod("HandleEngineExtraDelayChanged", Priv);
        static readonly FieldInfo LimitedField = typeof(KlothoNetworkService).GetField("_extraDelayLimitedPeers", Priv);
        static readonly FieldInfo WarningCountsField = typeof(KlothoNetworkService).GetField("_extraDelayLimitWarnings", Priv);
        static readonly FieldInfo ReportedField = typeof(KlothoNetworkService).GetField("_reportedEffective", Priv);
        static readonly FieldInfo LastBaselineField = typeof(KlothoNetworkService).GetField("_lastBroadcastBaseline", Priv);
        static readonly FieldInfo LastReportedField = typeof(KlothoNetworkService).GetField("_lastReportedEffective", Priv);
        static readonly FieldInfo LastPingTimeField = typeof(KlothoNetworkService).GetField("_lastPingTime", Priv);
        static readonly FieldInfo PingSequenceField = typeof(KlothoNetworkService).GetField("_pingSequence", Priv);
        static readonly FieldInfo AnsweredPingsField = typeof(KlothoNetworkService).GetField("_lastAnsweredPingSequences", Priv);
        static readonly FieldInfo ReportRaisesField = typeof(KlothoNetworkService).GetField("_reportRaises", Priv);
        static readonly FieldInfo ReportDecaysField = typeof(KlothoNetworkService).GetField("_reportDecays", Priv);
        static readonly FieldInfo SentPingNoncesField = typeof(KlothoNetworkService).GetField("_sentPingNonces", Priv);
        static readonly MessageSerializer Serializer = new MessageSerializer();

        const string LimitedLine = "[DynamicDelay] Extra delay limited:";
        const string ClearLine = "[DynamicDelay] Extra delay no longer limited:";
        const string NoMoreTail = "further limit changes for this peer are not logged until it reconnects";
        const string PushTag = "\"tag\":\"DynamicDelayPush\"";
        const string NewDelayKey = "\"newDelay\":";
        const int NewPeerId = 77;

        KlothoTestHarness _h;
        LogCapture _log;
        Action<int, int> _push;

        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { SmoothersField, TargetBaselineField, LastBroadcastTimeField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(PushMethod, "MaybePushExtraDelayUpdate is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
        }

        void Start(int maxRollbackTicks, int rttSanityMaxMs)
        {
            TestTransport.Reset();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { MaxRollbackTicks = maxRollbackTicks });
            _h.WithSessionConfig(() => new SessionConfig { RttSanityMaxMs = rttSanityMaxMs });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
            _push = (Action<int, int>)PushMethod.CreateDelegate(typeof(Action<int, int>), _h.Host.NetworkService);
        }

        // A fresh smoother for the guest's player on the host, in place of the one the harness's pongs fed.
        PlayerRttSmoother NewSmoother(TestPeer guest)
        {
            var smoother = new PlayerRttSmoother();
            ((Dictionary<int, PlayerRttSmoother>)SmoothersField.GetValue(_h.Host.NetworkService))[guest.LocalPlayerId] = smoother;
            return smoother;
        }

        // `count` samples of `rttMs` for the guest's player, the host's push after each.
        void Feed(PlayerRttSmoother smoother, int playerId, int peerId, int rttMs, int count = 10)
        {
            for (int i = 0; i < count; i++)
            {
                smoother.OnSample(rttMs);
                _push(playerId, peerId);
            }
        }

        // Samples as Feed, with the push interval cleared before each push, so each one that moves the delay is sent.
        void FeedPushing(PlayerRttSmoother smoother, int playerId, int peerId, int rttMs, int count)
        {
            for (int i = 0; i < count; i++)
            {
                smoother.OnSample(rttMs);
                LastBroadcastTimeField.SetValue(_h.Host.NetworkService, 0L);
                _push(playerId, peerId);
            }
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
            HandleDataReceivedMethod.Invoke(_h.Host.NetworkService, new object[] { fromPeer, data, length });
        }

        List<string> WarningLines(int peerId)
            => _log.Entries.Where(e => e.Level == KLogLevel.Warning && e.Message.Contains(LimitedLine) && e.Message.Contains($"peerId={peerId},"))
                .Select(e => e.Message).ToList();

        int Warnings(int peerId) => WarningLines(peerId).Count;

        int Clears(int peerId)
            => _log.Entries.Count(e => e.Level == KLogLevel.Information && e.Message.Contains(ClearLine) && e.Message.Contains($"peerId={peerId},"));

        List<int> PushedDelays()
            => _log.Entries.Where(e => e.Message.Contains(PushTag)).Select(e =>
            {
                int from = e.Message.IndexOf(NewDelayKey) + NewDelayKey.Length;
                return int.Parse(e.Message.Substring(from, e.Message.IndexOf(',', from) - from));
            }).ToList();

        // T8 — a round trip past RttSanityMaxMs (240 ms) is warned of once; samples hovering about the limit, and another
        // guest's samples, add nothing; the guest is cleared once its round trip is down to nine tenths of the limit
        // (216 ms), and warned of again when it passes it again.
        [Test]
        public void ARoundTripPastRttSanityMaxMs_IsWarnedOfOnce_AndClearedOnceWellBelowIt()
        {
            Start(maxRollbackTicks: 50, rttSanityMaxMs: 240);
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            int p2 = G2.LocalPlayerId, id2 = G2.Transport.LocalPeerId;
            var s1 = NewSmoother(G1);
            var s2 = NewSmoother(G2);

            Feed(s1, p1, id1, 100);
            Assert.AreEqual(0, Warnings(id1), "warnings at 100 ms");

            Feed(s1, p1, id1, 400);
            Assert.AreEqual(1, Warnings(id1), "warnings at 400 ms");

            Feed(s2, p2, id2, 50);
            Assert.AreEqual(1, Warnings(id1), "g1's warnings after g2's samples");
            Assert.AreEqual(0, Clears(id1), "g1's clears after g2's samples");
            Assert.AreEqual(0, Warnings(id2), "g2's warnings at 50 ms");

            Feed(s1, p1, id1, 230);
            Assert.AreEqual(0, Clears(id1), "clears at 230 ms, under the limit but above nine tenths of it");

            for (int i = 0; i < 20; i++)
            {
                Feed(s1, p1, id1, 250, 1);
                Feed(s1, p1, id1, 230, 1);
            }
            Assert.AreEqual(1, Warnings(id1), "warnings with the round trip hovering between 230 and 250 ms");
            Assert.AreEqual(0, Clears(id1), "clears with the round trip hovering between 230 and 250 ms");

            Feed(s1, p1, id1, 200);
            Assert.AreEqual(1, Clears(id1), "clears at 200 ms");

            Feed(s1, p1, id1, 250);
            Assert.AreEqual(2, Warnings(id1), "warnings at 250 ms, after the clear");
            Assert.AreEqual(1, Clears(id1), "clears");
        }

        // T8 — with a window of 20 ticks a 230 ms round trip is under RttSanityMaxMs, but its delay (10 + 2 ticks at
        // 25 ms) is cut to half the window (10): warned of. A 200 ms round trip (8 + 2) is no longer cut but above nine
        // tenths of half the window (9): not cleared. A 175 ms round trip (7 + 2) clears it.
        [Test]
        public void ADelayCutToHalfTheWindow_IsWarnedOf_UnderRttSanityMaxMs()
        {
            Start(maxRollbackTicks: 20, rttSanityMaxMs: 240);
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            var s1 = NewSmoother(G1);

            Feed(s1, p1, id1, 100);
            Assert.AreEqual(0, Warnings(id1), "warnings at 100 ms");

            Feed(s1, p1, id1, 230);
            Assert.AreEqual(1, Warnings(id1), "warnings at 230 ms");

            Feed(s1, p1, id1, 200);
            Assert.AreEqual(0, Clears(id1), "clears at 200 ms");

            Feed(s1, p1, id1, 175);
            Assert.AreEqual(1, Clears(id1), "clears at 175 ms");
            Assert.AreEqual(1, Warnings(id1), "warnings");
        }

        // T8 — RttSanityMaxMs raised to 2000 ms: a 400 ms round trip (16 + 2 ticks) fits half the window and is not
        // warned of; a 600 ms one (24 + 2) is cut to 25 and is.
        [Test]
        public void ALongRoundTripUnderARaisedRttSanityMaxMs_IsWarnedOfOnlyWhenItsDelayIsCut()
        {
            Start(maxRollbackTicks: 50, rttSanityMaxMs: 2000);
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            var s1 = NewSmoother(G1);

            Feed(s1, p1, id1, 400);
            Assert.AreEqual(0, Warnings(id1), "warnings at 400 ms");

            Feed(s1, p1, id1, 600);
            Assert.AreEqual(1, Warnings(id1), "warnings at 600 ms");
        }

        // T8 — a guest warned of leaves; a guest that comes in under the same peer id with a round trip past the limit is
        // warned of again.
        [Test]
        public void AGuestThatLeftAndCameBackUnderTheSamePeerId_IsWarnedOfAgain()
        {
            Start(maxRollbackTicks: 50, rttSanityMaxMs: 240);
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            var s1 = NewSmoother(G1);
            Feed(s1, p1, id1, 400);
            Assert.AreEqual(1, Warnings(id1), "precondition: g1 was warned of");

            _h.DisconnectPeer(G1);
            _h.PumpMessages();
            var baselines = (Dictionary<int, int>)TargetBaselineField.GetValue(_h.Host.NetworkService);
            Assert.IsFalse(baselines.ContainsKey(id1), "precondition: the host dropped the departed peer's delay state");

            var again = NewSmoother(G1);
            Feed(again, p1, id1, 400);
            Assert.AreEqual(2, Warnings(id1), "warnings for the peer that came back under the same id");
        }

        // T9 — once a guest is limited, clear, or hovering about the limit, the host's check allocates nothing.
        [Test]
        public void TheLimitCheck_AllocatesNothing_ForALimitedAClearOrAHoveringGuest()
        {
            Start(maxRollbackTicks: 50, rttSanityMaxMs: 240);
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            var s1 = NewSmoother(G1);
            var service = _h.Host.NetworkService;

            void Settle()
            {
                LastBroadcastTimeField.SetValue(service, 0L);
                _push(p1, id1);
            }

            long Steady(int rttMs) => AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    s1.OnSample(rttMs);
                    _push(p1, id1);
                }
            });

            Feed(s1, p1, id1, 600);
            Assert.AreEqual(1, Warnings(id1), "precondition: g1 is limited");
            Settle();
            long limited = Steady(600);

            Feed(s1, p1, id1, 100);
            Assert.AreEqual(1, Clears(id1), "precondition: g1 is clear");
            Settle();
            long clear = Steady(100);

            Feed(s1, p1, id1, 250);
            Assert.AreEqual(2, Warnings(id1), "precondition: g1 is limited again");
            Settle();
            long hovering = AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 500; i++)
                {
                    s1.OnSample(230);
                    _push(p1, id1);
                    s1.OnSample(250);
                    _push(p1, id1);
                }
            });
            Assert.AreEqual(2, Warnings(id1), "precondition: hovering added no warning");

            Assert.AreEqual(0, limited, "bytes allocated by 1000 pushes for a limited guest");
            Assert.AreEqual(0, clear, "bytes allocated by 1000 pushes for a clear guest");
            Assert.AreEqual(0, hovering, "bytes allocated by 1000 pushes for a guest hovering about the limit");
        }

        // T13a — a guest's round trip swings across the limit, three samples of 1000 ms and three of 10 ms two hundred
        // times over (a guest holding back its pongs and then answering at once). It is warned of three times and
        // cleared twice; only the third warning says no more follow, and the other guest is not logged. Once it leaves, a
        // guest under the same peer id is warned of again.
        [Test]
        public void AGuestSwingingItsRoundTrip_IsWarnedOfThreeTimes_AndNotLoggedAfterTheThird()
        {
            Start(maxRollbackTicks: 50, rttSanityMaxMs: 240);
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            int id2 = G2.Transport.LocalPeerId;
            var s1 = NewSmoother(G1);

            for (int i = 0; i < 200; i++)
            {
                Feed(s1, p1, id1, 1000, 3);
                Feed(s1, p1, id1, 10, 3);
            }

            var warnings = WarningLines(id1);
            Assert.AreEqual(3, warnings.Count, "warnings for the swinging round trip");
            Assert.AreEqual(2, Clears(id1), "clears for the swinging round trip");
            Assert.AreEqual(new[] { false, false, true }, warnings.Select(w => w.Contains(NoMoreTail)).ToArray(),
                "which warnings say no more follow");
            Assert.AreEqual(0, Warnings(id2) + Clears(id2), "lines for the other guest");

            _h.DisconnectPeer(G1);
            _h.PumpMessages();
            Feed(NewSmoother(G1), p1, id1, 400);
            Assert.AreEqual(4, Warnings(id1), "warnings for the peer that came back under the same id");
        }

        // A guest of player 1 in the room the host created after leaving: six samples of `rttMs` under `peerId`, through
        // the smoother the pong handler would use, pushing after each.
        void FeedTheSecondRoomsGuest(int playerId, int peerId, int rttMs)
        {
            var smoothers = (Dictionary<int, PlayerRttSmoother>)SmoothersField.GetValue(_h.Host.NetworkService);
            if (!smoothers.TryGetValue(playerId, out var smoother))
            {
                smoother = new PlayerRttSmoother();
                smoothers[playerId] = smoother;
            }
            FeedPushing(smoother, playerId, peerId, rttMs, 6);
        }

        // T12 — the host warns of g1 at 400 ms, leaves its room and creates another on the same service. Its limited
        // guests and their warning counts are empty, and a guest of player 1 under g1's peer id at 400 ms is warned of
        // again and gets 12 pushed.
        [Test]
        public void AServiceReusedAfterLeaveRoom_WarnsOfAGuestUnderAPeerIdItWarnedOfBefore()
        {
            Start(maxRollbackTicks: 50, rttSanityMaxMs: 240);
            var host = _h.Host.NetworkService;
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            FeedPushing(NewSmoother(G1), p1, id1, 400, 10);
            Assert.AreEqual(1, Warnings(id1), "precondition: g1 was warned of");

            host.LeaveRoom();
            Assert.IsNotNull(LimitedField, "_extraDelayLimitedPeers is missing");
            Assert.IsEmpty((HashSet<int>)LimitedField.GetValue(host), "limited guests");
            Assert.IsNotNull(WarningCountsField, "_extraDelayLimitWarnings is missing");
            Assert.IsEmpty((Dictionary<int, int>)WarningCountsField.GetValue(host), "warning counts");

            host.CreateRoom("again", 4);
            int pushes = PushedDelays().Count;
            FeedTheSecondRoomsGuest(p1, id1, 400);

            Assert.AreEqual(2, Warnings(id1), "warnings, the second in the second room");
            Assert.AreEqual(new[] { 12 }, PushedDelays().Skip(pushes).ToArray(), "pushes in the second room");
        }

        // T12 — the host pushes 12 for g1 at 400 ms, leaves its room and creates another on the same service. A guest of
        // player 1 at 50 ms, under g1's peer id or a new one, is not logged and gets 4 pushed: the first room's round
        // trips and delays are gone.
        [TestCase(true, TestName = "AServiceReusedAfterLeaveRoom_PushesTheDelayOfTheSecondRoomsGuest(same peer id)")]
        [TestCase(false, TestName = "AServiceReusedAfterLeaveRoom_PushesTheDelayOfTheSecondRoomsGuest(new peer id)")]
        public void AServiceReusedAfterLeaveRoom_PushesTheDelayOfTheSecondRoomsGuest(bool samePeerId)
        {
            Start(maxRollbackTicks: 50, rttSanityMaxMs: 240);
            var host = _h.Host.NetworkService;
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            FeedPushing(NewSmoother(G1), p1, id1, 400, 10);
            Assert.AreEqual(12, LastBaselineField.GetValue(host), "precondition: 12 was pushed");

            host.LeaveRoom();
            host.CreateRoom("again", 4);
            int peerId = samePeerId ? id1 : NewPeerId;
            int warned = Warnings(peerId), cleared = Clears(peerId), pushes = PushedDelays().Count;
            FeedTheSecondRoomsGuest(p1, peerId, 50);

            Assert.AreEqual(0, Warnings(peerId) - warned, "warnings in the second room");
            Assert.AreEqual(0, Clears(peerId) - cleared, "clears in the second room");
            Assert.AreEqual(new[] { 4 }, PushedDelays().Skip(pushes).ToArray(), "pushes in the second room");
        }

        // T12 — LeaveRoom empties the host's smoothers, per-guest delays and reports and its last push, and resets a
        // guest's last report. T13b — it empties the pings each guest answered and the reports the host holds.
        [Test]
        public void LeaveRoom_EmptiesTheDynamicDelayState()
        {
            foreach (var field in new[] { ReportedField, LastBaselineField, LastReportedField, LastPingTimeField, PingSequenceField,
                         AnsweredPingsField, ReportRaisesField, ReportDecaysField, SentPingNoncesField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(ReportEffectiveMethod, "HandleEngineExtraDelayChanged is missing");

            Start(maxRollbackTicks: 50, rttSanityMaxMs: 240);
            var host = _h.Host.NetworkService;
            var guest = G1.NetworkService;
            int p1 = G1.LocalPlayerId, id1 = G1.Transport.LocalPeerId;
            FeedPushing(NewSmoother(G1), p1, id1, 400, 3);
            LastPingTimeField.SetValue(host, 0L);
            host.Update();
            int sequence = (int)PingSequenceField.GetValue(host);
            var nonces = (long[])SentPingNoncesField.GetValue(host);
            Deliver(id1, new PongMessage { Timestamp = nonces[sequence % nonces.Length], Sequence = sequence });
            Deliver(id1, new ReactiveExtraDelayReportMessage { EffectiveExtraDelay = 3 });
            ReportEffectiveMethod.Invoke(guest, new object[] { 7 });
            ((System.Collections.IDictionary)ReportDecaysField.GetValue(host))[id1] = (320, -1);

            Assert.IsNotEmpty((Dictionary<int, PlayerRttSmoother>)SmoothersField.GetValue(host), "precondition: smoothers");
            Assert.IsNotEmpty((Dictionary<int, int>)TargetBaselineField.GetValue(host), "precondition: per-guest delays");
            Assert.AreEqual(1, ((Dictionary<int, int>)ReportedField.GetValue(host)).Count, "precondition: reports");
            Assert.IsNotEmpty((System.Collections.IDictionary)AnsweredPingsField.GetValue(host), "precondition: answered pings");
            Assert.IsNotEmpty((System.Collections.IDictionary)ReportRaisesField.GetValue(host), "precondition: held reports");
            Assert.IsNotEmpty((System.Collections.IDictionary)ReportDecaysField.GetValue(host), "precondition: decay intervals");
            Assert.AreEqual(12, LastBaselineField.GetValue(host), "precondition: last push");
            Assert.AreNotEqual(0L, LastBroadcastTimeField.GetValue(host), "precondition: last push time");
            Assert.AreEqual(7, LastReportedField.GetValue(guest), "precondition: the guest's last report");

            host.LeaveRoom();
            guest.LeaveRoom();

            Assert.IsEmpty((Dictionary<int, PlayerRttSmoother>)SmoothersField.GetValue(host), "smoothers");
            Assert.IsEmpty((Dictionary<int, int>)TargetBaselineField.GetValue(host), "per-guest delays");
            Assert.IsEmpty((Dictionary<int, int>)ReportedField.GetValue(host), "reports");
            Assert.IsEmpty((System.Collections.IDictionary)AnsweredPingsField.GetValue(host), "answered pings");
            Assert.IsEmpty((System.Collections.IDictionary)ReportRaisesField.GetValue(host), "held reports");
            Assert.IsEmpty((System.Collections.IDictionary)ReportDecaysField.GetValue(host), "decay intervals");
            Assert.AreEqual(0, LastBaselineField.GetValue(host), "last push");
            Assert.AreEqual(0L, LastBroadcastTimeField.GetValue(host), "last push time");
            Assert.AreEqual(-1, LastReportedField.GetValue(guest), "the guest's last report");
        }
    }
}
