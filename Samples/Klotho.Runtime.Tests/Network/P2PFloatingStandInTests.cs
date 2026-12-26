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
    /// A peer-to-peer host stands in for a guest that reconnected within the session, or joined late, at its own current
    /// tick until the guest's catch-up end marker reaches it. The stand-ins it sends after the catch-up batch never reach
    /// the guest, which drops commands of its own player from the network, and a real command of the guest on such a tick
    /// replaces the stand-in on every peer, below the tick they have verified. The guest prefills its own slots up to past
    /// the newest tick at which it holds another player's command, so its first real command lands past the host's
    /// stand-ins: no peer rolls back to a tick it has verified, and no peer reports a desync.
    /// </summary>
    [TestFixture]
    public class P2PFloatingStandInTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const int FramesAfter = 400;
        // SimulationConfig defaults the harness runs with.
        const int InputDelay = 4;
        const int QuorumMissDropTicks = 20;
        // The plan's bounds: the host's verified tick behind its current tick at the end, and the ticks compared at the end.
        const int MostHostLag = 40;
        const int EndTicksCompared = 10;
        // A guest whose loop stops once its own command has reached the host: the frames it stops for, the frames after, and
        // the host's verified tick behind its current tick while it stops.
        const int HeldAfterTheMarkerFrames = 150;
        const int FramesAfterTheHold = 300;
        const int MostHostLagWhileHeld = 60;
        const byte ProxyTimingFlag = 1;
        // A late join: its join delay, and the frames run after the late joiner's hold.
        const int JoinDelayTicks = 10;
        const int LateJoinFrames = 600;
        // How far past its current tick a peer takes the host's stand-ins to run (MaxRollbackTicks + 10), and the margin past
        // another player's newest command a peer prefills to after a catch-up.
        const int StandInLeadCap = 60;
        const int CatchupStandInMargin = 6;
        // Sequence numbers of a command sent far ahead, and of the own commands of a peer that rejoins.
        const int FarSeq = 777777;
        const int OwnSeqBase = 900000;

        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo EstimateStandInEndMethod = typeof(KlothoNetworkService).GetMethod("EstimateStandInEnd", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);

        // Runs kept for the tests that read the same form.
        static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>();
        static readonly Dictionary<string, HeldRun> HeldRuns = new Dictionary<string, HeldRun>();
        static readonly Dictionary<string, FarRun> FarRuns = new Dictionary<string, FarRun>();

        // Information and above: the watchdog's activations and releases.
        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
            public int Count(string substring) => Messages.Count(m => m.Contains(substring));
        }

        InfoLog _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        int _seqBase;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { LastTransportReconnectField, LastResyncResponseTimeField, LastCorrectiveResetMsField,
                         LastResyncFailureReportMsField, SnapshotsField, InputBufferField, SystemCommandsField, LateJoinCatchupsField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(RequestResyncMethod, "a reflected method is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // The extra delay a link measured at the accept gives every peer: its round trip, clamped to half the rollback window.
        static int RoundTripExtraDelay(int link) => Math.Min(2 * link + 2, 25);

        // `peers` (host included), 20 ticks in.
        void Start(int peers)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 120 });
            _h.CreateHost(4);
            for (int i = 1; i < peers; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Messages.Clear();
            _seqBase = 0;
        }

        // Each pre-tick: A and B in turn.
        void SendInputs(TestPeer peer)
        {
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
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

        void AgeTheHostsWallClockCooldowns()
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
        }

        void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!_h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

        static bool IsRealCommandOf(ICommand command, int playerId)
            => command.PlayerId == playerId && (command is ColdReconnectACommand || command is ColdReconnectBCommand);

        // The ticks within the last `count` the peers verified at which they hold different states, or no state.
        static int EndTicksDiffering(List<TestPeer> peers, int count)
        {
            int differing = 0;
            int upTo = peers.Min(p => p.Engine.LastVerifiedTick);
            for (int t = upTo - count; t <= upTo; t++)
            {
                long? first = null;
                bool differ = false;
                foreach (var p in peers)
                {
                    if (!States(p).TryGetValue(t, out long state))
                    {
                        differ = true;
                        break;
                    }
                    if (first == null)
                        first = state;
                    else if (first.Value != state)
                        differ = true;
                }
                if (differ)
                    differing++;
            }
            return differing;
        }

        // ── ① A guest that reconnects within the session ──

        sealed class Run
        {
            public string Form;
            public int Link, Stall, Delay;
            public int Desyncs, RollbacksBelowVerified, EndTicksDiffering;
            public int HostLag;
            public int Activations, Releases;
            public int ServedHostTick = int.MinValue, ApplyFrame = -1, HostTickAtTheApply = int.MinValue;
            public int JoinTick = int.MinValue;
            public int G1CommandsRunAfterTheEvent;
            public int NewestStandInBeforeTheMarker = int.MinValue;
            public int FarTick = int.MinValue;
            public bool FarHeldAtTheCompletion;
            public bool FarHeldAtTheServe;

            public bool Latched => Activations > Releases;

            public override string ToString()
                => $"[{Form}] desync {Desyncs} rollbacks below verified {RollbacksBelowVerified} end ticks differing {EndTicksDiffering} " +
                   $"host lag {HostLag} watchdog activations {Activations} releases {Releases} " +
                   $"served at host tick {ServedHostTick} join tick {JoinTick} applied at frame {ApplyFrame} host tick at the apply {HostTickAtTheApply} " +
                   $"g1 commands run after the event {G1CommandsRunAfterTheEvent} newest stand-in before the marker {NewestStandInBeforeTheMarker} " +
                   $"far tick {FarTick} held at the completion {FarHeldAtTheCompletion} held by the host at the serve {FarHeldAtTheServe}";
        }

        static string FormKey(int peers, int link, string ev, int stall, int hold, bool floor, int farLead, bool farAtTheEvent = false)
            => $"peers {peers} link {link} {ev}{(ev == "reconnect" ? $" hold {hold}" : "")} stall {stall} {(floor ? "floor" : "round trip")}" +
               (farLead > 0 ? $" far {farLead}" : "") + (farAtTheEvent ? " at the event" : "");

        // `peers` (host included), every peer sending inputs, g1 on a link of `link` frames. With a round trip every peer
        // runs at the extra delay of g1's round trip; on the floor no extra delay is pushed. At frame 120 g1 asks for a
        // resync ("resync"), or drops for `hold` frames and comes back within the session ("reconnect"); its loop stops for
        // `stall` frames from the frame the host serves its request. 400 frames follow. Records the host's stand-ins for g1
        // as g2 receives them until g1's catch-up end marker reaches the host. With `farLead`, g2 sends a far command
        // (SendAFarCommand) as the host serves g1's request, and the run notes whether g1 held it as it completed the
        // reconnect. With `farAtTheEvent`, g2 sends no inputs of its own and sends an empty far command at frame 120 instead,
        // which the host holds as it serves g1's request; the run notes whether it did.
        Run RunAForm(int peers, int link, string ev, int stall, int hold = 2, bool floor = false, int farLead = 0, bool farAtTheEvent = false)
        {
            string key = FormKey(peers, link, ev, stall, hold, floor, farLead, farAtTheEvent);
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            Start(peers);
            var run = new Run { Form = key, Link = link, Stall = stall };
            int frame = 0;
            foreach (var peer in _h.AllPeers)
                if (!farAtTheEvent || peer != G2)
                    SendInputs(peer);

            var all = _h.AllPeers.ToList();
            int g1Player = G1.LocalPlayerId;
            bool afterEvent = false;
            var verifiedAtTheFrameEnd = new Dictionary<TestPeer, int>();
            foreach (var peer in all)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                if (p != G1)
                {
                    p.Engine.OnRollbackExecuted += (from, to) =>
                    {
                        if (verifiedAtTheFrameEnd.TryGetValue(p, out int verified) && to <= verified)
                            run.RollbacksBelowVerified++;
                    };
                }
            }
            Host.Simulation.OnTickCommands = (tick, commands) =>
            {
                if (frame <= EventFrame)
                    return;
                foreach (var command in commands)
                {
                    if (IsRealCommandOf(command, g1Player))
                    {
                        run.G1CommandsRunAfterTheEvent++;
                        return;
                    }
                }
            };
            var serializer = new MessageSerializer();
            bool markerAtTheHost = false;
            int hostPeerId = Host.Transport.LocalPeerId;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (afterEvent && peerId == G1.Transport.LocalPeerId && serializer.Deserialize(data, length) is CatchupCompleteMessage)
                    markerAtTheHost = true;
            };
            G2.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (!afterEvent || markerAtTheHost || peerId != hostPeerId)
                    return;
                if (serializer.Deserialize(data, length) is CommandMessage command && command.PlayerId == g1Player
                    && (command.TimingFlags & ProxyTimingFlag) != 0)
                    run.NewestStandInBeforeTheMarker = Math.Max(run.NewestStandInBeforeTheMarker, command.Tick);
            };

            G1.Transport.LinkLatencyFrames = link;
            int extraDelay = floor ? 0 : RoundTripExtraDelay(link);
            run.Delay = InputDelay + extraDelay;
            if (!floor)
            {
                foreach (var peer in all)
                    peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
                // The harness's reconnect accept measures no round trip; a real one gives back the same value.
                G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            }

            int stallLeft = 0;
            bool served = false;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || !afterEvent || peerId != G1.Transport.LocalPeerId)
                    return;
                served = true;
                run.ServedHostTick = Host.Engine.CurrentTick;
                run.JoinTick = run.ServedHostTick + run.Delay;
                stallLeft = stall;
                if (farLead > 0 && !farAtTheEvent)
                    run.FarTick = SendAFarCommand(G2, farLead);
                if (run.FarTick != int.MinValue)
                    run.FarHeldAtTheServe = Host.Engine.HasCommand(run.FarTick, G2.LocalPlayerId);
            };
            G1.Engine.OnResyncCompleted += t => { if (afterEvent && run.ApplyFrame < 0) run.ApplyFrame = frame; };
            // The reconnect completes in the update that took in the full state, after the messages that came with it.
            int reconnectedFrame = -1;
            G1.NetworkService.OnReconnected += () => { if (afterEvent && reconnectedFrame < 0) reconnectedFrame = frame; };
            int g2Player = G2.LocalPlayerId;

            int total = EventFrame + FramesAfter;
            for (frame = 1; frame <= total; frame++)
            {
                if (frame == EventFrame)
                {
                    afterEvent = true;
                    if (farLead > 0 && farAtTheEvent)
                        run.FarTick = SendAFarCommand(G2, farLead, empty: true);
                    if (ev == "resync")
                        RequestResyncMethod.Invoke(G1.Engine, null);
                    else
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                }
                if (ev == "reconnect" && frame == EventFrame + hold)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);

                if (stallLeft > 0)
                {
                    stallLeft--;
                    _h.TickExcept(G1);
                }
                else
                    _h.Tick();
                RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();

                foreach (var p in all)
                    verifiedAtTheFrameEnd[p] = p.Engine.LastVerifiedTick;
                if (run.ApplyFrame == frame)
                    run.HostTickAtTheApply = Host.Engine.CurrentTick;
                if (reconnectedFrame == frame && run.FarTick != int.MinValue)
                    run.FarHeldAtTheCompletion = G1.Engine.HasCommand(run.FarTick, g2Player);
            }

            run.EndTicksDiffering = EndTicksDiffering(all, EndTicksCompared);
            run.HostLag = Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick;
            run.Activations = _log.Count("[PresumedDrop] Activated");
            run.Releases = _log.Count("[PresumedDrop] False positive");

            Runs[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        // No desync, no peer back to a tick it has verified, the same state on every peer at the end, and the host's verified
        // chain keeps up.
        static void AssertOneWriterPerTick(Run run)
        {
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the host and the other guests to a tick they had verified {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.LessOrEqual(run.HostLag, MostHostLag, $"the host's verified tick behind its current tick at the end {run}");
        }

        static void AssertG1RanAgain(Run run)
        {
            Assert.GreaterOrEqual(run.ApplyFrame, 0, $"precondition: g1 applied the state {run}");
            Assert.Greater(run.G1CommandsRunAfterTheEvent, 0, $"precondition: g1's commands ran after the event {run}");
        }

        // The host's stand-ins for g1 reached g1's join tick before g1's marker reached the host: stand-ins g1 never holds,
        // on ticks its own commands start at with no prefill past them.
        static void AssertTheHostStoodInPastTheJoinTick(Run run)
            => Assert.GreaterOrEqual(run.NewestStandInBeforeTheMarker, run.JoinTick, $"precondition: the host stood in for g1 at or past its join tick before g1's marker reached it {run}");

        // ── ② A late joiner held back after its full state ──

        sealed class HeldRun
        {
            public string Form;
            public int FullStateTick, JoinTick, CatchupEndTick = -1;
            public int Desyncs, RollbacksBelowVerified, ResyncRequests, PresumedDrops;
            public int NewestStandInBeforeTheMarker = int.MinValue;
            public int HostLag;

            public override string ToString()
                => $"[{Form}] F {FullStateTick} J {JoinTick} C {CatchupEndTick} desync {Desyncs} rollbacks below verified {RollbacksBelowVerified} " +
                   $"resync {ResyncRequests} presumed {PresumedDrops} host lag {HostLag} newest stand-in before the marker {NewestStandInBeforeTheMarker}";
        }

        static string HeldFormKey(bool tracking, int speed, int hold, int lateLatency)
            => $"tracking {tracking} speed {speed} hold {hold} late latency {lateLatency}";

        static int FindJoinTick(KlothoEngine engine)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue((InputBuffer)InputBufferField.GetValue(engine));
            foreach (var kv in byTick)
            {
                if (kv.Value.Any(c => c is PlayerJoinCommand))
                    return kv.Key;
            }
            return -1;
        }

        static int ParseInt(string s, string key)
        {
            int k = s.IndexOf(key, StringComparison.Ordinal);
            if (k < 0)
                return int.MinValue;
            k += key.Length;
            int e = k;
            while (e < s.Length && (char.IsDigit(s[e]) || s[e] == '-'))
                e++;
            return int.Parse(s.Substring(k, e - k));
        }

        // One frame in which `held` neither pumps its network service nor runs its engine, as a peer whose loop stops.
        void TickWithout(TestPeer held)
        {
            TestTransport.AdvanceFrame();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                    p.NetworkService.Update();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                    p.Engine.Update(0.025f);
        }

        // Host and two guests, every peer sending inputs, the catch-up running `speed` ticks a frame, 20 ticks in. A late
        // joiner (join delay 10) whose loop stops for `hold` frames after its full state, its link carrying its messages
        // `lateLatency` frames late; 600 frames follow. Records the host's stand-ins for the late joiner as g1 receives them
        // until the late joiner's catch-up end marker reaches the host.
        HeldRun RunAHeldLateJoin(bool tracking, int speed, int hold, int lateLatency)
        {
            string key = HeldFormKey(tracking, speed, hold, lateLatency);
            if (HeldRuns.TryGetValue(key, out var cached))
                return cached;

            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = speed, QuorumMissDropTicks = QuorumMissDropTicks });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = JoinDelayTicks });
            if (tracking)
                _h.WithParticipantTracking();
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _seqBase = 0;
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            _log.Messages.Clear();

            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            SendInputs(late);
            int lateId = late.LocalPlayerId;
            int latePeerId = late.Transport.LocalPeerId;
            int hostPeerId = Host.Transport.LocalPeerId;
            var run = new HeldRun { Form = key, FullStateTick = late.Engine.CurrentTick, JoinTick = FindJoinTick(Host.Engine) };
            Assert.Greater(run.JoinTick, run.FullStateTick, "precondition: the host holds the join command, ahead of the full state");

            var peers = new List<TestPeer> { Host, G1, G2, late };
            var resyncsBefore = peers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            var verifiedAtTheFrameEnd = new Dictionary<TestPeer, int>();
            foreach (var peer in peers)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                if (p != late)
                {
                    p.Engine.OnRollbackExecuted += (from, to) =>
                    {
                        if (verifiedAtTheFrameEnd.TryGetValue(p, out int verified) && to <= verified)
                            run.RollbacksBelowVerified++;
                    };
                }
            }
            late.Engine.OnCatchupComplete += () =>
            {
                if (run.CatchupEndTick < 0)
                    run.CatchupEndTick = late.Engine.CurrentTick;
            };
            var serializer = new MessageSerializer();
            bool markerAtTheHost = false;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (peerId == latePeerId && serializer.Deserialize(data, length) is CatchupCompleteMessage)
                    markerAtTheHost = true;
            };
            G1.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (markerAtTheHost || peerId != hostPeerId)
                    return;
                if (serializer.Deserialize(data, length) is CommandMessage command && command.PlayerId == lateId
                    && (command.TimingFlags & ProxyTimingFlag) != 0)
                    run.NewestStandInBeforeTheMarker = Math.Max(run.NewestStandInBeforeTheMarker, command.Tick);
            };
            late.Transport.LinkLatencyFrames = lateLatency;

            void Scan()
            {
                foreach (var message in _log.Messages)
                {
                    if (message.Contains("[PresumedDrop] Activated quorum-miss watchdog") && ParseInt(message, "playerId=") == lateId)
                        run.PresumedDrops++;
                }
                _log.Messages.Clear();
            }
            void NoteTheFrameEnd()
            {
                AgeTheHostsWallClockCooldowns();
                Scan();
                foreach (var p in peers)
                    verifiedAtTheFrameEnd[p] = p.Engine.LastVerifiedTick;
            }

            for (int i = 1; i <= hold; i++)
            {
                TickWithout(late);
                NoteTheFrameEnd();
            }
            for (int frame = 1; frame <= LateJoinFrames; frame++)
            {
                _h.Tick();
                NoteTheFrameEnd();
            }

            run.ResyncRequests = peers.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]);
            run.HostLag = Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick;

            HeldRuns[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        // ── ① In-session reconnects ──

        static IEnumerable<TestCaseData> LongHoldUps()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 12, 15 })
                    foreach (int hold in new[] { 2, 10 })
                        yield return new TestCaseData(peers, link, hold);
        }

        // T1 — g1 held up for 40 frames before it applies the full state of its reconnect, on a link whose round trip its
        // extra delay covers: its first real command lands past the host's stand-ins.
        [TestCaseSource(nameof(LongHoldUps))]
        public void AReconnectHeldUpOnALateLink_LeavesNoDesync(int peers, int link, int hold)
        {
            var run = RunAForm(peers, link, "reconnect", 40, hold);
            AssertG1RanAgain(run);
            AssertTheHostStoodInPastTheJoinTick(run);
            AssertOneWriterPerTick(run);
        }

        static IEnumerable<TestCaseData> ShortHoldUps()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 8, 12, 15 })
                    foreach (int stall in new[] { 0, 10, 20 })
                        yield return new TestCaseData(peers, link, stall);
        }

        // T2 — g1 held up for up to 20 frames on a late link: no peer runs a tick on the host's stand-in for g1 and then
        // on g1's command. A hold-up of 20 frames keeps the host standing in past g1's join tick; the shorter ones are
        // regression forms with no precondition.
        [TestCaseSource(nameof(ShortHoldUps))]
        public void AReconnectBrieflyHeldUpOnALateLink_RollsNoPeerBackToAVerifiedTick(int peers, int link, int stall)
        {
            var run = RunAForm(peers, link, "reconnect", stall);
            AssertG1RanAgain(run);
            if (stall >= 20)
                AssertTheHostStoodInPastTheJoinTick(run);
            AssertOneWriterPerTick(run);
        }

        static IEnumerable<TestCaseData> FloorReconnects()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 1, 4, 8, 12, 15 })
                    foreach (int stall in new[] { 0, 10, 20, 40 })
                        yield return new TestCaseData(peers, link, stall);
        }

        // T4 — no extra delay pushed, as before a round trip is measured: g1's own commands start after the last tick the
        // host stood in for it, which the host tells it. The stand-ins in flight span g1's round trip and its hold-up; past
        // InputDelay they reach its join tick.
        [TestCaseSource(nameof(FloorReconnects))]
        public void AReconnectOnTheFloor_LeavesNoDesync(int peers, int link, int stall)
        {
            var run = RunAForm(peers, link, "reconnect", stall, floor: true);
            AssertG1RanAgain(run);
            if (2 * link + 1 + stall > InputDelay)
                AssertTheHostStoodInPastTheJoinTick(run);
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the host and the other guests to a tick they had verified {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        static IEnumerable<TestCaseData> LinksPastTheExtraDelayCap()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 20, 25 })
                    foreach (int stall in new[] { 0, 10, 20, 40 })
                        foreach (int hold in new[] { 2, 10 })
                            yield return new TestCaseData(peers, link, stall, hold);
        }

        // T12 — a link whose round trip the extra delay no longer covers: the match ends with the same state on every peer,
        // and the watchdog holds no player dropped.
        [TestCaseSource(nameof(LinksPastTheExtraDelayCap))]
        public void AReconnectOnALinkPastTheExtraDelayCap_EndsWithTheSameState(int peers, int link, int stall, int hold)
        {
            var run = RunAForm(peers, link, "reconnect", stall, hold);
            AssertG1RanAgain(run);
            AssertTheHostStoodInPastTheJoinTick(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the host and the other guests to a tick they had verified {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.IsFalse(run.Latched, $"the watchdog holds a player dropped at the end {run}");
        }

        static IEnumerable<TestCaseData> BriefHoldUps()
        {
            foreach (int peers in new[] { 3, 4 })
                foreach (int link in new[] { 1, 4 })
                    foreach (int stall in new[] { 0, 10 })
                    {
                        yield return new TestCaseData(peers, link, "reconnect", stall, false);
                        yield return new TestCaseData(peers, link, "reconnect", stall, true);
                        yield return new TestCaseData(peers, link, "resync", stall, false);
                    }
        }

        // T5 — a reconnect or a resync barely held up: no desync, and the host's verified chain keeps up.
        [TestCaseSource(nameof(BriefHoldUps))]
        public void AReconnectOrResyncBarelyHeldUp_LeavesNoDesync_AndTheHostKeepsVerifying(int peers, int link, string ev, int stall, bool floor)
        {
            var run = RunAForm(peers, link, ev, stall, floor: floor);
            AssertG1RanAgain(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
            Assert.LessOrEqual(run.HostLag, MostHostLag, $"the host's verified tick behind its current tick at the end {run}");
        }

        // T6 — held up for 60 frames, where the estimate lies past the lead the guest takes: its commands start as before.
        [Test]
        public void AReconnectHeldUpNearTheRollbackWindow_LeavesNoDesync([Values(3, 4)] int peers, [Values(1, 4, 8, 12, 15)] int link)
        {
            var run = RunAForm(peers, link, "reconnect", 60);
            AssertG1RanAgain(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        // ── ② Late joins ──

        static IEnumerable<TestCaseData> HeldLateJoins()
        {
            foreach (bool tracking in new[] { false, true })
                foreach (int hold in new[] { 10, 20, 40, 60, 70 })
                    yield return new TestCaseData(tracking, 5, hold, 3);
            foreach (var (speed, hold, lateLatency) in new[] { (1, 9, 3), (1, 20, 3), (2, 9, 0), (2, 9, 3), (2, 20, 3), (2, 40, 3), (3, 9, 3), (3, 20, 3), (3, 40, 3) })
                yield return new TestCaseData(false, speed, hold, lateLatency);
            foreach (int lateLatency in new[] { 12, 15 })
                yield return new TestCaseData(false, 5, 0, lateLatency);
        }

        // T3 — a late joiner held back after its full state: its first real command lands past the host's stand-ins. On a
        // late link the host stood in for it at or past the end of its catch-up before its marker arrived.
        [TestCaseSource(nameof(HeldLateJoins))]
        public void ALateJoinersFirstOwnCommand_RollsNoPeerBackToAVerifiedTick(bool tracking, int speed, int hold, int lateLatency)
        {
            var run = RunAHeldLateJoin(tracking, speed, hold, lateLatency);
            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"precondition: the late joiner's catch-up ended {run}");
            if (lateLatency > 0)
                Assert.GreaterOrEqual(run.NewestStandInBeforeTheMarker, run.CatchupEndTick, $"precondition: the host stood in for the late joiner at or past the end of its catch-up before its marker arrived {run}");
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the host and the other guests to a tick they had verified {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.AreEqual(0, run.PresumedDrops, $"the quorum-miss watchdog took the late joiner for dropped {run}");
        }

        // ── ③ Another player's command far ahead ──

        // `from` sends, past its engine, one command `lead` ticks past the tick an honest one of its lands at (its current
        // tick + InputDelay + extra delay); with `empty`, an empty command, as `from` sends at every tick with no input.
        // Returns the command's tick.
        static int SendAFarCommand(TestPeer from, int lead, bool empty = false)
        {
            CommandBase command;
            if (empty)
                command = CommandPool.Get<EmptyCommand>();
            else
            {
                var a = CommandPool.Get<ColdReconnectACommand>();
                a.Seq = FarSeq;
                command = a;
            }
            command.PlayerId = from.LocalPlayerId;
            command.Tick = from.Engine.CurrentTick + from.Engine.InputDelay + from.Engine.RecommendedExtraDelay + lead;
            int tick = command.Tick;
            from.NetworkService.SendCommand(command);
            return tick;
        }

        // A late join or a cold reconnect with or without another player's far command.
        sealed class FarRun
        {
            public string Form;
            public int FarTick = int.MinValue, CatchupEndTick = -1;
            public bool FarHeldAtTheCatchupEnd;
            public bool FarHeldByTheHostAtTheJoin;
            // The tick the rejoining peer's first command after its catch-up aims at (its current tick + InputDelay + extra
            // delay), and the tick the host runs it at.
            public int FirstOwnTarget = int.MinValue, FirstOwnTick = int.MinValue;
            public int Desyncs, RollbacksBelowVerified, ResyncRequests, EndTicksDiffering;

            public int Lateness => FirstOwnTick == int.MinValue || FirstOwnTarget == int.MinValue ? int.MinValue : FirstOwnTick - FirstOwnTarget;

            public override string ToString()
                => $"[{Form}] far tick {FarTick} catch-up end {CatchupEndTick} far held at the catch-up end {FarHeldAtTheCatchupEnd} " +
                   $"first own command aimed at {FirstOwnTarget} run at {FirstOwnTick} lateness {Lateness} desync {Desyncs} " +
                   $"rollbacks below verified {RollbacksBelowVerified} resync {ResyncRequests} end ticks differing {EndTicksDiffering} " +
                   $"far held by the host at the join {FarHeldByTheHostAtTheJoin}";
        }

        // Every pre-tick of `peer` one command numbered from OwnSeqBase. The first one its engine takes after its catch-up
        // ends — none while it awaits the end of the host's stand-ins — is noted with the tick it aims at, and the host notes the tick it runs it at.
        void SendOwnInputsAndNoteTheFirst(TestPeer peer, FarRun run)
        {
            int n = 0;
            int firstSeq = -1;
            int playerId = peer.LocalPlayerId;
            peer.Engine.OnPreTick += tick =>
            {
                var command = CommandPool.Get<ColdReconnectACommand>();
                command.Seq = OwnSeqBase + n++;
                int seq = command.Seq;
                int target = peer.Engine.CurrentTick + peer.Engine.InputDelay + peer.Engine.RecommendedExtraDelay;
                peer.Engine.InputCommand(command);
                if (run.CatchupEndTick >= 0 && firstSeq < 0 && command.Tick != 0)
                {
                    firstSeq = seq;
                    run.FirstOwnTarget = target;
                }
            };
            Host.Simulation.OnTickCommands = (tick, commands) =>
            {
                if (firstSeq < 0 || run.FirstOwnTick != int.MinValue)
                    return;
                foreach (var command in commands)
                {
                    if (command.PlayerId == playerId && command is ColdReconnectACommand a && a.Seq == firstSeq)
                    {
                        run.FirstOwnTick = tick;
                        return;
                    }
                }
            };
        }

        // Counts `p`'s desyncs and, unless it is the peer that rejoins, its rollbacks to a tick it had verified at the end of
        // the frame before.
        static void Watch(TestPeer p, FarRun run, Dictionary<TestPeer, int> verifiedAtTheFrameEnd, bool countRollbacks)
        {
            p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
            p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
            p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            if (countRollbacks)
            {
                p.Engine.OnRollbackExecuted += (from, to) =>
                {
                    if (verifiedAtTheFrameEnd.TryGetValue(p, out int verified) && to <= verified)
                        run.RollbacksBelowVerified++;
                };
            }
        }

        // Notes the catch-up end of `peer`, and whether it held `farPlayer`'s far command there.
        static void NoteTheCatchupEnd(TestPeer peer, FarRun run, int farPlayer)
        {
            peer.Engine.OnCatchupComplete += () =>
            {
                if (run.CatchupEndTick >= 0)
                    return;
                run.CatchupEndTick = peer.Engine.CurrentTick;
                run.FarHeldAtTheCatchupEnd = run.FarTick != int.MinValue && peer.Engine.HasCommand(run.FarTick, farPlayer);
            };
        }

        // Host and two guests, every peer sending inputs, the catch-up running 5 ticks a frame, 20 ticks in. A late joiner
        // (join delay 10, link 3) whose loop stops for `hold` frames after its full state; in its first held frame g1 sends
        // a far command `lead` ticks ahead (none for 0). 600 frames follow. With `farFramesBefore`, g1 sends the far command
        // that many frames before the late joiner connects instead, and the host holds it as it registers the catch-up.
        FarRun RunALateJoinPastAFarCommand(int hold, int lead, int farFramesBefore = 0)
        {
            string key = $"late join hold {hold} far {lead}" + (farFramesBefore > 0 ? $" {farFramesBefore} frames before" : "");
            if (FarRuns.TryGetValue(key, out var cached))
                return cached;

            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = QuorumMissDropTicks });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = JoinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _seqBase = 0;
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            _log.Messages.Clear();
            int farTickBefore = int.MinValue;
            for (int i = farFramesBefore; i >= 1; i--)
            {
                if (i == farFramesBefore && lead > 0)
                    farTickBefore = SendAFarCommand(G1, lead);
                _h.Tick();
            }

            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            var run = new FarRun { Form = key, FarTick = farTickBefore };
            if (farTickBefore != int.MinValue)
                run.FarHeldByTheHostAtTheJoin = Host.Engine.HasCommand(farTickBefore, G1.LocalPlayerId);
            SendOwnInputsAndNoteTheFirst(late, run);
            NoteTheCatchupEnd(late, run, G1.LocalPlayerId);
            var peers = new List<TestPeer> { Host, G1, G2, late };
            var resyncsBefore = peers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            var verifiedAtTheFrameEnd = new Dictionary<TestPeer, int>();
            foreach (var p in peers)
                Watch(p, run, verifiedAtTheFrameEnd, p != late);
            late.Transport.LinkLatencyFrames = 3;

            void NoteTheFrameEnd()
            {
                AgeTheHostsWallClockCooldowns();
                foreach (var p in peers)
                    verifiedAtTheFrameEnd[p] = p.Engine.LastVerifiedTick;
            }
            for (int i = 1; i <= hold; i++)
            {
                if (i == 1 && lead > 0 && farFramesBefore == 0)
                    run.FarTick = SendAFarCommand(G1, lead);
                TickWithout(late);
                NoteTheFrameEnd();
            }
            for (int frame = 1; frame <= LateJoinFrames; frame++)
            {
                _h.Tick();
                NoteTheFrameEnd();
            }

            run.ResyncRequests = peers.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]);
            run.EndTicksDiffering = EndTicksDiffering(peers, EndTicksCompared);

            FarRuns[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        // Three peers, every peer sending inputs. g1 drops at frame 40 and comes back `hold` frames later as a restarted app,
        // whose loop stops for its first 20 frames; in the second of them g2 sends a far command `lead` ticks ahead (none for
        // 0). The run ends at frame 440.
        FarRun RunAColdReconnectPastAFarCommand(int hold, int lead)
        {
            string key = $"cold reconnect hold {hold} far {lead}";
            if (FarRuns.TryGetValue(key, out var cached))
                return cached;

            Start(3);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            var run = new FarRun { Form = key };
            var old = G1;
            var g2 = G2;
            var resyncsBefore = _h.AllPeers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            var verifiedAtTheFrameEnd = new Dictionary<TestPeer, int>();
            foreach (var p in _h.AllPeers)
                Watch(p, run, verifiedAtTheFrameEnd, p != old);

            const int dropFrame = 40, heldFrames = 20, frames = 440;
            int reconnectFrame = dropFrame + hold;
            TestPeer restarted = null;
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == dropFrame)
                    old.Transport.Disconnect();
                if (frame == reconnectFrame)
                {
                    restarted = _h.ColdReconnectGuest(old, new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                    resyncsBefore[restarted] = restarted.Engine.ResyncRequestTotalCount;
                    Watch(restarted, run, verifiedAtTheFrameEnd, false);
                    NoteTheCatchupEnd(restarted, run, g2.LocalPlayerId);
                    SendOwnInputsAndNoteTheFirst(restarted, run);
                }
                if (frame == reconnectFrame + 1 && lead > 0)
                    run.FarTick = SendAFarCommand(g2, lead);
                if (restarted != null && frame < reconnectFrame + heldFrames)
                    _h.TickExcept(restarted);
                else
                    _h.Tick();
                AgeTheHostsWallClockCooldowns();
                foreach (var p in _h.AllPeers)
                    verifiedAtTheFrameEnd[p] = p.Engine.LastVerifiedTick;
            }

            var peers = _h.AllPeers.ToList();
            run.ResyncRequests = peers.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]);
            run.EndTicksDiffering = EndTicksDiffering(peers, EndTicksCompared);

            FarRuns[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        static void AssertTheCatchupEndedPastTheFarCommand(FarRun run)
        {
            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"precondition: the catch-up ended {run}");
            Assert.IsTrue(run.FarHeldAtTheCatchupEnd, $"precondition: the rejoining peer held the far command at its catch-up end {run}");
            Assert.AreNotEqual(int.MinValue, run.Lateness, $"precondition: the host ran the first own command after the catch-up {run}");
        }

        static void AssertNoPeerBackToAVerifiedTick(FarRun run)
        {
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the other peers to a tick they had verified {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        // A far command past the bound: the rejoining peer takes its own inputs as soon as with no far command.
        static void AssertAsLateAsWithNone(FarRun run, FarRun none)
        {
            Assert.GreaterOrEqual(none.CatchupEndTick, 0, $"precondition: the catch-up ended with no far command {none}");
            Assert.AreNotEqual(int.MinValue, none.Lateness, $"precondition: the host ran the first own command with no far command {none}");
            AssertTheCatchupEndedPastTheFarCommand(run);
            Assert.Greater(run.FarTick - run.CatchupEndTick, StandInLeadCap - CatchupStandInMargin,
                $"precondition: the far command lies past the bound at the catch-up end {run}");
            Assert.AreEqual(none.Lateness, run.Lateness, $"ticks the first own command lands past its aim, against {none.Lateness} with no far command {run}");
            AssertNoPeerBackToAVerifiedTick(run);
        }

        static IEnumerable<TestCaseData> LateJoinsPastAFarCommand()
        {
            foreach (int lead in new[] { 60, 100, 200, 300 })
                yield return new TestCaseData(9, lead);
            foreach (int hold in new[] { 20, 40 })
                foreach (int lead in new[] { 100, 200, 300 })
                    yield return new TestCaseData(hold, lead);
        }

        // A late joiner that holds a command of g1's past the bound at the end of its catch-up takes its own inputs as soon as
        // with no such command.
        [TestCaseSource(nameof(LateJoinsPastAFarCommand))]
        public void ALateJoinerHoldingAFarCommand_TakesItsInputsAsSoonAsWithNone(int hold, int lead)
            => AssertAsLateAsWithNone(RunALateJoinPastAFarCommand(hold, lead), RunALateJoinPastAFarCommand(hold, 0));

        // A restarted app that holds a command of g2's past the bound at the end of its catch-up takes its own inputs as soon
        // as with no such command.
        [Test]
        public void AColdReconnectHoldingAFarCommand_TakesItsInputsAsSoonAsWithNone([Values(10, 40)] int hold, [Values(100, 300)] int lead)
            => AssertAsLateAsWithNone(RunAColdReconnectPastAFarCommand(hold, lead), RunAColdReconnectPastAFarCommand(hold, 0));

        static IEnumerable<TestCaseData> FarCommandsWithinTheBound()
        {
            yield return new TestCaseData("late join", 20);
            yield return new TestCaseData("late join", 40);
            yield return new TestCaseData("cold reconnect", 10);
            yield return new TestCaseData("cold reconnect", 40);
        }

        // A far command within the bound still counts: the prefill reaches past it, and the first own command lands after it.
        [TestCaseSource(nameof(FarCommandsWithinTheBound))]
        public void AFarCommandWithinTheBound_StillPushesTheFirstOwnCommandPastIt(string form, int hold)
        {
            var run = form == "late join" ? RunALateJoinPastAFarCommand(hold, 60) : RunAColdReconnectPastAFarCommand(hold, 60);
            AssertTheCatchupEndedPastTheFarCommand(run);
            Assert.LessOrEqual(run.FarTick - run.CatchupEndTick, StandInLeadCap - CatchupStandInMargin,
                $"precondition: the far command lies within the bound at the catch-up end {run}");
            Assert.Greater(run.FirstOwnTick, run.FarTick, $"the first own command lands past the far command {run}");
            Assert.AreEqual(0, run.RollbacksBelowVerified, $"rollbacks of the other peers to a tick they had verified {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // A late join with no far command.
        [Test]
        public void ALateJoinWithNoFarCommand_RollsNoPeerBackToAVerifiedTick([Values(9, 20, 40)] int hold)
        {
            var run = RunALateJoinPastAFarCommand(hold, 0);
            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"precondition: the catch-up ended {run}");
            AssertNoPeerBackToAVerifiedTick(run);
        }

        // g2 sends a far command as the host serves g1's reconnect, and g1 is held up after it: g1 prefills past the host's
        // stand-ins all the same.
        [Test]
        public void AReconnectHeldUpWithAFarCommand_RollsNoPeerBackToAVerifiedTick([Values(8, 12, 15)] int link, [Values(20, 40)] int stall,
            [Values(100, 300)] int lead)
        {
            var run = RunAForm(3, link, "reconnect", stall, farLead: lead);
            AssertG1RanAgain(run);
            Assert.IsTrue(run.FarHeldAtTheCompletion, $"precondition: g1 held g2's far command as it completed the reconnect {run}");
            AssertOneWriterPerTick(run);
        }

        // A reconnect with no far command.
        [Test]
        public void AReconnectWithNoFarCommand_RollsNoPeerBackToAVerifiedTick([Values(4, 8, 12, 15)] int link, [Values(0, 20, 40)] int stall)
        {
            var run = RunAForm(3, link, "reconnect", stall);
            AssertG1RanAgain(run);
            AssertOneWriterPerTick(run);
        }

        // g2 sends an empty far command, as it sends at every tick, as g1 drops, so the host holds it as it serves g1's
        // reconnect and g1's catch-up reaches it: the host stands in for g1 only until g1's own command reaches it.
        [Test]
        public void AReconnectPastAFarCommandTheHostHolds_RollsNoPeerBackToAVerifiedTick([Values(8, 12, 15)] int link, [Values(20, 40)] int stall,
            [Values(100, 300)] int lead)
        {
            var run = RunAForm(3, link, "reconnect", stall, farLead: lead, farAtTheEvent: true);
            AssertG1RanAgain(run);
            Assert.IsTrue(run.FarHeldAtTheServe, $"precondition: the host held g2's far command as it served g1 {run}");
            AssertOneWriterPerTick(run);
        }

        // g1 sends a far command 3 frames before a late joiner connects, so the host holds it as it registers the catch-up
        // and the catch-up reaches it: the host stands in for the late joiner only until its own command reaches it.
        [Test]
        public void ALateJoinPastAFarCommandTheHostHolds_RollsNoPeerBackToAVerifiedTick([Values(100, 300)] int lead)
        {
            var run = RunALateJoinPastAFarCommand(9, lead, farFramesBefore: 3);
            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"precondition: the catch-up ended {run}");
            Assert.IsTrue(run.FarHeldByTheHostAtTheJoin, $"precondition: the host held the far command as it registered the catch-up {run}");
            AssertNoPeerBackToAVerifiedTick(run);
        }

        // A guest whose loop stops once its own command has reached the host past its catch-up end marker.
        sealed class HeldAfterTheMarkerRun
        {
            public string Form;
            public int FarTick = int.MinValue, FirstOwnTick = int.MinValue, JoinTick = int.MinValue, CatchupEndTick = int.MinValue;
            public bool HeardAtTheHold, OpenAtTheHold;
            public int MostHostLagInTheHold, ActivationsInTheHold, EndTicksDiffering;

            public override string ToString()
                => $"[{Form}] far tick {FarTick} first own tick {FirstOwnTick} join tick {JoinTick} catch-up end {CatchupEndTick} " +
                   $"own command heard at the hold {HeardAtTheHold} catch-up open at the hold {OpenAtTheHold} " +
                   $"most host lag in the hold {MostHostLagInTheHold} watchdog activations in the hold {ActivationsInTheHold} " +
                   $"end ticks differing {EndTicksDiffering}";
        }

        static LateJoinCatchupInfo CatchupOf(TestPeer host, int playerId)
        {
            foreach (var entry in ((Dictionary<int, LateJoinCatchupInfo>)LateJoinCatchupsField.GetValue(host.NetworkService)).Values)
                if (entry.PlayerId == playerId)
                    return entry;
            return null;
        }

        int ActivationsFor(int playerId)
            => _log.Messages.Count(m => m.Contains("[PresumedDrop] Activated") && ParseInt(m, "playerId=") == playerId);

        // Host and two guests; the host and g1 send inputs, g2 none. At frame 120 g1 drops and comes back within the session
        // ("reconnect", on a link of `link` frames, every peer at the extra delay of its round trip), or does so and asks for
        // a resync 5 frames after its marker reached the host ("reconnect and resync"); or g1 drops at frame 110 and comes
        // back at frame 120 as a restarted app on a link of `link` frames ("cold reconnect"). g2 sends an empty command `lead`
        // ticks ahead at frame 120 (117 for a cold reconnect), which the host holds as it serves g1. `wait` frames after g1's
        // marker — the resync's, after a resync — reached the host, g1's loop stops for 150 frames; 300 frames follow.
        HeldAfterTheMarkerRun RunAGuestHeldAfterItsMarker(string form, int link, int lead, int wait)
        {
            bool cold = form == "cold reconnect", resync = form == "reconnect and resync";
            Start(3);
            var run = new HeldAfterTheMarkerRun { Form = $"{form} link {link} far {lead} wait {wait}" };
            SendInputs(Host);
            SendInputs(G1);
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            int g1Player = G1.LocalPlayerId;
            if (!cold)
            {
                G1.Transport.LinkLatencyFrames = link;
                int extraDelay = RoundTripExtraDelay(link);
                foreach (var peer in _h.AllPeers)
                    peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
                // The harness's reconnect accept measures no round trip; a real one gives back the same value.
                G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            }

            var old = G1;
            TestPeer target = cold ? null : G1;
            LateJoinCatchupInfo firstEntry = null;
            int markerFrame = -1, resyncFrame = -1, holdStart = int.MaxValue, activationsAtTheHold = 0;
            // A command of g1's own reached the host after its marker.
            bool heardAfterTheMarker = false;
            var commandFactory = new CommandFactory();
            var serializer = new MessageSerializer();
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (markerFrame < 0 || heardAfterTheMarker || !(serializer.Deserialize(data, length) is CommandMessage command) || command.PlayerId != g1Player)
                    return;
                var reader = new SpanReader(command.CommandDataSpan);
                heardAfterTheMarker = !(commandFactory.DeserializeCommandRaw(ref reader) is EmptyCommand);
            };
            int frames = EventFrame + FramesAfter + HeldAfterTheMarkerFrames + FramesAfterTheHold;
            for (int frame = 1; frame <= frames; frame++)
            {
                if (cold)
                {
                    if (frame == EventFrame - 10)
                        old.Transport.Disconnect();
                    if (frame == EventFrame - 3)
                        run.FarTick = SendAFarCommand(G2, lead, empty: true);
                    if (frame == EventFrame)
                    {
                        target = _h.ColdReconnectGuest(old, new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                        target.Transport.LinkLatencyFrames = link;
                        var t = target;
                        t.Engine.OnMatchReset += r => t.Simulation.AlignTick(t.Engine.CurrentTick);
                        t.Engine.OnResyncCompleted += tick => t.Simulation.AlignTick(t.Engine.CurrentTick);
                        SendInputs(target);
                    }
                }
                else if (frame == EventFrame)
                {
                    run.FarTick = SendAFarCommand(G2, lead, empty: true);
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                }
                if (!cold && frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                if (frame == resyncFrame)
                {
                    var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
                    foreach (var peerId in responses.Keys.ToList())
                        responses[peerId] = 0;
                    RequestResyncMethod.Invoke(G1.Engine, null);
                }
                bool holding = frame >= holdStart && frame < holdStart + HeldAfterTheMarkerFrames;
                if (frame == holdStart)
                {
                    var entry = CatchupOf(Host, g1Player);
                    run.OpenAtTheHold = entry != null;
                    run.HeardAtTheHold = heardAfterTheMarker;
                    activationsAtTheHold = ActivationsFor(g1Player);
                }
                if (holding)
                    _h.TickExcept(target);
                else
                    _h.Tick();
                if (!cold)
                    RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();
                if (holding)
                    run.MostHostLagInTheHold = Math.Max(run.MostHostLagInTheHold, Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick);
                if (frame == holdStart + HeldAfterTheMarkerFrames - 1)
                    run.ActivationsInTheHold = ActivationsFor(g1Player) - activationsAtTheHold;
                if (target == null || frame < EventFrame || markerFrame >= 0)
                    continue;
                var current = CatchupOf(Host, g1Player);
                if (current == null)
                    continue;
                if (firstEntry == null)
                    firstEntry = current;
                if (resync && resyncFrame < 0 && current == firstEntry && current.CompletionReceived)
                    resyncFrame = frame + 5;
                bool wanted = !resync || (current != firstEntry && current.IsInSessionResync);
                if (wanted && current.CompletionReceived)
                {
                    markerFrame = frame;
                    holdStart = frame + wait;
                    run.FirstOwnTick = current.FirstOwnTick;
                    run.JoinTick = current.JoinTick;
                    run.CatchupEndTick = current.CatchupEndTick;
                }
            }
            run.EndTicksDiffering = EndTicksDiffering(_h.AllPeers.ToList(), EndTicksCompared);
            return run;
        }

        static IEnumerable<TestCaseData> GuestsHeldAfterTheirMarker()
        {
            foreach (int link in new[] { 4, 8 })
                foreach (int lead in new[] { 100, 300 })
                    yield return new TestCaseData("reconnect", link, lead, 2 * link + 4);
            yield return new TestCaseData("cold reconnect", 4, 100, 12);
            yield return new TestCaseData("reconnect and resync", 4, 100, 12);
        }

        // g1's catch-up runs on to g2's far command, its marker naming a tick at or below the catch-up's join tick, and g1's
        // loop stops once its own command has reached the host: the quorum-miss watchdog takes g1, and the host keeps
        // verifying, with the same state on every peer at the end.
        [TestCaseSource(nameof(GuestsHeldAfterTheirMarker))]
        public void AGuestHeldUpAfterItsOwnCommandReachedTheHost_LeavesTheHostVerifying(string form, int link, int lead, int wait)
        {
            var run = RunAGuestHeldAfterItsMarker(form, link, lead, wait);
            Assert.IsTrue(run.HeardAtTheHold, $"precondition: g1's own command reached the host before its loop stopped {run}");
            Assert.LessOrEqual(run.FirstOwnTick, run.JoinTick, $"precondition: g1's marker named a tick at or below the catch-up's join tick {run}");
            Assert.IsTrue(run.OpenAtTheHold, $"precondition: g1's catch-up ran on as its loop stopped {run}");
            Assert.LessOrEqual(run.MostHostLagInTheHold, MostHostLagWhileHeld, $"the host's verified tick behind its current tick while g1's loop stopped {run}");
            Assert.Greater(run.ActivationsInTheHold, 0, $"the quorum-miss watchdog took g1 while its loop stopped {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        // The newest tick in [peer's current tick, bound] at which `peer` holds another player's command, + margin; by the
        // peer's own HasCommand.
        int ExpectedEstimate(TestPeer peer, int margin, int bound)
        {
            int newest = int.MinValue;
            int currentTick = peer.Engine.CurrentTick;
            foreach (var other in _h.AllPeers)
            {
                if (other == peer)
                    continue;
                for (int t = bound; t >= currentTick; t--)
                {
                    if (peer.Engine.HasCommand(t, other.LocalPlayerId))
                    {
                        newest = Math.Max(newest, t);
                        break;
                    }
                }
            }
            return newest == int.MinValue ? int.MinValue : newest + margin;
        }

        static IEnumerable<TestCaseData> EstimateEdges()
        {
            foreach (int lead in new[] { 70, 80, 120 })
                foreach (int margin in new[] { 2, 6 })
                    yield return new TestCaseData(lead, margin);
        }

        // g1 holds g2's commands up to a few ticks past its current tick and one far command above a gap. The estimate takes
        // the far command while the bound (current tick + 60 − margin) lies on it, and the newest tick below while the bound
        // lies one tick below it.
        [TestCaseSource(nameof(EstimateEdges))]
        public void TheStandInEndEstimate_TakesACommandUpToTheBound_AndNonePastIt(int lead, int margin)
        {
            Assert.IsNotNull(EstimateStandInEndMethod, "a reflected method is missing");
            Start(3);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            for (int i = 0; i < 40; i++)
                _h.Tick();
            int farTick = SendAFarCommand(G2, lead);
            int edgeTick = farTick - (StandInLeadCap - margin);
            for (int i = 0; i < 200 && G1.Engine.CurrentTick < edgeTick; i++)
                _h.Tick();

            int currentTick = G1.Engine.CurrentTick;
            int g2Player = G2.LocalPlayerId;
            Assert.AreEqual(edgeTick, currentTick, "precondition: g1 runs the tick at which the bound lies on the far command");
            Assert.IsTrue(G1.Engine.HasCommand(farTick, g2Player), "precondition: g1 holds the far command");
            Assert.IsFalse(G1.Engine.HasCommand(farTick - 1, g2Player), "precondition: g1 holds no command of g2's on the tick below it");
            Assert.IsTrue(G1.Engine.HasCommand(currentTick, g2Player), "precondition: g1 holds g2's command on its current tick");

            var estimate = (Func<int, int>)EstimateStandInEndMethod.CreateDelegate(typeof(Func<int, int>), G1.NetworkService);
            int onTheCommand = ExpectedEstimate(G1, margin, farTick);
            Assert.AreEqual(farTick + margin, onTheCommand, "precondition: the far command is the newest held up to the bound");
            Assert.AreEqual(onTheCommand, estimate(margin), $"the estimate with the bound on the far command (g1 at {currentTick})");
            int belowTheCommand = ExpectedEstimate(G1, margin + 1, farTick - 1);
            Assert.AreEqual(belowTheCommand, estimate(margin + 1), $"the estimate with the bound one tick below the far command (g1 at {currentTick})");
        }

        // ── Allocation ──

        // T10 — the estimate of how far the host's stand-ins run allocates nothing.
        [Test]
        public void TheStandInEndEstimate_AllocatesNothing()
        {
            Assert.IsNotNull(EstimateStandInEndMethod, "a reflected method is missing");
            Start(4);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            for (int i = 0; i < 40; i++)
                _h.Tick();
            var estimate = (Func<int, int>)EstimateStandInEndMethod.CreateDelegate(typeof(Func<int, int>), G1.NetworkService);
            Assert.Greater(estimate(0), G1.Engine.CurrentTick, "precondition: g1 holds another player's command past its current tick");
            int sink = 0;
            long bytes = AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 1000; i++)
                    sink += estimate(i & 7);
            });
            Assert.AreEqual(0, bytes, $"bytes allocated estimating how far the host's stand-ins run ({sink})");
        }

        // The estimate allocates nothing either while it looks below a far command past the bound.
        [Test]
        public void TheStandInEndEstimate_PastAFarCommand_AllocatesNothing()
        {
            Assert.IsNotNull(EstimateStandInEndMethod, "a reflected method is missing");
            Start(4);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            for (int i = 0; i < 40; i++)
                _h.Tick();
            int farTick = SendAFarCommand(G2, 200);
            for (int i = 0; i < 4; i++)
                _h.Tick();
            Assert.IsTrue(G1.Engine.HasCommand(farTick, G2.LocalPlayerId), "precondition: g1 holds the far command");
            Assert.Greater(farTick - G1.Engine.CurrentTick, StandInLeadCap, "precondition: the far command lies past the bound");
            var estimate = (Func<int, int>)EstimateStandInEndMethod.CreateDelegate(typeof(Func<int, int>), G1.NetworkService);
            int sink = 0;
            long bytes = AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 1000; i++)
                    sink += estimate(i & 7);
            });
            Assert.AreEqual(0, bytes, $"bytes allocated estimating how far the host's stand-ins run past a far command ({sink})");
        }
    }
}
