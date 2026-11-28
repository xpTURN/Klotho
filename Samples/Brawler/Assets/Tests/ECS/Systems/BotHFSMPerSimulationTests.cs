using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.ECS.FSM;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.Deterministic.Geometry;
using xpTURN.Klotho.Deterministic.Navigation;
using Brawler;

namespace xpTURN.Klotho.Tests.ECS.Systems
{
    /// <summary>
    /// Each simulation runs its bots on its own HFSM root: decisions built from its own data assets, and
    /// actions no other simulation writes into. A dedicated server ticks its rooms in parallel, so a root
    /// shared between simulations carries one room's assets and per-execution state into another.
    /// </summary>
    [TestFixture]
    public class BotHFSMPerSimulationTests
    {
        private const int MaxEntities      = 64;
        private const int MaxRollbackTicks = 10;
        private const int DeltaTimeMs      = 50;
        private const int GridHalf         = 10;

        private static readonly List<ICommand> NoCommands = new List<ICommand>();

        /// <summary>The bot root the given simulation runs its bots on.</summary>
        private static HFSMRoot RootOf(EcsSimulation sim) => sim.GetSystem<BotFSMSystem>().Root;

        private static FPNavMesh BuildGridStage(int half)
        {
            FP64 lo = FP64.FromInt(-half), hi = FP64.FromInt(half);
            var vertices = new[]
            {
                new FPVector3(lo, FP64.Zero, lo),
                new FPVector3(hi, FP64.Zero, lo),
                new FPVector3(hi, FP64.Zero, hi),
                new FPVector3(lo, FP64.Zero, hi),
            };
            var xs = new long[vertices.Length];
            var zs = new long[vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                xs[i] = FPGeoPredicates.Snap(vertices[i].x);
                zs[i] = FPGeoPredicates.Snap(vertices[i].z);
            }
            int[] tris = FPConstrainedDelaunay.Triangulate(xs, zs, null, eraseOuterAndHoles: false);
            return FPNavMeshBuildPipeline.Build(
                vertices, tris, new int[tris.Length / 3], 1.0, null, bakeAgentRadius: 0.5);
        }

        /// <summary>
        /// A simulation with navigation, so a bot that picks a destination can move. The default difficulty
        /// assets carry an evade knockback threshold of 0, which makes every bot evade; the threshold and
        /// margin are set here so the stage boundary decides.
        /// </summary>
        private static EcsSimulation CreateSimulation(FP64? stageBoundary = null)
        {
            FPNavMesh mesh = BuildGridStage(GridHalf);
            var query = new FPNavMeshQuery(mesh, null);
            var agents = new FPNavAgentSystem(mesh, query, new FPNavMeshPathfinder(mesh, query, null),
                                              new FPNavMeshFunnel(mesh, query, null), null);
            var bots = new BotFSMSystem(agents);
            bots.SetQuery(query);

            var dataAssets = BrawlerSimSetup.CreateDefaultDataAssets();
            foreach (var asset in dataAssets)
            {
                if (asset is BotDifficultyAsset difficulty)
                {
                    difficulty.EvadeKnockbackPct = 100;
                    difficulty.EvadeMargin       = FP64.One;
                }
                else if (asset is BotBehaviorAsset behavior && stageBoundary.HasValue)
                {
                    behavior.StageBoundary = stageBoundary.Value;
                }
            }

            var sim = new EcsSimulation(MaxEntities, MaxRollbackTicks, DeltaTimeMs);
            BrawlerSimSetup.RegisterSystems(sim, logger: null, dataAssets: dataAssets, botFSMSystem: bots,
                                            rebakeContext: BrawlerBuildingShapes.CreateContext(mesh, null));
            sim.Initialize();

            var seedEntity = sim.Frame.CreateEntity();
            sim.Frame.Add(seedEntity, new RandomSeedComponent { Seed = 12345UL });
            var timerEntity = sim.Frame.CreateEntity();
            sim.Frame.Add(timerEntity, new GameTimerStateComponent
            {
                StartTick = -1,
                LastReportedSeconds = -1,
                GameOverFired = false,
            });
            return sim;
        }

        private static EntityRef SpawnBot(EcsSimulation sim, int playerId, FPVector2 spawnPos)
        {
            var frame = sim.Frame;
            var entity = frame.CreateEntity(WarriorPrototype.Id);

            ref var character = ref frame.Get<CharacterComponent>(entity);
            character.PlayerId       = playerId;
            character.CharacterClass = 0; // Warrior
            character.StockCount     = 3;

            ref var owner = ref frame.Get<OwnerComponent>(entity);
            owner.OwnerId = playerId;

            ref var transform = ref frame.Get<TransformComponent>(entity);
            transform.Position = new FPVector3(spawnPos.x, FP64.Zero, spawnPos.y);

            frame.Add(entity, new BotComponent
            {
                State      = (byte)BotStateId.Idle,
                Difficulty = (byte)BotDifficulty.Normal,
            });
            frame.Add(entity, new SpawnMarkerComponent { PlayerId = playerId, SpawnPosition = spawnPos });

            HFSMManager.Init(ref frame, entity, RootOf(sim));
            return entity;
        }

