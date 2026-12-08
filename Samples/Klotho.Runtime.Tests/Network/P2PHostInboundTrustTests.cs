using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer host drops a message only a host sends when a guest sends it, keeps a guest's sync hash and
    /// resync-failure report only for the sender's own player, holds no hash past the future window, and answers a
    /// spectator's full-state requests once per cooldown. Messages are serialized and fed to HandleDataReceived, so
    /// they pass the pre-auth gate and the receive switch as they would off the wire.
    /// </summary>
    [TestFixture]
    public class P2PHostInboundTrustTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int SpectatorPeer = 99;

        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly FieldInfo MagicField = typeof(KlothoNetworkService).GetField("_sessionMagic", Priv);
        static readonly FieldInfo HashesField = typeof(KlothoNetworkService).GetField("_syncHashes", Priv);
        static readonly FieldInfo PendingPeersField = typeof(KlothoNetworkService).GetField("_pendingPeers", Priv);
        static readonly FieldInfo AnchorField = typeof(KlothoEngine).GetField("_lastMatchedSyncTick", Priv);
        static readonly PropertyInfo DroppedProperty = typeof(KlothoNetworkService).GetProperty("DroppedInboundMessageCount", Priv | BindingFlags.Public);
        static readonly MessageSerializer Serializer = new MessageSerializer();

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        static int Dropped(TestPeer p) => DroppedProperty == null ? 0 : (int)DroppedProperty.GetValue(p.NetworkService);

        [Test]
        public void DroppedCounter_IsFoundByReflection()
            => Assert.IsNotNull(DroppedProperty, "the drop counter the other tests read was not found");
        long Magic => (long)MagicField.GetValue(Host.NetworkService);
        IDictionary<(int, int), (long, long)> Hashes => (IDictionary<(int, int), (long, long)>)HashesField.GetValue(Host.NetworkService);
        int Anchor => (int)AnchorField.GetValue(Host.Engine);

        // The window from the default config, not from the code under test.
        static int Window()
        {
            var c = new SimulationConfig();
            return c.MaxRollbackTicks + c.MaxRollbackTicks / 2 + c.InputDelayTicks + 256 + new SessionConfig().LateJoinDelayTicks;
        }

        static void Deliver(TestPeer to, int fromPeer, NetworkMessageBase msg)
        {
            byte[] data;
            int length;
            using (var serialized = Serializer.SerializePooled(msg))
            {
                length = serialized.Length;
                data = new byte[length];
                Buffer.BlockCopy(serialized.Data, 0, data, 0, length);
            }
            HandleDataReceivedMethod.Invoke(to.NetworkService, new object[] { fromPeer, data, length });
        }

        void FromG1(NetworkMessageBase msg) => Deliver(Host, G1.Transport.LocalPeerId, msg);

        int LatestHostHashTick()
        {
            int latest = -1;
            foreach (var key in Hashes.Keys)
                if (key.Item2 == Host.LocalPlayerId && key.Item1 > latest)
                    latest = key.Item1;
            Assert.GreaterOrEqual(latest, 0, "precondition: a host hash");
            return latest;
        }

        int Warnings(string text)
        {
            int n = 0;
            foreach (var e in _log.Entries)
                if (e.Level >= KLogLevel.Warning && e.Message.Contains(text))
                    n++;
            return n;
        }

        void Play()
        {
            _h.StartPlaying();
            for (int i = 0; i < 40; i++)
                _h.Tick();
            _log.Clear();
        }

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        [Test]
        public void Host_GuestSyncComplete_InLobby_ChangesNothing()
        {
            int assigned = 0;
            Host.NetworkService.OnLocalPlayerIdAssigned += _ => assigned++;
            var clock = Host.NetworkService.SharedClock;
            FromG1(new SyncCompleteMessage { Magic = Magic, PlayerId = G1.LocalPlayerId, SharedEpoch = clock.SharedEpoch + 3_600_000, ClockOffset = clock.ClockOffset });
            Assert.AreEqual(0, Host.LocalPlayerId, "host player id");
            Assert.AreEqual(clock.SharedEpoch, Host.NetworkService.SharedClock.SharedEpoch, "shared clock");
            Assert.AreEqual(0, assigned, "OnLocalPlayerIdAssigned");
            Assert.AreEqual(SessionPhase.Synchronized, Host.Phase);
            _h.StartPlaying();
        }

        [Test]
        public void Host_GuestExtraDelayUpdate_ChangesNothing()
        {
            Play();
            int before = Host.Engine.RecommendedExtraDelay;
            FromG1(new RecommendedExtraDelayUpdateMessage { RecommendedExtraDelay = 1000, AvgRttMs = 1 });
            Assert.AreEqual(before, Host.Engine.RecommendedExtraDelay);
        }

        [Test]
        public void Host_GuestSyncRequest_GetsNoReply()
        {
            Play();
            int sends = Host.Transport.SendCallCount;
            FromG1(new SyncRequestMessage { Magic = Magic });
            Assert.AreEqual(0, Host.Transport.SendCallCount - sends);
        }

        [Test]
        public void Host_SyncHashNamingAnotherPlayer_IsDropped()
        {
            Play();
            int tick = LatestHostHashTick();
            int desyncs = 0;
            Host.NetworkService.OnDesyncDetected += (p, t, l, r) => desyncs++;
            FromG1(new SyncHashMessage { Tick = tick, PlayerId = G2.LocalPlayerId, Hash = 999 });
            Assert.AreEqual(0, desyncs, "desync in another player's name");
            Assert.IsFalse(Hashes.TryGetValue((tick, G2.LocalPlayerId), out var stored) && stored.Item1 == 999, "forged hash stored");
        }

        [Test]
        public void Host_SyncHashNamingTheHost_DoesNotMoveTheAnchor()
        {
            Play();
            int anchor = Anchor;
            // Inside the window, so only the binding stops it.
            FromG1(new SyncHashMessage { Tick = Host.CurrentTick + 100, PlayerId = Host.LocalPlayerId, Hash = 777 });
            Assert.AreEqual(anchor, Anchor);
        }

        [Test]
        public void Host_FarFutureSyncHashFlood_HoldsNothingPastTheWindow()
        {
            Play();
            int first = Host.CurrentTick + Window() + 1;
            int before = Hashes.Count;
            for (int i = 0; i < 20_000; i++)
                FromG1(new SyncHashMessage { Tick = first + i, PlayerId = G1.LocalPlayerId, Hash = 1 });
            Assert.AreEqual(before, Hashes.Count);
        }

        [Test]
        public void Host_ResyncFailureReport_NamingAnotherPlayerOrFromNoPlayer_IsDropped()
        {
            Play();
            FromG1(new ResyncFailureReportMessage { PlayerId = G2.LocalPlayerId, Tick = Host.CurrentTick });
            Deliver(Host, SpectatorPeer, new ResyncFailureReportMessage { PlayerId = 7, Tick = Host.CurrentTick });
            Assert.AreEqual(0, Warnings("[ResyncFailure] received"));
        }

        [Test]
        public void Host_SpectatorFullStateRequests_AreServedOncePerCooldown()
        {
            Play();
            ((HashSet<int>)PendingPeersField.GetValue(Host.NetworkService)).Add(SpectatorPeer);
            Deliver(Host, SpectatorPeer, new SpectatorJoinMessage { SpectatorName = "s" });
            Assert.AreEqual(1, Host.NetworkService.SpectatorCount);
            int sends = Host.Transport.SendCallCount;
            for (int i = 0; i < 100; i++)
                Deliver(Host, SpectatorPeer, new FullStateRequestMessage());
            Assert.AreEqual(1, Host.Transport.SendCallCount - sends);
        }

        [Test]
        public void Host_Drops_AreCounted_AndWarnedOncePerPeer()
        {
            Play();
            FromG1(new SyncCompleteMessage { Magic = Magic, PlayerId = 3 });
            FromG1(new SyncCompleteMessage { Magic = Magic, PlayerId = 3 });
            FromG1(new MatchAbortMessage());
            Assert.AreEqual(3, Dropped(Host), "counted");
            Assert.AreEqual(1, Warnings("further drops from this peer are counted"), "one warning per peer");
        }

        [Test]
        public void Host_GuestToHostMessages_StillHandled()
        {
            Play();
            int sends = Host.Transport.SendCallCount;
            FromG1(new PingMessage { Sequence = 1 });
            Assert.AreEqual(1, Host.Transport.SendCallCount - sends, "ping");

            // The hash goes before the full state request: the host takes none of G1's hashes for ticks before the
            // state it serves G1.
            int tick = LatestHostHashTick();
            var local = Hashes[(tick, Host.LocalPlayerId)];
            bool matched = false;
            Host.NetworkService.OnSyncHashCompared += (t, p, m) => { if (t == tick && p == G1.LocalPlayerId && m) matched = true; };
            FromG1(new SyncHashMessage { Tick = tick, PlayerId = G1.LocalPlayerId, Hash = local.Item1, CommandHash = local.Item2 });
            Assert.IsTrue(matched, "own sync hash");

            sends = Host.Transport.SendCallCount;
            FromG1(new FullStateRequestMessage { RequestTick = Host.CurrentTick });
            Assert.GreaterOrEqual(Host.Transport.SendCallCount - sends, 1, "full state request");

            FromG1(new ResyncFailureReportMessage { PlayerId = G1.LocalPlayerId, Tick = Host.CurrentTick });
            Assert.AreEqual(1, Warnings($"[ResyncFailure] received: playerId={G1.LocalPlayerId}"), "own resync failure report");
            Assert.AreEqual(0, Dropped(Host), "dropped");
        }

        [Test]
        public void Guest_HostToGuestMessages_StillHandled()
        {
            Play();
            Deliver(G1, 0, new RecommendedExtraDelayUpdateMessage { RecommendedExtraDelay = 10, AvgRttMs = 1 });
            Assert.AreEqual(10, G1.Engine.RecommendedExtraDelay);
        }
    }
}
