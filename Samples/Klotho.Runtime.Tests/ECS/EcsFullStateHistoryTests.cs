using System.Collections.Generic;
using NUnit.Framework;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.ECS.Tests
{
    /// <summary>
    /// <see cref="EcsSimulation"/> serializes the full state of a tick its ring still holds: the hash is the one the
    /// simulation had at that tick, the live state is left as it was, and a simulation that restores the state and runs
    /// the ticks that follow reaches the live hash. A tick past the ring is refused.
    /// </summary>
    [TestFixture]
    public class EcsFullStateHistoryTests
    {
        private const int MaxEntities = 256;
        private const int MaxRollbackTicks = 16;
        private const int DeltaTimeMs = 25;
        private const int TicksRun = 20;
        private const int TicksBack = 6;

        // One entity a tick, at the tick's x.
        private sealed class Spawner : ISystem
        {
            public void Update(ref Frame frame)
            {
                var e = frame.CreateEntity();
                frame.Add(e, new TransformComponent { Position = new FPVector3(FP64.FromInt(frame.Tick), FP64.Zero, FP64.Zero), Scale = FPVector3.One });
            }
        }

        // A system whose own state rides in the snapshots.
        private sealed class Stateful : ISystem, ISnapshotParticipant
        {
            public long State = 1;
            public void Update(ref Frame frame) { State = State * 31 + frame.Tick; }
            public int GetSnapshotSize() => 8;
            public void SaveSnapshot(ref SpanWriter writer) => writer.WriteInt64(State);
            public void RestoreSnapshot(ref SpanReader reader) => State = reader.ReadInt64();
        }

        private static (EcsSimulation sim, Stateful stateful) NewSimulation(bool participant)
        {
            var sim = new EcsSimulation(MaxEntities, MaxRollbackTicks, DeltaTimeMs);
            sim.AddSystem(new Spawner(), SystemPhase.Update);
            Stateful stateful = null;
            if (participant)
            {
                stateful = new Stateful();
                sim.AddSystem(stateful, SystemPhase.Update);
            }
            sim.Initialize();
            return (sim, stateful);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void APastTick_IsServedWithItsHash_AndTheLiveStateStays(bool participant)
        {
            var (sim, stateful) = NewSimulation(participant);
            var empty = new List<ICommand>();
            var hashAt = new Dictionary<int, long>();
            for (int i = 0; i < TicksRun; i++)
            {
                hashAt[sim.CurrentTick] = sim.GetStateHash();
                sim.SaveSnapshot();
                sim.Tick(empty);
            }
            int head = sim.CurrentTick;
            long liveHash = sim.GetStateHash();
            long liveState = stateful?.State ?? 0;
            int past = head - TicksBack;

            Assert.IsTrue(((IFullStateHistory)sim).TrySerializeFullStateAt(past, out var data, out long hash), "a tick the ring holds");
            Assert.AreEqual(hashAt[past], hash, "the hash at that tick");
            Assert.AreEqual(head, sim.CurrentTick, "the live tick");
            Assert.AreEqual(liveHash, sim.GetStateHash(), "the live hash");
            if (stateful != null)
                Assert.AreEqual(liveState, stateful.State, "the live system state");
            Assert.IsFalse(((IFullStateHistory)sim).TrySerializeFullStateAt(head - TicksRun, out _, out _), "the first tick, which the ring no longer holds");

            var (other, _) = NewSimulation(participant);
            other.RestoreFromFullState(data);
            Assert.AreEqual(past, other.CurrentTick, "the restored tick");
            Assert.AreEqual(hash, other.GetStateHash(), "the restored hash");
            for (int i = 0; i < TicksBack; i++)
            {
                other.SaveSnapshot();
                other.Tick(empty);
            }
            Assert.AreEqual(liveHash, other.GetStateHash(), "the hash after running to the head");
        }
    }
}
