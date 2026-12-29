using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest's command that the host does not take as it was sent: one for a slot the host has stood in for,
    /// has another command at, or can no longer roll back to. Every peer, the guest included, runs the same command there. A
    /// reliable command among them runs at a later tick, once on every peer.
    ///
    /// The harness's desync check folds which players have a command at a tick, not what the command holds, so these tests
    /// compare the commands each peer ran.
    /// </summary>
    [TestFixture]
    public class P2PRefusedGuestCommandTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const int FramesAfter = 420;
        const long FrameMs = 25;
        const int EndTicksCompared = 11;
        const int ReliableCap = 64;
        const int HostDecided = 2;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo ResyncStateField = typeof(KlothoEngine).GetField("_resyncState", Priv);
        static readonly FieldInfo ResyncElapsedField = typeof(KlothoEngine).GetField("_resyncElapsedMs", Priv);
        static readonly FieldInfo HeldReliableField = typeof(KlothoEngine).GetField("_heldReliableCommands", Priv);
        static readonly FieldInfo SpectatorBootstrappedField = typeof(KlothoEngine).GetField("_spectatorBootstrapped", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo CatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo MaxCommandTickField = typeof(KlothoNetworkService).GetField("_maxCommandTickByPeer", Priv);
        static readonly MethodInfo HandleCommandReceivedMethod = typeof(KlothoEngine).GetMethod("HandleCommandReceived", Priv);
        static readonly FieldInfo HasPendingRollbackField = typeof(KlothoEngine).GetField("_hasPendingRollback", Priv);
        static readonly FieldInfo LastCommandHeardTickField = typeof(KlothoNetworkService).GetField("_lastCommandHeardTick", Priv);
        static readonly FieldInfo MovedTickField = typeof(KlothoNetworkService).GetField("_movedReliableTickByPlayer", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly FieldInfo OwnReliableAtResetField = typeof(KlothoEngine).GetField("_ownReliableSequenceAtReset", Priv);
        static readonly FieldInfo StandInEndsOutstandingField = typeof(KlothoNetworkService).GetField("_standInEndsOutstanding", Priv);
        static readonly FieldInfo OwnCommandFloorField = typeof(KlothoEngine).GetField("_ownCommandFloorTick", Priv);
        static readonly MethodInfo HandleStandInEndMethod = typeof(KlothoNetworkService).GetMethod("HandleStandInEnd", Priv);
        static readonly FieldInfo AwaitsStandInEndField = typeof(KlothoNetworkService).GetField("_awaitsStandInEnd", Priv);
        static readonly MethodInfo HandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);
        static readonly MethodInfo ReceiveMessageMethod = typeof(TestTransport).GetMethod("ReceiveMessage", Priv | BindingFlags.Public);

        LogCapture _log;
        KlothoTestHarness _h;
        List<TestPeer> _all;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        // The frames run, and what came of the run.
        int _frame, _desyncs, _guestResyncs, _divergences;
        // The reliable commands issued, as the participants a run adds.
        readonly List<int> _issued = new List<int>();
        // The commands each peer ran last at each tick, from the tick of the last full state it took.
        readonly Dictionary<TestPeer, Dictionary<int, string>> _ran = new Dictionary<TestPeer, Dictionary<int, string>>();
        // The guest's handles to confirm: a game confirms its command as soon as this peer runs it, on a prediction too.
        readonly Dictionary<TestPeer, IReliableCommandHandle> _handles = new Dictionary<TestPeer, IReliableCommandHandle>();
        readonly HashSet<TestPeer> _ranItsOwn = new HashSet<TestPeer>();
        Spectator _spectator;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            _spectator = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── A run ──

        static InputBuffer Buffer(TestPeer p) => (InputBuffer)InputBufferField.GetValue(p.Engine);
        static Dictionary<int, List<ICommand>> SystemCommands(TestPeer p) => (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(p));
        static Dictionary<int, long> States(TestPeer p) => (Dictionary<int, long>)SnapshotsField.GetValue(p.Simulation);
        static int Held(TestPeer p) => ((List<ICommand>)HeldReliableField.GetValue(p.Engine)).Count;
        static int Window => new SimulationConfig().MaxRollbackTicks;

        // g1's link is `link` frames long and g2's 1. With `extraDelay` the peers place their inputs as far ahead as the
        // links need. Without `standsIn` the host does not stand in for a guest it does not hear.
        void Start(int link, bool extraDelay = true, bool standsIn = true)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig { CatchupMaxTicksPerFrame = 5 };
            if (!standsIn)
                config.QuorumMissDropTicks = 0;
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 120, MaxSpectators = 4 });
            _h.WithParticipantTracking(trackReliableCommands: true);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();

            _all = _h.AllPeers.ToList();
            _issued.Clear();
            _handles.Clear();
            _ranItsOwn.Clear();
            _ran.Clear();
            _frame = _desyncs = _guestResyncs = _divergences = 0;
            G1.Transport.LinkLatencyFrames = link;
            G2.Transport.LinkLatencyFrames = 1;
            _answers = new EveryRequestAnswered(Host);
            foreach (var peer in _all)
                Wire(peer, extraDelay ? 2 * link + 2 : 0);
        }

        void Wire(TestPeer p, int delay)
        {
            p.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
            // Every peer presses one continuous command every tick.
            int seq = p.LocalPlayerId * 100000;
            p.Engine.OnPreTick += tick =>
            {
                var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                c.Seq = seq++;
                p.Engine.InputCommand(c);
            };
            p.Engine.OnDesyncDetected += (l, r) => _desyncs++;
            p.Engine.OnSyncedEventDivergence += (t, e, k) => _divergences++;
            p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
            var ran = _ran[p] = new Dictionary<int, string>();
            p.Engine.OnResyncCompleted += t =>
            {
                p.Simulation.AlignTick(p.Engine.CurrentTick);
                _guestResyncs++;
                ran.Clear();
            };
            p.Simulation.OnTickCommands = (tick, commands) =>
            {
                ran[tick] = Describe(commands);
                if (commands.Any(c => c is IReliableCommand && c.PlayerId == p.LocalPlayerId))
                    _ranItsOwn.Add(p);
            };
        }

        static string Describe(List<ICommand> commands)
            => string.Join("/", commands.OrderBy(c => c.PlayerId).ThenBy(c => c.CommandTypeId).Select(Describe));

        static string Describe(ICommand c)
            => c.PlayerId + ":" + (c is EmptyCommand ? "-" : c is IReliableCommand r ? "r" + r.SequenceNumber
                : c is ColdReconnectContinuousCommand k ? k.Seq.ToString() : c.GetType().Name);

        void Issue(TestPeer p, bool earlierType = false)
        {
            var handle = earlierType ? p.Engine.IssueOnce(() => CommandPool.Get<EarlierTypeReliableCommand>())
                : p.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
            _handles[p] = handle;
            _issued.Add(TestSimulation.ReliableCommandParticipant(p.LocalPlayerId, ((ReliableCommandHandle)handle).AssignedSeq));
        }

        void Frame()
        {
            _frame++;
            foreach (var p in _ranItsOwn)
            {
                if (_handles.TryGetValue(p, out var handle))
                    handle.Confirm();
            }
            _ranItsOwn.Clear();
            _h.Tick();
            _spectator?.Update();
            AgeTheHostsWallClock();
        }

        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
                Frame();
        }

        EveryRequestAnswered _answers;

        // The host's cooldowns are wall-clock: one frame of the harness ages them by its time.
        void AgeTheHostsWallClock()
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= FrameMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(Host.Engine);
                if (stamp > 0)
                    field.SetValue(Host.Engine, stamp - FrameMs);
            }
            _answers.Frame();
        }

        // What `to` receives from `from` during the first `frames` frames after the event waits, and comes at once at their
        // end. g1 issues a reliable command at each frame after the event that `issues` names.
        void RunHeldUp(TestPeer from, TestPeer to, int frames, Func<int, bool> issues = null, int framesAfter = 500)
        {
            var queue = new List<(int, byte[])>();
            bool releasing = false;
            int fromPeerId = from.Transport.LocalPeerId;
            to.Transport.DropIncoming = (peerId, data) =>
            {
                int f = _frame - EventFrame;
                if (releasing || peerId != fromPeerId || f < 0 || f >= frames)
                    return false;
                queue.Add((peerId, (byte[])data.Clone()));
                return true;
            };
            while (_frame < EventFrame + framesAfter)
            {
                if (_frame + 1 - EventFrame == frames)
                {
                    releasing = true;
                    foreach (var (peerId, data) in queue)
                        ReceiveMessageMethod.Invoke(to.Transport, new object[] { peerId, data });
                    releasing = false;
                    queue.Clear();
                }
                if (issues != null && issues(_frame + 1 - EventFrame))
                    Issue(G1);
                Frame();
            }
        }

        // g1 asks for a full state at each frame `asks` names, counted from the event; one asked for while another is awaited
        // is a retry. The host's cooldown ends at each frame `cooldownEnds` names.
        void RunResyncs(int[] asks, int[] cooldownEnds)
        {
            while (_frame < EventFrame + FramesAfter)
            {
                int at = _frame + 1 - EventFrame;
                if (cooldownEnds.Contains(at))
                    ((Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService)).Clear();
                if (asks.Contains(at))
                {
                    if (AsksForAFullState(G1))
                        ResyncElapsedField.SetValue(G1.Engine, 5000f);
                    else
                        RequestResyncMethod.Invoke(G1.Engine, null);
                }
                Frame();
            }
        }

        // ── What a run comes to ──

        static List<int> ReliablesRun(TestPeer p) => p.Simulation.Participants.Where(x => x >= 10000).OrderBy(x => x).ToList();

        string Outcome() => $"desyncs {_desyncs}, guests' resyncs {_guestResyncs}, issued [{string.Join(",", _issued)}], " +
            string.Join(", ", _all.Select(p => $"p{p.LocalPlayerId} ran [{string.Join(",", ReliablesRun(p))}]")) +
            $", held {string.Join("/", _all.Select(Held))}";

        // Every reliable command issued is in every peer's state once, and the peers' states at the last ticks verified agree.
        void AssertEachRanOnceAndThePeersAgree()
        {
            var expected = _issued.OrderBy(x => x).ToList();
            foreach (var p in _all)
            {
                Assert.AreEqual(expected, ReliablesRun(p), $"the commands p{p.LocalPlayerId} ran — {Outcome()}");
                Assert.AreEqual(0, Held(p), $"commands p{p.LocalPlayerId} still holds — {Outcome()}");
            }
            int upTo = _all.Min(p => p.Engine.LastVerifiedTick);
            Assert.Greater(upTo, Host.Engine.CurrentTick - 40, $"precondition: the peers verify to the end — {Outcome()}");
            for (int t = upTo - EndTicksCompared + 1; t <= upTo; t++)
            {
                foreach (var p in _all)
                    Assert.AreEqual(States(Host)[t], States(p)[t], $"p{p.LocalPlayerId}'s state at tick {t} — {Outcome()}");
            }
        }

        void AssertNoDesyncAndResyncs(int guestResyncs)
        {
            Assert.AreEqual(0, _desyncs, $"desyncs — {Outcome()}");
            Assert.AreEqual(guestResyncs, _guestResyncs, $"the guests' resyncs — {Outcome()}");
        }

        void AssertThePeersRanTheSameCommands()
        {
            int upTo = _all.Min(p => p.Engine.LastVerifiedTick);
            var differing = new List<string>();
            for (int t = EventFrame / 2; t <= upTo; t++)
            {
                foreach (var p in _all)
                {
                    if (_ran[p].TryGetValue(t, out var ran) && _ran[Host].TryGetValue(t, out var hosts) && ran != hosts)
                        differing.Add($"tick {t}: p{p.LocalPlayerId} [{ran}], the host [{hosts}]");
                }
            }
            Assert.IsEmpty(differing.Take(4), $"{differing.Count} ticks run differently");
        }

        // ── The host's handling of one command ──

        static byte[] Bytes(ICommand cmd)
        {
            var data = new byte[cmd.GetSerializedSize()];
            var writer = new SpanWriter(data);
            cmd.Serialize(ref writer);
            return data;
        }

        static CommandMessage Message(TestPeer g, ICommand cmd, int tick, int flags = 0)
        {
            ((CommandBase)cmd).PlayerId = g.LocalPlayerId;
            ((CommandBase)cmd).Tick = tick;
            var data = Bytes(cmd);
            return new CommandMessage { Tick = tick, PlayerId = g.LocalPlayerId, SenderTick = tick, TimingFlags = (byte)flags, CommandData = data, CommandDataLength = data.Length };
        }

        void FromGuest(TestPeer g, ICommand cmd, int tick)
            => HandleCommandMessageMethod.Invoke(Host.NetworkService, new object[] { Message(g, cmd, tick), g.Transport.LocalPeerId });

        // A command of `of`'s that reaches g1 from the host.
        void FromHost(TestPeer of, ICommand cmd, int tick, int flags)
            => HandleCommandMessageMethod.Invoke(G1.NetworkService, new object[] { Message(of, cmd, tick, flags), Host.Transport.LocalPeerId });

        static bool AsksForAFullState(TestPeer p) => ResyncStateField.GetValue(p.Engine).ToString() == "Requested";

        static ICommand Reliable(int sequence) => new InboundProbeReliableCommand { SequenceNumber = sequence };

        // Runs before Reliable's at a tick they share, whatever their sequence numbers.
        static ICommand ReliableOfEarlierType(int sequence) => new EarlierTypeReliableCommand { SequenceNumber = sequence };

        static ICommand Pressed(int seq) => new ColdReconnectContinuousCommand { Seq = seq };

        // A guest's reliable command below the highest tick the host has had from it is refused as forged. A command sent
        // before the ones the host has had, held up on its own, is what the direct calls stand for.
        void ForgetTheNewestCommandTicks() => ((IDictionary)MaxCommandTickField.GetValue(Host.NetworkService)).Clear();

        // The ticks the host holds g1's reliable commands at, with their sequence numbers in order.
        List<(int Tick, List<int> Sequences)> ReliablesOfG1AtTheHost()
            => SystemCommands(Host).Select(k => (k.Key, k.Value.Where(c => c.PlayerId == G1.LocalPlayerId && c is IReliableCommand)
                    .Select(c => ((IReliableCommand)c).SequenceNumber).ToList()))
                .Where(k => k.Item2.Count > 0).OrderBy(k => k.Key).ToList();

        // The commands of g1's that reach a guest from the host, as (tick, whether the host decided them).
        List<(int Tick, bool Decided)> CommandsOfG1Reaching(TestPeer guest)
        {
            var reached = new List<(int, bool)>();
            guest.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is CommandMessage message && message.PlayerId == G1.LocalPlayerId)
                    reached.Add((message.Tick, (message.TimingFlags & HostDecided) != 0));
            };
            return reached;
        }

        // ── Slot commands ──

        // g1's commands reach the host at once after it stood in for g1 at their ticks. The host keeps its own; g1 takes them.
        [TestCase(1, 46)]
        [TestCase(1, 56)]
        [TestCase(4, 46)]
        [TestCase(4, 56)]
        [TestCase(8, 50)]
        [TestCase(8, 56)]
        public void CommandsForTicksTheHostStoodInFor_AreRunTheSameByEveryPeer_WithoutAResync(int link, int heldUp)
        {
            Start(link);
            RunHeldUp(G1, Host, heldUp);

            AssertThePeersRanTheSameCommands();
            AssertEachRanOnceAndThePeersAgree();
            AssertNoDesyncAndResyncs(guestResyncs: 0);
        }

        // The host waits for g1's commands without standing in for it. The first ones reach it past its rollback window, and
        // it keeps the prediction of g1 it ran at their ticks. g1 hears of it past its own window and takes a full state.
        [Test]
        public void CommandsPastTheRollbackWindow_AtTicksTheHostRanOnAPrediction_AreRunTheSameByEveryPeer([Values(1, 4)] int link, [Values(64, 70)] int heldUp)
        {
            Start(link, standsIn: false);
            var toG1 = CommandsOfG1Reaching(G1);
            RunHeldUp(G1, Host, heldUp);

            Assert.Greater(toG1.Count(m => m.Decided), 0, "precondition: the host did not take some");
            Assert.AreEqual(0, Host.NetworkService.RelaySealDropCount, "precondition: none reached a tick the host stood in for");
            AssertThePeersRanTheSameCommands();
            AssertEachRanOnceAndThePeersAgree();
            AssertNoDesyncAndResyncs(guestResyncs: 1);
        }

        // g1 sends commands from one full state and takes a second one, which starts it at a tick it has sent for already.
        // It sends others there, and the host holds the first ones.
        [TestCase(4, -100, true)]
        [TestCase(8, -100, true)]
        [TestCase(8, -60, false)]
        [TestCase(8, -60, true)]
        public void CommandsForTicksTheHostHoldsOthersAt_AfterASecondFullState_AreRunTheSameByEveryPeer(int link, int first, bool asksTwice)
        {
            Start(link);
            RunResyncs(asksTwice ? new[] { first, first + 1, 0, 1 } : new[] { first, first + 1, 0 }, new[] { 0, link + 41 });

            AssertThePeersRanTheSameCommands();
            AssertEachRanOnceAndThePeersAgree();
            Assert.AreEqual(0, _desyncs, Outcome());
        }

        [Test]
        public void TheHostsDecision_GoesToTheGuestThatSentTheCommand_AndTheGuestPlaysOn()
        {
            Start(link: 4);
            var toG1 = CommandsOfG1Reaching(G1);
            var toG2 = CommandsOfG1Reaching(G2);

            RunHeldUp(G1, Host, 56, framesAfter: 80);

            Assert.Greater(toG1.Count(m => m.Decided), 0, "decisions sent to g1");
            Assert.AreEqual(0, toG2.Count(m => m.Decided), "decisions sent to g2");
            int later = Host.Engine.CurrentTick + 10;
            Frames(40);
            Assert.IsInstanceOf<ColdReconnectContinuousCommand>(Buffer(Host).GetCommand(later, G1.LocalPlayerId), "the host's command of g1's at a later tick");
            Assert.AreEqual(_ran[G1][later], _ran[Host][later], "what g1 and the host ran at a later tick");
        }

        [Test]
        public void ACommandTheHostHoldsAlready_IsNotAnswered_AndAnotherIs()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int g1 = G1.LocalPlayerId;
            var toG1 = CommandsOfG1Reaching(G1);
            ICommand SameAsHeld(int tick) => Pressed(((ColdReconnectContinuousCommand)Buffer(Host).GetCommand(tick, g1)).Seq);

            int tick = Host.Engine.CurrentTick - 5;
            FromGuest(G1, SameAsHeld(tick), tick);
            Frames(4);
            Assert.AreEqual(0, toG1.Count, "after the same command");

            tick = Host.Engine.CurrentTick - 5;
            FromGuest(G1, Pressed(7), tick);
            Frames(4);
            Assert.AreEqual(new[] { (tick, true) }, toG1.ToArray(), "after another command");

            tick = Host.Engine.CurrentTick - Window;
            FromGuest(G1, SameAsHeld(tick), tick);
            Frames(4);
            Assert.AreEqual(1, toG1.Count, "after the same command past the window");

            tick = Host.Engine.CurrentTick - Window;
            FromGuest(G1, Pressed(9), tick);
            Frames(4);
            Assert.AreEqual(2, toG1.Count, "after another command past the window");
            Assert.AreEqual((tick, true), toG1[1]);
        }

        [Test]
        public void ACommandForATickTheHostStoodInFor_IsNeitherStoredNorRelayed()
        {
            Start(link: 1);
            RunHeldUp(G1, Host, frames: 400, framesAfter: 60);
            int g1 = G1.LocalPlayerId;
            int tick = Enumerable.Range(EventFrame, Host.Engine.CurrentTick - EventFrame).LastOrDefault(t => Host.Engine.IsCommandSealed(t, g1));
            Assert.Greater(tick, Host.Engine.CurrentTick - Window, "precondition: a tick inside the window that the host sealed when it stood in for g1");
            string held = Describe(Buffer(Host).GetCommand(tick, g1));
            var toG1 = CommandsOfG1Reaching(G1);
            var toG2 = CommandsOfG1Reaching(G2);
            int dropped = Host.NetworkService.RelaySealDropCount;

            FromGuest(G1, Pressed(7), tick);
            G1.Transport.PollEvents();
            G2.Transport.PollEvents();
            Frames(2);

            Assert.AreEqual(1, Host.NetworkService.RelaySealDropCount - dropped);
            Assert.AreEqual(held, Describe(Buffer(Host).GetCommand(tick, g1)), "what the host holds");
            Assert.AreEqual(0, toG2.Count(m => m.Tick == tick), "commands for the tick that reach g2");
            Assert.AreEqual(1, toG1.Count(m => m.Tick == tick && m.Decided), "decisions for the tick that reach g1");
        }

        // A stand-in for g1 as the host sends it to every guest, and a command of g1's own that comes back to it, leave what
        // g1 holds. The host's decision on that slot replaces it.
        [Test]
        public void OnlyTheHostsDecision_ReplacesWhatTheGuestHoldsForItself()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int tick = G1.Engine.CurrentTick - 3;
            int held = ((ColdReconnectContinuousCommand)Buffer(G1).GetCommand(tick, G1.LocalPlayerId)).Seq;
            int HeldNow() => ((ColdReconnectContinuousCommand)Buffer(G1).GetCommand(tick, G1.LocalPlayerId)).Seq;

            FromHost(G1, Pressed(7), tick, 0);
            FromHost(G1, Pressed(7), tick, 1);
            Assert.AreEqual(held, HeldNow());

            FromHost(G1, Pressed(7), tick, 1 | HostDecided);
            Assert.AreEqual(7, HeldNow());
        }

        // A decision g1 has run already changes nothing, also past its rollback window; another one there makes it ask for a
        // full state. At a slot g1 has not filled yet it takes the decision as any other command.
        [Test]
        public void TheHostsDecision_AtASlotTheGuestRanTheSameAt_OrHasNotFilled()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int past = G1.Engine.CurrentTick - Window - 5;
            int ahead = G1.Engine.CurrentTick + 30;
            int held = ((ColdReconnectContinuousCommand)Buffer(G1).GetCommand(past, G1.LocalPlayerId)).Seq;

            FromHost(G1, Pressed(held), past, 1 | HostDecided);
            Assert.IsFalse(AsksForAFullState(G1), "after the one g1 ran");

            Assert.IsFalse(Buffer(G1).HasCommandForTick(ahead, G1.LocalPlayerId), "precondition: a slot g1 has not filled");
            FromHost(G1, Pressed(7), ahead, 1 | HostDecided);
            Assert.AreEqual(7, ((ColdReconnectContinuousCommand)Buffer(G1).GetCommand(ahead, G1.LocalPlayerId))?.Seq);

            FromHost(G1, Pressed(7), past, 1 | HostDecided);
            Assert.IsTrue(AsksForAFullState(G1), "after another one");
        }

        // g1 holds no command at a tick it has discarded the commands of, or has taken a full state past. It ran either one
        // for good.
        [Test]
        public void TheHostsDecision_ForAVerifiedTickTheGuestHoldsNoCommandAt_ChangesNothing([Values] bool fullState)
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int tick = -1;
            bool heldBefore = true, heldAfter = true, rollsBack = true;
            void Take(int at)
            {
                tick = at;
                heldBefore = Buffer(G1).HasCommandForTick(at, G1.LocalPlayerId);
                FromHost(G1, Pressed(7), at, 1 | HostDecided);
                heldAfter = Buffer(G1).HasCommandForTick(at, G1.LocalPlayerId);
                rollsBack = (bool)HasPendingRollbackField.GetValue(G1.Engine);
            }

            if (fullState)
            {
                G1.Engine.OnResyncCompleted += _ => Take(G1.Engine.LastVerifiedTick);
                RequestResyncMethod.Invoke(G1.Engine, null);
                Frames(20);
            }
            else
            {
                Take(G1.Engine.LastVerifiedTick - Window - 20);
            }

            Assert.Greater(tick, 0, "precondition: the decision came");
            Assert.IsFalse(heldBefore, "precondition: g1 holds no command there");
            Assert.IsFalse(heldAfter);
            Assert.IsFalse(rollsBack);
            Assert.IsFalse(AsksForAFullState(G1));
        }

        // ── Reliable commands ──

        // Held up for 36 frames they reach the host before it stands in for g1.
        [Test]
        public void ReliableCommandsForTicksTheHostStoodInFor_RunOnceOnEveryPeer_AndChangeNoVerifiedTick(
            [Values(1, 4)] int link, [Values(36, 46)] int heldUp)
        {
            Start(link);
            RunHeldUp(G1, Host, heldUp, f => f >= 0 && f < heldUp && f % 5 == 0);

            AssertThePeersRanTheSameCommands();
            AssertEachRanOnceAndThePeersAgree();
            AssertNoDesyncAndResyncs(guestResyncs: 0);
            Assert.AreEqual(0, _divergences, "events that changed at a verified tick");
        }

        [Test]
        public void ReliableCommandsPastTheRollbackWindow_RunOnceOnEveryPeer([Values(1, 4, 8)] int link, [Values(60, 75, 100)] int heldUp)
        {
            Start(link);
            RunHeldUp(G1, Host, heldUp, f => f >= 0 && f < heldUp && f % 5 == 0 || f == heldUp + 3 || f == heldUp + 40);

            AssertEachRanOnceAndThePeersAgree();
        }

        // As many as the host moves to one tick, and more: they go on to the ticks after it. The guest stays connected as long
        // as they end within the rollback window of the first.
        [Test]
        public void ReliableCommandsTheHostMoves_KeepTheirOrderAndTheCapOfATick()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int past = Host.Engine.CurrentTick - Window - 10;
            int first = Host.Engine.NextOwnSystemCommandTick;
            int most = ReliableCap * (Window + 1);
            ForgetTheNewestCommandTicks();

            for (int s = 0; s < most; s++)
                FromGuest(G1, Reliable(s), past);

            var at = ReliablesOfG1AtTheHost();
            Assert.IsTrue(G1.Transport.IsConnected, "g1 stays connected");
            Assert.AreEqual(Enumerable.Range(first, Window + 1).ToList(), at.Select(a => a.Tick).ToList(), "the ticks");
            Assert.IsTrue(at.All(a => a.Sequences.Count == ReliableCap), "the cap of a tick");
            Assert.AreEqual(Enumerable.Range(0, most).ToList(), at.SelectMany(a => a.Sequences).ToList(), "the order");

            FromGuest(G1, Reliable(most), past);

            Assert.AreEqual(at.Count, ReliablesOfG1AtTheHost().Count, "the ticks after one more");
            Assert.AreEqual(1, Host.Transport.DisconnectPeerCallCount, "g1 is disconnected");
        }

        // One sent after a command the host moved, for a tick before the one that went to, runs there or later.
        [Test]
        public void AReliableCommandSentAfterAMovedOne_DoesNotRunBeforeIt()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            ForgetTheNewestCommandTicks();

            FromGuest(G1, Reliable(0), Host.Engine.CurrentTick - Window - 10);
            FromGuest(G1, Reliable(1), Host.Engine.CurrentTick);
            int moved = ReliablesOfG1AtTheHost()[0].Tick;
            FromGuest(G1, Reliable(2), moved);
            FromGuest(G1, Reliable(3), moved + 4);

            Assert.Greater(moved, Host.Engine.CurrentTick, "precondition: the first went to a later tick");
            var at = ReliablesOfG1AtTheHost();
            Assert.AreEqual(new[] { moved, moved + 4 }, at.Select(a => a.Tick).ToArray());
            Assert.AreEqual(new[] { 0, 1, 2 }, at[0].Sequences.ToArray());
            Assert.AreEqual(new[] { 3 }, at[1].Sequences.ToArray());
        }

        // One sent for the tick a moved command went to runs there, also when the host's own next command goes to a later
        // tick by then, and at the next tick when that one is full.
        [Test]
        public void AReliableCommandForTheTickAMovedOneWentTo_RunsThere_WhileItHasRoom()
        {
            Start(link: 1, extraDelay: false);
            Host.Engine.ApplyExtraDelay(10, ExtraDelaySource.DynamicPush);
            Frames(80);
            ForgetTheNewestCommandTicks();
            FromGuest(G1, Reliable(0), Host.Engine.CurrentTick - Window - 10);
            int moved = ReliablesOfG1AtTheHost()[0].Tick;
            Frames(3);
            Assert.Greater(Host.Engine.NextOwnSystemCommandTick, moved, "precondition: the host's own go past it by now");

            for (int s = 1; s < ReliableCap; s++)
                FromGuest(G1, Reliable(s), moved);
            Assert.AreEqual(new[] { moved }, ReliablesOfG1AtTheHost().Select(a => a.Tick).ToArray());

            FromGuest(G1, Reliable(ReliableCap), moved);
            var at = ReliablesOfG1AtTheHost();
            Assert.AreEqual(new[] { ReliableCap, 1 }, at.Select(a => a.Sequences.Count).ToArray());
            Assert.Greater(at[1].Tick, moved);
            Assert.IsTrue(G1.Transport.IsConnected, "g1 stays connected");
        }

        // Of two types a tick would run the other way round, they go to one tick after the other.
        [Test]
        public void ReliableCommandsOfDifferentTypesTheHostMoves_RunInTheOrderTheyWereIssued(
            [Values(1, 4)] int link, [Values(55, 80)] int heldUp, [Values(0, 5)] int apart)
        {
            Start(link);
            _spectator = new Spectator(_log);
            var spectatorRan = new List<int>();
            _spectator.Simulation.OnTickCommands = (tick, commands) => spectatorRan.AddRange(SequencesOfG1(commands));
            RunHeldUp(G1, Host, heldUp, f =>
            {
                if (f == 2 + apart)
                {
                    if (apart == 0)
                        Issue(G1);
                    Issue(G1, earlierType: true);
                }
                return apart > 0 && f == 2;
            });

            Assert.AreEqual(2, Host.NetworkService.MovedReliableCount, "precondition: the host moved both");
            foreach (var p in _all)
                Assert.AreEqual(_issued, ReliablesInTheOrderRun(p), $"p{p.LocalPlayerId} — {Outcome()}");
            Assert.AreEqual(new[] { 0, 1 }, spectatorRan.ToArray(), "the spectator");
            AssertEachRanOnceAndThePeersAgree();
        }

        static IEnumerable<int> SequencesOfG1(List<ICommand> commands)
            => commands.OfType<IReliableCommand>().Select(c => c.SequenceNumber);

        static List<int> ReliablesInTheOrderRun(TestPeer p) => p.Simulation.Participants.Where(x => x >= 10000).ToList();

        // One that comes in time after a command the host moved, for the tick that one went to, does not run before it either.
        // Another guest's there does not matter to it.
        [Test]
        public void AReliableCommandThatWouldRunBeforeAMovedOne_GoesToTheNextTick()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            ForgetTheNewestCommandTicks();
            int past = Host.Engine.CurrentTick - Window - 10;
            int first = Host.Engine.NextOwnSystemCommandTick;
            FromGuest(G2, Reliable(0), first);

            FromGuest(G1, ReliableOfEarlierType(0), past);
            FromGuest(G1, Reliable(1), past);
            FromGuest(G1, ReliableOfEarlierType(2), first);
            FromGuest(G1, ReliableOfEarlierType(3), first + 5);

            var at = ReliablesOfG1AtTheHost();
            Assert.AreEqual(new[] { first, first + 1, first + 5 }, at.Select(a => a.Tick).ToArray());
            Assert.AreEqual(new[] { 0, 1 }, at[0].Sequences.ToArray());
            Assert.AreEqual(new[] { 2 }, at[1].Sequences.ToArray());
            Assert.AreEqual(new[] { 3 }, at[2].Sequences.ToArray());
        }

        // Two types in turn take a tick for every two commands. Half the rollback window on, the host goes back to filling the
        // ticks up, so that the guest is not disconnected for them.
        [Test]
        public void ReliableCommandsOfTwoTypesInTurn_KeepTheirOrderForHalfTheRollbackWindow_AndTheGuestStaysConnected()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            ForgetTheNewestCommandTicks();
            int past = Host.Engine.CurrentTick - Window - 10;
            int first = Host.Engine.NextOwnSystemCommandTick;
            int inOrder = Window + 1;
            void Send(int from, int to)
            {
                for (int s = from; s < to; s++)
                    FromGuest(G1, s % 2 == 0 ? Reliable(s) : ReliableOfEarlierType(s), past);
            }

            Send(0, inOrder);
            Assert.AreEqual(Enumerable.Range(0, inOrder).ToList(), HostWouldRunOfG1(), "the first ones");

            Send(inOrder, 240);
            var at = ReliablesOfG1AtTheHost();
            Assert.IsTrue(G1.Transport.IsConnected, "g1 stays connected");
            Assert.AreEqual(240, at.Sum(a => a.Sequences.Count));
            Assert.AreEqual(first + Window / 2 + 2, at[at.Count - 1].Tick, "the last tick");
        }

        // g1's reliable commands the host holds, in the order it runs them in.
        List<int> HostWouldRunOfG1()
            => SystemCommands(Host).OrderBy(k => k.Key).SelectMany(k => k.Value.Where(c => c.PlayerId == G1.LocalPlayerId && c is IReliableCommand)
                .OrderBy(c => c, Comparer<ICommand>.Create(CommandOrdering.Compare)).Select(c => ((IReliableCommand)c).SequenceNumber)).ToList();

        [Test]
        public void ReliableCommandsOfDifferentTypesThatComeInTime_ShareTheirTick()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int tick = Host.Engine.CurrentTick + 3;

            FromGuest(G1, Reliable(0), tick);
            FromGuest(G1, ReliableOfEarlierType(1), tick);

            var at = ReliablesOfG1AtTheHost();
            Assert.AreEqual(new[] { tick }, at.Select(a => a.Tick).ToArray());
            Assert.AreEqual(new[] { 1, 0 }, HostWouldRunOfG1().ToArray(), "a tick runs them by their types");
        }

        // The host's own next command goes to an earlier tick once its extra delay has come down: one it moves then still runs
        // no earlier than the last one it moved.
        [Test]
        public void ACommandMovedAfterTheExtraDelayCameDown_DoesNotRunBeforeTheLastMovedOne()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            ForgetTheNewestCommandTicks();
            int past = Host.Engine.CurrentTick - Window - 10;
            Host.Engine.ApplyExtraDelay(10, ExtraDelaySource.DynamicPush);
            FromGuest(G1, Reliable(0), past);
            int moved = ReliablesOfG1AtTheHost()[0].Tick;
            Host.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
            Assert.Less(Host.Engine.NextOwnSystemCommandTick, moved, "precondition: the host's own go to an earlier tick");

            FromGuest(G1, Reliable(1), past);

            var at = ReliablesOfG1AtTheHost();
            Assert.AreEqual(new[] { moved }, at.Select(a => a.Tick).ToArray());
            Assert.AreEqual(new[] { 0, 1 }, at[0].Sequences.ToArray());
        }

        // The message carries the host's tick, not g1's: g2 does not count it as g1's timing.
        [Test]
        public void AMovedCommand_CastsNoTimingVoteForItsGuest()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            ForgetTheNewestCommandTicks();
            int reached = 0, votes = 0;
            bool taking = false;
            // The vote comes right after the command it comes with.
            G2.NetworkService.OnCommandReceived += c =>
            {
                taking = c is IReliableCommand;
                reached += taking ? 1 : 0;
            };
            G2.NetworkService.OnFrameAdvantageReceived += (playerId, tick, advantage) => votes += taking ? 1 : 0;

            FromGuest(G1, Reliable(0), Host.Engine.CurrentTick - Window - 10);
            Frames(4);

            Assert.AreEqual(1, reached, "precondition: the command reached g2");
            Assert.AreEqual(0, votes);
        }

        // The host can stand in for g1 past the tick its own next command goes to: a command for such a tick runs there, not
        // before it.
        [Test]
        public void AReliableCommandForATickAheadOfTheHostsOwn_DoesNotRunBeforeIt()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int tick = Host.Engine.NextOwnSystemCommandTick + 5;
            Host.Engine.ForceInsertEmptyCommandsRange(G1.LocalPlayerId, tick, tick);
            Assert.IsTrue(Host.Engine.IsCommandSealed(tick, G1.LocalPlayerId), "precondition: the host stood in for g1 there");

            FromGuest(G1, Reliable(0), tick);

            Assert.AreEqual(new[] { tick }, ReliablesOfG1AtTheHost().Select(a => a.Tick).ToArray());
        }

        // The tick the host moved a guest's commands to belongs to the match: it is gone when the host leaves the room.
        [Test]
        public void TheTickACommandWasMovedTo_IsForgottenWithTheRoom()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            ForgetTheNewestCommandTicks();
            FromGuest(G1, Reliable(0), Host.Engine.CurrentTick - Window - 10);
            var moved = (IDictionary)MovedTickField.GetValue(Host.NetworkService);
            Assert.AreEqual(1, moved.Count, "precondition: the host moved one");

            Host.NetworkService.LeaveRoom();

            Assert.AreEqual(0, moved.Count);
        }

        // g1 has discarded its own command by the time the host's tick for it comes: it ran it at a tick it can no longer
        // correct, and takes a full state.
        [Test]
        public void AMovedCommandTheGuestNoLongerHolds_MakesItTakeAFullState()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);

            FromHost(G1, Reliable(0), G1.Engine.CurrentTick + 3, 1 | HostDecided);

            Assert.IsTrue(AsksForAFullState(G1));
        }

        // g1 rolls its command back from the tick it ran it at and runs it at the host's. g2's of the same sequence number
        // stays where it is.
        [Test]
        public void TheGuestThatIssuedAMovedCommand_TakesItBackFromTheTickItRanItAt()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            DropTheReliablesOfG1AtTheHost();
            FromHost(G2, Reliable(0), G1.Engine.CurrentTick + 1, 0);
            Issue(G1);
            Frames(6);
            int of1 = _issued[0], of2 = TestSimulation.ReliableCommandParticipant(G2.LocalPlayerId, 0);
            CollectionAssert.AreEquivalent(new[] { of1, of2 }, ReliablesRun(G1), "precondition: g1 ran both");

            FromHost(G1, Reliable(0), G1.Engine.CurrentTick + 4, 1 | HostDecided);
            Frame();
            Assert.AreEqual(new[] { of2 }, ReliablesRun(G1).ToArray(), "before the tick the host moved it to");

            Frames(6);
            CollectionAssert.AreEquivalent(new[] { of1, of2 }, ReliablesRun(G1), "after it");
            Assert.IsFalse(AsksForAFullState(G1));
        }

        // g1 issued it again for a later tick than the host runs it at.
        [Test]
        public void AMovedCommandForATickBeforeTheGuestsOwn_RunsThere()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            DropTheReliablesOfG1AtTheHost();
            G1.Engine.ApplyExtraDelay(20, ExtraDelaySource.DynamicPush);
            Issue(G1);
            Assert.IsEmpty(ReliablesRun(G1), "precondition: g1 has not run its own");

            FromHost(G1, Reliable(0), G1.Engine.CurrentTick - 3, 1 | HostDecided);
            Frame();
            Assert.AreEqual(_issued.ToArray(), ReliablesRun(G1).ToArray());

            Frames(30);
            Assert.AreEqual(_issued.ToArray(), ReliablesRun(G1).ToArray(), "after the tick g1 issued it for");
        }

        // Past its rollback window it can not.
        [Test]
        public void AMovedCommandTheGuestRanPastItsRollbackWindow_MakesItTakeAFullState()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            DropTheReliablesOfG1AtTheHost();
            Issue(G1);
            Frames(Window + 5);
            Assert.IsTrue(HoldsReliableOf(G1), "precondition: g1 still holds its own");

            FromHost(G1, Reliable(0), G1.Engine.CurrentTick + 4, 1 | HostDecided);

            Assert.IsTrue(AsksForAFullState(G1));
        }

        [Test]
        public void AnotherPlayersReliableCommandPastTheRollbackWindow_MakesTheGuestTakeAFullState()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);

            FromHost(G2, Reliable(0), G1.Engine.CurrentTick - Window, 0);
            Assert.IsFalse(AsksForAFullState(G1), "after one inside the window");

            FromHost(G2, Reliable(1), G1.Engine.CurrentTick - Window - 1, 0);
            Assert.IsTrue(AsksForAFullState(G1), "after one past it");
        }

        // The host has no one to ask for a state.
        [Test]
        public void AnotherCommandPastTheRollbackWindow_MakesTheHostRollBackAsFarAsItCan()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int g1 = G1.LocalPlayerId, past = Host.Engine.CurrentTick - Window - 5;
            Buffer(Host).AddCommandOverwrite(new EmptyCommand(g1, past));

            HandleCommandReceivedMethod.Invoke(Host.Engine, new object[] { new ColdReconnectContinuousCommand { PlayerId = g1, Tick = past, Seq = 7 } });

            Assert.IsTrue((bool)HasPendingRollbackField.GetValue(Host.Engine));
            Assert.IsFalse(AsksForAFullState(Host));
        }

        // ── Reliable commands and a corrective reset ──

        // g1's commands are on their way when the host resets: the reset makes g1 discard them, and the host has not run them.
        // Held up for 30 frames they come for a tick the host could still have rolled back to.
        [TestCase(1, 30, 20, true)]
        [TestCase(1, 55, 40, true)]
        [TestCase(4, 30, 25, true)]
        [TestCase(8, 55, 40, false)]
        [TestCase(8, 80, 60, true)]
        public void AReliableCommandOnItsWayWhenTheHostResets_RunsOnceOnEveryPeer_WithoutAResync(int link, int heldUp, int resetAt, bool extraDelay)
        {
            Start(link, extraDelay);
            int issuedFor = -1, resetTick = -1;
            bool heldByG1 = true;
            RunHeldUp(G1, Host, heldUp, f =>
            {
                if (f == 4)
                    issuedFor = SystemCommands(G1).Single(k => k.Value.Any(c => c.PlayerId == G1.LocalPlayerId)).Key;
                if (f == resetAt)
                {
                    resetTick = Host.CurrentTick;
                    CorrectiveResetMethod.Invoke(Host.Engine, new object[] { resetTick });
                }
                if (f == heldUp)
                    heldByG1 = HoldsReliableOf(G1);
                return f == 2;
            });

            Assert.Less(issuedFor, resetTick, "precondition: the command was for a tick before the reset");
            Assert.IsFalse(heldByG1, "precondition: g1 discarded it with the reset");
            AssertEachRanOnceAndThePeersAgree();
            Assert.AreEqual(0, _guestResyncs, $"the guests' resyncs — {Outcome()}");
        }

        [Test]
        public void AReliableCommandForTheTickOfAReset_RunsThere_AndOneForATickBeforeIt_Later()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            int reset = Host.CurrentTick;
            CorrectiveResetMethod.Invoke(Host.Engine, new object[] { reset });
            Frames(3);
            ForgetTheNewestCommandTicks();

            FromGuest(G1, Reliable(0), reset);
            Assert.AreEqual(new[] { reset }, ReliablesOfG1AtTheHost().Select(a => a.Tick).ToArray());

            FromGuest(G2, Reliable(0), reset - 1);
            Assert.AreEqual(1, Host.NetworkService.MovedReliableCount, "the ones the host moved");
        }

        // The host's tick for it lies behind g1's own: g1 rolls back to it.
        [Test]
        public void ACommandTheResetDiscarded_ThatComesBackForATickTheGuestHasRun_RunsThere()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            DropTheReliablesOfG1AtTheHost();
            Issue(G1);
            Frames(8);
            CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.CurrentTick });
            Frames(14);
            Assert.IsFalse(HoldsReliableOf(G1), "precondition: g1 discarded its own");
            Assert.IsEmpty(ReliablesRun(G1), "precondition: with what it did");

            int tick = G1.Engine.CurrentTick - 8;
            FromHost(G1, Reliable(0), tick, 1 | HostDecided);
            Frame();

            Assert.AreEqual(_issued, ReliablesRun(G1));
            Assert.IsNotEmpty(Reliables(_ran[G1][tick]), "what g1 ran at the host's tick");
            Assert.IsFalse(AsksForAFullState(G1));
        }

        // The reset leaves g1 further behind the host than it can roll back: the host may no longer hold what it ran at g1's
        // ticks, so g1 takes a full state.
        [Test]
        public void ACommandTheResetDiscarded_MakesAGuestFarBehindTheHostTakeAFullState([Values(0, 1)] int past)
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            DropTheReliablesOfG1AtTheHost();
            Issue(G1);
            Frames(8);
            CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.CurrentTick });
            Frames(4);
            Assert.IsFalse(HoldsReliableOf(G1), "precondition: g1 discarded its own");

            FromHost(G1, Reliable(0), G1.Engine.CurrentTick + Window + past, 1 | HostDecided);

            Assert.AreEqual(past > 0, AsksForAFullState(G1));
            Assert.AreEqual(past == 0, HoldsReliableOf(G1), "g1 holds the host's");
        }

        // g1 still held it at the reset, so what it did is in g1's state: the reset does not stand for it.
        [Test]
        public void AMovedCommandTheGuestHeldAtAReset_AndNoLongerHolds_MakesItTakeAFullState()
        {
            Start(link: 1, extraDelay: false);
            Frames(80);
            Issue(G1);
            CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.CurrentTick });
            Frames(3);
            Assert.IsTrue(HoldsReliableOf(G1), "precondition: g1 kept it at the reset");
            Frames(80);
            Assert.IsFalse(HoldsReliableOf(G1), "precondition: g1 no longer holds it");

            FromHost(G1, Reliable(0), G1.Engine.CurrentTick + 3, 1 | HostDecided);

            Assert.IsTrue(AsksForAFullState(G1));
        }

        // The command and the report the host resets on reach it together: the command is stored and has not run yet.
        [Test]
        public void AReliableCommandThatComesRightBeforeTheReportTheHostResetsOn_RunsOnceOnEveryPeer(
            [Values(1, 4)] int link, [Values(25, 35)] int heldUp)
        {
            Start(link);
            RunHeldUp(G1, Host, heldUp, f =>
            {
                if (f == heldUp + link - 1)
                    ReceiveMessageMethod.Invoke(Host.Transport, new object[] { G2.Transport.LocalPeerId, FailureReport(G2) });
                return f == 2;
            });

            Assert.GreaterOrEqual(Host.Engine.LastCorrectiveResetTick, EventFrame + heldUp, "precondition: the host reset");
            Assert.AreEqual(0, Host.NetworkService.MovedReliableCount, "precondition: the command came for a tick before the reset, and first");
            AssertEachRanOnceAndThePeersAgree();
            AssertNoDesyncAndResyncs(guestResyncs: 0);
        }

        static byte[] FailureReport(TestPeer of)
        {
            var report = new ResyncFailureReportMessage { PlayerId = of.LocalPlayerId, Tick = of.CurrentTick, Reason = (byte)ResyncFailureReason.RetryExhausted };
            using (var serialized = new MessageSerializer().SerializePooled(report))
                return serialized.Data.Take(serialized.Length).ToArray();
        }

        // Both belong to the match: its ticks and its sequence numbers start again in the next one.
        [Test]
        public void TheTickOfAReset_AndTheSequenceNumberItLeft_AreForgottenWhenTheEngineStops()
        {
            Start(link: 1, extraDelay: false);
            Issue(G1);
            Frames(80);
            CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.CurrentTick });
            Frames(4);
            Assert.Greater(Host.Engine.LastCorrectiveResetTick, 0, "precondition: the host reset");
            Assert.AreEqual(0, OwnReliableAtResetField.GetValue(G1.Engine), "precondition: g1 keeps the number of its last command");

            Host.Engine.Stop();
            G1.Engine.Stop();

            Assert.AreEqual(-1, Host.Engine.LastCorrectiveResetTick);
            Assert.AreEqual(-1, OwnReliableAtResetField.GetValue(G1.Engine));
        }

        void DropTheReliablesOfG1AtTheHost()
            => Host.Transport.DropIncoming = (peerId, data) => new MessageSerializer().Deserialize(data, data.Length) is CommandMessage message
                && message.PlayerId == G1.LocalPlayerId && BitConverter.ToInt32(message.CommandDataSpan) == new InboundProbeReliableCommand().CommandTypeId;

        static bool HoldsReliableOf(TestPeer p) => SystemCommands(p).Values.Any(l => l.Any(c => c.PlayerId == p.LocalPlayerId && c is IReliableCommand));

        // The host moves a command to the tick one of its own issued then goes to, also while its extra delay comes down.
        [Test]
        public void AMovedCommand_GoesToTheTickOfTheHostsOwn([Values] bool delayCameDown)
        {
            Start(link: 1, extraDelay: false);
            Host.Engine.ApplyExtraDelay(10, ExtraDelaySource.DynamicPush);
            Frames(80);
            if (delayCameDown)
                Host.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
            ForgetTheNewestCommandTicks();

            FromGuest(G1, Reliable(0), Host.Engine.CurrentTick - Window - 10);
            Issue(Host);

            int hosts = SystemCommands(Host).Single(k => k.Value.Any(c => c.PlayerId == Host.LocalPlayerId)).Key;
            Assert.Greater(hosts, Host.Engine.CurrentTick + 10, "precondition: past the extra delay");
            Assert.AreEqual(new[] { hosts }, ReliablesOfG1AtTheHost().Select(a => a.Tick).ToArray());
        }

        // The host counts a moved command as heard from its guest. One for a tick it has not verified yet, moved behind an
        // earlier one, shows a guest it stands in for to be back; a late one does not.
        [Test]
        public void AMovedCommand_IsHeardFromItsGuest()
        {
            Start(link: 1, extraDelay: false);
            RunHeldUp(G1, Host, frames: 400, framesAfter: 60);
            int g1 = G1.LocalPlayerId;
            int[] heard = (int[])LastCommandHeardTickField.GetValue(Host.NetworkService);
            Assert.Less(heard[g1], Host.Engine.CurrentTick - 40, "precondition: the host has not heard from g1 for a while");
            int released = Host.NetworkService.PresumedDropFalsePositiveCount;
            ForgetTheNewestCommandTicks();

            FromGuest(G1, Reliable(0), Host.Engine.CurrentTick - Window - 10);
            Assert.AreEqual(Host.Engine.CurrentTick, heard[g1]);
            Assert.AreEqual(released, Host.NetworkService.PresumedDropFalsePositiveCount, "after a late one");

            FromGuest(G1, Reliable(1), Host.Engine.CurrentTick);
            Assert.AreEqual(2, Host.NetworkService.MovedReliableCount, "precondition: the host moved both");
            Assert.AreEqual(released + 1, Host.NetworkService.PresumedDropFalsePositiveCount, "after one for the current tick");
        }

        // The spectator takes each tick once, when the host has verified it.
        [Test]
        public void ASpectator_RunsAMovedReliableCommandAtTheHostsTick([Values(1, 4)] int link, [Values(46, 60)] int heldUp)
        {
            Start(link);
            _spectator = new Spectator(_log);
            var ran = new Dictionary<int, string>();
            _spectator.Simulation.OnTickCommands = (tick, commands) => ran[tick] = Reliables(Describe(commands));

            RunHeldUp(G1, Host, heldUp, f => f >= 0 && f < heldUp && f % 5 == 0);

            Assert.IsTrue(_spectator.Bootstrapped, "precondition: the spectator started");
            Assert.Greater(Host.NetworkService.MovedReliableCount, 0, "precondition: the host moved commands");
            int upTo = Math.Min(_spectator.Engine.LastVerifiedTick, Host.Engine.LastVerifiedTick);
            Assert.Greater(upTo, Host.Engine.CurrentTick - 40, "precondition: the spectator follows to the end");
            var ticks = Enumerable.Range(EventFrame, upTo - EventFrame + 1).ToList();
            Assert.IsEmpty(ticks.Where(t => ran[t] != Reliables(_ran[Host][t])), "ticks the spectator ran other reliable commands at");
            Assert.AreEqual(_issued.Count, ticks.Sum(t => ran[t] == "" ? 0 : ran[t].Split('/').Length), "the reliable commands the spectator ran");
        }

        static string Reliables(string described) => string.Join("/", described.Split('/').Where(c => c.Contains(":r")));

        // ── A guest that hears nothing for a while ──

        // The commands it missed come for ticks it can no longer roll back to: it takes a full state at once.
        [Test]
        public void AGuestThatHearsNothingForLongerThanTheRollbackWindow_TakesOneFullState_WithoutADesync(
            [Values(1, 4, 8)] int link, [Values(75, 100)] int heldUp)
        {
            Start(link);
            RunHeldUp(Host, G1, heldUp);

            AssertEachRanOnceAndThePeersAgree();
            AssertNoDesyncAndResyncs(guestResyncs: 1);
        }

        [Test]
        public void AGuestThatHearsNothingForLessThanTheRollbackWindow_TakesNoFullState([Values(1, 4)] int link, [Values(10, 30)] int heldUp)
        {
            Start(link);
            RunHeldUp(Host, G1, heldUp);

            AssertEachRanOnceAndThePeersAgree();
            AssertNoDesyncAndResyncs(guestResyncs: 0);
        }

        // ── An answer the guest skips ──

        [Test]
        public void AnAnswerTheGuestSkips_LeavesNoCatchUpOpen([Values(4, 8, 12)] int link)
        {
            Start(link);
            RunResyncs(new[] { 0, 1 }, Array.Empty<int>());

            Assert.IsFalse(G1.Engine.AwaitsResyncAnswer, "precondition: both answers came");
            Assert.AreEqual(1, _guestResyncs, "precondition: g1 skipped the second");
            Assert.AreEqual(0, ((IDictionary)CatchupsField.GetValue(Host.NetworkService)).Count, "catch-ups the host keeps open");
        }

        // The host answers two requests at once when both come within its cooldown, so g1 goes on awaiting an answer that does
        // not come.
        [Test]
        public void AnAnswerTheGuestSkips_LeavesNoCatchUpOpen_WhileItAwaitsOneTheHostDoesNotSend([Values(4, 8, 12)] int link)
        {
            Start(link);
            RunResyncs(new[] { 0, 1, 2 }, Array.Empty<int>());

            Assert.IsTrue(G1.Engine.AwaitsResyncAnswer, "precondition: g1 awaits a third answer");
            Assert.AreEqual(1, _guestResyncs, "precondition: g1 skipped the second");
            Assert.AreEqual(0, ((IDictionary)CatchupsField.GetValue(Host.NetworkService)).Count, "catch-ups the host keeps open");
        }

        // It has gone on with its own commands since the state it took.
        [Test]
        public void AnAnswerTheGuestSkips_TakesNoneOfItsCommands([Values(4, 8, 12)] int link)
        {
            Start(link);
            int answers = 0, skippedAt = -1;
            G1.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is FullStateResponseMessage && ++answers == 2)
                    skippedAt = G1.CurrentTick;
            };
            RunResyncs(new[] { 0, 1 }, Array.Empty<int>());

            Assert.AreEqual(1, _guestResyncs, "precondition: g1 skipped the second");
            Assert.Greater(skippedAt, 0, "precondition: the second came");
            string empty = G1.LocalPlayerId + ":-";
            int upTo = Host.Engine.LastVerifiedTick;
            Assert.IsEmpty(_ran[Host].Where(r => r.Key >= skippedAt && r.Key <= upTo && r.Value.Split('/').Contains(empty)).Select(r => r.Key).OrderBy(t => t),
                "ticks the host ran without g1's command");
        }

        // The host answers three requests; the second and the third answer are held up on their way, so g1 skips them. A
        // marker goes with each, but for one g1 skips while the host has not answered the marker before it: that one ends
        // both catch-ups.
        [Test]
        public void EachAnswerTheGuestSkips_EndsItsCatchUp([Values(4, 8, 12)] int link, [Values(80, 1)] int apart)
        {
            Start(link);
            var (answers, ends) = RunThreeAnswers(link, 80, apart);

            Assert.AreEqual(5, answers, "precondition: the host answered each request, and the two held up came");
            Assert.IsFalse(G1.Engine.AwaitsResyncAnswer, "precondition: all three came");
            Assert.AreEqual(1, _guestResyncs, "precondition: g1 took one");
            Assert.AreEqual(apart == 1 ? 2 : 3, ends, "the ends g1 sent");
            Assert.AreEqual(0, ((IDictionary)CatchupsField.GetValue(Host.NetworkService)).Count, "catch-ups the host keeps open");
        }

        // g1 waits for the host's last stand-in, after the state it took, when it skips the next: the wait ends with the
        // host's answer as it would have.
        [Test]
        public void AnAnswerTheGuestSkips_WhileItWaitsForTheHostsStandIns_LeavesTheWait([Values(6, 8, 12)] int link)
        {
            Start(link);
            int took = -1, waited = -1;
            bool waitsAtTheSkip = false;
            G1.Engine.OnResyncCompleted += _ => took = _frame;
            G1.Engine.OnPreTick += _ =>
            {
                bool waits = (bool)AwaitsStandInEndField.GetValue(G1.NetworkService);
                if (took > 0 && _frame == took + 4)
                    waitsAtTheSkip = waits;
                if (took > 0 && waits)
                    waited = _frame - took;
            };
            RunThreeAnswers(link, 2, 2);

            Assert.AreEqual(1, _guestResyncs, "precondition: g1 took one and skipped the others");
            Assert.IsTrue(waitsAtTheSkip, "precondition: g1 waited when it skipped the second");
            Assert.LessOrEqual(waited, 2 * link + 2, "the frames g1 waited");
        }

        // A full state that comes unasked, before g1 has asked for any, starts no catch-up of g1's.
        [Test]
        public void AFullStateTheGuestDoesNotApply_AsksForNoEnd_BeforeItsFirstResync()
        {
            Start(link: 1);
            var another = AnswerTo(G2);
            int ends = CountEndsOfG1();

            ReceiveMessageMethod.Invoke(G1.Transport, new object[] { Host.Transport.LocalPeerId, another });
            Frames(10);

            Assert.AreEqual(1, _guestResyncs, "precondition: only g2 took one");
            Assert.AreEqual(0, _ends - ends, "the ends g1 sent");
        }

        // The host's answer to that end moves none of g1's own commands.
        [Test]
        public void TheHostsAnswerToTheEndOfASkippedCatchUp_IsNotTaken()
        {
            Start(link: 4);
            var its = AnswerTo(G1);
            Frames(40);
            int ends = CountEndsOfG1();
            ReceiveMessageMethod.Invoke(G1.Transport, new object[] { Host.Transport.LocalPeerId, its });
            for (int f = 0; f < 6 && (int)StandInEndsOutstandingField.GetValue(G1.NetworkService) == 0; f++)
                Frame();
            Assert.AreEqual(1, StandInEndsOutstandingField.GetValue(G1.NetworkService), "precondition: the host's answer is to come");
            Assert.AreEqual(1, _guestResyncs, "precondition: g1 did not take it again");
            var floor = OwnCommandFloorField.GetValue(G1.Engine);

            HandleStandInEndMethod.Invoke(G1.NetworkService, new object[]
                { new CatchupCompleteMessage { PlayerId = G1.LocalPlayerId, FirstOwnTick = G1.Engine.CurrentTick + 20 } });

            Assert.AreEqual(floor, OwnCommandFloorField.GetValue(G1.Engine), "the start of g1's own commands");
            Frames(6);
            Assert.AreEqual(1, _ends - ends, "precondition: g1 sent an end");
        }

        int _ends;

        int CountEndsOfG1()
        {
            _ends = 0;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (peerId == G1.Transport.LocalPeerId && new MessageSerializer().Deserialize(data, length) is CatchupCompleteMessage)
                    _ends++;
            };
            return _ends;
        }

        // The full state the host sends when the guest asks for one, as the guest received it.
        byte[] AnswerTo(TestPeer guest)
        {
            byte[] answer = null;
            guest.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is FullStateResponseMessage)
                    answer = data.Take(length).ToArray();
            };
            RequestResyncMethod.Invoke(guest.Engine, null);
            Frames(12);
            Assert.IsNotNull(answer, "precondition: the host answered");
            return answer;
        }

        // g1 asks for a full state three times and the host answers each. The second answer comes `late` frames late and the
        // third `apart` frames after it. Returns the full states that came to g1, a held up one twice, and the
        // CatchupCompletes that came to the host.
        (int Answers, int Ends) RunThreeAnswers(int link, int late, int apart)
        {
            var heldUp = new List<(int Frame, int PeerId, byte[] Data)>();
            int answers = 0, ends = 0;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (peerId == G1.Transport.LocalPeerId && new MessageSerializer().Deserialize(data, length) is CatchupCompleteMessage)
                    ends++;
            };
            G1.Transport.DropIncoming = (peerId, data) =>
            {
                if (!(new MessageSerializer().Deserialize(data, data.Length) is FullStateResponseMessage message) || message.KindEnum != FullStateKind.Unicast
                    || ++answers == 1 || answers > 3)
                    return false;
                heldUp.Add((_frame + late + (answers - 2) * (apart - 1), peerId, (byte[])data.Clone()));
                return true;
            };
            G1.Engine.OnPreTick += tick =>
            {
                foreach (var (_, peerId, data) in heldUp.Where(m => m.Frame == _frame).ToList())
                    ReceiveMessageMethod.Invoke(G1.Transport, new object[] { peerId, data });
            };
            RunResyncs(new[] { 0, 1, 2 }, Enumerable.Range(link, 6).ToArray());
            return (answers, ends);
        }

        // ── Allocation ──

        // Moving a reliable command, and a guest's replacing its own with the host's, allocate nothing. The list the buffer
        // keeps a tick's reliable commands in grows with them; the rounds measured fill one tick's from half to full, where it
        // does not.
        [Test]
        public void TheMove_AndTheGuestsReplacement_AllocateNothing()
        {
            const int Calls = 8;
            const int Rounds = ReliableCap / Calls;
            Start(link: 1, extraDelay: false);
            Frames(80);
            ForgetTheNewestCommandTicks();
            int past = Host.Engine.CurrentTick - Window - 10;
            var moved = Enumerable.Range(0, ReliableCap).Select(s => Message(G1, Reliable(s), past)).ToArray();
            int own = G1.Engine.CurrentTick - 3;
            var decided = new[] { Message(G1, Pressed(7), own, 1 | HostDecided), Message(G1, Pressed(8), own, 1 | HostDecided) };
            var toHost = (Action<CommandMessage, int>)HandleCommandMessageMethod.CreateDelegate(typeof(Action<CommandMessage, int>), Host.NetworkService);
            var toGuest = (Action<CommandMessage, int>)HandleCommandMessageMethod.CreateDelegate(typeof(Action<CommandMessage, int>), G1.NetworkService);
            int g1Peer = G1.Transport.LocalPeerId, hostPeer = Host.Transport.LocalPeerId;
            foreach (var command in Enumerable.Range(0, ReliableCap).Select(_ => CommandPool.Get<InboundProbeReliableCommand>()).ToList())
                CommandPool.Return(command);

            var peers = new[] { Host, G1 };
            var transports = peers.Select(p => TransportField.GetValue(p.NetworkService)).ToArray();
            var loggers = peers.Select(p => ServiceLoggerField.GetValue(p.NetworkService)).ToArray();
            foreach (var p in peers)
            {
                TransportField.SetValue(p.NetworkService, new FakeTransport());
                ServiceLoggerField.SetValue(p.NetworkService, null);
            }
            try
            {
                int next = 0;
                void Round()
                {
                    for (int i = 0; i < Calls; i++)
                    {
                        toHost(moved[next++], g1Peer);
                        toGuest(decided[i % 2], hostPeer);
                    }
                }
                for (int i = 0; i < Rounds / 2 + 1; i++)
                    Round();
                long bytes = AllocProbe.SmallestWindow(Round, passes: Rounds / 2 - 1);

                Assert.AreEqual(next, Host.NetworkService.MovedReliableCount, "precondition: the host moved each one");
                Assert.AreEqual(8, ((ColdReconnectContinuousCommand)Buffer(G1).GetCommand(own, G1.LocalPlayerId)).Seq, "precondition: g1 took each decision");
                Assert.AreEqual(0, bytes, "bytes");
            }
            finally
            {
                for (int i = 0; i < peers.Length; i++)
                {
                    TransportField.SetValue(peers[i].NetworkService, transports[i]);
                    ServiceLoggerField.SetValue(peers[i].NetworkService, loggers[i]);
                }
            }
        }

        // A peer-to-peer spectator, built as KlothoSession builds one, run once a frame after the peers.
        sealed class Spectator
        {
            readonly TestTransport _transport = new TestTransport();
            readonly SpectatorService _service = new SpectatorService();
            public readonly TestSimulation Simulation = new TestSimulation { UseDeterministicHash = true };
            public KlothoEngine Engine;

            public bool Bootstrapped => Engine != null && (bool)SpectatorBootstrappedField.GetValue(Engine);

            public Spectator(IKLogger logger)
            {
                var factory = new CommandFactory();
                _service.Initialize(_transport, factory, null, logger);
                ISimulationConfig simulationConfig = null;
                _service.OnSimulationConfigReceived += config => simulationConfig = config;
                _service.OnSessionConfigReceived += sessionConfig =>
                {
                    var engine = new KlothoEngine(simulationConfig, sessionConfig);
                    engine.Initialize(Simulation, logger);
                    engine.SetCommandFactory(factory);
                    Engine = engine;
                    _service.SetEngine(engine);
                    _service.OnSpectatorStarted += info => engine.StartSpectator(info);
                    _service.OnConfirmedInputReceived += (tick, command) => engine.ReceiveConfirmedCommand(command);
                    _service.OnTickConfirmed += engine.ConfirmSpectatorTick;
                    _service.OnFullStateReceived += (tick, stateData, _, _) =>
                    {
                        Simulation.RestoreFromFullState(stateData);
                        engine.ResetToTick(tick);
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
    }
}
