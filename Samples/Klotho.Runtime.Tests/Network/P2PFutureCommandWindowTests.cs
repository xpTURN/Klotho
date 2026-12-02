using System.Collections.Generic;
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
    /// A peer-to-peer host neither stores nor relays a guest's command for a tick past its future window, and
    /// disconnects a guest that sends more reliable commands for one tick than the cap. Commands are fed to the
    /// host's HandleCommandMessage directly: the test transport forwards a guest's broadcast to the other guests
    /// itself, so the host's relay shows only in the host's own sends.
    /// </summary>
    [TestFixture]
    public class P2PFutureCommandWindowTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int ReliableCap = 64;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo CommandsField = typeof(InputBuffer).GetField("_commands", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly MethodInfo HandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);
        static readonly PropertyInfo DroppedProperty = typeof(KlothoNetworkService).GetProperty("DroppedFutureCommandCount", Priv | BindingFlags.Public);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        static int Dropped(TestPeer p) => DroppedProperty == null ? 0 : (int)DroppedProperty.GetValue(p.NetworkService);

        [Test]
        public void DroppedCounter_IsFoundByReflection()
            => Assert.IsNotNull(DroppedProperty, "the drop counter the other tests read was not found");
        static InputBuffer Buffer(TestPeer p) => (InputBuffer)InputBufferField.GetValue(p.Engine);
        static int TickSlots(TestPeer p) => ((System.Collections.ICollection)CommandsField.GetValue(Buffer(p))).Count;

        static int SystemCommandsAt(TestPeer p, int tick)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(p));
            return byTick.TryGetValue(tick, out var list) ? list.Count : 0;
        }

        // The window from the default config, not from the code under test.
        static int Window()
        {
            var c = new SimulationConfig();
            return c.MaxRollbackTicks + c.MaxRollbackTicks / 2 + c.InputDelayTicks + 256 + new SessionConfig().LateJoinDelayTicks;
        }

        static CommandMessage Message(ICommand cmd, int headerPlayerId)
        {
            var data = new byte[cmd.GetSerializedSize()];
            var writer = new SpanWriter(data);
            cmd.Serialize(ref writer);
            return new CommandMessage
            {
                Tick = cmd.Tick,
                PlayerId = headerPlayerId,
                SenderTick = cmd.Tick,
                CommandData = data,
                CommandDataLength = writer.Position,
            };
        }

        void FromG1(ICommand cmd) => FromG1(cmd, cmd.PlayerId);

        void FromG1(ICommand cmd, int headerPlayerId)
            => HandleCommandMessageMethod.Invoke(Host.NetworkService, new object[] { Message(cmd, headerPlayerId), G1.Transport.LocalPeerId });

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

        [Test]
        public void Host_CommandPastTheWindow_IsNotStored()
        {
            int tick = Host.CurrentTick + Window() + 1;
            FromG1(new EmptyCommand(G1.LocalPlayerId, tick));
            Assert.IsFalse(Host.Engine.HasCommand(tick, G1.LocalPlayerId), "stored past the window");
        }

        [Test]
        public void Host_CommandPastTheWindow_IsNotRelayed()
        {
            int tick = Host.CurrentTick + Window() + 1;
            int sends = Host.Transport.SendCallCount;
            FromG1(new EmptyCommand(G1.LocalPlayerId, tick));
            G2.NetworkService.Update();
            Assert.AreEqual(0, Host.Transport.SendCallCount - sends, "relayed past the window");
            Assert.IsFalse(G2.Engine.HasCommand(tick, G1.LocalPlayerId), "the other guest holds it");
        }

        [Test]
        public void Host_FarFutureFlood_HoldsNothingPastTheWindow()
        {
            int hostSlots = TickSlots(Host);
            int g2Slots = TickSlots(G2);
            int first = Host.CurrentTick + Window() + 1;
            for (int i = 0; i < 20_000; i++)
                FromG1(new EmptyCommand(G1.LocalPlayerId, first + i));
            G2.NetworkService.Update();
            Assert.AreEqual(hostSlots, TickSlots(Host), "host tick slots grew");
            Assert.AreEqual(g2Slots, TickSlots(G2), "the other guest's tick slots grew");
        }

        [Test]
        public void Host_CommandPastTheWindow_KeepsTheSender_CountsIt_AndWarnsOnce()
        {
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int tick = Host.CurrentTick + Window() + 1;
            FromG1(new EmptyCommand(G1.LocalPlayerId, tick));
            FromG1(new EmptyCommand(G1.LocalPlayerId, tick + 1));
            Assert.AreEqual(0, Host.Transport.DisconnectPeerCallCount - disconnects, "sender disconnected");
            Assert.AreEqual(2, Dropped(Host), "drops not counted");
            int warnings = 0;
            foreach (var e in _log.Entries)
                if (e.Level == KLogLevel.Warning && e.Message.Contains("past the future window"))
                    warnings++;
            Assert.AreEqual(1, warnings, "one warning per sending peer");
        }

        [Test]
        public void Host_CommandAtTheWindowEdge_IsStoredAndRelayed()
        {
            int tick = Host.CurrentTick + Window();
            int sends = Host.Transport.SendCallCount;
            FromG1(new EmptyCommand(G1.LocalPlayerId, tick));
            Assert.IsTrue(Host.Engine.HasCommand(tick, G1.LocalPlayerId), "edge not stored");
            Assert.GreaterOrEqual(Host.Transport.SendCallCount - sends, 1, "edge not relayed");
        }

        [Test]
        public void HonestGuests_AtTheLargestDelays_DropNothing()
        {
            Assert.AreEqual(25, new SimulationConfig().MaxRollbackTicks / 2, "largest recommended extra delay");
            foreach (var g in _h.Guests)
                g.Engine.ApplyExtraDelay(1000, ExtraDelaySource.DynamicPush);
            for (int i = 0; i < 300; i++)
                _h.Tick();
            foreach (var g in _h.Guests)
                g.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
            for (int i = 0; i < 100; i++)
                _h.Tick();
            Assert.AreEqual(0, Dropped(Host), "honest command dropped");
            Assert.Greater(Host.Engine.LastVerifiedTick, 400, "chain did not advance");
        }

        [Test]
        public void Host_ForgedHeader_FarFuture_StillDisconnects()
        {
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int tick = Host.CurrentTick + Window() + 1;
            FromG1(new EmptyCommand(G1.LocalPlayerId, tick), G2.LocalPlayerId);
            Assert.AreEqual(1, Host.Transport.DisconnectPeerCallCount - disconnects, "forged header not disconnected");
            Assert.AreEqual(0, Dropped(Host), "counted as a future drop");
        }

        [Test]
        public void Host_ReliableFloodAtOneTick_DisconnectsTheSender()
        {
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int tick = Host.CurrentTick + 10;
            for (int seq = 0; seq <= ReliableCap; seq++)
                FromG1(new InboundProbeReliableCommand { PlayerId = G1.LocalPlayerId, Tick = tick, SequenceNumber = seq });
            G2.NetworkService.Update();
            Assert.AreEqual(1, Host.Transport.DisconnectPeerCallCount - disconnects, "flood sender not disconnected");
            Assert.AreEqual(ReliableCap, SystemCommandsAt(Host, tick), "host holds past the cap");
            Assert.AreEqual(ReliableCap, SystemCommandsAt(G2, tick), "relayed past the cap");
        }

        [Test]
        public void Host_ReliableCommandsUpToTheCapAtOneTick_AreKept()
        {
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int tick = Host.CurrentTick + 10;
            for (int seq = 0; seq < ReliableCap; seq++)
                FromG1(new InboundProbeReliableCommand { PlayerId = G1.LocalPlayerId, Tick = tick, SequenceNumber = seq });
            G2.NetworkService.Update();
            Assert.AreEqual(0, Host.Transport.DisconnectPeerCallCount - disconnects, "sender at the cap disconnected");
            Assert.AreEqual(ReliableCap, SystemCommandsAt(Host, tick), "host");
            Assert.AreEqual(ReliableCap, SystemCommandsAt(G2, tick), "the other guest");
        }
    }
}
