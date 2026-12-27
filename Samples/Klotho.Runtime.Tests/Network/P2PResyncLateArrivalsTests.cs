using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// What reaches the peers late around a peer-to-peer resync, on a host and two guests of which the first resyncs: a
    /// command that reaches the host at or past the end of its rollback window, a command the host takes in the frame
    /// it serves the state at its current tick, the hash comparisons that follow the resync, and the answer to the
    /// first request of a resync that timed out. Every peer runs the same commands as the host, and the peers end on
    /// the same state. The commands each peer ran are compared, not only the hashes: the test simulation folds only
    /// the type of a command into its state.
    /// </summary>
    public abstract class P2PResyncLateArrivalsTests
    {
        private protected const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        private protected const int EventFrame = 120;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        private protected static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        private protected static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        private protected static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        private protected static readonly MethodInfo ReceiveMessageMethod = typeof(TestTransport).GetMethod("ReceiveMessage", Priv);

        private protected sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
            public int Count(string text) => Messages.Count(m => m.Contains(text));
        }

        private protected KlothoTestHarness _h;
        private protected InfoLog _log;
        private protected int _frame;
        int _sequenceBase;
        private protected TestPeer Host => _h.Host;
        private protected TestPeer G1 => _h.Guests[0];
        private protected TestPeer G2 => _h.Guests[1];

        // Per peer: its desyncs, and per tick the commands of the tick's last run.
        private protected readonly Dictionary<TestPeer, int> _desyncs = new Dictionary<TestPeer, int>();
        private protected readonly Dictionary<TestPeer, Dictionary<int, string>> _ran = new Dictionary<TestPeer, Dictionary<int, string>>();

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { SnapshotsField, LastResyncResponseTimeField, LastCorrectiveResetMsField, LastResyncFailureReportMsField, LastTransportReconnectField, InputBufferField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(RequestResyncMethod, "RequestFullStateResync is missing");
            Assert.IsNotNull(ReceiveMessageMethod, "TestTransport.ReceiveMessage is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
            _desyncs.Clear();
            _ran.Clear();
            _g1CommandsAtTheHost.Clear();
            _hostHeldG1Before.Clear();
            _ticksPerBurst = 1;
        }

        private protected void Start(SimulationConfig sim, int lateJoinDelayTicks, bool forwardGuestBroadcasts = true, bool deterministicHash = true)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(sim);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = lateJoinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = deterministicHash;
            Host.Transport.ForwardGuestBroadcasts = forwardGuestBroadcasts;
            _h.StartPlaying();
            _harnessFrames = 0;
            for (int i = 0; i < 20; i++)
                TickTheHarness();
            _sequenceBase = 0;
            _frame = 0;
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                _desyncs[p] = 0;
                _ran[p] = new Dictionary<int, string>();
                p.Engine.OnDesyncDetected += (local, remote) => _desyncs[p]++;
                p.NetworkService.OnFullStateReceived += (t, d, h, k) => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Simulation.OnTickCommands = (tick, commands) => _ran[p][tick] = Describe(commands);
            }
            _log.Messages.Clear();
            _answers = new EveryRequestAnswered(Host);
        }

        static string Describe(List<ICommand> commands)
            => string.Join(",", commands.Where(c => !(c is ISystemCommand)).OrderBy(c => c.PlayerId).Select(Describe));

        static string Describe(ICommand command)
            => command is ColdReconnectACommand a ? $"{command.PlayerId}:A{a.Seq}"
                : command is ColdReconnectBCommand b ? $"{command.PlayerId}:B{b.Seq}"
                : $"{command.PlayerId}:{command.GetType().Name}";

        // The peer sends a real command each tick, of two types in turn and each with its own number.
        private protected void SendInputs(TestPeer peer)
        {
            int n = 0;
            int baseSeq = ++_sequenceBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                CommandBase command;
                if (n % 2 == 0)
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = baseSeq + n;
                    command = a;
                }
                else
                {
                    var b = CommandPool.Get<ColdReconnectBCommand>();
                    b.Seq = baseSeq + n;
                    command = b;
                }
                n++;
                peer.Engine.InputCommand(command);
            };
        }

        EveryRequestAnswered _answers;

        // The host's resync and corrective-reset cooldowns are wall-clock: one frame of the harness ages them 25 ms.
        private protected void AgeTheHostsWallClockCooldowns()
        {
            const long frameMs = 25;
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= frameMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(Host.Engine);
                if (stamp > 0)
                    field.SetValue(Host.Engine, stamp - frameMs);
            }
            _answers.Frame();
        }

        private protected void ClearTheHostsResyncCooldowns()
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] = 0;
        }

        private protected void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!_h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        // Ticks of time in one frame of the harness, the frames after it up to the next carrying none: 1 is a frame per
        // tick; k > 1 is the frames a slow or stalled frame gives, k ticks run in one frame.
        private protected int _ticksPerBurst = 1;
        int _harnessFrames;
        private protected bool _inABurst;

        private protected void TickTheHarness()
        {
            int i = _harnessFrames++ % _ticksPerBurst;
            _inABurst = _ticksPerBurst > 1 && i == 0;
            _h.Tick(i == 0 ? 0.025f * _ticksPerBurst : 0f);
        }

        private protected void RequestAResync(TestPeer peer) => RequestResyncMethod.Invoke(peer.Engine, null);

        private protected static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

        private protected static InputBuffer Buffer(TestPeer peer) => (InputBuffer)InputBufferField.GetValue(peer.Engine);

        // The ticks among the last `count` ticks every peer verified at which the peers' states differ.
        private protected static List<int> EndTicksDiffering(IList<TestPeer> peers, int count = 10)
        {
            var differing = new List<int>();
            int upTo = peers.Min(p => p.Engine.LastVerifiedTick);
            for (int t = upTo - count; t <= upTo; t++)
            {
                long? first = null;
                bool differ = false;
                foreach (var p in peers)
                {
                    if (!States(p).TryGetValue(t, out long state)) { differ = true; break; }
                    if (first == null) first = state;
                    else if (first.Value != state) differ = true;
                }
                if (differ) differing.Add(t);
            }
            return differing;
        }

        // The ticks from `fromTick` up to the last one both verified at which the two peers last ran other commands.
        private protected List<int> TicksRunDifferently(TestPeer a, TestPeer b, int fromTick)
        {
            var differing = new List<int>();
            int upTo = Math.Min(a.Engine.LastVerifiedTick, b.Engine.LastVerifiedTick);
            for (int t = fromTick; t <= upTo; t++)
            {
                _ran[a].TryGetValue(t, out var ranA);
                _ran[b].TryGetValue(t, out var ranB);
                if (ranA != ranB)
                    differing.Add(t);
            }
            return differing;
        }

        private protected string Describe(TestPeer a, TestPeer b, List<int> ticks)
            => string.Join(" | ", ticks.Take(4).Select(t => $"{t}: [{(_ran[a].TryGetValue(t, out var x) ? x : "-")}] vs [{(_ran[b].TryGetValue(t, out var y) ? y : "-")}]"));

        private protected string Ticks() => string.Join(", ", _h.AllPeers.Select(p => $"p{p.LocalPlayerId} {p.Engine.CurrentTick}/{p.Engine.LastVerifiedTick}"));

        // A command of g1's that the host takes in, with its lag behind the host's tick then, and whether it came in the
        // first frame of a burst (TickTheHarness).
        private protected readonly List<(int Tick, int Lag, bool HostHeldOne, bool InABurst)> _g1CommandsAtTheHost = new List<(int, int, bool, bool)>();
        readonly HashSet<int> _hostHeldG1Before = new HashSet<int>();

        // Records each command of g1's the host takes in (OnDataReceived runs after the host's own handler, in the same
        // poll), and whether the host held a command of g1's at its tick at the end of the frame before. A command is
        // told by its player, not by the peer it came from: g1 comes back under another peer id when it reconnects.
        private protected void WatchG1sCommandsAtTheHost()
        {
            var serializer = new MessageSerializer();
            int g1Player = G1.LocalPlayerId;
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                if (data.Length == 0 || data[0] != (byte)NetworkMessageType.Command)
                    return;
                if (serializer.Deserialize(data) is CommandMessage command && command.PlayerId == g1Player)
                    _g1CommandsAtTheHost.Add((command.Tick, Host.Engine.CurrentTick - command.Tick, _hostHeldG1Before.Contains(command.Tick), _inABurst));
            };
        }

        private protected void NoteWhatTheHostHoldsOfG1()
        {
            _hostHeldG1Before.Clear();
            int current = Host.Engine.CurrentTick;
            for (int t = current - 2 * Host.Engine.SimulationConfig.MaxRollbackTicks; t <= current + 20; t++)
            {
                if (Host.Engine.HasCommand(t, G1.LocalPlayerId))
                    _hostHeldG1Before.Add(t);
            }
        }
    }

    /// <summary>
    /// The host neither stores nor relays a command that reaches it MaxRollbackTicks or more behind its current tick:
    /// its rollback would run on the next tick, past the window. A tick above its verified tick the host holds no command
    /// of the player at is confirmed with the prediction the host ran there, so its chain goes on; one at or below it,
    /// which the host has cleaned up, is not confirmed again. The host and the other guest run the same commands; the late
    /// guest that ran its own resyncs again.
    /// </summary>
    [TestFixture]
    public class P2PResyncCommandPastTheRollbackWindowTests : P2PResyncLateArrivalsTests
    {
        static readonly MethodInfo HandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly FieldInfo RelaySealDropCountField = typeof(KlothoNetworkService).GetField("_relaySealDropCount", Priv);

        sealed class HeldRun
        {
            public int Resyncs;
            public int HeldStates;
        }

        // g1 (and every peer, by the same extra delay) runs on a link `link` frames long. At the event frame g1 asks for a
        // resync ("resync") or reconnects and then asks for one ("reconnect"); the full state, and everything after it on
        // g1's link, is held `held` frames — the first time (`once`) or every time.
        HeldRun RunAHeldFullState(string ev, int link, int held, bool once, int maxRollbackTicks = 50)
        {
            int frames = Math.Max(600, held + 400);
            var sim = new SimulationConfig { CatchupMaxTicksPerFrame = 5 };
            if (maxRollbackTicks != 50)
                sim.MaxRollbackTicks = maxRollbackTicks;
            Start(sim, 120);
            SendInputs(Host);
            SendInputs(G1);
            var run = new HeldRun();
            G1.Engine.OnResyncCompleted += t => run.Resyncs++;
            int extraDelay = Math.Min(2 * link + 2, 25);
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            WatchG1sCommandsAtTheHost();

            int releaseFrame = -1, secondRequestFrame = -1;
            bool armed = false, holding = false, releasing = false, reconnected = false;
            var heldMessages = new List<(int, byte[])>();
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (releasing)
                    return false;
                if (armed && !holding && data.Length > 0 && data[0] == (byte)NetworkMessageType.FullState)
                {
                    holding = true;
                    releaseFrame = _frame + held;
                    run.HeldStates++;
                    if (once)
                        armed = false;
                }
                if (!holding)
                    return false;
                heldMessages.Add((from, data));
                return true;
            };
            G1.NetworkService.OnReconnected += () => reconnected = true;

            for (_frame = 1; _frame <= EventFrame + frames; _frame++)
            {
                if (_frame == EventFrame)
                {
                    if (ev == "resync")
                    {
                        armed = true;
                        RequestAResync(G1);
                    }
                    else
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                }
                if (ev == "reconnect" && _frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                if (_frame == secondRequestFrame)
                {
                    ClearTheHostsResyncCooldowns();
                    armed = true;
                    RequestAResync(G1);
                }
                if (_frame == releaseFrame)
                {
                    releasing = true;
                    foreach (var (fromPeer, message) in heldMessages)
                        ReceiveMessageMethod.Invoke(G1.Transport, new object[] { fromPeer, message });
                    heldMessages.Clear();
                    releasing = false;
                    holding = false;
                }
                NoteWhatTheHostHoldsOfG1();
                TickTheHarness();
                RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();
                if (ev == "reconnect" && reconnected && secondRequestFrame < 0 && G1.Phase == SessionPhase.Playing && G1.Transport.IsConnected)
                    secondRequestFrame = _frame + 60;
            }
            return run;
        }

        // What g1 sends the host from the event frame on is held `held` frames, and the host does not stand in for g1: g1's
        // commands reach the host late with no full state between them.
        void RunHeldCommands(int link, int held)
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = 0 }, 120);
            SendInputs(Host);
            SendInputs(G1);
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(Math.Min(2 * link + 2, 25), ExtraDelaySource.DynamicPush);
            WatchG1sCommandsAtTheHost();
            int g1Peer = G1.Transport.LocalPeerId;
            bool holding = false;
            var heldMessages = new List<byte[]>();
            Host.Transport.DropIncoming = (from, data) =>
            {
                if (!holding || from != g1Peer)
                    return false;
                heldMessages.Add((byte[])data.Clone());
                return true;
            };
            for (_frame = 1; _frame <= EventFrame + held + 400; _frame++)
            {
                holding = _frame >= EventFrame && _frame < EventFrame + held;
                if (_frame == EventFrame + held)
                {
                    foreach (var message in heldMessages)
                        ReceiveMessageMethod.Invoke(Host.Transport, new object[] { g1Peer, message });
                }
                NoteWhatTheHostHoldsOfG1();
                TickTheHarness();
                AgeTheHostsWallClockCooldowns();
            }
        }

        bool ACommandOfG1sReachedTheHostPastItsWindow()
            => _g1CommandsAtTheHost.Any(c => c.Lag >= Host.Engine.SimulationConfig.MaxRollbackTicks);

        static IEnumerable<TestCaseData> HeldForms()
        {
            foreach (string ev in new[] { "resync", "reconnect" })
                foreach (bool once in new[] { true, false })
                    foreach (int link in new[] { 4, 8, 20 })
                        foreach (int held in new[] { 58, 80, 150 })
                            yield return new TestCaseData(ev, link, held, once);
        }

        // T4 — the host and g2 run the same commands, end on the same state, and the host's chain goes on. Held 58 frames, g1
        // takes the end of the host's stand-ins and its first commands reach the host past the window; held longer, it sends
        // empty commands up to the ticks that reach the host in time.
        [TestCaseSource(nameof(HeldForms))]
        public void AResyncHeldPastTheRollbackWindow_LeavesTheHostAndTheOtherGuestRunningTheSameCommands(string ev, int link, int held, bool once)
        {
            var run = RunAHeldFullState(ev, link, held, once);

            Assert.GreaterOrEqual(run.HeldStates, 1, "precondition: a full state reached g1 and was held");
            Assert.AreEqual(held == 58, ACommandOfG1sReachedTheHostPastItsWindow(),
                $"precondition: whether a command of g1's reached the host past its rollback window; most lag {(_g1CommandsAtTheHost.Count > 0 ? _g1CommandsAtTheHost.Max(c => c.Lag) : -1)}");
            AssertTheHostAndG2RanTheSameCommandsAndEndOnTheSameState();
            AssertTheHostsChainGoesOn();
        }

        [Test]
        public void CommandsHeldPastTheRollbackWindow_LeaveTheHostAndTheOtherGuestRunningTheSameCommands([Values(4, 8, 20)] int link, [Values(80, 150)] int held)
        {
            RunHeldCommands(link, held);

            Assert.IsTrue(ACommandOfG1sReachedTheHostPastItsWindow(), "precondition: a command of g1's reached the host past its rollback window");
            AssertTheHostAndG2RanTheSameCommandsAndEndOnTheSameState();
            AssertTheHostsChainGoesOn();
        }

        void AssertTheHostsChainGoesOn()
            => Assert.GreaterOrEqual(Host.Engine.LastVerifiedTick, Host.Engine.CurrentTick - Host.Engine.SimulationConfig.MaxRollbackTicks,
                $"the host's chain fell behind: {Ticks()}");

        // By the link: a full state held 56 or 57 frames, or g1's commands held until the one that reaches the host latest is at
        // the end of its window or four ticks past it.
        static IEnumerable<TestCaseData> WindowEndForms()
        {
            foreach (var (link, held) in new[] { (4, 56), (4, 57), (8, 56), (8, 57), (12, 56) })
                yield return new TestCaseData("resync", link, held);
            foreach (var (link, held) in new[] { (4, 61), (4, 65), (8, 65), (8, 69), (12, 68), (12, 72) })
                yield return new TestCaseData("commands", link, held);
        }

        // T8 — a command that reaches the host exactly MaxRollbackTicks behind it is in the window when taken, but its
        // rollback runs on the next tick, past the window. The host and g2 still run the same command there.
        [TestCaseSource(nameof(WindowEndForms))]
        public void ACommandThatReachesTheHostAtTheEndOfItsRollbackWindow_IsRunTheSameByTheHostAndTheOtherGuest(string what, int link, int held)
        {
            RunHeld(what, link, held);

            int window = Host.Engine.SimulationConfig.MaxRollbackTicks;
            Assert.IsTrue(_g1CommandsAtTheHost.Any(c => c.Lag == window),
                $"precondition: a command of g1's reached the host exactly {window} ticks behind it; lags {string.Join(",", _g1CommandsAtTheHost.Select(c => c.Lag).Where(l => l >= window - 3).Distinct().OrderBy(l => l))}");
            AssertTheHostAndG2RanTheSameCommandsAndEndOnTheSameState();
        }

        void RunHeld(string what, int link, int held)
        {
            if (what == "commands")
                RunHeldCommands(link, held);
            else
                RunAHeldFullState(what, link, held, once: true);
        }

        // Each link is a whole number of bursts long: g1's commands, sent in the frame its ticks run, reach the host in the
        // frame the host's ticks run.
        static readonly (int TicksPerFrame, int Link)[] BurstLinks = { (2, 4), (2, 8), (3, 6), (3, 12) };

        // Held 53, 54 or 55 frames, by the link and the burst, a full state leaves g1 behind by so much that a command of its
        // reaches the host in a burst near its window's end; held 74, none does.
        static IEnumerable<TestCaseData> BurstHeldForms()
        {
            foreach (var (ticksPerFrame, link) in BurstLinks)
                foreach (string ev in new[] { "resync", "reconnect" })
                    foreach (bool once in new[] { true, false })
                        foreach (int held in new[] { link == 12 ? 53 : ticksPerFrame == 2 ? 55 : 54, 74 })
                            yield return new TestCaseData(ev, link, held, once, ticksPerFrame);
        }

        static IEnumerable<TestCaseData> BurstWindowEndForms()
        {
            foreach (var (ticksPerFrame, link) in BurstLinks)
            {
                yield return new TestCaseData("resync", link, 55, ticksPerFrame);
                foreach (int held in new[] { ticksPerFrame == 2 ? link + 58 : link == 6 ? 66 : 72, 78, 150 })
                    yield return new TestCaseData("commands", link, held, ticksPerFrame);
            }
        }

        // T14 — T4 and T8 with `ticksPerFrame` ticks run in one frame and none in the frames after it up to the next. A
        // command that reaches the host inside its window, but fewer than that frame's ticks from the window's end, is
        // run by the host as by g2.
        [TestCaseSource(nameof(BurstHeldForms))]
        public void AResyncHeldPastTheRollbackWindow_WithSeveralTicksInAFrame_LeavesTheHostAndTheOtherGuestRunningTheSameCommands(string ev, int link, int held, bool once, int ticksPerFrame)
        {
            _ticksPerBurst = ticksPerFrame;
            RunAHeldFullState(ev, link, held, once);

            AssertTheFramesTicksReachedTheWindowsEnd(ticksPerFrame, reached: held != 74);
            AssertTheHostAndG2RanTheSameCommandsAndEndOnTheSameState();
        }

        [TestCaseSource(nameof(BurstWindowEndForms))]
        public void ACommandThatReachesTheHostNearTheEndOfItsRollbackWindow_WithSeveralTicksInAFrame_IsRunTheSameByTheHostAndTheOtherGuest(string what, int link, int held, int ticksPerFrame)
        {
            _ticksPerBurst = ticksPerFrame;
            RunHeld(what, link, held);

            AssertTheFramesTicksReachedTheWindowsEnd(ticksPerFrame);
            AssertTheHostAndG2RanTheSameCommandsAndEndOnTheSameState();
        }

        // A command of g1's reached the host in the first frame of a burst, inside its window but fewer than the frame's
        // ticks from the window's end: run after them, its rollback would target a tick past the window.
        void AssertTheFramesTicksReachedTheWindowsEnd(int ticksPerFrame, bool reached = true)
        {
            int window = Host.Engine.SimulationConfig.MaxRollbackTicks;
            Assert.AreEqual(reached, _g1CommandsAtTheHost.Any(c => c.InABurst && c.Lag > window - ticksPerFrame && c.Lag < window),
                $"precondition: whether a command of g1's reached the host in a burst {window - ticksPerFrame + 1} to {window - 1} ticks behind it; lags in bursts {string.Join(",", _g1CommandsAtTheHost.Where(c => c.InABurst).Select(c => c.Lag).Where(l => l >= window - 5).Distinct().OrderBy(l => l))}");
        }

        void AssertTheHostAndG2RanTheSameCommandsAndEndOnTheSameState()
        {
            var differing = TicksRunDifferently(Host, G2, EventFrame);
            Assert.IsEmpty(differing, $"the host and g2 ran other commands at {differing.Count} ticks: {Describe(Host, G2, differing)}");
            var endDiffering = EndTicksDiffering(new[] { Host, G2 });
            Assert.IsEmpty(endDiffering, $"the host's and g2's states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }

        // T9 — g1 resyncs on a long link while every peer's link is long, so its first commands after the full state reach
        // the host past its window at ticks the host holds no command of g1's at. The host confirms those ticks with what
        // it ran there, and every peer keeps verifying.
        [TestCase(1)] [TestCase(2)] [TestCase(5)] [TestCase(20)]
        public void ACommandPastTheWindowAtATickTheHostHoldsNothingAt_IsConfirmedWithTheHostsPrediction_AndEveryPeerKeepsVerifying(int syncCheckInterval)
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, InputDelayTicks = 4, SyncCheckInterval = syncCheckInterval }, 10);
            foreach (var peer in _h.AllPeers)
                peer.Transport.LinkLatencyFrames = 12;
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            for (int i = 0; i < 60; i++)
                _h.Tick();
            WatchG1sCommandsAtTheHost();
            int window = Host.Engine.SimulationConfig.MaxRollbackTicks;
            // What the host holds of g1's at such a tick when the command arrives — the seal is made while the command is
            // handled, and the slot is cleaned up some ticks later.
            int g1Player = G1.LocalPlayerId;
            var heldAtArrival = new Dictionary<int, (bool Sealed, bool Empty)>();
            var serializer = new MessageSerializer();
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                if (data.Length == 0 || data[0] != (byte)NetworkMessageType.Command)
                    return;
                if (serializer.Deserialize(data) is CommandMessage command && command.PlayerId == g1Player
                    && Host.Engine.CurrentTick - command.Tick >= window && !heldAtArrival.ContainsKey(command.Tick))
                    heldAtArrival[command.Tick] = (Host.Engine.IsCommandSealed(command.Tick, g1Player),
                        Buffer(Host).GetCommand(command.Tick, g1Player) is EmptyCommand);
            };
            for (_frame = 0; _frame < 400; _frame++)
            {
                AgeTheHostsWallClockCooldowns();
                if (_frame == 20)
                    RequestAResync(G1);
                NoteWhatTheHostHoldsOfG1();
                _h.Tick();
            }

            var pastTheWindow = _g1CommandsAtTheHost.Where(c => c.Lag >= window && !c.HostHeldOne).Select(c => c.Tick).ToList();
            Assert.IsNotEmpty(pastTheWindow, "precondition: a command of g1's reached the host past its window at a tick the host held none of g1's at");
            foreach (int tick in pastTheWindow)
            {
                Assert.IsTrue(heldAtArrival.TryGetValue(tick, out var held) && held.Sealed, $"the host left g1's tick {tick} unsealed");
                Assert.IsTrue(held.Empty, $"the host's command of g1's at tick {tick} is not the prediction it ran (the harness predicts an empty command)");
            }
            foreach (var peer in new[] { Host, G2 })
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, peer.Engine.CurrentTick - window,
                    $"p{peer.LocalPlayerId} stopped verifying: {Ticks()}");
        }

        // T15 — g1 sends again its command for a tick 120 ticks below the host's verified tick, which the host has cleaned
        // up, and the copy reaches the host past its window. The host confirms nothing there again: it holds no command of
        // g1's at that tick after the copy, and g2 gets no command of g1's for it. The state hash is fixed: on the 50-frame
        // link g2 takes g1's commands past its own window, which is not what is tested here.
        [Test]
        public void ACopyOfACommandForATickTheHostVerifiedAndCleanedUp_IsNotConfirmedAgain_NorSentToTheOtherGuest(
            [Values(0, 8, 50)] int link, [Values(false, true)] bool g1SendsEachTick)
        {
            Start(new SimulationConfig { SyncCheckInterval = 5 }, 10, deterministicHash: false);
            foreach (var guest in _h.Guests)
                guest.Transport.LinkLatencyFrames = link;
            if (g1SendsEachTick)
                SendInputs(G1);
            for (int i = 0; i < 600; i++)
                _h.Tick();

            int g1Player = G1.LocalPlayerId;
            int tick = Host.Engine.LastVerifiedTick - 120;
            Assert.IsFalse(Host.Engine.HasCommand(tick, g1Player), $"precondition: the host cleaned up g1's slot at tick {tick}");
            int copiesAtTheHost = 0;
            bool heldAfterTheCopy = false;
            var hostSerializer = new MessageSerializer();
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                if (data.Length > 0 && data[0] == (byte)NetworkMessageType.Command && hostSerializer.Deserialize(data) is CommandMessage command
                    && command.PlayerId == g1Player && command.Tick == tick)
                {
                    copiesAtTheHost++;
                    heldAfterTheCopy = Host.Engine.HasCommand(tick, g1Player);
                }
            };
            var sendersToG2 = new List<int>();
            var g2Serializer = new MessageSerializer();
            G2.Transport.OnDataReceived += (from, data, length) =>
            {
                if (data.Length > 0 && data[0] == (byte)NetworkMessageType.Command && g2Serializer.Deserialize(data) is CommandMessage command
                    && command.PlayerId == g1Player && command.Tick == tick)
                    sendersToG2.Add(from);
            };
            var copy = CommandPool.Get<ColdReconnectACommand>();
            copy.PlayerId = g1Player;
            copy.Tick = tick;
            copy.Seq = -1;
            G1.NetworkService.SendCommand(copy);
            for (int i = 0; i < 300; i++)
                _h.Tick();

            Assert.AreEqual(1, copiesAtTheHost, "precondition: the copy reached the host once");
            Assert.IsFalse(heldAfterTheCopy, $"the host confirmed g1's tick {tick} again");
            Assert.IsEmpty(sendersToG2, $"g2 got g1's command for tick {tick} from peers {string.Join(",", sendersToG2)}");
        }

        // T7 — the host's check of a command past its window, and the drop of one at a tick it holds a command at, allocate
        // nothing.
        [Test]
        public void TheWindowCheck_AndTheDropOfACommandPastTheWindow_AllocateNothing()
        {
            Assert.IsNotNull(HandleCommandMessageMethod, "HandleCommandMessage is missing");
            Assert.IsNotNull(TransportField, "_transport is missing");
            Assert.IsNotNull(ServiceLoggerField, "_logger is missing");
            Assert.IsNotNull(RelaySealDropCountField, "_relaySealDropCount is missing");
            Start(new SimulationConfig(), 10, forwardGuestBroadcasts: false);
            SendInputs(G1);
            for (int i = 0; i < 120; i++)
                _h.Tick();
            int window = Host.Engine.SimulationConfig.MaxRollbackTicks;
            int tick = Host.Engine.CurrentTick - window;
            Assert.IsTrue(Host.Engine.HasCommand(tick, G1.LocalPlayerId), "precondition: the host holds g1's command at the end of its window");
            Assert.IsFalse(Host.Engine.IsCommandSealed(tick, G1.LocalPlayerId), "precondition: the slot is not sealed — the seal guard does not take the command first");

            var arrival = new ColdReconnectACommand { PlayerId = G1.LocalPlayerId, Tick = tick, Seq = -1 };
            var writer = new byte[arrival.GetSerializedSize()];
            var span = new SpanWriter(writer);
            arrival.Serialize(ref span);
            var message = new CommandMessage { Tick = tick, PlayerId = G1.LocalPlayerId, SenderTick = tick, CommandData = writer };
            message.CommandDataLength = writer.Length;
            var take = (Action<CommandMessage, int>)HandleCommandMessageMethod.CreateDelegate(typeof(Action<CommandMessage, int>), Host.NetworkService);
            int g1Peer = G1.Transport.LocalPeerId;
            var hostTransport = TransportField.GetValue(Host.NetworkService);
            var hostLogger = ServiceLoggerField.GetValue(Host.NetworkService);
            var fake = new FakeTransport();
            TransportField.SetValue(Host.NetworkService, fake);
            ServiceLoggerField.SetValue(Host.NetworkService, null);
            try
            {
                void Round()
                {
                    for (int i = 0; i < 200; i++)
                        take(message, g1Peer);
                }

                int sealDropsBefore = (int)RelaySealDropCountField.GetValue(Host.NetworkService);
                var held = Buffer(Host).GetCommand(tick, G1.LocalPlayerId);
                Round();
                Assert.AreSame(held, Buffer(Host).GetCommand(tick, G1.LocalPlayerId), "precondition: the host kept the command it held");
                Assert.AreEqual(sealDropsBefore, (int)RelaySealDropCountField.GetValue(Host.NetworkService), "precondition: the seal guard took none");
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 5; i++)
                        Round();
                });
                Assert.AreEqual(0, bytes, "bytes allocated checking and dropping a command past the host's rollback window");
            }
            finally
            {
                TransportField.SetValue(Host.NetworkService, hostTransport);
                ServiceLoggerField.SetValue(Host.NetworkService, hostLogger);
            }
        }
    }

    /// <summary>
    /// A command the host takes in the frame it serves a resync the state at its current tick rolls the host back at the
    /// end of the frame. The host runs that rollback before it serves the state, so the state served holds the command,
    /// and the guest that takes it goes on without a desync.
    /// </summary>
    [TestFixture]
    public class P2PResyncServedWithAPendingRollbackTests : P2PResyncLateArrivalsTests
    {
        // T11 — the host holds g1's messages `heldFrames` frames, past half its rollback window, so it serves g1's resync
        // the state at its current tick. g1's commands of those frames and its request reach the host in one poll: the
        // commands roll the host back, and the request is served in the same poll.
        [TestCase(30)] [TestCase(36)] [TestCase(44)]
        public void ACommandTakenInTheFrameTheHostServesItsCurrentState_IsInTheStateServed(int heldFrames)
        {
            Start(new SimulationConfig(), 10, forwardGuestBroadcasts: false);
            SendInputs(Host);
            SendInputs(G1);
            SendInputs(G2);
            for (int i = 0; i < 40; i++)
                _h.Tick();
            int g1Peer = G1.Transport.LocalPeerId;
            bool holding = true;
            var held = new List<(int, byte[])>();
            Host.Transport.DropIncoming = (from, data) =>
            {
                if (!holding || from != g1Peer)
                    return false;
                held.Add((from, data));
                return true;
            };
            int servedTick = -1;
            G1.NetworkService.OnFullStateReceived += (t, d, h, k) => servedTick = t;
            var hostRollbacks = new List<(int From, int To)>();
            Host.Engine.OnRollbackExecuted += (from, to) => hostRollbacks.Add((from, to));
            for (int i = 0; i < heldFrames; i++)
                _h.Tick();
            RequestAResync(G1);
            holding = false;
            int servedAt = Host.Engine.CurrentTick;
            foreach (var (from, data) in held)
                ReceiveMessageMethod.Invoke(Host.Transport, new object[] { from, data });
            held.Clear();
            int rollbacksBefore = hostRollbacks.Count;
            _h.Tick();
            var rollbacksInTheServingFrame = hostRollbacks.Skip(rollbacksBefore).ToList();
            int desyncsBefore = _desyncs[G1] + _desyncs[Host];
            for (int i = 0; i < 300; i++)
            {
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
            }

            Assert.AreEqual(servedAt, Host.Engine.LastServedFullStateTick, "precondition: the host served the state at its current tick");
            Assert.AreEqual(servedAt, servedTick, "precondition: g1 received that state");
            Assert.IsTrue(rollbacksInTheServingFrame.Any(r => r.To < servedAt),
                $"precondition: g1's commands rolled the host back below the served tick in the frame it served ({string.Join(",", rollbacksInTheServingFrame)})");
            Assert.AreEqual(desyncsBefore, _desyncs[G1] + _desyncs[Host], $"desyncs after the resync: g1 {_desyncs[G1]}, host {_desyncs[Host]}");
            Assert.AreEqual(1, G1.Engine.ResyncRequestTotalCount, "g1's resync requests");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }
    }

    /// <summary>
    /// After a resync the guest's hashes for the ticks around it reach the other peers a link late, and the host's stand-ins
    /// for its ticks are put right a round trip later. A sync hash mismatch is reported only if it still holds
    /// SyncHashMismatchConfirmTicks after it is first seen, which covers that round trip on these links: the resync is
    /// followed by no desync, with sync checks every tick or every few ticks.
    /// </summary>
    [TestFixture]
    public class P2PResyncFollowedByNoDesyncTests : P2PResyncLateArrivalsTests
    {
        static IEnumerable<TestCaseData> Forms()
        {
            foreach (int interval in new[] { 1, 2, 5 })
                foreach (var (g1Link, othersLink) in new[] { (2, 8), (8, 2), (12, 4), (2, 12), (4, 12) })
                    yield return new TestCaseData(interval, g1Link, othersLink);
        }

        // T1 — g1 asks for a resync while every peer sends a command each tick.
        [TestCaseSource(nameof(Forms))]
        public void AResyncOnLinksOfDifferentLengths_IsFollowedByNoDesync(int syncCheckInterval, int g1Link, int othersLink)
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, InputDelayTicks = 4, SyncCheckInterval = syncCheckInterval }, 10);
            foreach (var peer in _h.AllPeers)
                peer.Transport.LinkLatencyFrames = othersLink;
            G1.Transport.LinkLatencyFrames = g1Link;
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            for (int i = 0; i < 60; i++)
                _h.Tick();
            int resyncs = 0;
            G1.Engine.OnResyncCompleted += t => resyncs++;
            foreach (var peer in _h.AllPeers)
                _desyncs[peer] = 0;
            for (_frame = 0; _frame < 400; _frame++)
            {
                AgeTheHostsWallClockCooldowns();
                if (_frame == 20)
                    RequestAResync(G1);
                _h.Tick();
            }

            Assert.AreEqual(1, resyncs, "precondition: g1 applied one resync");
            Assert.AreEqual(0, _desyncs.Values.Sum(), $"desyncs: {string.Join(", ", _desyncs.Select(kv => $"p{kv.Key.LocalPlayerId} {kv.Value}"))}");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }
    }

    /// <summary>
    /// A resync on long links. The guest that resyncs reaches the others a link late, and its first commands after the
    /// state reach the host late and the other guest later still. With every peer on the extra delay the host's
    /// calculator gives for the round trip when RttSanityMaxMs does not cut it — the round trip in ticks plus two, at
    /// most half the rollback window — the resync is followed by no desync on links up to 16 frames each way with the
    /// default window. Round trips that need more than half the default window end with the peers on one state once
    /// the window is doubled.
    /// </summary>
    [TestFixture]
    public class P2PResyncOnLongLinksTests : P2PResyncLateArrivalsTests
    {
        int _resyncs, _clamps, _fromTick;

        // g1 asks for a resync at frame 20 of 400 while every peer sends a command each tick, on g1's link `g1Link` and
        // the others' `othersLink`; the round trip is twice the longer link.
        void RunAResync(int maxRollbackTicks, int syncCheckInterval, int g1Link, int othersLink)
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, InputDelayTicks = 4, SyncCheckInterval = syncCheckInterval, MaxRollbackTicks = maxRollbackTicks }, 10);
            foreach (var peer in _h.AllPeers)
                peer.Transport.LinkLatencyFrames = othersLink;
            G1.Transport.LinkLatencyFrames = g1Link;
            int extraDelay = Math.Min(2 * Math.Max(g1Link, othersLink) + 2, maxRollbackTicks / 2);
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            for (int i = 0; i < 60; i++)
                _h.Tick();
            _resyncs = 0;
            G1.Engine.OnResyncCompleted += t => _resyncs++;
            foreach (var peer in _h.AllPeers)
                _desyncs[peer] = 0;
            int clampsBefore = _log.Count("[Rollback] clamped");
            for (_frame = 0; _frame < 400; _frame++)
            {
                AgeTheHostsWallClockCooldowns();
                if (_frame == 20)
                {
                    _fromTick = Host.Engine.CurrentTick;
                    RequestAResync(G1);
                }
                _h.Tick();
            }
            _clamps = _log.Count("[Rollback] clamped") - clampsBefore;
        }

        static IEnumerable<TestCaseData> CoveredForms()
        {
            foreach (int interval in new[] { 1, 2, 5, 20 })
                foreach (var (g1Link, othersLink) in new[] { (12, 12), (8, 16), (16, 8), (16, 16) })
                    yield return new TestCaseData(interval, g1Link, othersLink);
        }

        // T5 — the default window (50 ticks) on the links that leave desyncs and different end states with no extra delay.
        [TestCaseSource(nameof(CoveredForms))]
        public void AResyncOnLinksTheExtraDelayCovers_IsFollowedByNoDesync(int syncCheckInterval, int g1Link, int othersLink)
        {
            RunAResync(50, syncCheckInterval, g1Link, othersLink);

            Assert.AreEqual(1, _resyncs, "precondition: g1 applied one resync");
            Assert.AreEqual(0, _desyncs.Values.Sum(), $"desyncs: {string.Join(", ", _desyncs.Select(kv => $"p{kv.Key.LocalPlayerId} {kv.Value}"))}");
            Assert.AreEqual(0, _clamps, "rollbacks cut to the end of the window");
            var differing = TicksRunDifferently(Host, G2, _fromTick);
            Assert.IsEmpty(differing, $"the host and g2 ran other commands at {differing.Count} ticks: {Describe(Host, G2, differing)}");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }

        static IEnumerable<TestCaseData> WideWindowForms()
        {
            foreach (int interval in new[] { 1, 2, 5, 20 })
                foreach (var (g1Link, othersLink) in new[] { (16, 24), (20, 20), (24, 16) })
                    yield return new TestCaseData(interval, g1Link, othersLink);
        }

        // T6 — round trips whose delay (42 to 50 ticks) is past half the default window, on a window of 100 ticks. g1 may
        // still desync on the way; the host and g2 do not, they run the same commands, and the peers end on one state.
        [TestCaseSource(nameof(WideWindowForms))]
        public void AResyncOnLinksPastHalfTheDefaultWindow_WithTheWindowDoubled_EndsWithThePeersOnOneState(int syncCheckInterval, int g1Link, int othersLink)
        {
            RunAResync(100, syncCheckInterval, g1Link, othersLink);

            Assert.GreaterOrEqual(_resyncs, 1, "precondition: g1 applied a resync");
            Assert.AreEqual(0, _desyncs[Host], "host desyncs");
            Assert.AreEqual(0, _desyncs[G2], "g2 desyncs");
            var differing = TicksRunDifferently(Host, G2, _fromTick);
            Assert.IsEmpty(differing, $"the host and g2 ran other commands at {differing.Count} ticks: {Describe(Host, G2, differing)}");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }
    }

    /// <summary>
    /// A guest whose resync timed out asks again, and the host answers both requests. The guest applies the first answer
    /// and, once the resync is applied, the later one too: the host registered its catch-up anew when it answered the
    /// later request. The guest and the host go on without a desync. A later answer held behind the first leaves the
    /// guest, between the two, running its own commands at ticks the host filled for it: the guest desyncs until the
    /// later answer, and the peers end on one state.
    /// </summary>
    [TestFixture]
    public class P2PResyncLaterAnswerTests : P2PResyncLateArrivalsTests
    {
        // T2 — the full state of g1's resync, and everything after it on g1's link, is held `held` frames, past the
        // resync timeout (200 frames), so g1 asks again before the first answer arrives.
        [TestCase(4, 205, 300)] [TestCase(4, 220, 300)] [TestCase(4, 400, 300)]
        [TestCase(8, 205, 300)] [TestCase(8, 220, 300)] [TestCase(8, 400, 300)]
        [TestCase(4, 205, 50)] [TestCase(8, 220, 50)] [TestCase(4, 400, 50)]
        public void ATimedOutResyncWhoseFirstAnswerArrivesLate_AppliesTheLaterAnswerToo_AndIsFollowedByNoDesync(int link, int held, int maxRollbackTicks)
        {
            int frames = held + 400;
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, MaxRollbackTicks = maxRollbackTicks }, 120);
            SendInputs(Host);
            SendInputs(G1);
            int extraDelay = Math.Min(2 * link + 2, 25);
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            int resyncs = 0;
            G1.Engine.OnResyncCompleted += t => resyncs++;
            int releaseFrame = -1;
            bool armed = false, holding = false, releasing = false;
            var heldMessages = new List<(int, byte[])>();
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (releasing)
                    return false;
                if (armed && !holding && data.Length > 0 && data[0] == (byte)NetworkMessageType.FullState)
                {
                    holding = true;
                    armed = false;
                    releaseFrame = _frame + held;
                }
                if (!holding)
                    return false;
                heldMessages.Add((from, data));
                return true;
            };
            int requestsBefore = G1.Engine.ResyncRequestTotalCount;
            for (_frame = 1; _frame <= EventFrame + frames; _frame++)
            {
                if (_frame == EventFrame)
                {
                    armed = true;
                    RequestAResync(G1);
                }
                if (_frame == releaseFrame)
                {
                    releasing = true;
                    foreach (var (fromPeer, message) in heldMessages)
                        ReceiveMessageMethod.Invoke(G1.Transport, new object[] { fromPeer, message });
                    heldMessages.Clear();
                    releasing = false;
                    holding = false;
                }
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
            }

            int timeouts = _log.Count("timed out, retrying");
            Assert.GreaterOrEqual(timeouts, 1, "precondition: g1's resync timed out and it asked again");
            Assert.AreEqual(1 + timeouts, G1.Engine.ResyncRequestTotalCount - requestsBefore, "g1's resync requests: the request and its retries");
            Assert.AreEqual(1 + timeouts, resyncs, "g1's resyncs applied: every answer");
            Assert.AreEqual(0, _desyncs[Host], "host desyncs");
            Assert.AreEqual(0, _desyncs[G1], "g1 desyncs");
            var differing = TicksRunDifferently(Host, G2, EventFrame);
            Assert.IsEmpty(differing, $"the host and g2 ran other commands at {differing.Count} ticks: {Describe(Host, G2, differing)}");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }

        static readonly FieldInfo ResyncStateField = typeof(KlothoEngine).GetField("_resyncState", Priv);
        static readonly FieldInfo AwaitsStandInEndField = typeof(KlothoEngine).GetField("_awaitsStandInEnd", Priv);

        sealed class AnswerRun
        {
            public int Resyncs;
            public int AnswersReleased;
            public int G1DesyncsAfterTheDivergence = -1;
            // The full states g1 took while it waited for the end of the host's stand-ins, and the ticks at which the
            // host received an empty command of g1's after one of its own.
            public int StatesTakenWhileWaiting;
            public readonly List<int> EmptiesOverItsOwn = new List<int>();
        }

        // g1 asks for a resync at the event frame. Everything on its link from the first full state on is held `held`
        // frames; with `gap`, everything from the second full state on stays held `gap` frames more. `divergeAfter`
        // frames after the release, g1's state is made to differ once (none if negative). `g1Inputs` — whether g1 sends
        // commands of its own; one that sends none verifies with the host's stand-in empties.
        AnswerRun RunAHeldAnswer(int link, int held, int gap, int maxRollbackTicks, bool g1Inputs, int after, int divergeAfter = -1)
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, MaxRollbackTicks = maxRollbackTicks }, 120);
            SendInputs(Host);
            SendInputs(G2);
            if (g1Inputs)
                SendInputs(G1);
            int extraDelay = Math.Min(2 * link + 2, 25);
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            var run = new AnswerRun();
            var serializer = new MessageSerializer();
            G1.Engine.OnResyncCompleted += t => run.Resyncs++;
            Assert.IsNotNull(AwaitsStandInEndField, "KlothoEngine._awaitsStandInEnd is missing");
            G1.NetworkService.OnFullStateReceived += (t, d, h, k) =>
            {
                if ((bool)AwaitsStandInEndField.GetValue(G1.Engine))
                    run.StatesTakenWhileWaiting++;
            };
            var commandFactory = new CommandFactory();
            var ownOfG1 = new HashSet<int>();
            int g1Player = G1.LocalPlayerId;
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                if (!(serializer.Deserialize(data, length) is CommandMessage command) || command.PlayerId != g1Player)
                    return;
                var reader = new SpanReader(command.CommandDataSpan);
                if (!(commandFactory.DeserializeCommandRaw(ref reader) is EmptyCommand))
                    ownOfG1.Add(command.Tick);
                else if (ownOfG1.Contains(command.Tick))
                    run.EmptiesOverItsOwn.Add(command.Tick);
            };
            int releaseFrame = -1, firstRelease = -1, desyncsBefore = 0;
            bool armed = false, holding = false, releasing = false;
            var heldMessages = new List<(int, byte[])>();
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (releasing)
                    return false;
                if (armed && !holding && data.Length > 0 && data[0] == (byte)NetworkMessageType.FullState)
                {
                    holding = true;
                    armed = false;
                    releaseFrame = _frame + held;
                }
                if (!holding)
                    return false;
                heldMessages.Add((from, data));
                return true;
            };
            for (_frame = 1; _frame <= EventFrame + held + gap + after; _frame++)
            {
                if (_frame == EventFrame)
                {
                    armed = true;
                    RequestAResync(G1);
                }
                if (_frame == releaseFrame)
                {
                    if (firstRelease < 0)
                        firstRelease = _frame;
                    int fullStates = 0, cut = heldMessages.Count;
                    for (int i = 0; i < heldMessages.Count && gap > 0; i++)
                    {
                        if (heldMessages[i].Item2[0] == (byte)NetworkMessageType.FullState && ++fullStates == 2)
                        {
                            cut = i;
                            break;
                        }
                    }
                    var rest = heldMessages.Skip(cut).ToList();
                    run.AnswersReleased += heldMessages.Take(cut).Count(m => m.Item2[0] == (byte)NetworkMessageType.FullState
                        && serializer.Deserialize(m.Item2) is FullStateResponseMessage fullState && fullState.KindEnum == FullStateKind.Unicast);
                    releasing = true;
                    foreach (var (fromPeer, message) in heldMessages.Take(cut))
                        ReceiveMessageMethod.Invoke(G1.Transport, new object[] { fromPeer, message });
                    releasing = false;
                    heldMessages.Clear();
                    if (rest.Count > 0)
                    {
                        heldMessages.AddRange(rest);
                        releaseFrame = _frame + gap;
                        gap = 0;
                    }
                    else
                        holding = false;
                }
                if (divergeAfter >= 0 && firstRelease > 0 && _frame == firstRelease + divergeAfter)
                {
                    desyncsBefore = _desyncs[G1];
                    G1.Simulation.DivergeState();
                }
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
            }
            if (divergeAfter >= 0)
                run.G1DesyncsAfterTheDivergence = _desyncs[G1] - desyncsBefore;
            return run;
        }

        // Whether g1, asked for a resync now, sends a request.
        bool G1AsksAgain()
        {
            int requests = G1.Engine.ResyncRequestTotalCount;
            RequestAResync(G1);
            return G1.Engine.ResyncRequestTotalCount > requests;
        }

        // T12 — g1 sends no commands of its own and the window is short, so g1 verifies past the tick of the later answer
        // before the answer, held `gap` frames after the first, arrives. The retreat guard skips the later answer; g1 is
        // left as before the answer arrived and asks again when it desyncs.
        [TestCase(4, 205, 300, 50)] [TestCase(4, 205, 220, 100)] [TestCase(8, 205, 300, 50)] [TestCase(8, 205, 220, 100)]
        public void ALaterAnswerTheRetreatGuardSkips_LeavesTheGuestAskingAgain_AndThePeersOnTheSameState(int link, int held, int gap, int maxRollbackTicks)
        {
            Assert.IsNotNull(ResyncStateField, "_resyncState is missing");
            RunAHeldAnswer(link, held, gap, maxRollbackTicks, g1Inputs: false, after: 400);

            Assert.GreaterOrEqual(_log.Count("apply skipped (retreat guard)"), 1, "precondition: the retreat guard skipped a later answer");
            Assert.AreEqual("None", ResyncStateField.GetValue(G1.Engine).ToString(), "g1's resync state after the skipped answer");
            Assert.AreEqual(0, _desyncs[Host], "host desyncs");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
            Assert.IsTrue(G1AsksAgain(), "g1 asks for a resync again");
        }

        // T13 — the answers to g1's resync are held past every retry, so g1 gives up and reports it. The answers that
        // arrive after are dropped as unexpected; g1 is left asking again, and a divergence of its state after them
        // (`divergeAfter` frames after the release) is recovered from.
        [TestCase(4, 650, 300, -1)] [TestCase(8, 700, 300, -1)] [TestCase(4, 900, 300, -1)] [TestCase(4, 650, 50, -1)]
        [TestCase(4, 650, 300, 100)] [TestCase(8, 700, 300, 100)] [TestCase(4, 900, 300, 100)] [TestCase(4, 650, 50, 100)]
        public void AnswersArrivingAfterTheGuestGaveUp_AreDropped_AndLeaveTheGuestAskingAgain(int link, int held, int maxRollbackTicks, int divergeAfter)
        {
            Assert.IsNotNull(ResyncStateField, "_resyncState is missing");
            var run = RunAHeldAnswer(link, held, 0, maxRollbackTicks, g1Inputs: true, after: divergeAfter < 0 ? 600 : 900, divergeAfter);

            Assert.AreEqual(1, _log.Count("max retry count exceeded"), "precondition: g1 gave up its resync");
            Assert.GreaterOrEqual(run.AnswersReleased, 1, "precondition: answers reached g1 after it gave up");
            Assert.AreEqual(run.AnswersReleased, _log.Count("not in Requested state"), "the answers dropped as unexpected: every answer");
            Assert.AreEqual(0, run.Resyncs, "g1's resyncs applied");
            Assert.AreEqual("None", ResyncStateField.GetValue(G1.Engine).ToString(), "g1's resync state");
            Assert.AreEqual(0, _desyncs[Host], "host desyncs");
            if (divergeAfter >= 0)
                Assert.GreaterOrEqual(run.G1DesyncsAfterTheDivergence, 1, "precondition: g1 desynced after its state was made to differ");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
            Assert.IsTrue(G1AsksAgain(), "g1 asks for a resync again");
        }

        static IEnumerable<TestCaseData> LaterAnswersHeldLonger()
        {
            foreach (int link in new[] { 4, 8 })
                foreach (int held in new[] { 205, 220, 400 })
                {
                    yield return new TestCaseData(link, held, 60, 50);
                    foreach (int gap in held < 400 ? new[] { 60, 120 } : new[] { 60, 150, 300 })
                        yield return new TestCaseData(link, held, gap, 300);
                }
        }

        // The later answer reaches g1 up to 300 frames after the first, and the host's answer to g1's marker queues behind it:
        // g1's wait does not run out while it awaits a resync answer, and no peer desyncs. Held 205 or 220 frames g1 has
        // verified past the later answer 150 frames after the first, and would skip it.
        [TestCaseSource(nameof(LaterAnswersHeldLonger))]
        public void ALaterAnswerHeldBehindTheFirst_LeavesNoDesync(int link, int held, int gap, int maxRollbackTicks)
        {
            var run = RunAHeldAnswer(link, held, gap, maxRollbackTicks, g1Inputs: true, after: 600);

            Assert.GreaterOrEqual(run.Resyncs, 2, "precondition: g1 applied the first answer and a later one");
            Assert.GreaterOrEqual(run.StatesTakenWhileWaiting, 1, "precondition: a later answer reached g1 while it waited for the end of the host's stand-ins");
            Assert.IsEmpty(run.EmptiesOverItsOwn, "the ticks g1 sent an empty command for after one of its own");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(0, _desyncs[peer], $"desyncs of player {peer.LocalPlayerId}");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }

        // T10 — the window is 300 ticks and the later answer reaches g1 60 frames after the first. When it answered the
        // later request, the host confirmed g1's ticks from the first answer's on with the empty commands it ran there,
        // sealed. g1 sends empty commands only from the first answer until the host has told it the last tick filled for
        // it, so it runs no command of its own at those ticks: no peer desyncs, and the peers end on one state.
        [TestCase(4, 205)] [TestCase(4, 220)] [TestCase(8, 205)] [TestCase(8, 220)]
        public void ALaterAnswerHeldBehindTheFirst_LeavesTheGuestRunningNoCommandOfItsOwnWhereTheHostFilledIt(int link, int held)
        {
            var run = RunAHeldAnswer(link, held, 60, 300, g1Inputs: true, after: 600);

            Assert.GreaterOrEqual(_log.Count("timed out, retrying"), 1, "precondition: g1's resync timed out and it asked again");
            Assert.AreEqual(2, run.Resyncs, "precondition: g1 applied the first answer and the later one");
            int g1Player = G1.LocalPlayerId;
            string G1Slot(TestPeer peer, int tick)
                => _ran[peer].TryGetValue(tick, out var ran) ? ran.Split(',').FirstOrDefault(c => c.StartsWith($"{g1Player}:")) : null;
            int ownWhereTheHostRanEmpty = TicksRunDifferently(Host, G1, EventFrame).Count(t =>
                G1Slot(Host, t)?.Contains("Empty") == true && G1Slot(G1, t) != null && !G1Slot(G1, t).Contains("Empty"));
            Assert.AreEqual(0, ownWhereTheHostRanEmpty, "ticks at which g1 ran its own command where the host ran an empty one");
            Assert.AreEqual(0, _desyncs[G1], "g1 desyncs");
            Assert.AreEqual(0, _desyncs[Host], "host desyncs");
            Assert.AreEqual(0, _desyncs[G2], "g2 desyncs");
            var differing = TicksRunDifferently(Host, G2, EventFrame);
            Assert.IsEmpty(differing, $"the host and g2 ran other commands at {differing.Count} ticks: {Describe(Host, G2, differing)}");
            var endDiffering = EndTicksDiffering(_h.AllPeers.ToList());
            Assert.IsEmpty(endDiffering, $"the peers' states differ at the end: {string.Join(",", endDiffering)} ({Ticks()})");
        }
    }
}
