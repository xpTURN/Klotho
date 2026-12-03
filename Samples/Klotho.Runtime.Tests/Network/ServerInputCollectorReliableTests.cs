using System.Collections.Generic;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Tests.Network
{
    /// <summary>
    /// ServerInputCollector reliable inbox: authoritative tick placement, per-player high-water
    /// sequence dedup, peer↔player validation (past-tick check not applicable — no client tick).
    /// </summary>
    [TestFixture]
    public class ServerInputCollectorReliableTests
    {
        // Minimal reliable-command double (CommandBase so the collector can stamp commit Tick;
        // PlayerId/Tick inherited, SerializeData/DeserializeData are the only abstract members).
        private sealed class FakeReliable : CommandBase, IReliableCommand
        {
            public override int CommandTypeId => 4242;
            public int OrderKey => 0;
            public int SequenceNumber { get; set; }
            protected override void SerializeData(ref SpanWriter writer) { }
            protected override void DeserializeData(ref SpanReader reader) { }
        }

        private static ServerInputCollector NewCollector(int peerId, int playerId)
        {
            var collector = new ServerInputCollector();
            collector.Configure(new Dictionary<int, int> { { peerId, playerId } });
            collector.AddPlayer(playerId);
            return collector;
        }

        [Test]
        public void TryAcceptReliable_PeerMismatch_Rejected()
        {
            var c = NewCollector(peerId: 0, playerId: 0);
            var cmd = new FakeReliable { PlayerId = 0, SequenceNumber = 1 };
            // peerId 9 is not mapped to playerId 0 → spoof/unregistered.
            Assert.IsFalse(c.TryAcceptReliable(peerId: 9, playerId: 0, sequenceNumber: 1, cmd),
                "PeerMismatch must reject reliable submit (security)");
        }

        [Test]
        public void TryAcceptReliable_DuplicateSeq_Ignored()
        {
            var c = NewCollector(0, 0);
            Assert.IsTrue(c.TryAcceptReliable(0, 0, 1, new FakeReliable { PlayerId = 0, SequenceNumber = 1 }),
                "first seq accepted");
            Assert.IsFalse(c.TryAcceptReliable(0, 0, 1, new FakeReliable { PlayerId = 0, SequenceNumber = 1 }),
                "seq <= high-water is a duplicate resend → ignored");
            Assert.IsTrue(c.TryAcceptReliable(0, 0, 2, new FakeReliable { PlayerId = 0, SequenceNumber = 2 }),
                "higher seq accepted");
        }

        [Test]
        public void CollectTickInputs_PlacesReliableAtExecutedTick()
        {
            var c = NewCollector(0, 0);
            var rel = new FakeReliable { PlayerId = 0, SequenceNumber = 1 };
            c.TryAcceptReliable(0, 0, 1, rel);

            var batch = c.CollectTickInputs(tick: 7);

            Assert.Contains(rel, batch, "drained reliable must be placed into the executed tick's batch");
            Assert.AreEqual(7, rel.Tick, "commit tick must be stamped onto the reliable command");

            // Inbox drained — next tick has no leftover reliable (only the empty player slot).
            var next = c.CollectTickInputs(tick: 8);
            Assert.IsFalse(next.Contains(rel), "reliable must not be re-placed on a later tick (drained once)");
        }

        // ── the inbox limit ──

        private static int Pending(ServerInputCollector c, int tick, int playerId)
        {
            int count = 0;
            foreach (var cmd in c.CollectTickInputs(tick))
                if (cmd is FakeReliable && cmd.PlayerId == playerId)
                    count++;
            return count;
        }

        [Test]
        public void TryAcceptReliable_PastTheLimit_Overflows_AndDropsThePending()
        {
            var c = NewCollector(0, 0);
            c.SetReliableInboxLimit(3);
            for (int seq = 0; seq < 3; seq++)
            {
                Assert.IsTrue(c.TryAcceptReliable(0, 0, seq, new FakeReliable { SequenceNumber = seq }, out bool under));
                Assert.IsFalse(under);
            }
            Assert.IsFalse(c.TryAcceptReliable(0, 0, 3, new FakeReliable { SequenceNumber = 3 }, out bool overflow));
            Assert.IsTrue(overflow, "the fourth pending command overflows a limit of three");
            Assert.AreEqual(0, Pending(c, 5, 0), "the overflowing player's pending commands are dropped");
        }

        [Test]
        public void TryAcceptReliable_ADuplicate_DoesNotCountTowardTheLimit()
        {
            var c = NewCollector(0, 0);
            c.SetReliableInboxLimit(3);
            Assert.IsTrue(c.TryAcceptReliable(0, 0, 0, new FakeReliable { SequenceNumber = 0 }, out _));
            Assert.IsTrue(c.TryAcceptReliable(0, 0, 1, new FakeReliable { SequenceNumber = 1 }, out _));
            Assert.IsFalse(c.TryAcceptReliable(0, 0, 1, new FakeReliable { SequenceNumber = 1 }, out bool duplicateOverflow));
            Assert.IsFalse(duplicateOverflow, "a duplicate is not an overflow");
            Assert.IsTrue(c.TryAcceptReliable(0, 0, 2, new FakeReliable { SequenceNumber = 2 }, out _), "the third distinct command fits");
        }

        [Test]
        public void TryAcceptReliable_WithoutALimit_KeepsEveryCommand()
        {
            var c = NewCollector(0, 0);
            for (int seq = 0; seq < 200; seq++)
                Assert.IsTrue(c.TryAcceptReliable(0, 0, seq, new FakeReliable { SequenceNumber = seq }));
            Assert.AreEqual(200, Pending(c, 5, 0));
        }

        [Test]
        public void ClearReliableState_DropsThePending_AndForgetsTheSequence()
        {
            var c = NewCollector(0, 0);
            Assert.IsTrue(c.TryAcceptReliable(0, 0, 1000, new FakeReliable { SequenceNumber = 1000 }));
            c.ClearReliableState(0);
            Assert.AreEqual(0, Pending(c, 5, 0), "the pending command is gone");
            Assert.IsTrue(c.TryAcceptReliable(0, 0, 0, new FakeReliable { SequenceNumber = 0 }), "sequence 0 is new again");
            Assert.AreEqual(1, Pending(c, 6, 0));
        }

        // ── a player's commands whose ordering keys sort against their sequence ──
        // A client takes a tick's commands in ordering-key order and drops a reliable command whose sequence is not
        // above the last one it took from that player. A player's command that would sort before the one placed last
        // on a tick waits for the next tick, and so do the player's commands after it.

        private sealed class OrderedFake : CommandBase, IReliableCommand
        {
            private readonly int _typeId;
            private readonly int _orderKey;

            public OrderedFake(int typeId, int orderKey)
            {
                _typeId = typeId;
                _orderKey = orderKey;
            }

            public override int CommandTypeId => _typeId;
            public int OrderKey => _orderKey;
            public int SequenceNumber { get; set; }
            protected override void SerializeData(ref SpanWriter writer) { }
            protected override void DeserializeData(ref SpanReader reader) { }
        }

        // X sorts before Y by type id, Y before Z by OrderKey.
        private static OrderedFake X(int seq) => new OrderedFake(4241, 0) { SequenceNumber = seq };
        private static OrderedFake Y(int seq) => new OrderedFake(4243, 0) { SequenceNumber = seq };
        private static OrderedFake Z(int seq) => new OrderedFake(4244, 1) { SequenceNumber = seq };

        private const int Player = 1;

        private static ServerInputCollector Holding(params OrderedFake[] commands)
        {
            var c = NewCollector(peerId: 0, playerId: Player);
            foreach (var cmd in commands)
                Assert.IsTrue(c.TryAcceptReliable(0, Player, cmd.SequenceNumber, cmd));
            return c;
        }

        // The player's reliable commands placed on the tick, in placement order.
        private static List<ICommand> Placed(ServerInputCollector c, int tick, int playerId = Player)
        {
            var placed = new List<ICommand>();
            foreach (var cmd in c.CollectTickInputs(tick))
                if (cmd is IReliableCommand && cmd.PlayerId == playerId)
                    placed.Add(cmd);
            return placed;
        }

        [Test]
        public void ACommandSortingBeforeThePlacedOne_WaitsForTheNextTick()
        {
            var y0 = Y(0);
            var x1 = X(1);
            var c = Holding(y0, x1);

            CollectionAssert.AreEqual(new ICommand[] { y0 }, Placed(c, 10));
            CollectionAssert.AreEqual(new ICommand[] { x1 }, Placed(c, 11));
            Assert.AreEqual(11, x1.Tick, "the deferred command is stamped with the tick it is placed on");
        }

        [Test]
        public void ACommandSortingAfterTheOneThatWaits_WaitsWithIt()
        {
            var y0 = Y(0);
            var x1 = X(1);
            var z2 = Z(2);
            var c = Holding(y0, x1, z2);

            CollectionAssert.AreEqual(new ICommand[] { y0 }, Placed(c, 10), "the later sequence is not placed ahead of the one that waits");
            CollectionAssert.AreEqual(new ICommand[] { x1, z2 }, Placed(c, 11));
        }

        [Test]
        public void ACommandWhoseOrderKeySortsBeforeThePlacedOne_WaitsForTheNextTick()
        {
            var z0 = Z(0);
            var y1 = Y(1);
            var c = Holding(z0, y1);

            CollectionAssert.AreEqual(new ICommand[] { z0 }, Placed(c, 10));
            CollectionAssert.AreEqual(new ICommand[] { y1 }, Placed(c, 11));
        }

        [Test]
        public void CommandsSortingInSequenceOrder_ShareATick()
        {
            var x0 = X(0);
            var y1 = Y(1);
            var z2 = Z(2);
            var c = Holding(x0, y1, z2);

            CollectionAssert.AreEqual(new ICommand[] { x0, y1, z2 }, Placed(c, 10));
        }

        // The payload PlayerId is the client's and is not trusted; the player id the collector stamps is 1 here.
        [Test]
        public void CommandsOfOneTypeInSequenceOrder_ShareATick_WhateverPlayerIdTheyCarry()
        {
            var c = NewCollector(peerId: 0, playerId: Player);
            for (int seq = 0; seq < 64; seq++)
                Assert.IsTrue(c.TryAcceptReliable(0, Player, seq, new OrderedFake(4243, 0) { PlayerId = 0, SequenceNumber = seq }));

            Assert.AreEqual(64, Placed(c, 10).Count);
            Assert.AreEqual(0, Placed(c, 11).Count);
        }

        [Test]
        public void CommandsHeldByThePlacementFloor_KeepTheirSequenceOrder()
        {
            var y0 = Y(0);
            var x1 = X(1);
            var c = Holding(y0, x1);
            c.SetReliablePlacementFloor(Player, 12);

            Assert.AreEqual(0, Placed(c, 10).Count);
            Assert.AreEqual(0, Placed(c, 11).Count);
            CollectionAssert.AreEqual(new ICommand[] { y0 }, Placed(c, 12));
            CollectionAssert.AreEqual(new ICommand[] { x1 }, Placed(c, 13));
        }

        [Test]
        public void APlayerWhoseCommandWaits_DoesNotHoldBackAnotherPlayer()
        {
            var c = new ServerInputCollector();
            c.Configure(new Dictionary<int, int> { { 0, 1 }, { 1, 2 } });
            c.AddPlayer(1);
            c.AddPlayer(2);
            var y0 = Y(0);
            var x1 = X(1);
            var other0 = Y(0);
            var other1 = Y(1);
            Assert.IsTrue(c.TryAcceptReliable(0, 1, 0, y0));
            Assert.IsTrue(c.TryAcceptReliable(0, 1, 1, x1));
            Assert.IsTrue(c.TryAcceptReliable(1, 2, 0, other0));
            Assert.IsTrue(c.TryAcceptReliable(1, 2, 1, other1));

            var tick10 = c.CollectTickInputs(10);
            CollectionAssert.Contains(tick10, y0);
            CollectionAssert.DoesNotContain(tick10, x1);
            CollectionAssert.Contains(tick10, other0);
            CollectionAssert.Contains(tick10, other1);
            CollectionAssert.Contains(c.CollectTickInputs(11), x1);
        }
    }
}
