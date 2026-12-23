using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;

namespace xpTURN.Klotho.Helper.Tests
{
    /// <summary>
    /// The test simulation's full state carries no tick, and the engine saves a snapshot right after a restore, before
    /// the tests align the simulation to the restored tick. Aligned, the simulation holds that snapshot under the
    /// restored tick and none below it, as a simulation whose state carries its tick does; an alignment with no restore
    /// before it moves only the tick.
    /// </summary>
    [TestFixture]
    public class TestSimulationAlignTickTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo StateSnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo ParticipantSnapshotsField = typeof(TestSimulation).GetField("_participantSnapshots", Priv);

        static int[] StateLabels(TestSimulation sim) =>
            ((Dictionary<int, long>)StateSnapshotsField.GetValue(sim)).Keys.OrderBy(k => k).ToArray();

        static int[] ParticipantLabels(TestSimulation sim) =>
            ((Dictionary<int, int[]>)ParticipantSnapshotsField.GetValue(sim)).Keys.OrderBy(k => k).ToArray();

        static TestSimulation Simulation()
        {
            var sim = new TestSimulation { UseDeterministicHash = true, TrackParticipants = true };
            sim.Initialize();
            sim.SeedParticipants(new[] { 1, 2 });
            return sim;
        }

        // The engine's order every tick: a snapshot, then the tick.
        static void Run(TestSimulation sim, int ticks)
        {
            var none = new List<ICommand>();
            for (int i = 0; i < ticks; i++)
            {
                sim.SaveSnapshot();
                sim.Tick(none);
            }
        }

        // The full state of another simulation at `tick`, whose state and participants differ from a fresh one's.
        static (byte[] Data, long Hash) StateAt(int tick)
        {
            var source = Simulation();
            Run(source, tick);
            source.DivergeState();
            source.SeedParticipants(new[] { 1, 2, 3 });
            return source.SerializeFullStateWithHash();
        }

        // The engine's order on a full state: the restore and a snapshot, then the tests' alignment.
        static void RestoreAndAlign(TestSimulation sim, byte[] data, int tick)
        {
            sim.RestoreFromFullState(data);
            sim.SaveSnapshot();
            sim.AlignTick(tick);
        }

        [Test]
        public void ASimulationBehindTheRestoredTick_KeepsNoRollbackTargetBelowIt()
        {
            const int behind = 10, restored = 30;
            var sim = Simulation();
            Run(sim, behind);
            var (data, hash) = StateAt(restored);

            RestoreAndAlign(sim, data, restored);

            Assert.AreEqual(-1, sim.GetNearestRollbackTick(restored - 1), "the rollback target below the restored tick");
            Assert.AreEqual(restored, sim.GetNearestRollbackTick(restored), "the rollback target at the restored tick");
            CollectionAssert.AreEqual(new[] { restored }, StateLabels(sim), "the state snapshots");
            CollectionAssert.AreEqual(new[] { restored }, ParticipantLabels(sim), "the participant snapshots");
            sim.Rollback(restored);
            Assert.AreEqual(hash, sim.GetStateHash(), "the state rolled back to the restored tick");
        }

        [Test]
        public void ASimulationAheadOfTheRestoredTick_KeepsNoSnapshotUnderItsOldTick()
        {
            const int ahead = 40, restored = 30;
            var sim = Simulation();
            Run(sim, ahead);
            var (data, hash) = StateAt(restored);

            RestoreAndAlign(sim, data, restored);

            Assert.AreEqual(restored, sim.GetNearestRollbackTick(ahead), "the rollback target at the old tick");
            Assert.AreEqual(restored, sim.GetNearestRollbackTick(restored), "the rollback target at the restored tick");
            CollectionAssert.AreEqual(new[] { restored }, StateLabels(sim), "the state snapshots");
            CollectionAssert.AreEqual(new[] { restored }, ParticipantLabels(sim), "the participant snapshots");
            sim.Rollback(restored);
            Assert.AreEqual(hash, sim.GetStateHash(), "the state rolled back to the restored tick");
        }

        // With no restore since the last alignment — none at all, or one already aligned — the alignment moves only the tick.
        [TestCase(false)]
        [TestCase(true)]
        public void AnAlignmentWithNoRestoreBeforeIt_MovesOnlyTheTick(bool afterAnAlignedRestore)
        {
            var sim = Simulation();
            Run(sim, 10);
            if (afterAnAlignedRestore)
            {
                RestoreAndAlign(sim, StateAt(30).Data, 30);
                Run(sim, 5);
            }
            var stateLabels = StateLabels(sim);
            var participantLabels = ParticipantLabels(sim);

            sim.AlignTick(sim.CurrentTick + 15);

            CollectionAssert.AreEqual(stateLabels, StateLabels(sim), "the state snapshots");
            CollectionAssert.AreEqual(participantLabels, ParticipantLabels(sim), "the participant snapshots");
            Assert.AreEqual(afterAnAlignedRestore ? 50 : 25, sim.CurrentTick, "the tick");
        }
    }
}
