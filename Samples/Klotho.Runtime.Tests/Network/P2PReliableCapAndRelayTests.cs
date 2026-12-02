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
    /// Peer-to-peer reliable commands: a guest whose commands pile on one tick (a lowered delay, a command's
    /// own extra delay) stays under the host's per-tick cap, the host stores and relays a reliable command
    /// only once per sequence number, and a slot-path retry carries the command's first sequence number.
    /// </summary>
    [TestFixture]
    public class P2PReliableCapAndRelayTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int ReliableCap = 64;
        const int LargestRecommendedDelay = 25;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo HighWaterField = typeof(InputBuffer).GetField("_reliableSeqHighWater", Priv);
        static readonly MethodInfo HandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);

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

        // Per-tick counts only grow until the tick is cleaned up, so the largest sample is the final count.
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

        static ICommand NewReliable() => CommandPool.Get<InboundProbeReliableCommand>();

        static CommandMessage Message(ICommand cmd)
        {
            var data = new byte[cmd.GetSerializedSize()];
            var writer = new SpanWriter(data);
            cmd.Serialize(ref writer);
            return new CommandMessage { Tick = cmd.Tick, PlayerId = cmd.PlayerId, SenderTick = cmd.Tick, CommandData = data, CommandDataLength = writer.Position };
        }

        void FromG1(ICommand cmd)
            => HandleCommandMessageMethod.Invoke(Host.NetworkService, new object[] { Message(cmd), G1.Transport.LocalPeerId });

        // A command-sensitive state hash shows a peer that ran different commands. The late-join test leaves
        // it off: a late joiner seeded from a full state does not carry it.
        void Start(bool commandHash = true)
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

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        // Lowers G1's delay from the largest recommended value to 0, then issues `perFrame` reliable commands
        // each frame for `frames` frames. Returns the per-tick counts seen on the host and on G2.
        (Dictionary<int, int> host, Dictionary<int, int> g2) IssueThroughDelayDrop(int perFrame, int frames)
        {
            G1.Engine.ApplyExtraDelay(1000, ExtraDelaySource.DynamicPush);
            for (int i = 0; i < 10; i++)
                _h.Tick();
            Assert.AreEqual(LargestRecommendedDelay, G1.Engine.RecommendedExtraDelay, "precondition: delay at its largest");
            G1.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);

            var host = new Dictionary<int, int>();
            var g2 = new Dictionary<int, int>();
            for (int f = 0; f < frames; f++)
            {
                for (int j = 0; j < perFrame; j++)
                    G1.Engine.IssueOnce(NewReliable);
                Sample(Host, G1.LocalPlayerId, host);
                Sample(G2, G1.LocalPlayerId, g2);
                _h.Tick();
            }
            for (int i = 0; i < 5; i++)
            {
                Sample(Host, G1.LocalPlayerId, host);
                Sample(G2, G1.LocalPlayerId, g2);
                _h.Tick();
            }
            return (host, g2);
        }

        [Test]
        public void Guest_DelayDropWithThreeReliablePerFrame_StaysConnected_AndNoTickPassesTheCap()
        {
            Start();
            Host.Transport.ForwardGuestBroadcasts = false;
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            var (host, g2) = IssueThroughDelayDrop(3, LargestRecommendedDelay + 1);
            Assert.AreEqual(0, Host.Transport.DisconnectPeerCallCount - disconnects, "honest guest disconnected");
            Assert.LessOrEqual(host.Values.Max(), ReliableCap, "a tick past the cap on the host");
            Assert.AreEqual(78, host.Values.Sum(), "host holds every command");
            Assert.AreEqual(78, g2.Values.Sum(), "the other guest holds every command");
        }

        [Test]
        public void Guest_ExtraDelayLeadWithThreeReliablePerFrame_StaysConnected()
        {
            Start();
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            G1.Engine.InputCommand(CommandPool.Get<EmptyCommand>(), extraDelay: 30);
            var host = new Dictionary<int, int>();
            for (int f = 0; f < 32; f++)
            {
                for (int j = 0; j < 3; j++)
                    G1.Engine.IssueOnce(NewReliable);
                Sample(Host, G1.LocalPlayerId, host);
                _h.Tick();
            }
            for (int i = 0; i < 3; i++)
            {
                Sample(Host, G1.LocalPlayerId, host);
                _h.Tick();
            }
            Assert.AreEqual(0, Host.Transport.DisconnectPeerCallCount - disconnects, "honest guest disconnected");
            Assert.LessOrEqual(host.Values.Max(), ReliableCap, "a tick past the cap on the host");
            Assert.AreEqual(96, host.Values.Sum(), "host holds every command");
        }

        [Test]
        public void Host_SameSequenceReliableFlood_IsStoredAndRelayedOnce()
        {
            Start();
            int tick = Host.CurrentTick + 10;
            int sends = Host.Transport.SendCallCount;
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            for (int i = 0; i < 1000; i++)
                FromG1(new InboundProbeReliableCommand { PlayerId = G1.LocalPlayerId, Tick = tick, SequenceNumber = 0 });
            G2.NetworkService.Update();
            Assert.AreEqual(1, Host.Transport.SendCallCount - sends, "relays");
            Assert.AreEqual(0, Host.Transport.DisconnectPeerCallCount - disconnects, "sender disconnected");
            Assert.AreEqual(1, ReliableAt(Host, tick, G1.LocalPlayerId), "host");
            Assert.AreEqual(1, ReliableAt(G2, tick, G1.LocalPlayerId), "the other guest");
        }

        [Test]
        public void Retry_CarriesTheFirstSequence_AndAStaleRecycledOneSwallowsNothing()
        {
            Start();
            Host.Transport.ForwardGuestBroadcasts = false;
            var made = new List<InboundProbeReliableCommand>();
            G1.Engine.IssueOnce(() => { var c = CommandPool.Get<InboundProbeReliableCommand>(); made.Add(c); return c; });
            int first = made[0].SequenceNumber;
            for (int i = 0; i < 15; i++)
                _h.Tick();

            // The next rent of this type returns an instance still holding someone else's later sequence.
            var stale = CommandPool.Get<InboundProbeReliableCommand>();
            stale.SequenceNumber = 500;
            CommandPool.Return(stale);
            for (int i = 0; i < 10; i++)
                _h.Tick();

            Assert.GreaterOrEqual(made.Count, 2, "precondition: the handle retried");
            for (int i = 1; i < made.Count; i++)
                Assert.AreEqual(first, made[i].SequenceNumber, $"retry {i} sequence");
            Assert.AreEqual(first, HighWater(Host, G1.LocalPlayerId), "host high-water");
            Assert.AreEqual(first, HighWater(G2, G1.LocalPlayerId), "the other guest's high-water");

            var next = new List<InboundProbeReliableCommand>();
            G1.Engine.IssueOnce(() => { var c = CommandPool.Get<InboundProbeReliableCommand>(); next.Add(c); return c; });
            int nextTick = next[0].Tick;
            for (int i = 0; i < 2; i++)
                _h.Tick();
            Assert.AreEqual(1, ReliableAt(G1, nextTick, G1.LocalPlayerId), "sender");
            Assert.AreEqual(1, ReliableAt(Host, nextTick, G1.LocalPlayerId), "host");
            Assert.AreEqual(1, ReliableAt(G2, nextTick, G1.LocalPlayerId), "the other guest");
        }

        [Test]
        public void Host_DuplicateReliable_IsNotRelayedToALateJoiner()
        {
            Start(false);
            for (int i = 0; i < 5; i++)
            {
                G1.Engine.IssueOnce(NewReliable);
                _h.Tick();
            }
            _h.AdvanceAllToTick(Host.CurrentTick + 10);
            var late = _h.AddLateJoinGuest();
            _h.PumpMessages(20);
            for (int i = 0; i < 200 && (late.Phase != SessionPhase.Playing || _h.IsCatchingUp(late)); i++)
                _h.Tick();
            Assert.IsTrue(late.Phase == SessionPhase.Playing && !_h.IsCatchingUp(late), "precondition: late joiner active");
            Assert.Greater(HighWater(Host, G1.LocalPlayerId), 2, "precondition: host has seen sequence 2");

            int tick = Host.CurrentTick + 10;
            FromG1(new InboundProbeReliableCommand { PlayerId = G1.LocalPlayerId, Tick = tick, SequenceNumber = 2 });
            late.NetworkService.Update();
            Assert.AreEqual(0, ReliableAt(late, tick, G1.LocalPlayerId), "the late joiner stored a duplicate the others dropped");
        }

        [Test]
        public void OneReliablePerFrame_WithoutADelayChange_KeepsItsTicks()
        {
            Start();
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            for (int f = 0; f < 30; f++)
            {
                int expected = G1.CurrentTick + G1.Engine.InputDelay + G1.Engine.RecommendedExtraDelay;
                var made = new List<ICommand>();
                G1.Engine.IssueOnce(() => { var c = NewReliable(); made.Add(c); return c; });
                Assert.AreEqual(expected, made[0].Tick, $"frame {f}");
                _h.Tick();
            }
            Assert.AreEqual(0, Host.Transport.DisconnectPeerCallCount - disconnects);
        }

        [Test]
        public void DelayDropSpread_KeepsEveryPeersStateHashEqual()
        {
            Start();
            IssueThroughDelayDrop(3, LargestRecommendedDelay + 1);
            int verified = G1.Engine.LastVerifiedTick;
            for (int i = 0; i < 60; i++)
                _h.Tick();
            Assert.Greater(G1.Engine.LastVerifiedTick, verified + 30, "chain did not advance");
            _h.AssertStateHashConsistent();
        }

        [Test]
        public void NonReliableIssueOnceRetry_IsUnchanged()
        {
            Start();
            var made = new List<ICommand>();
            G1.Engine.IssueOnce(() => { var c = CommandPool.Get<EmptyCommand>(); made.Add(c); return c; });
            for (int i = 0; i < 25; i++)
                _h.Tick();
            Assert.AreEqual(2, made.Count, "initial send and one retry");
            Assert.IsFalse(made[1] is IReliableCommand);
        }
    }
}
