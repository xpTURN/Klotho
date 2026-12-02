using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// Peer-to-peer reliable commands across a full state: a late joiner does not run the host's retry, a peer
    /// that resynced does not run its own retry the others dropped, a command the catchup brings back after
    /// the full state is kept, and a guest that resynced still keeps each tick under the host's cap.
    /// </summary>
    [TestFixture]
    public class P2PReliableSeqContinuityTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int ReliableCap = 64;
        const int LargestRecommendedDelay = 25;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo HighWaterField = typeof(InputBuffer).GetField("_reliableSeqHighWater", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly PropertyInfo DuplicateDroppedProperty = typeof(KlothoNetworkService).GetProperty("DroppedDuplicateReliableCount", Priv | BindingFlags.Public);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        static InputBuffer Buffer(TestPeer p) => (InputBuffer)InputBufferField.GetValue(p.Engine);

        static int ReliableAt(TestPeer p, int tick, int playerId)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(p));
            return byTick.TryGetValue(tick, out var list) ? list.Count(c => c.PlayerId == playerId && c is IReliableCommand) : 0;
        }

        static int HighWater(TestPeer p, int playerId)
            => ((Dictionary<int, int>)HighWaterField.GetValue(Buffer(p))).TryGetValue(playerId, out int hw) ? hw : -1;

        static int DuplicatesDropped(TestPeer p) => DuplicateDroppedProperty == null ? -1 : (int)DuplicateDroppedProperty.GetValue(p.NetworkService);

        static void Sample(TestPeer p, int playerId, Dictionary<int, int> seen)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(p));
            foreach (var kv in byTick)
            {
                int n = kv.Value.Count(c => c.PlayerId == playerId && c is IReliableCommand);
                if (n > 0 && (!seen.TryGetValue(kv.Key, out int old) || n > old))
                    seen[kv.Key] = n;
            }
        }

        static Func<ICommand> Recording(List<InboundProbeReliableCommand> made)
            => () => { var c = CommandPool.Get<InboundProbeReliableCommand>(); made.Add(c); return c; };

        void Start(bool commandHash)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            Host.Simulation.UseDeterministicHash = commandHash;
            foreach (var g in _h.Guests)
                g.Simulation.UseDeterministicHash = commandHash;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
        }

        // Resyncs one guest the way its desync path does, and returns the full-state tick.
        int ResyncGuest(TestPeer guest)
        {
            int resyncTick = -1;
            Action<int> onResync = t => resyncTick = t;
            guest.Engine.OnResyncCompleted += onResync;
            RequestResyncMethod.Invoke(guest.Engine, null);
            for (int i = 0; i < 100 && resyncTick < 0; i++)
                _h.Tick();
            guest.Engine.OnResyncCompleted -= onResync;
            Assert.GreaterOrEqual(resyncTick, 0, "precondition: the resync completed");
            return resyncTick;
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        [Test]
        public void LateJoiner_DoesNotStoreTheHostsRetry()
        {
            Start(false);
            var made = new List<InboundProbeReliableCommand>();
            Host.Engine.IssueOnce(Recording(made));
            for (int i = 0; i < 5; i++)
                _h.Tick();
            _h.AdvanceAllToTick(Host.CurrentTick + 10);
            var late = _h.AddLateJoinGuest();
            _h.PumpMessages(20);
            for (int i = 0; i < 200 && (late.Phase != SessionPhase.Playing || _h.IsCatchingUp(late)); i++)
                _h.Tick();
            Assert.IsTrue(late.Phase == SessionPhase.Playing && !_h.IsCatchingUp(late), "precondition: late joiner active");
            Assert.AreEqual(-1, HighWater(late, Host.LocalPlayerId), "precondition: the late joiner holds no host high-water");

            int sends = made.Count;
            for (int i = 0; i < 45; i++)
                _h.Tick();
            Assert.Greater(made.Count, sends, "precondition: the host retried after the late join");
            Assert.AreEqual(-1, HighWater(late, Host.LocalPlayerId), "the late joiner stored the host's retry");
        }

        [Test]
        public void ResyncedGuest_DoesNotStoreItsOwnRetry()
        {
            Start(false);
            var made = new List<InboundProbeReliableCommand>();
            G1.Engine.IssueOnce(Recording(made));
            for (int i = 0; i < 10; i++)
                _h.Tick();
            Assert.AreEqual(made[0].SequenceNumber, HighWater(Host, G1.LocalPlayerId), "precondition: the host holds the original");

            // The tracker retries an unresolved handle as soon as the resync completes, inside the same tick.
            int sends = made.Count;
            ResyncGuest(G1);
            for (int i = 0; i < 40 && made.Count == sends; i++)
                _h.Tick();
            Assert.Greater(made.Count, sends, "precondition: the guest retried after its resync");
            int retryTick = made[sends].Tick;
            for (int i = 0; i < 2; i++)
                _h.Tick();
            Assert.AreEqual(0, ReliableAt(G1, retryTick, G1.LocalPlayerId), "the resynced guest stored its own retry");
            Assert.AreEqual(0, ReliableAt(Host, retryTick, G1.LocalPlayerId), "the host stored the retry");
        }

        [Test]
        public void ResyncedGuest_KeepsTheCatchupsCommandsAtOrAfterTheFullStateTick()
        {
            Start(false);
            var made = new List<InboundProbeReliableCommand>();
            G2.Engine.IssueOnce(Recording(made));
            int g2Tick = made[0].Tick;
            _h.Tick();
            Assert.AreEqual(1, ReliableAt(G1, g2Tick, G2.LocalPlayerId), "precondition: the guest holds the other guest's command");

            int resyncTick = ResyncGuest(G1);
            Assert.LessOrEqual(resyncTick, g2Tick, "precondition: the command is at or after the full-state tick");
            for (int i = 0; i < 30 && ReliableAt(G1, g2Tick, G2.LocalPlayerId) == 0; i++)
                _h.Tick();
            Assert.AreEqual(1, ReliableAt(G1, g2Tick, G2.LocalPlayerId), "the catchup's command after the full state was not kept");
        }

        [Test]
        public void GuestWhoseBufferEmptied_KeepsEachTickUnderTheCap()
        {
            Start(false);
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            G1.Engine.ApplyExtraDelay(1000, ExtraDelaySource.DynamicPush);
            for (int i = 0; i < 10; i++)
                _h.Tick();
            Assert.AreEqual(LargestRecommendedDelay, G1.Engine.RecommendedExtraDelay, "precondition: delay at its largest");
            G1.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);

            var host = new Dictionary<int, int>();
            for (int f = 0; f < LargestRecommendedDelay + 1; f++)
            {
                for (int j = 0; j < 3; j++)
                    G1.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
                Sample(Host, G1.LocalPlayerId, host);
                _h.Tick();
                if (f == 12)
                    Buffer(G1).Clear();   // as a resync does
            }
            for (int i = 0; i < 5; i++)
            {
                Sample(Host, G1.LocalPlayerId, host);
                _h.Tick();
            }
            Assert.AreEqual(0, Host.Transport.DisconnectPeerCallCount - disconnects, "honest guest disconnected");
            Assert.LessOrEqual(host.Values.Max(), ReliableCap, "a tick past the cap on the host");
        }

        [Test]
        public void HostsFirstSend_IsBroadcast_AndAGuestsRetryStillReachesTheHost()
        {
            Start(false);
            var hostMade = new List<InboundProbeReliableCommand>();
            Host.Engine.IssueOnce(Recording(hostMade));
            for (int i = 0; i < 3; i++)
                _h.Tick();
            Assert.AreEqual(hostMade[0].SequenceNumber, HighWater(G1, Host.LocalPlayerId), "the host's first send did not reach a guest");

            int duplicates = DuplicatesDropped(Host);
            G1.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
            for (int i = 0; i < 25; i++)
                _h.Tick();
            Assert.Greater(DuplicatesDropped(Host), duplicates, "a guest's retry did not reach the host");
        }
    }
}
