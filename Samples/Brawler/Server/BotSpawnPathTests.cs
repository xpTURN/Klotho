using System;

using Brawler;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.ECS.FSM;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;

namespace xpTURN.Klotho.BrawlerDedicatedServer.Tests
{
    /// <summary>
    /// Bots spawned the way a match spawns them — <c>BrawlerServerCallbacks</c> into
    /// <c>BrawlerSimSetup.InitializeWorldState</c> — come up with a running HFSM: each carries an
    /// <c>HFSMComponent</c>, and within a few hundred ticks at least one is in a state past Idle. A bot
    /// spawned without its HFSM initialized has no <c>HFSMComponent</c>, stays out of the bot system's
    /// filter and never changes state. Its leaf state reads -1, so "not Idle" alone would pass it.
    ///
    /// Run: dotnet run -- --test
    /// </summary>
    public static class BotSpawnPathTests
    {
        private static int _passed;
        private static int _failed;

        private const int BotCount = 3;

        public static int RunAll()
        {
            _passed = 0;
            _failed = 0;
            Console.WriteLine("\n=== BotSpawnPath Tests ===\n");

            using var loggerFactory = KLoggerFactory.Create(b =>
            {
                b.SetMinimumLevel(KLogLevel.Error);
                b.AddConsole();
            });
            var logger = loggerFactory.CreateLogger("BotSpawnPath");

            int bots = -1, withHfsm = -1, pastIdle = -1;
            string failure = null;
            try
            {
                var assets = BrawlerStageAssets.Load(logger);
                var setup = new KlothoFlowSetup
                {
                    Logger = logger,
                    Transport = new NullTransport(logger),
                    EnableReplayRecording = false,
                    CallbacksFactory = (_, __) => new SessionCallbacks(new BrawlerServerCallbacks(logger,
                        assets.CollidersFor(0), assets.NavMeshFor(0), maxPlayers: 4, botCount: BotCount,
                        dataAssets: assets.DataAssets, stageId: 0, rebakeSnapshot: assets.RebakeSnapshotFor(0)), null),
                };
                var session = new KlothoSessionFlow(setup).StartLocal(
                    new SimulationConfig(), new SessionConfig { MinPlayers = 1, CountdownDurationMs = 0, RandomSeed = 4242 });
                for (int i = 0; i < 400 && session.Engine.State != KlothoState.Running; i++)
                    session.Update(0.025f);
                for (int i = 0; i < 400; i++)
                    session.Update(0.025f);

                var frame = ((EcsSimulation)session.Simulation).Frame;
                bots = 0;
                withHfsm = 0;
                pastIdle = 0;
                var filter = frame.Filter<BotComponent>();
                while (filter.Next(out var entity))
                {
                    bots++;
                    if (frame.Has<HFSMComponent>(entity)) withHfsm++;
                    int leaf = HFSMManager.GetLeafStateId(ref frame, entity);
                    if (leaf > BotHFSMRoot.Idle && leaf <= BotHFSMRoot.Skill) pastIdle++;
                }
                session.Stop(saveReplay: false);
            }
            catch (Exception e)
            {
                failure = $"{e.GetType().Name}: {e.Message}";
            }

            Assert($"a match with {BotCount} bots runs without throwing{(failure != null ? " — " + failure : "")}",
                failure == null);
            Assert($"every bot is spawned with an HFSM ({bots} spawned, {withHfsm} with HFSM, of {BotCount}) "
                + $"and at least one is past Idle ({pastIdle})",
                bots == BotCount && withHfsm == BotCount && pastIdle > 0);

            Console.WriteLine($"\n=== BotSpawnPath results: {_passed} passed, {_failed} failed ===");
            return _failed;
        }

        private static void Assert(string name, bool condition)
        {
            if (condition) { _passed++; Console.WriteLine($"  PASS: {name}"); }
            else { _failed++; Console.WriteLine($"  FAIL: {name}"); }
        }
    }
}
