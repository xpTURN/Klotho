using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using xpTURN.Klotho.Logging;

using xpTURN.Klotho.ECS;

namespace xpTURN.Klotho.Core.Tests
{
    /// <summary>
    /// The participants an <see cref="EcsSimulation"/> reports are the player ids of its
    /// SessionParticipantComponent slots: one per player that ever joined, in slot order, and a
    /// player that left is still among them. A P2P roster rebuilt after a full state reads this
    /// list, so it has to survive a full-state round trip unchanged.
    /// </summary>
    [TestFixture]
    public class EcsParticipantSourceTests
    {
        private static readonly MethodInfo _handlePlayerJoinedMethod =
            typeof(KlothoEngine).GetMethod("HandlePlayerJoinedNotification",
                BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly MethodInfo _applyFullStateMethod =
            typeof(KlothoEngine).GetMethod("ApplyFullState", BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly FieldInfo _activePlayerIdsField =
            typeof(KlothoEngine).GetField("_activePlayerIds", BindingFlags.NonPublic | BindingFlags.Instance);

        private IKLogger _logger;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            var factory = KLoggerFactory.Create(b =>
            {
                b.SetMinimumLevel(KLogLevel.Warning);
                b.AddUnityDebug();
            });
            _logger = factory.CreateLogger("EcsParticipantSourceTests");
        }

        private KlothoEngine MakeEngine()
        {
            var engine = new KlothoEngine(new SimulationConfig(), new SessionConfig());
            engine.Initialize(new EcsSimulation(maxEntities: 16, maxRollbackTicks: 8, deltaTimeMs: 50), _logger);
            return engine;
        }

        private static void PlayerJoined(KlothoEngine engine, int playerId)
            => _handlePlayerJoinedMethod.Invoke(engine, new object[] { playerId });

        private static List<int> Participants(ISimulation simulation)
        {
            var ids = new List<int>();
            Assert.IsTrue(((IParticipantSource)simulation).TryCollectParticipantIds(ids),
                "an EcsSimulation always tracks its participants");
            return ids;
        }

        [Test]
        public void ASimulationNobodyJoined_ReportsNoParticipants()
        {
            var engine = MakeEngine();

            CollectionAssert.IsEmpty(Participants(engine.Simulation));
        }

        [Test]
        public void JoinedPlayers_AreReportedInSlotOrder()
        {
            var engine = MakeEngine();

            PlayerJoined(engine, 0);
            PlayerJoined(engine, 2);
            PlayerJoined(engine, 1);
            PlayerJoined(engine, 2);

            CollectionAssert.AreEqual(new[] { 0, 2, 1 }, Participants(engine.Simulation),
                "one entry per slot, in the order the slots were created");
        }

        [Test]
        public void APlayerThatLeft_IsStillAParticipant()
        {
            var engine = MakeEngine();
            PlayerJoined(engine, 0);
            PlayerJoined(engine, 1);
            PlayerJoined(engine, 2);

            engine.NotifyPlayerLeft(1);

            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Participants(engine.Simulation),
                "leaving takes a player out of the roster, not out of the state");
        }

        [Test]
        public void TheCollectedIds_AreAppendedToTheList()
        {
            var engine = MakeEngine();
            PlayerJoined(engine, 3);

            var ids = new List<int> { 9 };
            Assert.IsTrue(((IParticipantSource)engine.Simulation).TryCollectParticipantIds(ids));

            CollectionAssert.AreEqual(new[] { 9, 3 }, ids);
        }

        [Test]
        public void AFullStateRoundTrip_CarriesTheParticipants()
        {
            var source = MakeEngine();
            PlayerJoined(source, 0);
            PlayerJoined(source, 1);
            PlayerJoined(source, 2);
            source.NotifyPlayerLeft(1);
            byte[] state = ((EcsSimulation)source.Simulation).SerializeFullState();

            var target = MakeEngine();
            PlayerJoined(target, 0);
            ((EcsSimulation)target.Simulation).RestoreFromFullState(state);

            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, Participants(target.Simulation),
                "the restored state reports the participants of the state it was restored from");
        }

        // The roster is rebuilt against the network service's player list, and an engine can run without one.
        [TestCase("CorrectiveReset")]
        [TestCase("ResyncRequest")]
        [TestCase("LateJoin")]
        public void AFullStateWithParticipants_OnAnEngineWithoutANetworkService_LeavesTheRosterAsItIs(string reason)
        {
            var engine = MakeEngine();
            PlayerJoined(engine, 0);
            PlayerJoined(engine, 1);
            var roster = (List<int>)_activePlayerIdsField.GetValue(engine);
            var before = roster.ToArray();
            CollectionAssert.IsNotEmpty(Participants(engine.Simulation), "precondition: the state holds participants");
            var (data, hash) = ((EcsSimulation)engine.Simulation).SerializeFullStateWithHash();
            var applyReason = System.Enum.Parse(_applyFullStateMethod.GetParameters()[3].ParameterType, reason);

            object result = null;
            Assert.DoesNotThrow(() => result = _applyFullStateMethod.Invoke(
                engine, new object[] { engine.CurrentTick + 10, data, hash, applyReason }));

            Assert.AreEqual("Applied", result.ToString(), "precondition: the full state was applied");
            CollectionAssert.AreEqual(before, roster);
        }
    }
}
