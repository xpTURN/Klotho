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
    /// A peer-to-peer host that disconnects a guest for breaking a rule on the command path warns and disconnects
    /// once, and ignores the guest's later commands until the disconnect arrives; the future window covers the
    /// late-join delay. The host's transport announces a disconnect on its next poll, as LiteNetLib does, so the
    /// commands already handed to the host keep arriving in between. Commands are fed to the host's
    /// HandleCommandMessage directly.
    /// </summary>
    [TestFixture]
    public class P2PGuardDisconnectOnceTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int ReliableCap = 64;

        static readonly MethodInfo HandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);
        static readonly PropertyInfo DroppedProperty = typeof(KlothoNetworkService).GetProperty("DroppedFutureCommandCount", Priv | BindingFlags.Public);
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        // The window from the default configs, not from the code under test.
        static int WindowWithoutLateJoinDelay()
        {
            var c = new SimulationConfig();
            return c.MaxRollbackTicks + c.MaxRollbackTicks / 2 + c.InputDelayTicks + 256;
        }

        static int Window() => WindowWithoutLateJoinDelay() + new SessionConfig().LateJoinDelayTicks;

        static int Dropped(TestPeer p) => DroppedProperty == null ? -1 : (int)DroppedProperty.GetValue(p.NetworkService);

        static int SystemCommandsAt(TestPeer p, int tick)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(InputBufferField.GetValue(p.Engine));
            return byTick.TryGetValue(tick, out var list) ? list.Count : 0;
        }

        static CommandMessage Message(ICommand cmd, int headerPlayerId)
        {
            var data = new byte[cmd.GetSerializedSize()];
            var writer = new SpanWriter(data);
            cmd.Serialize(ref writer);
            return new CommandMessage { Tick = cmd.Tick, PlayerId = headerPlayerId, SenderTick = cmd.Tick, CommandData = data, CommandDataLength = writer.Position };
        }

        void FromG1(ICommand cmd) => FromG1(Message(cmd, cmd.PlayerId));

        void FromG1(CommandMessage msg)
            => HandleCommandMessageMethod.Invoke(Host.NetworkService, new object[] { msg, G1.Transport.LocalPeerId });

        void ReliableFlood(int tick, int count)
        {
            for (int i = 0; i < count; i++)
                FromG1(new InboundProbeReliableCommand { PlayerId = G1.LocalPlayerId, Tick = tick, SequenceNumber = i });
        }

        int Warnings(string text)
        {
            int n = 0;
            foreach (var e in _log.Entries)
                if (e.Level == KLogLevel.Warning && e.Message.Contains(text))
                    n++;
            return n;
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
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            Host.Transport.DeferPeerDisconnected = true;
            _log.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        [Test]
        public void Host_ReliableFloodPastTheCap_WarnsAndDisconnectsOnce()
        {
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int tick = Host.CurrentTick + 10;
            ReliableFlood(tick, 1000);
            Assert.AreEqual(1, Host.Transport.DisconnectPeerCallCount - disconnects, "disconnect calls");
            Assert.AreEqual(1, Warnings("— disconnect"), "disconnect warnings");
            Assert.AreEqual(ReliableCap, SystemCommandsAt(Host, tick), "kept on the host");
        }

        [Test]
        public void Host_ForgedHeaderFlood_WarnsAndDisconnectsOnce()
        {
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            int tick = Host.CurrentTick + 10;
            for (int i = 0; i < 100; i++)
                FromG1(new EmptyCommand(G2.LocalPlayerId, tick + i));
            Assert.AreEqual(1, Host.Transport.DisconnectPeerCallCount - disconnects, "disconnect calls");
            Assert.AreEqual(1, Warnings("Command not from the player it names"), "warnings");
        }

        [Test]
        public void Host_DisconnectedGuest_LaterCommandsAreNotDecoded()
        {
            ReliableFlood(Host.CurrentTick + 10, ReliableCap + 1);
            FromG1(new CommandMessage { Tick = Host.CurrentTick + 10, PlayerId = G1.LocalPlayerId, SenderTick = Host.CurrentTick, CommandData = new byte[2], CommandDataLength = 2 });
            Assert.AreEqual(0, Warnings("Command data too short"), "a later command from the disconnected guest was read");
        }

        [Test]
        public void Host_CommandWithinTheLateJoinDelay_IsKept_AndOnePastTheWindowIsDropped()
        {
            int inside = Host.CurrentTick + WindowWithoutLateJoinDelay() + 1;
            int sends = Host.Transport.SendCallCount;
            FromG1(new EmptyCommand(G1.LocalPlayerId, inside));
            Assert.IsTrue(Host.Engine.HasCommand(inside, G1.LocalPlayerId), "a command within the late-join delay was not stored");
            Assert.GreaterOrEqual(Host.Transport.SendCallCount - sends, 1, "a command within the late-join delay was not relayed");

            int past = Host.CurrentTick + Window() + 1;
            int dropped = Dropped(Host);
            FromG1(new EmptyCommand(G1.LocalPlayerId, past));
            Assert.IsFalse(Host.Engine.HasCommand(past, G1.LocalPlayerId), "one past the window was stored");
            Assert.AreEqual(dropped + 1, Dropped(Host), "one past the window was not counted");
        }

        [Test]
        public void Host_GuestIdAfterItsDisconnect_IsGuardedAgain()
        {
            // Drain what the guests sent on the last tick, so only the commands below reach the host.
            Host.NetworkService.Update();
            int disconnects = Host.Transport.DisconnectPeerCallCount;
            ReliableFlood(Host.CurrentTick + 10, ReliableCap + 1);
            Host.NetworkService.Update();
            FromG1(new EmptyCommand(G1.LocalPlayerId, Host.CurrentTick + 10));
            Assert.AreEqual(2, Host.Transport.DisconnectPeerCallCount - disconnects, "the id was not guarded again after its disconnect");
        }
    }
}
