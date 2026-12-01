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
    }
}
