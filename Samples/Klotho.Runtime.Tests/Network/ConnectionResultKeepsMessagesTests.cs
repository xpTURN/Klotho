using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A completed connection keeps what reaches its transport until a session takes it, and no longer than its link lasts:
    /// a session made inside the completion callback leaves nothing to keep, and a link that is lost or connected anew ends
    /// the keeping.
    /// </summary>
    [TestFixture]
    public class ConnectionResultKeepsMessagesTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        static int Listeners(TestTransport transport, string name)
            => ((System.Delegate)typeof(TestTransport).GetField(name, Priv).GetValue(transport))?.GetInvocationList().Length ?? 0;

        static KlothoTestHarness Playing(out LogCapture log)
        {
            TestTransport.Reset();
            log = new LogCapture();
            var h = new KlothoTestHarness(log);
            h.WithSimulationConfig(new SimulationConfig());
            h.CreateHost(4);
            h.AddGuest();
            h.StartPlaying();
            for (int i = 0; i < 20; i++)
                h.Tick();
            return h;
        }

        static ConnectionResult Connect(KlothoTestHarness h, LogCapture log, TestTransport transport)
        {
            ConnectionResult completed = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, r => completed = r, e => Assert.Fail(e.Message), log);
            for (int i = 0; i < 60 && completed == null; i++)
            {
                h.PumpMessages(1);
                connection.Update();
            }
            Assert.IsNotNull(completed, "precondition: the connection completed");
            for (int i = 0; i < 5; i++)
            {
                h.Tick();
                transport.PollEvents();
            }
            return completed;
        }

        [TearDown]
        public void TearDown() => TestTransport.Reset();

        [Test]
        public void WhatIsKept_IsTakenOnce()
        {
            var h = Playing(out var log);
            var transport = new TestTransport();
            var delivered = new List<byte[]>();
            transport.OnDataReceived += Deliver;
            void Deliver(int peerId, byte[] data, int length) => delivered.Add(data);
            var result = Connect(h, log, transport);
            transport.OnDataReceived -= Deliver;

            var kept = result.TakeHeld();

            Assert.IsNotNull(kept);
            Assert.Greater(kept.Count, 0);
            foreach (var (_, data) in kept)
                Assert.IsFalse(delivered.Any(d => ReferenceEquals(d, data)), "the transport may use its buffer again");
            Assert.IsNull(result.TakeHeld());
            foreach (var name in new[] { "OnDataReceived", "OnConnected", "OnDisconnected" })
                Assert.AreEqual(0, Listeners(transport, name), name);
            h.Reset();
        }

        [Test]
        public void ALinkLostOrConnectedAnew_EndsTheKeeping([Values(false, true)] bool anew)
        {
            var h = Playing(out var log);
            var transport = new TestTransport();
            var result = Connect(h, log, transport);

            if (anew)
                transport.Connect("localhost", 7777);
            else
                transport.Disconnect();

            Assert.AreEqual(0, Listeners(transport, "OnDataReceived"));
            Assert.IsNull(result.TakeHeld());
            h.Reset();
        }

        [Test]
        public void ASessionMadeInsideTheCallback_LeavesNothingToKeep()
        {
            var h = Playing(out var log);
            var transport = new TestTransport();
            ConnectionResult completed = null;
            List<(int, byte[])> kept = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, r => { completed = r; kept = r.TakeHeld(); }, e => Assert.Fail(e.Message), log);
            for (int i = 0; i < 60 && completed == null; i++)
            {
                h.PumpMessages(1);
                connection.Update();
            }

            Assert.IsNotNull(completed, "precondition: the connection completed");
            Assert.IsNull(kept);
            Assert.AreEqual(0, Listeners(transport, "OnDataReceived"));
            h.Reset();
        }

        // A service that leaves before its first update starts its next room without the old one's messages.
        [Test]
        public void AServiceThatLeavesBeforeItsFirstUpdate_ForgetsWhatWasKept([Values(false, true)] bool serverDriven)
        {
            var h = Playing(out var log);
            var transport = new TestTransport();
            var result = Connect(h, log, transport);
            var factory = new CommandFactory();
            if (serverDriven)
            {
                var client = new ServerDrivenClientService();
                client.InitializeFromConnection(result, factory, log);
                Assert.IsNotNull(typeof(ServerDrivenClientService).GetField("_heldByConnection", Priv).GetValue(client), "precondition: the service took the messages");
                client.LeaveRoom();
                Assert.IsNull(typeof(ServerDrivenClientService).GetField("_heldByConnection", Priv).GetValue(client));
            }
            else
            {
                var service = new KlothoNetworkService();
                service.InitializeFromConnection(result, factory, log);
                Assert.IsNotNull(typeof(KlothoNetworkService).GetField("_heldByConnection", Priv).GetValue(service), "precondition: the service took the messages");
                service.LeaveRoom();
                Assert.IsNull(typeof(KlothoNetworkService).GetField("_heldByConnection", Priv).GetValue(service));
            }
            h.Reset();
        }

        [Test]
        public void AServiceThatLeavesBeforeItsFirstUpdate_ForgetsTheLinkLostBeforeIt([Values(false, true)] bool serverDriven)
        {
            var h = Playing(out var log);
            var transport = new TestTransport();
            var result = Connect(h, log, transport);
            transport.SimulateDisconnect(DisconnectReason.RemoteDisconnect);
            var factory = new CommandFactory();
            SessionPhase nextRoom;
            if (serverDriven)
            {
                var client = new ServerDrivenClientService();
                client.InitializeFromConnection(result, factory, log);
                client.LeaveRoom();
                client.JoinRoom("next");
                client.Update();
                nextRoom = client.Phase;
            }
            else
            {
                var service = new KlothoNetworkService();
                service.InitializeFromConnection(result, factory, log);
                service.LeaveRoom();
                service.JoinRoom("next");
                service.Update();
                nextRoom = service.Phase;
            }

            Assert.AreEqual(SessionPhase.Lobby, nextRoom);
            h.Reset();
        }
    }
}
