using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer spectator of a match whose host stands in for a guest it does not hear. The guest's commands take the
    /// place of the empty ones once they come, on every peer: the spectator ends with the commands and the state of the
    /// host too, one that joined meanwhile included.
    ///
    /// The harness's state folds which players have a command at a tick and its type, so a state that misses a real command
    /// differs; the commands each peer ran are compared as well.
    /// </summary>
    [TestFixture]
    public class P2PSpectatorStandInTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SimulationField = typeof(KlothoEngine).GetField("_simulation", Priv);
        static readonly FieldInfo EventCollectorField = typeof(KlothoEngine).GetField("_eventCollector", Priv);
        static readonly FieldInfo AccumulatorField = typeof(KlothoEngine).GetField("_accumulator", Priv);
        static readonly FieldInfo SpectatorsField = typeof(KlothoNetworkService).GetField("_spectators", Priv);
        static readonly MethodInfo HandleRollbackExecutedMethod = typeof(KlothoNetworkService).GetMethod("HandleRollbackExecuted", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo ReceiveMessageMethod = typeof(TestTransport).GetMethod("ReceiveMessage", Priv | BindingFlags.Public);

        LogCapture _log;
        KlothoTestHarness _h;
        int _frame;
        Watch _host, _g2;
        readonly List<Spectator> _spectators = new List<Spectator>();
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        [TearDown]
        public void TearDown()
        {
#if DEBUG
            CommandPool.SetDiagnosticLogger(null);
#endif
            _h?.Reset();
            _h = null;
            _spectators.Clear();
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── A run ──

        // The commands a peer ran last at each tick, and what is left of the events it was told of.
        sealed class Watch
        {
            public readonly Dictionary<int, string> Ran = new Dictionary<int, string>();
            public readonly Dictionary<int, HashSet<long>> Events = new Dictionary<int, HashSet<long>>(), Synced = new Dictionary<int, HashSet<long>>();
            string _last;

            public Watch(KlothoEngine engine, TestSimulation simulation, bool raises)
            {
                simulation.OnTickCommands = (tick, commands) => Ran[tick] = _last = Describe(commands);
                if (!raises)
                    return;
                simulation.EventRaiser = (ISimulationEventRaiser)EventCollectorField.GetValue(engine);
                // One event of each mode a tick, which holds the tick's commands.
                simulation.OnAfterTickRaise = (tick, raiser) =>
                {
                    raiser.RaiseEvent(new Regular { Payload = _last.GetHashCode() });
                    raiser.RaiseEvent(new Confirmed { Payload = _last.GetHashCode() });
                };
                // A spectator predicts the ticks past the confirmed one anew after each batch, and is not told that the
                // events of the prediction before are canceled.
                engine.OnEventPredicted += (t, e) => { Told(Events, t).Clear(); Told(Events, t).Add(e.GetContentHash()); };
                engine.OnEventConfirmed += (t, e) => Told(Events, t).Add(e.GetContentHash());
                engine.OnEventCanceled += (t, e) => Assert.IsTrue(Told(Events, t).Remove(e.GetContentHash()), $"an event canceled at tick {t} that is not left");
                engine.OnSyncedEvent += (t, e) => Assert.IsTrue(Told(Synced, t).Add(e.GetContentHash()), $"a Synced event told twice at tick {t}");
                engine.OnSyncedEventDivergence += (t, e, kind) =>
                {
                    if (kind == SyncedDivergenceKind.Added)
                        Told(Synced, t).Add(e.GetContentHash());
                    else
                        Told(Synced, t).Remove(e.GetContentHash());
                };
            }

            static HashSet<long> Told(Dictionary<int, HashSet<long>> of, int tick)
                => of.TryGetValue(tick, out var told) ? told : of[tick] = new HashSet<long>();
        }

        sealed class Regular : SimulationEvent
        {
            public int Payload;
            public override int EventTypeId => 9_999_411;
            public override long GetContentHash() => (uint)Payload;
        }

        sealed class Confirmed : SimulationEvent
        {
            public int Payload;
            public override int EventTypeId => 9_999_412;
            public override EventMode Mode => EventMode.Synced;
            public override long GetContentHash() => (uint)Payload;
        }

        static string Describe(List<ICommand> commands)
            => string.Join("/", commands.OrderBy(c => c.PlayerId).ThenBy(c => c.CommandTypeId).Select(c =>
                c.PlayerId + ":" + (c is EmptyCommand ? "-" : c is ColdReconnectContinuousCommand k ? k.Seq.ToString() : c.GetType().Name)));

        // A peer-to-peer spectator, built as KlothoSession builds one, run once a frame after the peers.
        sealed class Spectator
        {
            readonly SpectatorService _service = new SpectatorService();
            public readonly TestTransport Transport = new TestTransport();
            public readonly TestSimulation Simulation;
            public KlothoEngine Engine;
            public Watch Watch;
            public int FullStates, FullStateTick = -1, HostTickAtFullState;
            public bool Stopped;
            // The ticks each input message carried since the full state.
            public readonly List<(int From, int To)> Batches = new List<(int, int)>();

            public Spectator(IKLogger logger, Func<int> hostTick, bool raises, bool history)
            {
                Simulation = new TestSimulation { UseDeterministicHash = history };
                var factory = new CommandFactory();
                _service.Initialize(Transport, factory, null, logger);
                Transport.OnDataReceived += (peerId, data, length) =>
                {
                    if (new MessageSerializer().Deserialize(data, length) is SpectatorInputMessage m)
                        Batches.Add((m.StartTick, m.StartTick + m.TickCount - 1));
                };
                ISimulationConfig simulationConfig = null;
                _service.OnSimulationConfigReceived += config => simulationConfig = config;
                _service.OnSessionConfigReceived += sessionConfig =>
                {
                    Engine = new KlothoEngine(simulationConfig, sessionConfig);
                    Engine.Initialize(Simulation, logger, simulationCallbacks: null);
                    Engine.SetCommandFactory(factory);
                    Watch = new Watch(Engine, Simulation, raises);
                    _service.SetEngine(Engine);
                    _service.OnSpectatorStarted += info => Engine.StartSpectator(info);
                    _service.OnConfirmedInputReceived += (tick, command) => Engine.ReceiveConfirmedCommand(command);
                    _service.OnTickConfirmed += Engine.ConfirmSpectatorTick;
                    _service.OnFullStateReceived += (tick, stateData, _, _) =>
                    {
                        Simulation.RestoreFromFullState(stateData);
                        Engine.ResetToTick(tick);
                        Simulation.AlignTick(tick);
                        FullStates++;
                        Batches.Clear();
                        FullStateTick = tick;
                        HostTickAtFullState = hostTick();
                    };
                };
                _service.Connect("localhost", 7777);
            }

            public void Update()
            {
                _service.Update();
                Engine?.Update(0.025f);
            }
        }

        // g1's link is `link` frames long and g2's 1. Without `standsIn` the host does not stand in for a guest it does not
        // hear.
        void Start(int link, bool standsIn = true, bool raises = false, bool history = true)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig { CatchupMaxTicksPerFrame = 5 };
            if (!standsIn)
                config.QuorumMissDropTicks = 0;
            _h.WithSimulationConfig(config);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = history;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _frame = 0;
            G1.Transport.LinkLatencyFrames = link;
            G2.Transport.LinkLatencyFrames = 1;
            foreach (var p in _h.AllPeers)
            {
                p.Engine.ApplyExtraDelay(2 * link + 2, ExtraDelaySource.DynamicPush);
                int seq = p.LocalPlayerId * 100000;
                var engine = p.Engine;
                engine.OnPreTick += tick =>
                {
                    var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                    c.Seq = seq++;
                    engine.InputCommand(c);
                };
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            _host = new Watch(Host.Engine, Host.Simulation, raises);
            _g2 = new Watch(G2.Engine, G2.Simulation, raises);
        }

        Spectator Join(int link = 1, bool raises = false, bool history = true)
        {
            var spectator = new Spectator(_log, () => Host.CurrentTick, raises, history);
            spectator.Transport.LinkLatencyFrames = link;
            _spectators.Add(spectator);
            return spectator;
        }

        void Frame()
        {
            _frame++;
            _h.Tick();
            foreach (var spectator in _spectators)
            {
                if (!spectator.Stopped)
                    spectator.Update();
            }
        }

        // What the host receives from g1 during the first `heldUp` frames after the event waits, and comes at once at their
        // end. `at` runs before each frame, with its number counted from the event.
        void RunHeldUp(int heldUp, Action<int> at = null, int framesAfter = 400)
        {
            var queue = new List<byte[]>();
            bool releasing = false;
            int g1 = G1.Transport.LocalPeerId;
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                int f = _frame - EventFrame;
                if (releasing || peerId != g1 || f < 0 || f >= heldUp)
                    return false;
                queue.Add((byte[])data.Clone());
                return true;
            };
            while (_frame < EventFrame + framesAfter)
            {
                if (_frame + 1 - EventFrame == heldUp)
                {
                    releasing = true;
                    foreach (var data in queue)
                        ReceiveMessageMethod.Invoke(Host.Transport, new object[] { g1, data });
                    releasing = false;
                    queue.Clear();
                }
                at?.Invoke(_frame + 1 - EventFrame);
                Frame();
            }
        }

        static Dictionary<int, long> States(TestSimulation simulation) => (Dictionary<int, long>)SnapshotsField.GetValue(simulation);

        void AssertFollowsTheHost(Spectator s, bool state = true)
        {
            int upTo = Math.Min(s.Engine.LastVerifiedTick, Host.Engine.LastVerifiedTick);
            Assert.GreaterOrEqual(upTo, Host.Engine.LastVerifiedTick - 14, "the spectator stopped verifying");
            int from = Math.Max(s.FullStateTick, EventFrame / 2);
            var differing = Enumerable.Range(from, upTo - from + 1).Where(t => s.Watch.Ran[t] != _host.Ran[t])
                .Select(t => $"tick {t}: [{s.Watch.Ran[t]}], the host [{_host.Ran[t]}]").ToList();
            Assert.IsEmpty(differing.Take(3), $"{differing.Count} ticks the spectator ran differently");
            if (state)
                Assert.AreEqual(States(Host.Simulation)[upTo], States(s.Simulation)[upTo], $"the spectator's state at tick {upTo}");
        }

        int TicksTheHostRanEmpty() => _host.Ran.Count(r => r.Key > EventFrame && r.Value.Split('/').Contains(G1.LocalPlayerId + ":-"));

        // ── The commands ──

        [Test]
        public void ASpectator_RunsTheCommandsThatTakeThePlaceOfTheHostsStandIns(
            [Values(1, 4, 8)] int link, [Values(48, 60, 100)] int heldUp, [Values(0, 6)] int spectatorLink)
        {
            Start(link);
            var spectator = Join(spectatorLink);
            RunHeldUp(heldUp);

            AssertFollowsTheHost(spectator);
            Assert.AreEqual(1, spectator.FullStates, "the full states it took");
        }

        [Test]
        public void EverySpectator_RunsThem()
        {
            Start(link: 4);
            var spectators = new[] { Join(0), Join(3), Join(6) };
            RunHeldUp(60, f => { if (f == 30) Join(2); });

            foreach (var spectator in spectators)
                AssertFollowsTheHost(spectator);
            AssertFollowsTheHost(_spectators[3]);
        }

        // A guest and a spectator end with the same events for each tick: those of the commands it ran last.
        [Test]
        public void ASpectator_IsToldTheEventsOfTheCommandsItRanLast_AsAGuestIs([Values(1, 8)] int link, [Values(60, 100)] int heldUp)
        {
            Start(link, raises: true);
            var spectator = Join(raises: true);
            RunHeldUp(heldUp);

            AssertFollowsTheHost(spectator);
            int upTo = Math.Min(spectator.Engine.LastVerifiedTick, G2.Engine.LastVerifiedTick) - 1;
            for (int t = EventFrame; t <= upTo; t++)
            {
                var expected = new[] { (long)(uint)_host.Ran[t].GetHashCode() };
                CollectionAssert.AreEqual(expected, _g2.Events[t], $"precondition: the guest's events at tick {t}");
                CollectionAssert.AreEqual(expected, _g2.Synced[t], $"precondition: the guest's Synced events at tick {t}");
                CollectionAssert.AreEqual(expected, spectator.Watch.Events[t], $"the spectator's events at tick {t}");
                CollectionAssert.AreEqual(expected, spectator.Watch.Synced[t], $"the spectator's Synced events at tick {t}");
            }
        }

        // The spectator is told the events of the ticks it runs, as it runs them. It stands still for `stopped` frames, and
        // then gets what came meanwhile at once.
        [Test]
        public void ASpectator_IsToldTheEventsOfATick_OnceForEachRunOfIt([Values(0, 1, 6)] int spectatorLink, [Values(0, 8, 60)] int stopped)
        {
            const int StopsAt = 70;
            Start(link: 1, raises: true);
            var spectator = Join(spectatorLink, raises: true);
            int earliestRun = int.MaxValue, told = 0;
            var toldNow = new HashSet<(int, string)>();
            var toldAgain = new SortedSet<int>();
            void Tell(int tick, string how)
            {
                told++;
                if (tick < earliestRun || !toldNow.Add((tick, how)))
                    toldAgain.Add(tick);
            }
            RunHeldUp(60, f =>
            {
                earliestRun = int.MaxValue;
                toldNow.Clear();
                spectator.Stopped = f >= StopsAt && f < StopsAt + stopped;
                if (f != 1)
                    return;
                spectator.Simulation.OnTickCommands += (tick, commands) => earliestRun = Math.Min(earliestRun, tick);
                spectator.Engine.OnEventConfirmed += (tick, e) => Tell(tick, "confirmed");
                spectator.Engine.OnSyncedEvent += (tick, e) => Tell(tick, "synced");
                spectator.Engine.OnSyncedEventDivergence += (tick, e, kind) => Tell(tick, kind.ToString());
            });

            AssertFollowsTheHost(spectator);
            Assert.Greater(told, 300, "precondition: it was told events");
            Assert.IsEmpty(toldAgain, "ticks whose events it was told without running them, or twice");
        }

        // ── A spectator that joins meanwhile ──

        [Test]
        public void ASpectatorThatJoinsWhileTheHostStandsIn_EndsInTheHostsState([Values(1, 4)] int link, [Values(48, 60)] int heldUp,
            [Values(2, 20, 30, 40, 46, 58)] int joinsAt, [Values] bool standsIn)
        {
            Start(link, standsIn);
            RunHeldUp(heldUp, f => { if (f == joinsAt) Join(); });

            AssertFollowsTheHost(_spectators[0]);
            Assert.AreEqual(1, _spectators[0].FullStates, "the full states it took");
        }

        // No tick the host holds changes any more: the state is the one at the end of the host's verified ticks. A sealed
        // empty command does not change either.
        [Test]
        public void ASpectatorThatJoinsAMatchWithoutAStandIn_TakesTheStateAtTheEndOfTheVerifiedTicks([Values] bool sealedEmpties)
        {
            Start(link: 1);
            for (int i = 0; i < 100; i++)
                Frame();
            if (sealedEmpties)
            {
                int g1 = G1.LocalPlayerId, tick = Buffer(Host.Engine).NewestTickOf(g1) + 1;
                Host.Engine.ForceInsertEmptyCommandsRange(g1, tick, tick + 2);
                for (int i = 0; i < 15; i++)
                    Frame();
                Assert.Greater(Host.Engine.LastVerifiedTick, tick + 2, "precondition");
                Assert.IsTrue(Buffer(Host.Engine).GetCommand(tick, g1) is EmptyCommand && Buffer(Host.Engine).IsSealed(tick, g1), "precondition");
            }
            var spectator = Join(link: 0);
            int verifiedEnd = -1;
            for (int i = 0; i < 10 && spectator.FullStates == 0; i++)
            {
                verifiedEnd = Host.Engine.LastVerifiedTick + 1;
                Frame();
            }

            Assert.AreEqual(1, spectator.FullStates, "precondition: it took a state");
            Assert.GreaterOrEqual(spectator.FullStateTick, verifiedEnd, "the state's tick");
        }

        // What a player that asks for a state gets does not change: the state at the end of the verified ticks.
        [Test]
        public void APlayerThatAsksWhileTheHostStandsIn_IsServedAsBefore()
        {
            Start(link: 1);
            RunHeldUp(60, framesAfter: 55);
            Assert.Greater(TicksTheHostRanEmpty(), 0, "precondition: the host stands in");
            int verifiedEnd = Host.Engine.LastVerifiedTick + 1;
            typeof(KlothoEngine).GetMethod("HandleFullStateRequested", Priv).Invoke(Host.Engine, new object[] { G2.Transport.LocalPeerId, 0 });

            Assert.AreEqual(verifiedEnd, Host.Engine.LastServedFullStateTick, "the tick of the state served");
        }

        // The host's simulation holds no state of an earlier tick, or cannot give one at all.
        [Test]
        public void ASpectatorOfASimulationThatKeepsNoHistory_StartsAtTheHostsTick([Values] bool implementsHistory)
        {
            Start(link: 1, history: !implementsHistory);
            for (int i = 0; i < 100; i++)
                Frame();
            if (!implementsHistory)
            {
                var plain = DispatchProxy.Create<ISimulation, PlainSimulation>();
                ((PlainSimulation)plain).Of = Host.Simulation;
                SimulationField.SetValue(Host.Engine, plain);
            }
            var spectator = Join(link: 0, history: !implementsHistory);
            for (int i = 0; i < 100; i++)
                Frame();

            Assert.AreEqual(1, spectator.FullStates, "the full states it took");
            Assert.LessOrEqual(spectator.HostTickAtFullState - spectator.FullStateTick, 2, "how far before the host's tick the state lies");
            AssertFollowsTheHost(spectator, state: !implementsHistory);
        }

        // Implements ISimulation and nothing else.
        public class PlainSimulation : DispatchProxy
        {
            public ISimulation Of;
            protected override object Invoke(MethodInfo method, object[] args) => method.Invoke(Of, args);
        }

        // ── A host whose verified tick stands still ──

        // What g1 sent before it left comes in two parts. The first ends the host's stand-in, so the verified tick stands
        // until the host stands in anew. The second changes ticks the spectator was sent, and the host drops those from its
        // buffer before the verified tick rises.
        [Test]
        public void TicksChangedWhileTheVerifiedTickStandsStill_ReachTheSpectator_WhichGoesOn([Values(1, 4)] int link, [Values(48, 60)] int heldUp)
        {
            const int FirstPart = 40, Left = 44, Between = 22;
            Start(link);
            var spectator = Join();
            var parts = new[] { new List<byte[]>(), new List<byte[]>() };
            bool releasing = false;
            int g1 = G1.Transport.LocalPeerId;
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                int f = _frame - EventFrame;
                if (releasing || peerId != g1 || f < 0)
                    return false;
                if (f < Left)
                    parts[f < FirstPart ? 0 : 1].Add((byte[])data.Clone());
                return true;
            };
            while (_frame < EventFrame + 400)
            {
                int f = _frame - EventFrame;
                if (f == heldUp || f == heldUp + Between)
                {
                    releasing = true;
                    foreach (var data in parts[f == heldUp ? 0 : 1])
                        ReceiveMessageMethod.Invoke(Host.Transport, new object[] { g1, data });
                    releasing = false;
                }
                Frame();
            }

            AssertFollowsTheHost(spectator);
        }

        static List<SpectatorInfo> Sent(TestPeer host) => (List<SpectatorInfo>)SpectatorsField.GetValue(host.NetworkService);
        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        // Each message goes on from the last tick sent, but for the ticks a rollback of the host's changed.
        [Test]
        public void TheTicksSentToASpectator_LeaveNoGap_AndRepeatOnlyAfterARollback()
        {
            Start(link: 4);
            var spectator = Join();
            var rollbacks = new List<int>();
            Host.Engine.OnRollbackExecuted += (from, to) => rollbacks.Add(to);
            RunHeldUp(60);

            int last = spectator.FullStateTick - 1;
            int repeats = 0;
            foreach (var (from, to) in spectator.Batches)
            {
                Assert.LessOrEqual(from, last + 1, "a gap in the ticks sent");
                if (from <= last)
                {
                    repeats++;
                    Assert.Contains(from, rollbacks, "the first tick of a repeat");
                }
                last = Math.Max(last, to);
            }
            Assert.Greater(repeats, 0, "precondition: a rollback changed ticks already sent");
        }

        // ── One command ──

        // A spectator engine that has confirmed ticks 0 ~ confirmed with empty commands and predicted as far as it may.
        sealed class Lone
        {
            public readonly KlothoEngine Engine;
            public readonly EcsSimulation Simulation;
            public readonly LogCapture Log = new LogCapture();
            public readonly List<int> Ran = new List<int>();
            public readonly Dictionary<int, int> Synced = new Dictionary<int, int>(), Events = new Dictionary<int, int>();
            public int Confirmed;

            sealed class Raiser : ISystem
            {
                public Lone Of;
                public void Update(ref Frame frame)
                {
                    Of.Ran.Add(frame.Tick);
                    if (frame.EventRaiser == null)
                        return;
                    frame.EventRaiser.RaiseEvent(new Regular { Payload = frame.Tick * 7 + 1 });
                    frame.EventRaiser.RaiseEvent(new Confirmed { Payload = frame.Tick * 7 + 2 });
                }
            }

            public Lone(int capacity, int confirmed, int fullStateTick = 0)
            {
                var config = new SimulationConfig();
                Simulation = new EcsSimulation(16, capacity, config.TickIntervalMs);
                Simulation.AddSystem(new Raiser { Of = this }, SystemPhase.Update);
                Engine = new KlothoEngine(config, new SessionConfig());
                Engine.Initialize(Simulation, Log);
                Engine.SetCommandFactory(new CommandFactory());
                Engine.StartSpectator(new SpectatorStartInfo { PlayerCount = 1, RandomSeed = 1, TickInterval = config.TickIntervalMs, PlayerIds = new List<int> { 0 } });
                Engine.OnEventPredicted += (t, e) => Count(Events, t, 1, ((Regular)e).Payload == e.Tick * 7 + 1);
                Engine.OnEventConfirmed += (t, e) => Count(Events, t, 1, ((Regular)e).Payload == e.Tick * 7 + 1);
                Engine.OnEventCanceled += (t, e) => Count(Events, t, -1, ((Regular)e).Payload == e.Tick * 7 + 1);
                Engine.OnSyncedEvent += (t, e) => Count(Synced, t, 1, true);
                Engine.OnSyncedEventDivergence += (t, e, kind) => Count(Synced, t, kind == SyncedDivergenceKind.Added ? 1 : -1, true);
                for (int t = 0; t < fullStateTick; t++)
                    Simulation.Tick(new List<ICommand>());
                Engine.ResetToTick(fullStateTick);
                for (int t = fullStateTick; t <= confirmed; t++)
                    Confirm(new EmptyCommand(0, t));
                for (int i = 0; i < 4 * confirmed; i++)
                    Engine.Update(0.025f);
                Confirmed = confirmed;
                Ran.Clear();
            }

            static void Count(Dictionary<int, int> to, int tick, int by, bool wellFormed)
            {
                Assert.IsTrue(wellFormed, $"an event told at tick {tick} is another tick's");
                to[tick] = (to.TryGetValue(tick, out int n) ? n : 0) + by;
            }

            public void Confirm(ICommand command) { Engine.ReceiveConfirmedCommand(command); Engine.ConfirmSpectatorTick(command.Tick); }
            // Runs the tick, and predicts four more.
            public void NextTick() { Confirm(new EmptyCommand(0, ++Confirmed)); Engine.Update(0f); }
            public ICommand Held(int tick) => Buffer(Engine).GetCommand(tick, 0);
        }

        static ColdReconnectContinuousCommand Real(int tick, int seq)
        {
            var c = CommandPool.Get<ColdReconnectContinuousCommand>();
            c.PlayerId = 0; c.Tick = tick; c.Seq = seq;
            return c;
        }

        static int Capacity => new SimulationConfig().GetSnapshotCapacity();

        // A host rollback reaches 50 ticks before the host's tick; the spectator runs up to 4 ticks past it.
        [Test]
        public void ASpectatorsSession_ReRunsFromAsFarBackAsAHostRollbackReaches([Values(50, 52, 53, 54)] int depth)
        {
            var spectator = new Lone(SessionRingCapacity(), confirmed: 100);
            int current = spectator.Engine.CurrentTick;
            Assert.AreEqual(105, current, "precondition: it predicted as far as it may");
            int tick = current - depth;
            spectator.Engine.ReceiveConfirmedCommand(Real(tick, 7));
            spectator.NextTick();

            CollectionAssert.AreEqual(Enumerable.Range(tick, 105 - tick + 1), spectator.Ran, "the ticks it ran again");
            for (int t = tick; t <= 101; t++)
            {
                Assert.AreEqual(1, spectator.Events[t], $"events left at tick {t}");
                Assert.AreEqual(1, spectator.Synced[t], $"Synced events left at tick {t}");
            }
            Assert.IsEmpty(spectator.Log.Entries.Where(e => e.Message.Contains("destroys a NEWER")), "event ring slots overwritten");
        }

        // The ring the spectator session gives its simulation.
        int SessionRingCapacity()
        {
            Start(link: 1);
            for (int i = 0; i < 20; i++)
                Frame();
            var session = KlothoSession.CreateSpectator(new SpectatorSessionSetup
            {
                Logger = _log,
                Transport = new TestTransport(),
                HostAddress = "localhost",
                Port = 7777,
                CallbacksFactory = (simulationConfig, sessionConfig) => new SpectatorCallbacks(null, null),
            });
            var pump = (TestTransport)typeof(KlothoSession).GetField("_spectatorTransport", Priv).GetValue(session);
            for (int i = 0; i < 5 && session.Simulation == null; i++)
            {
                Frame();
                pump.PollEvents();
            }
            var ring = typeof(EcsSimulation).GetFields(Priv).Select(f => f.GetValue(session.Simulation)).OfType<FrameRingBuffer>().Single();
            return (int)typeof(FrameRingBuffer).GetField("_capacity", Priv).GetValue(ring);
        }

        [Test]
        public void SeveralTicksThatChange_AreRunOnce_FromTheEarliest()
        {
            var spectator = new Lone(Capacity, confirmed: 100);
            foreach (int tick in new[] { 80, 70, 90 })
                spectator.Engine.ReceiveConfirmedCommand(Real(tick, tick));
            Assert.IsEmpty(spectator.Ran, "precondition: it waits for the next tick the host confirms");
            spectator.NextTick();

            CollectionAssert.AreEqual(Enumerable.Range(70, 36), spectator.Ran, "the ticks it ran again");
            foreach (int tick in new[] { 70, 80, 90 })
                Assert.AreEqual(tick, ((ColdReconnectContinuousCommand)spectator.Held(tick)).Seq, $"the command held at tick {tick}");
        }

        [Test]
        public void ACommandForATickNotRunYet_TakesTheEmptysPlace_WithoutARerun()
        {
            var spectator = new Lone(Capacity, confirmed: 100);
            for (int t = 101; t <= 110; t++)
                spectator.Confirm(new EmptyCommand(0, t));
            spectator.Engine.ReceiveConfirmedCommand(Real(108, 7));
            spectator.Engine.Update(0f);

            // The predicted ticks 101 ~ 104 run again as they are confirmed.
            CollectionAssert.AreEqual(Enumerable.Range(101, 14), spectator.Ran, "the ticks it ran");
            Assert.IsInstanceOf<ColdReconnectContinuousCommand>(spectator.Held(108), "the command held");
        }

        [Test]
        public void ACommandForATickBeforeTheFullState_CausesNoRerun()
        {
            var spectator = new Lone(Capacity, confirmed: 100, fullStateTick: 60);
            spectator.Engine.ReceiveConfirmedCommand(new EmptyCommand(0, 50));
            spectator.Engine.ReceiveConfirmedCommand(Real(50, 7));
            spectator.NextTick();

            CollectionAssert.AreEqual(Enumerable.Range(101, 5), spectator.Ran, "the ticks it ran again");
            Assert.IsEmpty(spectator.Log.Entries.Where(e => e.Message.Contains("Rollback skipped")));
        }

        [Test]
        public void ACommandForASlotThatHoldsARealOne_IsDropped()
        {
            var spectator = new Lone(Capacity, confirmed: 100);
            spectator.Engine.ReceiveConfirmedCommand(Real(80, 7));
            spectator.NextTick();
            spectator.Ran.Clear();
            spectator.Engine.ReceiveConfirmedCommand(Real(80, 8));
            spectator.Engine.ReceiveConfirmedCommand(new EmptyCommand(0, 80));
            spectator.NextTick();

            Assert.AreEqual(7, ((ColdReconnectContinuousCommand)spectator.Held(80)).Seq, "the command held");
            CollectionAssert.AreEqual(Enumerable.Range(102, 5), spectator.Ran, "the ticks it ran again");
        }

        // ── Ticks confirmed together ──

        const int VerifiedBefore = 104, PredictedBefore = 4;

        // A spectator that has run the ticks up to 104 verified and, if `predicted`, four more. `act` then runs once `ticks`
        // more have been confirmed, with no time passed; `replacedBefore` ticks before 104, a command took an empty one's
        // place meanwhile. Returns the last tick it verified: the last one confirmed. When no tick has to be run
        // again, the last two wait for their time.
        int ConfirmTogether(int ticks, bool predicted, Action<Lone> watch, int replacedBefore = -1)
        {
            var spectator = new Lone(SessionRingCapacity(), confirmed: 100);
            while (spectator.Confirmed < VerifiedBefore)
                spectator.Confirm(new EmptyCommand(0, ++spectator.Confirmed));
            AccumulatorField.SetValue(spectator.Engine, 0f);
            spectator.Engine.Update(0f);
            for (int i = 0; predicted && i < PredictedBefore; i++)
                spectator.Engine.Update(0.025f);
            Assert.AreEqual((VerifiedBefore, VerifiedBefore + 1 + (predicted ? PredictedBefore : 0)), (spectator.Engine.LastVerifiedTick, spectator.Engine.CurrentTick), "precondition");

            watch(spectator);
            if (replacedBefore >= 0)
                spectator.Engine.ReceiveConfirmedCommand(Real(VerifiedBefore - replacedBefore, 7));
            for (int i = 0; i < ticks; i++)
                spectator.Confirm(new EmptyCommand(0, ++spectator.Confirmed));
            spectator.Engine.Update(0f);
            int last = predicted || replacedBefore >= 0 ? spectator.Confirmed : spectator.Confirmed - 2;
            Assert.AreEqual((last, last + 1), (spectator.Engine.LastVerifiedTick, spectator.Engine.CurrentTick), "the last tick verified, and the next to run");
            return last;
        }

        static IEnumerable<int> TicksAfter(int tick, int upTo) => Enumerable.Range(tick + 1, Math.Max(0, upTo - tick));

        // More ticks than the engine's event ring holds, too.
        [Test]
        public void EachTicksEvents_AreToldOnce([Values(2, 5, 12, 60)] int ticks, [Values(-1, 5, 50)] int replacedBefore, [Values] bool predicted)
        {
            List<int> regular = new List<int>(), synced = new List<int>();
            int last = ConfirmTogether(ticks, predicted, spectator =>
            {
                spectator.Engine.OnEventPredicted += (t, e) => regular.Add(t);
                spectator.Engine.OnEventConfirmed += (t, e) => regular.Add(t);
                spectator.Engine.OnEventCanceled += (t, e) => regular.Add(-t);
                spectator.Engine.OnSyncedEvent += (t, e) => synced.Add(t);
                spectator.Engine.OnSyncedEventDivergence += (t, e, kind) => synced.Add(-t);
            }, replacedBefore);

            CollectionAssert.AreEqual(TicksAfter(VerifiedBefore + (predicted ? PredictedBefore : 0), last), regular, "the ticks whose events it was told; those predicted were told before");
            CollectionAssert.AreEqual(TicksAfter(VerifiedBefore, last), synced, "the ticks whose Synced events it was told");
        }

        [Test]
        public void EachTickRunForTheFirstTime_IsReportedAsExecuted_Verified([Values(2, 5, 12, 60)] int ticks, [Values(-1, 5)] int replacedBefore, [Values] bool predicted)
        {
            var executed = new List<int>();
            var withState = new List<(int, FrameState)>();
            int last = ConfirmTogether(ticks, predicted, spectator =>
            {
                spectator.Engine.OnTickExecuted += executed.Add;
                spectator.Engine.OnTickExecutedWithState += (t, state) => withState.Add((t, state));
            }, replacedBefore);

            var firstRun = TicksAfter(VerifiedBefore + (predicted ? PredictedBefore : 0), last).ToList();
            CollectionAssert.AreEqual(firstRun, executed);
            CollectionAssert.AreEqual(firstRun.Select(t => (t, FrameState.Verified)), withState);
        }

        // ── The pool ──

        [Test]
        public void TheEmptyReplaced_AndACommandDropped_GoBackToThePoolOnce()
        {
            var spectator = new Lone(Capacity, confirmed: 100);
            var empty = CommandPool.Get<EmptyCommand>();
            empty.PlayerId = 0; empty.Tick = 101;
            spectator.Confirm(empty);
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            var dropped = Real(101, 8);
            spectator.Engine.ReceiveConfirmedCommand(Real(101, 7));
            spectator.Engine.ReceiveConfirmedCommand(dropped);

            Assert.AreSame(empty, CommandPool.Get<EmptyCommand>(), "the empty command the pool hands out next");
            Assert.AreSame(dropped, CommandPool.Get<ColdReconnectContinuousCommand>(), "the command the pool hands out next");
            Assert.AreEqual(0, ownership.Entries.Count, "commands that go back twice or from outside the pool");
        }

        // ── Allocation ──

        [Test]
        public void TheReplacement_AndTheResend_AllocateNothing()
        {
            const int Rounds = 40;
            var lone = new Lone(Capacity, confirmed: 100);
            for (int t = 101; t <= 101 + Rounds; t++)
                lone.Engine.ReceiveConfirmedCommand(new EmptyCommand(0, t));
            var commands = Enumerable.Range(101, Rounds).Select(t => Real(t, t)).ToArray();
            var again = Enumerable.Range(101, Rounds).Select(t => Real(t, t)).ToArray();
            for (int i = 0; i < Rounds; i++)
            {
                CommandPool.Return(CommandPool.Get<EmptyCommand>());
                CommandPool.Return(CommandPool.Get<ColdReconnectContinuousCommand>());
            }

            Start(link: 1);
            Join(link: 0);
            for (int i = 0; i < 60; i++)
                Frame();
            var service = Host.NetworkService;
            object transport = TransportField.GetValue(service), logger = ServiceLoggerField.GetValue(service);
            TransportField.SetValue(service, new FakeTransport());
            ServiceLoggerField.SetValue(service, null);
            try
            {
                var rolledBack = (Action<int, int>)HandleRollbackExecutedMethod.CreateDelegate(typeof(Action<int, int>), service);
                int current = Host.CurrentTick, sent = Sent(Host)[0].LastSentTick, next = 0;
                void Round()
                {
                    lone.Engine.ReceiveConfirmedCommand(commands[next]);
                    lone.Engine.ReceiveConfirmedCommand(again[next++]);
                    rolledBack(current, sent - 8);
                }
                for (int i = 0; i < 10; i++)
                    Round();
                long bytes = AllocProbe.SmallestWindow(Round, passes: Rounds - 12);

                Assert.AreEqual(commands[next - 1], lone.Held(100 + next), "precondition: each took its place");
                Assert.AreEqual(Host.Engine.LastVerifiedTick, Sent(Host)[0].LastSentTick, "precondition: the host resent up to its verified tick");
                Assert.AreEqual(0, bytes, "bytes");
            }
            finally
            {
                TransportField.SetValue(service, transport);
                ServiceLoggerField.SetValue(service, logger);
            }
        }
    }
}
