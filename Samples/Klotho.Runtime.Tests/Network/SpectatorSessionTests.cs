using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.Deterministic.Navigation;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// What a spectator's engine does as a player's does: it drops the commands no rollback can need, it finishes a full
    /// state it takes (the match end the state holds, the navmesh, OnFullStateApplied), and it raises OnFrameVerified for
    /// the ticks it verifies. Peer-to-peer and server-driven.
    ///
    /// Every peer is a KlothoSession with an EcsSimulation.
    /// </summary>
    [TestFixture]
    public class SpectatorSessionTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const float FrameTime = 0.025f;
        const int RollbackTicks = 50;

        // Each player's commands move its body. The match ends at EndAt, and a building stands from BuildAt.
        sealed class Game : ISimulationCallbacks, IViewCallbacks, ICommandSystem
        {
            public int EndAt, BuildAt, Seq, StatesApplied, LowestTickRun = int.MaxValue;
            public bool Throws;
            public Mesh Mesh;
            public readonly List<bool> BuildingAtApplied = new List<bool>();
            public readonly List<int> AppliedAt = new List<int>();

            public void RegisterSystems(EcsSimulation simulation)
            {
                simulation.AddSystem(this, SystemPhase.PreUpdate);
                if (EndAt > 0)
                    simulation.AddSystem(new EndSystem { At = EndAt }, SystemPhase.PreUpdate);
                if (BuildAt > 0)
                {
                    Mesh = new Mesh(BuildAt + 5);
                    simulation.AddSystem(new BuildSystem { At = BuildAt }, SystemPhase.PreUpdate);
                    simulation.AddSystem(Mesh.Driver, SystemPhase.PreUpdate);
                    simulation.AddSystem(Mesh, SystemPhase.PreUpdate);
                }
            }

            public void OnInitializeWorld(IKlothoEngine engine)
            {
                for (int player = 0; player < 4; player++)
                {
                    var body = engine.InitFrame.CreateEntity();
                    engine.InitFrame.Add(body, new OwnerComponent { OwnerId = player });
                    engine.InitFrame.Add(body, new TransformComponent());
                }
            }

            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }

            public void OnCommand(ref Frame frame, ICommand command)
            {
                LowestTickRun = Math.Min(LowestTickRun, frame.Tick);
                if (!(command is ColdReconnectContinuousCommand move))
                    return;
                var filter = frame.Filter<OwnerComponent, TransformComponent>();
                while (filter.Next(out var body))
                {
                    if (frame.GetReadOnly<OwnerComponent>(body).OwnerId != move.PlayerId)
                        continue;
                    ref var transform = ref frame.Get<TransformComponent>(body);
                    transform.Position.x = transform.Position.x + FP64.FromInt(move.Seq % 7 + 1);
                }
            }

            public void OnPollInput(int playerId, int tick, ICommandSender sender)
            {
                var move = CommandPool.Get<ColdReconnectContinuousCommand>();
                move.PlayerId = playerId;
                move.Tick = tick;
                move.Seq = Seq++;
                sender.Send(move);
            }

            public void OnFullStateApplied(IKlothoEngine engine, Frame frame)
            {
                StatesApplied++;
                AppliedAt.Add(engine.CurrentTick - frame.Tick);
                if (Mesh != null)
                    BuildingAtApplied.Add(Mesh.HasBuilding);
                if (Throws)
                    throw new InvalidOperationException("the game's hook");
            }

            public void OnGameStart(IKlothoEngine engine) { }
            public void OnTickExecuted(int tick) { }
            public void OnLateJoinActivated(IKlothoEngine engine) { }
        }

        sealed class EndEvent : SimulationEvent, IMatchEndEvent
        {
            public override int EventTypeId => 9_999_129;
            public override EventMode Mode => EventMode.Synced;
            public override long GetContentHash() => (long)EventTypeId << 32;
            public int WinnerPlayerId => 1;
            public FixedString32 Reason => default;
        }

        sealed class EndSystem : ISystem
        {
            public int At;

            public void Update(ref Frame frame)
            {
                ref var end = ref frame.GetSingleton<MatchEndStateComponent>();
                if (frame.Tick < At || end.Ended)
                    return;
                end.Ended = true;
                end.WinnerPlayerId = 1;
                frame.EventRaiser?.RaiseEvent(new EndEvent());
            }
        }

        // A building is an entity owned by 99.
        sealed class BuildSystem : ISystem
        {
            public int At;

            public void Update(ref Frame frame)
            {
                if (frame.Tick != At)
                    return;
                var building = frame.CreateEntity();
                frame.Add(building, new OwnerComponent { OwnerId = 99 });
                frame.Add(building, new TransformComponent { Position = new FPVector3(FP64.FromInt(4), FP64.Zero, FP64.FromInt(4)) });
            }
        }

        // A 20 x 20 floor the building is cut from at its effective tick.
        sealed class Mesh : ISystem, INavFingerprintSource, IFPNavMeshPlacementSource, IFPNavMeshInstaller
        {
            const long Unit = FPGeoPredicates.SNAP_UNITS_PER_WORLD;
            public readonly FPNavMeshRebakeDriver Driver;
            readonly int _square, _effectiveTick;
            readonly FPNavMesh _base;
            FPNavMesh _mesh;

            public Mesh(int effectiveTick)
            {
                _effectiveTick = effectiveTick;
                FP64 lo = FP64.FromInt(-10), hi = FP64.FromInt(10);
                var v = new[] { new FPVector3(lo, FP64.Zero, lo), new FPVector3(hi, FP64.Zero, lo), new FPVector3(hi, FP64.Zero, hi), new FPVector3(lo, FP64.Zero, hi) };
                int[] triangles = FPConstrainedDelaunay.Triangulate(v.Select(p => FPGeoPredicates.Snap(p.x)).ToArray(), v.Select(p => FPGeoPredicates.Snap(p.z)).ToArray(), null, eraseOuterAndHoles: false);
                _mesh = _base = FPNavMeshBuildPipeline.Build(v, triangles, new int[triangles.Length / 3], 1.0, null, bakeAgentRadius: 0.5);
                var catalog = new FPBuildingShapeCatalogBuilder();
                _square = catalog.Add(new[] { -Unit, Unit, Unit, -Unit }, new[] { -Unit, -Unit, Unit, Unit });
                Driver = new FPNavMeshRebakeDriver(this, this);
                Driver.SetSnapshot(FPNavMeshRebaker.CreateSnapshot(_base, null, prewarm: false, shapeCatalog: catalog.Build()));
            }

            public bool HasBuilding => _mesh.Triangles.Length != _base.Triangles.Length;
            public int Capacity => 4;

            public int Collect(ref Frame frame, FPNavMeshTimedPlacement[] buffer, out int eligible)
            {
                int n = 0;
                var filter = frame.Filter<OwnerComponent, TransformComponent>();
                while (filter.Next(out var e))
                {
                    if (frame.GetReadOnly<OwnerComponent>(e).OwnerId != 99)
                        continue;
                    var at = frame.GetReadOnly<TransformComponent>(e).Position;
                    buffer[n++] = new FPNavMeshTimedPlacement
                    {
                        Sequence = 1, Placement = new FPBuildingPlacement(_square, at.x, at.z, FP64.Zero), EffectiveTick = _effectiveTick, RemovalEffectiveTick = int.MaxValue,
                    };
                }
                eligible = n;
                return n;
            }

            public void DestroyDue(ref Frame frame, int tick) { }
            public void Install(ref Frame frame, FPNavMesh mesh) => _mesh = mesh;
            public void Reseed(ref Frame frame) { }
            public long GetNavFingerprint() => unchecked((long)FPNavMeshRebaker.ComputeFingerprint(_mesh));
            public void Update(ref Frame frame) { }
        }

        sealed class Peer
        {
            public readonly TestTransport Transport = new TestTransport();
            public Game Game;
            public KlothoSession Session;
            public KlothoEngine Engine => Session.Engine;
            public EcsSimulation Simulation => Session.Simulation;
            public readonly List<int> Ends = new List<int>();
            public InputBuffer Inputs => (InputBuffer)typeof(KlothoEngine).GetField("_inputBuffer", Priv).GetValue(Engine);
            public int HeldTicks => ((System.Collections.IDictionary)typeof(InputBuffer).GetField("_commands", Priv).GetValue(Inputs)).Count;
            public bool ClosesSoon => (long)typeof(KlothoSession).GetField("_clientShutdownEndMs", Priv).GetValue(Session) > 0;
        }

        static readonly FieldInfo GameStartTime = typeof(KlothoNetworkService).GetField("_gameStartTime", Priv);

        readonly LogCapture _log = new LogCapture();
        readonly List<Peer> _peers = new List<Peer>();
        readonly Dictionary<int, long> _hostStates = new Dictionary<int, long>();
        int _endAt, _buildAt;
        bool _sampling;
        KlothoEngine _host;
        EcsSimulation _hostSimulation;
        Action _updateHost;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _peers.Clear();
            _hostStates.Clear();
            _log.Clear();
            _endAt = _buildAt = 0;
            _sampling = false;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var peer in _peers)
                peer.Session?.Stop(saveReplay: false);
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── A match ──

        Game NewGame() => new Game { EndAt = _endAt, BuildAt = _buildAt };

        static SimulationConfig SimulationConfig(NetworkMode mode, bool predicts = true) => new SimulationConfig
        {
            Mode = mode, TickIntervalMs = 25, MaxRollbackTicks = RollbackTicks, InputDelayTicks = 4, UsePrediction = predicts, HardToleranceMs = 0,
        };

        static SessionConfig SessionConfig() => new SessionConfig
        {
            CountdownDurationMs = 0, MinPlayers = 2, MaxPlayers = 4, MaxSpectators = 4, RandomSeed = 77,
        };

        // Two players, playing.
        void Start(NetworkMode mode)
        {
            var game = NewGame();
            var transport = new TestTransport();
            IKlothoNetworkService service;
            if (mode == NetworkMode.P2P)
            {
                var session = KlothoSession.Create(new KlothoSessionSetup
                {
                    Logger = _log, Transport = transport, SimulationCallbacks = game, SimulationConfig = SimulationConfig(mode), SessionConfig = SessionConfig(), EnableReplayRecording = false,
                });
                session.HostGame("match", 4);
                transport.Listen("localhost", 7777, 8);
                _host = session.Engine;
                _hostSimulation = session.Simulation;
                service = session.NetworkService;
                _updateHost = () => session.Update(FrameTime);
                Join();
                session.SetReady(true);
            }
            else
            {
                var config = SimulationConfig(mode, predicts: false);
                var server = new ServerNetworkService { MaxSpectatorsPerRoom = 4 };
                var factory = new CommandFactory();
                server.Initialize(transport, factory, _log);
                _hostSimulation = new EcsSimulation(config.MaxEntities, config.GetSnapshotCapacity(), config.TickIntervalMs, _log);
                game.RegisterSystems(_hostSimulation);
                _hostSimulation.LockAssetRegistry();
                _host = new KlothoEngine(config, SessionConfig()) { EnableReplayRecording = false };
                _host.Initialize(_hostSimulation, server, _log, game);
                _host.SetCommandFactory(factory);
                service = server;
                server.SubscribeEngine(_host);
                server.CreateRoom("match", 4);
                server.Listen("localhost", 7777, 8);
                _host.OnTickExecuted += tick => _hostStates[tick + 1] = _hostSimulation.GetStateHash();
                _updateHost = () =>
                {
                    transport.PollEvents();
                    server.Update();
                    if (server.Phase == SessionPhase.Playing)
                        _host.Update(FrameTime);
                };
                Join();
                Join();
            }
            for (int i = 0; i < 400 && _host.CurrentTick < 20; i++)
            {
                if (_host.State != KlothoState.Running && service is KlothoNetworkService)
                    GameStartTime.SetValue(service, 0L);
                Frame();
            }
            Assert.GreaterOrEqual(_host.CurrentTick, 20, "precondition: the match runs");
        }

        void Join()
        {
            var peer = new Peer { Game = NewGame() };
            peer.Game.Seq = 100000 * (_peers.Count + 1);
            ConnectionResult connected = null;
            var connection = KlothoConnection.Connect(peer.Transport, "localhost", 7777, result => connected = result, e => Assert.Fail(e.Message), _log);
            Frames(100, until: () => { connection.Update(); return connected != null; });
            Assert.IsNotNull(connected, "precondition: the player connected");
            peer.Session = KlothoSession.Create(new KlothoSessionSetup
            {
                Logger = _log, Connection = connected, SimulationCallbacks = peer.Game, SessionConfig = SessionConfig(), EnableReplayRecording = false,
            });
            peer.Engine.OnMatchEnded += (tick, end) => peer.Ends.Add(tick);
            peer.Transport.LinkLatencyFrames = 1;
            _peers.Add(peer);
            Frames(6);
            peer.Session.SetReady(true);
            Frames(6);
        }

        // A spectator comes. It has started from the match's state once it has verified a tick.
        Peer Watch(int link = 1, bool throws = false, Action<Peer> ready = null)
        {
            var peer = new Peer { Game = NewGame() };
            peer.Game.Throws = throws;
            peer.Transport.LinkLatencyFrames = link;
            peer.Session = KlothoSession.CreateSpectator(new SpectatorSessionSetup
            {
                Logger = _log, Transport = peer.Transport, HostAddress = "localhost", Port = 7777,
                CallbacksFactory = (simulationConfig, sessionConfig) =>
                {
                    if (_sampling)
                        ((SimulationConfig)simulationConfig).ComponentMemoryPeakSampling = true;
                    return new SpectatorCallbacks(peer.Game, peer.Game);
                },
            }, onReady: session =>
            {
                peer.Session = session;
                session.Engine.OnMatchEnded += (tick, end) => peer.Ends.Add(tick);
                ready?.Invoke(peer);
            });
            _peers.Add(peer);
            Frames(100, until: () => peer.Session.Engine != null && peer.Engine.LastVerifiedTick > 0);
            Assert.Greater(peer.Engine.LastVerifiedTick, 0, "precondition: the spectator watches");
            return peer;
        }

        void Frame()
        {
            TestTransport.AdvanceFrame();
            _updateHost();
            for (int i = 0; i < _peers.Count; i++)
                _peers[i].Session?.Update(FrameTime);
            for (int tick = Math.Max(0, _host.LastVerifiedTick - 10); tick <= _host.LastVerifiedTick; tick++)
            {
                if (_hostSimulation.HasSnapshot(tick) && _hostSimulation.TrySerializeFullStateAt(tick, out _, out long hash))
                    _hostStates[tick] = hash;
            }
        }

        void Frames(int count, Func<bool> until = null)
        {
            for (int i = 0; i < count && (until == null || !until()); i++)
                Frame();
        }

        void FramesToTick(int tick) => Frames(2000, until: () => _host.CurrentTick >= tick);

        void AssertInTheHostsState(Peer spectator)
        {
            int tick = spectator.Engine.LastVerifiedTick;
            Assert.IsTrue(spectator.Simulation.TrySerializeFullStateAt(tick, out _, out long hash) && _hostStates.TryGetValue(tick, out long host) && host == hash, $"the spectator's state before tick {tick} is the host's");
            Assert.GreaterOrEqual(tick, _host.LastVerifiedTick - 12, "the spectator goes on");
        }

        int Reports(string what) => _log.Entries.Count(e => e.Message.Contains(what));

        // ── Commands no rollback can need ──

        [Test]
        public void ASpectator_HoldsTheCommandsOfTheRollbackWindow_HoweverLongItWatches([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode, [Values(1, 6)] int link)
        {
            Start(mode);
            var spectator = Watch(link);
            Frames(150);
            for (int i = 0; i < 300; i++)
            {
                Frame();
                Assert.LessOrEqual(spectator.HeldTicks, RollbackTicks + 20, $"ticks held at {spectator.Engine.CurrentTick}");
            }
            AssertInTheHostsState(spectator);
        }

        // The farthest tick it can roll back to is that of its oldest snapshot.
        [Test]
        public void ASpectator_HoldsTheCommandsOfEveryTickItCanRollBackTo([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode, [Values(1, 6)] int link)
        {
            Start(mode);
            var spectator = Watch(link);
            Frames(120);
            int deepest = 0;
            for (int i = 0; i < 60; i++)
            {
                Frame();
                int oldest = spectator.Engine.CurrentTick;
                while (spectator.Simulation.HasSnapshot(oldest - 1))
                    oldest--;
                deepest = Math.Max(deepest, spectator.Engine.CurrentTick - oldest);
                Assert.LessOrEqual(spectator.Inputs.OldestTick, oldest, $"the oldest tick held at {spectator.Engine.CurrentTick}");
            }
            Assert.GreaterOrEqual(deepest, RollbackTicks + 4, "precondition: it keeps the snapshots of the rollback window and of the ticks it predicts");
        }

        // Runs again from the farthest tick a command of the host's can change.
        [Test]
        public void ARerunOfTheWholeWindow_EndsInTheHostsState()
        {
            Start(NetworkMode.P2P);
            var spectator = Watch();
            Frames(150);
            int from = spectator.Engine.CurrentTick - RollbackTicks - 4;
            typeof(KlothoEngine).GetField("_spectatorPredictionStartTick", Priv).SetValue(spectator.Engine, from);
            spectator.Game.LowestTickRun = int.MaxValue;
            Frames(4);

            Assert.AreEqual(from, spectator.Game.LowestTickRun, "precondition: the first tick it ran again");
            AssertInTheHostsState(spectator);
        }

        [Test]
        public void ACommandOfATickItCleared_IsGoneByTheNextFrame_AndRunsNothingAgain()
        {
            Start(NetworkMode.P2P);
            var spectator = Watch();
            Frames(150);
            var old = CommandPool.Get<ColdReconnectContinuousCommand>();
            old.PlayerId = 1;
            old.Tick = spectator.Engine.CurrentTick - 100;
            spectator.Engine.ReceiveConfirmedCommand(old);
            int verified = spectator.Engine.LastVerifiedTick;
            spectator.Game.LowestTickRun = int.MaxValue;
            Frame();

            Assert.Greater(spectator.Inputs.OldestTick, verified - RollbackTicks - 20, "the oldest tick held");
            Frames(20);
            Assert.Greater(spectator.Game.LowestTickRun, verified, "the lowest tick run");
            AssertInTheHostsState(spectator);
        }

        // ── What follows a full state ──

        [Test]
        public void ASpectatorOfAMatchThatEnded_IsToldSoOnce_AndClosesAsAPlayerDoes([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode)
        {
            _endAt = 40;
            Start(mode);
            FramesToTick(100);
            Assert.AreEqual(1, _peers[0].Ends.Count, "precondition: the player was told of the end");
            var spectator = Watch();
            Frames(30);

            Assert.IsTrue(spectator.Simulation.IsMatchEndedState, "precondition: the state it took holds the end");
            Assert.AreEqual(1, spectator.Ends.Count, "times it was told of the end");
            Assert.IsTrue(spectator.Engine.IsMatchEnded);
            Assert.IsTrue(spectator.ClosesSoon, "the session is to close");
        }

        // The state it starts from is from before the end, of the tick of the end, or from after it.
        [Test]
        public void ASpectatorThatComesAroundTheEnd_IsToldOfItOnce([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode, [Range(-4, 8)] int after)
        {
            _endAt = 60;
            Start(mode);
            FramesToTick(_endAt + after);
            var spectator = Watch();
            Frames(40);

            Assert.IsTrue(spectator.Engine.IsMatchEnded);
            Assert.AreEqual(1, spectator.Ends.Count, "times it was told of the end");
        }

        [Test]
        public void WhatFollowsAFullState_ComesWithTheEngineAtItsTick([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode)
        {
            _endAt = 40;
            Start(mode);
            FramesToTick(100);
            var endedAt = new List<int>();
            var spectator = Watch(ready: p => p.Engine.OnMatchEnded += (tick, end) => endedAt.Add(p.Engine.CurrentTick - tick));

            CollectionAssert.AreEqual(new[] { 0 }, endedAt, "ticks the engine was off by when it told of the end");
            CollectionAssert.AreEqual(new[] { 0 }, spectator.Game.AppliedAt, "ticks the engine was off by at OnFullStateApplied");
        }

        // The host broadcasts its state to every peer when it resets the match.
        [Test]
        public void AnotherFullStateAfterTheEnd_DoesNotTellOfItAgain([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode)
        {
            _endAt = 40;
            Start(mode);
            FramesToTick(100);
            var spectator = Watch();
            Frames(10);
            TakeAState(spectator, hashOffset: 0);
            Frames(10);

            Assert.AreEqual(2, spectator.Game.StatesApplied, "precondition: it took another state");
            Assert.AreEqual(1, spectator.Ends.Count, "times it was told of the end");
        }

        // The state's fingerprint is compared as soon as the state is in.
        [Test]
        public void ASpectatorOfAMatchWithABuilding_HasItsNavMeshAtOnce([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode)
        {
            _buildAt = 30;
            Start(mode);
            FramesToTick(130);
            var spectator = Watch();
            Frames(10);

            Assert.AreEqual(0, Reports("Static environment mismatch"), "reports of a mismatch");
            CollectionAssert.AreEqual(new[] { true }, spectator.Game.BuildingAtApplied, "the building was in the mesh when OnFullStateApplied came");
            AssertInTheHostsState(spectator);
        }

        [Test]
        public void AGameThatThrowsFromOnFullStateApplied_DoesNotStopTheSpectator([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode)
        {
            Start(mode);
            var spectator = Watch(throws: true);
            Frames(60);

            Assert.AreEqual(1, spectator.Game.StatesApplied, "precondition: the hook ran");
            Assert.AreEqual(1, Reports("OnFullStateApplied threw"), "reports of the throw");
            AssertInTheHostsState(spectator);
        }

        // It is not told of an end it cannot trust. The state stays in, as on a player.
        [Test]
        public void AStateWhoseHashIsNotTheHosts_IsReported_AndEndsNothing()
        {
            _endAt = 60;
            Start(NetworkMode.P2P);
            var spectator = Watch();
            Assert.IsEmpty(spectator.Ends, "precondition: the match has not ended");
            FramesToTick(100);
            spectator.Ends.Clear();
            typeof(KlothoEngine).GetField("_matchEndedDispatched", Priv).SetValue(spectator.Engine, false);
            Assert.AreEqual(0, Reports("full state hash mismatch"), "precondition: the host's states match");
            TakeAState(spectator, hashOffset: 1);

            Assert.AreEqual(1, Reports("full state hash mismatch"), "reports of the hash");
            Assert.AreEqual(2, spectator.Game.StatesApplied, "the states the game was given");
            Assert.IsEmpty(spectator.Ends, "ends it was told of");
            TakeAState(spectator, hashOffset: 0);
            Assert.AreEqual(1, spectator.Ends.Count, "ends it was told of with a state that matches");
        }

        // Hands the spectator the host's state as its service does.
        void TakeAState(Peer spectator, long hashOffset)
        {
            int tick = _host.LastVerifiedTick;
            Assert.IsTrue(_hostSimulation.TrySerializeFullStateAt(tick, out byte[] state, out long hash));
            var service = typeof(KlothoSession).GetField("_spectatorService", Priv).GetValue(spectator.Session);
            var handler = (Action<int, byte[], long, FullStateKind>)typeof(SpectatorService).GetField("OnFullStateReceived", Priv).GetValue(service);
            handler(tick, state, hash + hashOffset, FullStateKind.Unicast);
        }

        // ── OnFrameVerified ──

        // When its link gets slower it runs ahead of the ticks confirmed to it, and verifies them as it runs them again.
        [Test]
        public void EachTickASpectatorVerifies_IsRaisedOnce_InOrder([Values(NetworkMode.P2P, NetworkMode.ServerDriven)] NetworkMode mode, [Values] bool runsAhead)
        {
            Start(mode);
            var raised = new List<int>();
            int predicted = 0, wrong = 0;
            var spectator = Watch(ready: p =>
            {
                p.Engine.OnFrameVerified += tick =>
                {
                    raised.Add(tick);
                    if (!p.Engine.IsFrameVerified(tick) || p.Engine.LastVerifiedTick != tick || p.Simulation.Frame.Tick != tick + 1)
                        wrong++;
                };
                p.Engine.OnTickExecutedWithState += (tick, state) => { if (state == FrameState.Predicted) predicted++; };
            });
            Frames(40);
            if (runsAhead)
                spectator.Transport.LinkLatencyFrames = 4;
            Frames(110);

            Assert.Greater(raised.Count, 100, "ticks raised");
            CollectionAssert.AreEqual(Enumerable.Range(raised[0], raised.Count), raised, "the ticks raised");
            Assert.AreEqual(spectator.Engine.LastVerifiedTick, raised[raised.Count - 1], "the last one");
            Assert.AreEqual(0, wrong, "ticks raised before they were verified, or with another state");
            Assert.AreEqual(runsAhead, predicted > 50, $"precondition: it predicted ({predicted} ticks)");
        }

        // A tick it runs again with another command is verified again, as on a player.
        [Test]
        public void ATickRunAgain_IsRaisedAgain()
        {
            Start(NetworkMode.P2P);
            var spectator = Watch();
            Frames(60);
            var raised = new List<int>();
            spectator.Engine.OnFrameVerified += raised.Add;
            int tick = spectator.Engine.LastVerifiedTick - 20;
            typeof(KlothoEngine).GetField("_spectatorPredictionStartTick", Priv).SetValue(spectator.Engine, tick);
            Frames(6);

            Assert.AreEqual(tick, raised[0], "the first tick raised");
            CollectionAssert.AreEqual(Enumerable.Range(tick, raised.Count), raised, "the ticks raised");
        }

        // A simulation of another kind runs its ticks again in a loop of its own.
        [Test]
        public void ATickRunAgain_IsRaised_WithAnotherSimulationToo()
        {
            var engine = new KlothoEngine(SimulationConfig(NetworkMode.P2P), SessionConfig()) { EnableReplayRecording = false };
            engine.Initialize(new TestSimulation(), _log);
            engine.StartSpectator(new SpectatorStartInfo { PlayerCount = 1, RandomSeed = 1, TickInterval = 25, PlayerIds = new List<int> { 0 } });
            engine.ResetToTick(0);
            var raised = new List<int>();
            engine.OnFrameVerified += raised.Add;
            engine.Update(1f);
            Assert.IsEmpty(raised, "ticks raised while it only predicted");
            engine.ConfirmSpectatorTick(2);
            engine.Update(0f);

            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, raised, "the ticks raised");
        }

        // Its counts come from OnFrameVerified.
        [Test]
        public void ComponentMemoryPeakSampling_CountsOnASpectator()
        {
            _sampling = true;
            Start(NetworkMode.P2P);
            var spectator = Watch();
            Frames(60);

            var sampler = (xpTURN.Klotho.ECS.Diagnostics.ComponentMemoryPeakSampler)typeof(KlothoEngine).GetField("_memSampler", Priv).GetValue(spectator.Engine);
            Assert.Greater(sampler.ObservedTicks, 50, "ticks sampled");
            Assert.AreEqual(4, sampler.PeakCounts[ComponentStorageRegistry.GetTypeId<OwnerComponent>()], "bodies");
        }
    }
}
