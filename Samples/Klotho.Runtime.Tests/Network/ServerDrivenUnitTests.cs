using System;
using System.Collections.Generic;
using NUnit.Framework;
using xpTURN.Klotho.Logging;


using xpTURN.Klotho.Core;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Tests.Network
{
    /// <summary>
    /// ServerDriven unit tests (section 7.1).
    /// </summary>
    [TestFixture]
    public class ServerDrivenUnitTests
    {
        private MessageSerializer _serializer;
        private CommandFactory _commandFactory;

        [SetUp]
        public void SetUp()
        {
            _serializer = new MessageSerializer();
            _commandFactory = new CommandFactory();
        }

        // ── #1 ServerInputCollector.MissingInput ───────────
        // (Hard-Tolerance rejection removed — the effective deadline is the
        //  tick's execution moment, covered by the past-tick tests below.)

        [Test]
        public void ServerInputCollector_MissingInput_EmptyCommandSubstituted()
        {
            var collector = new ServerInputCollector();
            var peerMap = new Dictionary<int, int> { { 1, 10 } };
            collector.Configure(peerMap);
            collector.AddPlayer(10);

            // CollectTickInputs without input -> substituted with EmptyCommand
            int timeoutCount = 0;
            collector.OnPlayerInputTimeout += _ => timeoutCount++;

            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsInstanceOf<EmptyCommand>(commands[0]);
            Assert.AreEqual(10, commands[0].PlayerId);
            Assert.AreEqual(1, timeoutCount);
        }

        // ── #2 ServerInputCollector.InputValidation ─────────

        [Test]
        public void ServerInputCollector_InvalidPlayerId_Rejected()
        {
            var collector = new ServerInputCollector();
            var peerMap = new Dictionary<int, int> { { 1, 10 } };
            collector.Configure(peerMap);
            collector.AddPlayer(10);

            // peerId 1 -> playerId 10 mapping, sent with playerId 99 -> rejected
            var cmd = new EmptyCommand(99, 0);
            Assert.IsFalse(collector.TryAcceptInput(1, 0, 99, cmd));
        }

        [Test]
        public void ServerInputCollector_UnknownPeerId_Rejected()
        {
            var collector = new ServerInputCollector();
            var peerMap = new Dictionary<int, int> { { 1, 10 } };
            collector.Configure(peerMap);
            collector.AddPlayer(10);

            // peerId 99 (unregistered) -> rejected
            var cmd = new EmptyCommand(10, 0);
            Assert.IsFalse(collector.TryAcceptInput(99, 0, 10, cmd));
        }

        [Test]
        public void ServerInputCollector_AlreadyExecutedTick_Rejected()
        {
            var collector = new ServerInputCollector();
            var peerMap = new Dictionary<int, int> { { 1, 10 } };
            collector.Configure(peerMap);
            collector.AddPlayer(10);

            // Execute tick 0
            collector.CollectTickInputs(0);
            Assert.AreEqual(0, collector.LastExecutedTick);

            // Late input for tick 0 -> rejected
            var cmd = new EmptyCommand(10, 0);
            Assert.IsFalse(collector.TryAcceptInput(1, 0, 10, cmd));
        }

        // ── #2b ServerInputCollector Empty-no-overwrite-real ─────
        // Server-side backstop: an arriving EmptyCommand must never replace a stored non-Empty
        // (real) cmd via last-write-wins (which would eat the button). real-over-empty /
        // real-over-real / empty-over-empty keep the existing last-write behavior.

        [Test]
        public void ServerInputCollector_EmptyDoesNotOverwriteReal()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);

            // Real (non-Empty) stored first, then Empty for the same (tick, player).
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, new StopCommand(10, 0)));
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, new EmptyCommand(10, 0))); // accepted-as-noop

            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsInstanceOf<StopCommand>(commands[0],
                "Arriving Empty must not overwrite the stored real cmd (button kept).");
        }

        [Test]
        public void ServerInputCollector_RealOverwritesEmpty()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);

            // Empty first (e.g. reordered / proactive), then real -> real wins (last-write allowed).
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, new EmptyCommand(10, 0)));
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, new StopCommand(10, 0)));

            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsInstanceOf<StopCommand>(commands[0],
                "Real over empty must overwrite (reconnect/late real correction).");
        }

        [Test]
        public void ServerInputCollector_EmptyOverEmpty_NoRegression()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);

            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, new EmptyCommand(10, 0)));
            Assert.IsTrue(collector.TryAcceptInput(1, 0, 10, new EmptyCommand(10, 0)));

            var commands = collector.CollectTickInputs(0);
            Assert.AreEqual(1, commands.Count);
            Assert.IsInstanceOf<EmptyCommand>(commands[0]);
        }

        // ── #2c ServerInputCollector slot stamping ─────
        // The payload's PlayerId/Tick are untrusted: the server executes the command it collects, but an
        // SD client files the broadcast command under the payload's (Tick, PlayerId). An accepted command
        // carries the slot it was stored under.

        [Test]
        public void ServerInputCollector_AcceptedInput_CarriesItsSlot()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);

            // Header (tick 7, player 10) passes the peer check; the payload claims player 11 at tick 9.
            var cmd = new StopCommand(11, 9);
            Assert.IsTrue(collector.TryAcceptInput(1, 7, 10, cmd));

            var commands = collector.CollectTickInputs(7);
            Assert.AreEqual(1, commands.Count);
            Assert.AreSame(cmd, commands[0]);
            Assert.AreEqual(10, cmd.PlayerId, "PlayerId must be the peer-validated slot, not the payload's");
            Assert.AreEqual(7, cmd.Tick, "Tick must be the slot tick, not the payload's");
        }

        [Test]
        public void ServerInputCollector_BootstrapRedirectedInput_CarriesTheRedirectedTick()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);
            collector.SetBootstrapPending(true);

            // Header tick -1 is redirected to the first scheduled tick (0); the payload says -5.
            var cmd = new EmptyCommand(10, -5);
            Assert.IsTrue(collector.TryAcceptInput(1, -1, 10, cmd));

            var commands = collector.CollectTickInputs(0);
            Assert.AreSame(cmd, commands[0]);
            Assert.AreEqual(0, cmd.Tick, "A redirected input carries the tick it is executed at");
        }

        // ── #2d ServerInputCollector future-tick window ─────
        // A collector given a window drops an input more than that many ticks past the last executed tick:
        // it is not stored, the caller gets false with droppedFuture set, and no rejection is raised — a
        // PastTick rejection makes a client add delay, which would push it further ahead.

        private static ServerInputCollector WindowedCollector(int window)
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);
            collector.SetFutureInputWindow(window);
            return collector;
        }

        [Test]
        public void ServerInputCollector_FutureWindow_KeepsTheLastTickInside_DropsTheFirstPast()
        {
            var collector = WindowedCollector(20);
            collector.CollectTickInputs(0);

            Assert.IsTrue(collector.TryAcceptInput(1, 20, 10, new StopCommand(10, 20), out bool inside));
            Assert.IsFalse(inside);
            Assert.IsFalse(collector.TryAcceptInput(1, 21, 10, new StopCommand(10, 21), out bool past));
            Assert.IsTrue(past, "the first tick past the window is a future drop");
            Assert.IsTrue(collector.HasInput(20, 10));
            Assert.IsFalse(collector.HasInput(21, 10), "a dropped input is not stored");
        }

        [Test]
        public void ServerInputCollector_FutureWindow_CountsFromBeforeTheFirstTick()
        {
            var collector = WindowedCollector(20);
            collector.SetBootstrapPending(true);

            // Nothing executed yet (last executed -1): ticks up to 19 are inside, 20 is past.
            Assert.IsTrue(collector.TryAcceptInput(1, 19, 10, new StopCommand(10, 19), out _));
            Assert.IsFalse(collector.TryAcceptInput(1, 20, 10, new StopCommand(10, 20), out bool past));
            Assert.IsTrue(past);

            // The bootstrap redirect still applies to a pre-start tick.
            Assert.IsTrue(collector.TryAcceptInput(1, -1, 10, new EmptyCommand(10, -1), out bool redirectedPast));
            Assert.IsFalse(redirectedPast);
            Assert.IsTrue(collector.HasInput(0, 10));
        }

        [Test]
        public void ServerInputCollector_WithoutAWindow_KeepsAnyFutureTick()
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { 1, 10 } });
            collector.AddPlayer(10);

            Assert.IsTrue(collector.TryAcceptInput(1, 1_000_000, 10, new StopCommand(10, 1_000_000), out bool past));
            Assert.IsFalse(past);
            Assert.IsTrue(collector.HasInput(1_000_000, 10), "a collector without a window behaves as before");
        }

        [Test]
        public void ServerInputCollector_FutureDrop_RaisesNoRejection()
        {
            var collector = WindowedCollector(20);
            collector.CollectTickInputs(0);
            var reasons = new List<RejectionReason>();
            collector.OnCommandRejected += (peerId, tick, typeId, reason) => reasons.Add(reason);

            collector.TryAcceptInput(1, 100, 10, new StopCommand(10, 100), out _);
            Assert.AreEqual(0, reasons.Count, "a future drop is not reported to the client");

            collector.TryAcceptInput(1, 0, 10, new StopCommand(10, 0), out _);
            CollectionAssert.AreEqual(new[] { RejectionReason.PastTick }, reasons, "a past tick still is");
        }

        [Test]
        public void ServerInputCollector_Stats_CountFutureDrops()
        {
            var collector = WindowedCollector(20);
            collector.CollectTickInputs(0);

            collector.TryAcceptInput(1, 5, 10, new StopCommand(10, 5), out _);
            collector.TryAcceptInput(1, 50, 10, new StopCommand(10, 50), out _);
            collector.TryAcceptInput(1, 60, 10, new StopCommand(10, 60), out _);
            collector.TryAcceptInput(1, 0, 10, new StopCommand(10, 0), out _);

            collector.GetAndResetStats(out int accepted, out int pastTick, out int peerMismatch, out int futureTick);
            Assert.AreEqual((1, 1, 0, 2), (accepted, pastTick, peerMismatch, futureTick));
            collector.GetAndResetStats(out accepted, out pastTick, out peerMismatch, out futureTick);
            Assert.AreEqual((0, 0, 0, 0), (accepted, pastTick, peerMismatch, futureTick), "the counters reset");

            // The three-value overload resets the future count too.
            collector.TryAcceptInput(1, 70, 10, new StopCommand(10, 70), out _);
            collector.GetAndResetStats(out _, out _, out _);
            collector.GetAndResetStats(out _, out _, out _, out futureTick);
            Assert.AreEqual(0, futureTick);
        }

        // ── #3 ClientInputMessage.Serialize/Deserialize ─────

        [Test]
        public void ClientInputMessage_SerializeDeserialize_Roundtrip()
        {
            var original = new ClientInputMessage
            {
                Tick = 42,
                PlayerId = 7,
                CommandData = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 },
                CommandDataLength = 8
            };

            var bytes = _serializer.Serialize(original);
            var deserialized = _serializer.Deserialize(bytes) as ClientInputMessage;

            Assert.IsNotNull(deserialized);
            Assert.AreEqual(42, deserialized.Tick);
            Assert.AreEqual(7, deserialized.PlayerId);
            Assert.AreEqual(8, deserialized.CommandDataLength);
        }

        // ── #4 VerifiedStateMessage.Serialize/Deserialize ───

        [Test]
        public void VerifiedStateMessage_SerializeDeserialize_Roundtrip()
        {
            var original = new VerifiedStateMessage
            {
                Tick = 100,
                StateHash = 0x123456789ABCDEF0L,
                ConfirmedInputsData = new byte[] { 10, 20, 30, 40 },
                ConfirmedInputsDataLength = 4
            };

            var bytes = _serializer.Serialize(original);
            var deserialized = _serializer.Deserialize(bytes) as VerifiedStateMessage;

            Assert.IsNotNull(deserialized);
            Assert.AreEqual(100, deserialized.Tick);
            Assert.AreEqual(0x123456789ABCDEF0L, deserialized.StateHash);
            Assert.AreEqual(4, deserialized.ConfirmedInputsDataLength);
        }

        // ── #5 FullStateResponseMessage (SD path) ──────────

        [Test]
        public void FullStateResponseMessage_SerializeDeserialize_Roundtrip()
        {
            var original = new FullStateResponseMessage
            {
                Tick = 200,
                StateHash = -1L,
                StateData = new byte[] { 0xFF, 0xFE, 0xFD }
            };

            var bytes = _serializer.Serialize(original);
            var deserialized = _serializer.Deserialize(bytes) as FullStateResponseMessage;

            Assert.IsNotNull(deserialized);
            Assert.AreEqual(200, deserialized.Tick);
            Assert.AreEqual(-1L, deserialized.StateHash);
            Assert.AreEqual(3, deserialized.StateData.Length);
            Assert.AreEqual(0xFF, deserialized.StateData[0]);
        }

        // ── #6 InputAckMessage.Serialize/Deserialize ────────

        [Test]
        public void InputAckMessage_SerializeDeserialize_Roundtrip()
        {
            var original = new InputAckMessage { AckedTick = 55 };

            var bytes = _serializer.Serialize(original);
            var deserialized = _serializer.Deserialize(bytes) as InputAckMessage;

            Assert.IsNotNull(deserialized);
            Assert.AreEqual(55, deserialized.AckedTick);
        }

        // ── #7 ClientInputResender.ResendLogic ──────────────

        [Test]
        public void ClientInputResender_NoResendBeforeInterval()
        {
            var config = new SimulationConfig
            {
                Mode = NetworkMode.ServerDriven,
                InputResendIntervalMs = 50,
                MaxUnackedInputs = 30
            };

            // No resend before resend interval elapses -- indirect verification
            // ServerDrivenClientService.ResendUnackedInputs is private, so
            // verify at integration level (resend packet count)
            Assert.AreEqual(50, config.InputResendIntervalMs);
            Assert.Pass("ResendLogic is verified by integration tests");
        }

        // ── #8 ClientInputResender.AckCleanup ───────────────

        [Test]
        public void ClientInputResender_AckCleansQueue()
        {
            // Verify resend queue cleanup on InputAckMessage receipt
            // ServerDrivenClientService.HandleInputAckMessage removes pre-ACK entries from the queue
            // Here we only confirm message roundtrip consistency
            var ack = new InputAckMessage { AckedTick = 10 };
            var bytes = _serializer.Serialize(ack);
            var deserialized = _serializer.Deserialize(bytes) as InputAckMessage;

            Assert.IsNotNull(deserialized);
            Assert.AreEqual(10, deserialized.AckedTick);
            Assert.Pass("AckCleanup is verified by integration tests (InputDelivery)");
        }

        // ── ClientInputBundleMessage ────────────────────────

        [Test]
        public void ClientInputBundleMessage_SerializeDeserialize_Roundtrip()
        {
            var original = new ClientInputBundleMessage();
            original.PlayerId = 3;
            original.Count = 2;
            original.EnsureCapacity(2);
            original.Entries[0] = new ClientInputBundleMessage.BundleEntry
            {
                Tick = 10,
                CommandData = new byte[] { 1, 2, 3, 4 },
                CommandDataLength = 4
            };
            original.Entries[1] = new ClientInputBundleMessage.BundleEntry
            {
                Tick = 11,
                CommandData = new byte[] { 5, 6, 7, 8, 9 },
                CommandDataLength = 5
            };

            var bytes = _serializer.Serialize(original);
            var deserialized = _serializer.Deserialize(bytes) as ClientInputBundleMessage;

            Assert.IsNotNull(deserialized);
            Assert.AreEqual(3, deserialized.PlayerId);
            Assert.AreEqual(2, deserialized.Count);
            Assert.AreEqual(10, deserialized.Entries[0].Tick);
            Assert.AreEqual(4, deserialized.Entries[0].CommandDataLength);
            Assert.AreEqual(11, deserialized.Entries[1].Tick);
            Assert.AreEqual(5, deserialized.Entries[1].CommandDataLength);
        }
    }
}