        private static int LeafOf(EcsSimulation sim, EntityRef entity)
        {
            var frame = sim.Frame;
            return HFSMManager.GetLeafStateId(ref frame, entity);
        }

        private static AIAction SkillUpdateOf(EcsSimulation sim)
        {
            foreach (var state in RootOf(sim).States)
                if (state != null && state.StateId == BotHFSMRoot.Skill)
                    return state.OnUpdateActions[0];
            Assert.Fail("the bot root has no Skill state");
            return null;
        }

        /// <summary>Records the player id of the command it receives; with <c>hold</c>, reads it only after
        /// <see cref="Release"/> is set.</summary>
        private sealed class HeldCommandSystem : ICommandSystem
        {
            private readonly bool _hold;
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            public int SeenPlayerId = -1;

            public HeldCommandSystem(bool hold) => _hold = hold;

            public void OnCommand(ref Frame frame, ICommand command)
            {
                Entered.Set();
                if (_hold) Release.Wait(5000);
                SeenPlayerId = ((PlayerInputCommand)command).PlayerId;
            }
        }

        [Test]
        public void EachSimulation_HasItsOwnBotRoot_OfTheSameShape()
        {
            var first  = CreateSimulation();
            var second = CreateSimulation();
            var a = RootOf(first);
            var b = RootOf(second);

            Assert.AreNotSame(a, b, "two simulations must not share a bot root");
            Assert.AreEqual(BotHFSMRoot.Id, a.RootId);
            Assert.AreEqual(a.RootId, b.RootId);
            Assert.AreEqual(a.States.Length, b.States.Length);
            for (int i = 0; i < a.States.Length; i++)
            {
                Assert.AreEqual(a.States[i]?.StateId, b.States[i]?.StateId);
                Assert.AreEqual(a.States[i]?.Name, b.States[i]?.Name);
            }
            Assert.IsTrue(HFSMRoot.Has(BotHFSMRoot.Id), "the HFSM window finds bot roots through the registry");
        }

        [Test]
        public void EachSimulation_DecidesWithItsOwnBotAssets()
        {
            var wide   = CreateSimulation();                       // stage boundary 18 (asset default)
            var narrow = CreateSimulation(FP64.FromInt(8));
            var spawn  = new FPVector2(FP64.FromInt(7), FP64.Zero);
            var wideBot   = SpawnBot(wide, 5, spawn);
            var narrowBot = SpawnBot(narrow, 5, spawn);

            wide.Tick(NoCommands);
            narrow.Tick(NoCommands);

            Assert.AreNotEqual(BotHFSMRoot.Evade, LeafOf(wide, wideBot),
                "x = 7 is inside 18 - 1, so this bot has no edge to evade");
            Assert.AreEqual(BotHFSMRoot.Evade, LeafOf(narrow, narrowBot),
                "x = 7 is at 8 - 1, the edge of this simulation's own stage boundary");
        }

        [Test]
        public void SkillCommands_OfTwoSimulations_DoNotMix()
        {
            var first  = CreateSimulation();
            var second = CreateSimulation();
            var firstBot  = SpawnBot(first, 5, new FPVector2(FP64.Zero, FP64.Zero));
            var secondBot = SpawnBot(second, 6, new FPVector2(FP64.Zero, FP64.Zero));
            var firstSkill  = SkillUpdateOf(first);
            var secondSkill = SkillUpdateOf(second);

            var held = new HeldCommandSystem(hold: true);
            var free = new HeldCommandSystem(hold: false);
            var worker = new Thread(() =>
            {
                var context = new AIContext { Frame = first.Frame, Entity = firstBot, CommandSystem = held };
                firstSkill.Execute(ref context);
            });
            worker.Start();
            Assert.IsTrue(held.Entered.Wait(5000), "the first bot's skill never reached OnCommand");

            var secondContext = new AIContext { Frame = second.Frame, Entity = secondBot, CommandSystem = free };
            secondSkill.Execute(ref secondContext);
            held.Release.Set();
            Assert.IsTrue(worker.Join(5000), "the first bot's skill did not finish");

            Assert.AreEqual(6, free.SeenPlayerId);
            Assert.AreEqual(5, held.SeenPlayerId,
                "the first bot's command carried the second bot's id: the two simulations write one command object");
        }
    }
}
