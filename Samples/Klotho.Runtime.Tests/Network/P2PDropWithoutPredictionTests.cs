using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer host without prediction waits at a tick until it holds every player's command there. While it fills the
    /// slots of a dropped player it can still wait for another one, and a command that reaches it meanwhile leaves it waiting.
    /// </summary>
    [TestFixture]
    public class P2PDropWithoutPredictionTests
    {
        KlothoTestHarness _h;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            CommandPool.ClearAll();
        }

        [Test]
        public void AHostThatWaitsForAGuest_WhileAnotherIsDropped_GoesOnWithItsCommands()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(null).WithSimulationConfig(new SimulationConfig { UsePrediction = false });
            _h.CreateHost(4);
            TestPeer dropped = _h.AddGuest(), waitedFor = _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
            for (int i = 0; i < 40; i++)
                _h.Tick();
            dropped.Transport.LoseLink(DisconnectReason.NetworkFailure);
            for (int i = 0; i < 10; i++)
                _h.Tick();

            for (int i = 0; i < 20; i++)
                _h.TickExcept(waitedFor);
            int waitsAt = _h.Host.CurrentTick;
            Assert.IsFalse(_h.Host.Engine.HasCommand(waitsAt, waitedFor.LocalPlayerId), "precondition: the host waits for the guest");
            for (int i = 0; i < 40; i++)
                _h.Tick();

            Assert.GreaterOrEqual(_h.Host.CurrentTick, waitsAt + 30, "the host goes on");
        }
    }
}
