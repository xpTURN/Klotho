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
    /// A peer-to-peer guest's catch-up end marker names the first tick of its own commands. A marker past the tick the
    /// catch-up was opened with stops the host's stand-ins for the guest, and the quorum-miss watchdog then takes the guest
    /// as it takes any other player. A guest that names a tick far ahead — within the host's future-command window or past
    /// it — and sends none of its commands below that tick is presumed dropped once it has been silent, and the host and
    /// the other guests keep verifying: after a cold reconnect, a reconnect within the session, a resync and a late join.
    /// A guest that names a tick past its join tick honestly is not presumed dropped. A command the game calls on a guest
    /// while it catches up, before its marker reaches the host, leaves the host standing in for it.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class P2PCatchupFirstOwnTickTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // A reconnect or resync within the session: its frame, the frames after it, and the reconnecting guest's link.
        const int EventFrame = 120;
        const int FramesAfter = 400;
        const int Link = 4;
        // A cold reconnect: the frame the old app drops, and the frames its new app's loop stops for once it connects.
        const int DropFrame = 40;
        const int ColdHeldFrames = 20;
        const int ColdFrames = 440;
        // A late join: its join delay, the frames its loop stops for after its full state, its link, and the frames after.
        const int JoinDelayTicks = 10;
        const int LateHoldFrames = 9;
        const int LateLink = 3;
        const int LateJoinFrames = 600;
        // Each honest peer's verified tick behind its current tick at the end, and the ticks compared at the end.
        const int MostLag = 40;
        const int EndTicksCompared = 10;
        const int OwnSeqBase = 900000;
        // A command the game calls while the guest catches up: its sequence numbers, and the host's verified tick behind its
        // current tick.
        const int CalledSeqBase = 700000;
        const int MostLagWithACall = 20;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly MethodInfo IsPlayerInActiveCatchupMethod = typeof(KlothoNetworkService).GetMethod("IsPlayerInActiveCatchup", Priv);
        static readonly MethodInfo InjectCatchupPlayerInputsMethod = typeof(KlothoNetworkService).GetMethod("InjectCatchupPlayerInputs", Priv);

        // Information and above: the watchdog's activations.
        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
        }

        sealed class Run
        {
            public string Form;
            // The marker the host took first: the first own tick it names, and the join tick of the catch-up it ended.
            public int FirstOwnTick = int.MinValue, JoinTick = int.MinValue;
            public int CommandsDropped;
            public int HostLag, OthersLag, EndTicksDiffering;
            public int Desyncs, Activations;

            public override string ToString()
                => $"[{Form}] first own tick {FirstOwnTick} join tick {JoinTick} commands dropped {CommandsDropped} host lag {HostLag} " +
                   $"other guests' lag {OthersLag} end ticks differing {EndTicksDiffering} desync {Desyncs} watchdog activations {Activations}";
        }

        // The host's side of a guest that names its first own tick `lead` ticks past the one it would name, in every
        // marker, and sends none of its commands below the newest tick so named.
        sealed class Forger
        {
            readonly MessageSerializer _serializer = new MessageSerializer();
            readonly int _playerId;
            readonly int _lead;
            readonly Run _run;
            int _forgedTick = int.MinValue;
            int _pendingFrom = -1;

            public Forger(int playerId, int lead, Run run)
            {
                _playerId = playerId;
                _lead = lead;
                _run = run;
            }

            public bool Drop(int from, byte[] data)
            {
                var message = _serializer.Deserialize(data);
                if (message is CatchupCompleteMessage marker && marker.PlayerId == _playerId)
                {
                    _forgedTick = Math.Max(_forgedTick, marker.FirstOwnTick + _lead);
                    _pendingFrom = from;
                    return true;
                }
                if (message is CommandMessage command && command.PlayerId == _playerId && _forgedTick != int.MinValue && command.Tick < _forgedTick)
                {
                    _run.CommandsDropped++;
                    return true;
                }
                return false;
            }

            // Hands the host the marker that replaces the one it dropped.
            public void DeliverThePendingMarker(TestPeer host)
            {
                if (_pendingFrom < 0)
                    return;
                int from = _pendingFrom;
                _pendingFrom = -1;
                Deliver(host, from, new CatchupCompleteMessage { PlayerId = _playerId, FirstOwnTick = _forgedTick });
                NoteTheMarker(host, from, _run);
            }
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
            foreach (var field in new[] { SnapshotsField, LateJoinCatchupsField, LastTransportReconnectField, LastResyncResponseTimeField,
                         LastCorrectiveResetMsField, LastResyncFailureReportMsField, TransportField, ServiceLoggerField })
                Assert.IsNotNull(field, "a reflected field is missing");
            foreach (var method in new[] { RequestResyncMethod, HandleDataReceivedMethod, IsPlayerInActiveCatchupMethod, InjectCatchupPlayerInputsMethod })
                Assert.IsNotNull(method, "a reflected method is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static Dictionary<int, LateJoinCatchupInfo> Catchups(TestPeer host) => (Dictionary<int, LateJoinCatchupInfo>)LateJoinCatchupsField.GetValue(host.NetworkService);

        static LateJoinCatchupInfo CatchupOf(TestPeer host, int playerId)
        {
            foreach (var entry in Catchups(host).Values)
                if (entry.PlayerId == playerId)
                    return entry;
            return null;
        }

        static void Deliver(TestPeer to, int fromPeer, NetworkMessageBase msg)
        {
            var serializer = new MessageSerializer();
            byte[] data;
            int length;
            using (var serialized = serializer.SerializePooled(msg))
            {
                length = serialized.Length;
                data = new byte[length];
                Buffer.BlockCopy(serialized.Data, 0, data, 0, length);
            }
            HandleDataReceivedMethod.Invoke(to.NetworkService, new object[] { fromPeer, data, length });
        }

        // Notes the first marker the host took from `from`, with the join tick of the catch-up it ended.
        static void NoteTheMarker(TestPeer host, int from, Run run)
        {
            if (run.FirstOwnTick != int.MinValue || !Catchups(host).TryGetValue(from, out var entry) || !entry.CompletionReceived)
                return;
            run.FirstOwnTick = entry.FirstOwnTick;
            run.JoinTick = entry.JoinTick;
        }

        // Host and two guests, every peer sending inputs, the catch-up running `speed` ticks a frame, 20 ticks in.
        void Start(int joinDelayTicks, int speed = 5)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = speed });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = joinDelayTicks });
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

        // Each pre-tick one command numbered from OwnSeqBase, for a peer that comes in after the start.
        static void SendOwnInputs(TestPeer peer)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                var command = CommandPool.Get<ColdReconnectACommand>();
                command.Seq = OwnSeqBase + n++;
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

        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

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

        void Watch(TestPeer peer, Run run)
        {
            var p = peer;
            p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
            p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
            p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
        }

        // The host's marker from `playerId` as it takes it, for a guest that sends its own.
        void NoteTheMarkerAsTheHostTakesIt(int playerId, Run run)
        {
            var serializer = new MessageSerializer();
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (serializer.Deserialize(data, length) is CatchupCompleteMessage marker && marker.PlayerId == playerId)
                    NoteTheMarker(Host, peerId, run);
            };
        }

        void Finish(Run run, int playerId, List<TestPeer> honest)
        {
            run.HostLag = Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick;
            run.OthersLag = honest.Where(p => p != Host).Max(p => p.Engine.CurrentTick - p.Engine.LastVerifiedTick);
            run.EndTicksDiffering = EndTicksDiffering(honest, EndTicksCompared);
            run.Activations = _log.Messages.Count(m => m.Contains("[PresumedDrop] Activated quorum-miss watchdog") && ParseInt(m, "playerId=") == playerId);
        }

        // g1 reconnects within the session ("reconnect") or resyncs ("resync") at frame 120 on a link of 4 frames, every
        // peer at the extra delay of g1's round trip; g1's loop stops for `stall` frames from the frame the host serves it.
        // With `lead`, every marker of g1's names its first own tick that far ahead and g1 sends none of its commands below.
        Run RunInSession(string ev, int lead, int stall = 0)
        {
            Start(120);
            var run = new Run { Form = $"{ev} stall {stall} lead {lead}" };
            int g1Player = G1.LocalPlayerId;
            var honest = new List<TestPeer> { Host, G2 };
            foreach (var peer in _h.AllPeers)
                Watch(peer, run);
            G1.Transport.LinkLatencyFrames = Link;
            int extraDelay = Math.Min(2 * Link + 2, 25);
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            // The harness's reconnect accept measures no round trip; a real one gives back the same value.
            G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);

            Forger forger = null;
            if (lead > 0)
            {
                forger = new Forger(g1Player, lead, run);
                Host.Transport.DropIncoming = forger.Drop;
            }
            else
                NoteTheMarkerAsTheHostTakesIt(g1Player, run);

            int stallLeft = 0;
            bool served = false;
            bool afterEvent = false;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || !afterEvent || peerId != G1.Transport.LocalPeerId)
                    return;
                served = true;
                stallLeft = stall;
            };
            for (int frame = 1; frame <= EventFrame + FramesAfter; frame++)
            {
                if (frame == EventFrame)
                {
                    afterEvent = true;
                    if (ev == "resync")
                        RequestResyncMethod.Invoke(G1.Engine, null);
                    else
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                }
                if (ev == "reconnect" && frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                if (stallLeft > 0)
                {
                    stallLeft--;
                    _h.TickExcept(G1);
                }
                else
                    _h.Tick();
                RunWhileDisconnected(G1);
                forger?.DeliverThePendingMarker(Host);
                AgeTheHostsWallClockCooldowns();
            }
            Finish(run, g1Player, honest);
            return run;
        }

        // g1 drops at frame 40 and comes back `hold` frames later as a restarted app sending its own inputs, whose loop
        // stops for its first 20 frames. With `lead`, as in RunInSession.
        Run RunAColdReconnect(int lead, int hold = 10)
        {
            Start(120);
            var run = new Run { Form = $"cold reconnect hold {hold} lead {lead}" };
            var old = G1;
            int g1Player = old.LocalPlayerId;
            var honest = new List<TestPeer> { Host, G2 };
            foreach (var peer in _h.AllPeers)
                Watch(peer, run);
            Forger forger = null;
            if (lead > 0)
            {
                forger = new Forger(g1Player, lead, run);
                Host.Transport.DropIncoming = forger.Drop;
            }
            else
                NoteTheMarkerAsTheHostTakesIt(g1Player, run);

            int reconnectFrame = DropFrame + hold;
            TestPeer restarted = null;
            for (int frame = 1; frame <= ColdFrames; frame++)
            {
                if (frame == DropFrame)
                    old.Transport.Disconnect();
                if (frame == reconnectFrame)
                {
                    restarted = _h.ColdReconnectGuest(old, new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                    Watch(restarted, run);
                    SendOwnInputs(restarted);
                }
                if (restarted != null && frame < reconnectFrame + ColdHeldFrames)
                    _h.TickExcept(restarted);
                else
                    _h.Tick();
                forger?.DeliverThePendingMarker(Host);
                AgeTheHostsWallClockCooldowns();
            }
            Finish(run, g1Player, honest);
            return run;
        }

        // A late joiner (join delay 10, link 3) sending its own inputs, whose loop stops for 9 frames after its full state;
        // 600 frames follow. With `lead`, as in RunInSession.
        Run RunALateJoin(int lead)
        {
            Start(JoinDelayTicks);
            var run = new Run { Form = $"late join lead {lead}" };
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int latePlayer = late.LocalPlayerId;
            var honest = new List<TestPeer> { Host, G1, G2 };
            foreach (var peer in _h.AllPeers)
                Watch(peer, run);
            SendOwnInputs(late);
            late.Transport.LinkLatencyFrames = LateLink;
            Forger forger = null;
            if (lead > 0)
            {
                forger = new Forger(latePlayer, lead, run);
                Host.Transport.DropIncoming = forger.Drop;
            }
            else
                NoteTheMarkerAsTheHostTakesIt(latePlayer, run);

            for (int i = 1; i <= LateHoldFrames; i++)
            {
                TickWithout(late);
                forger?.DeliverThePendingMarker(Host);
                AgeTheHostsWallClockCooldowns();
            }
            for (int frame = 1; frame <= LateJoinFrames; frame++)
            {
                _h.Tick();
                forger?.DeliverThePendingMarker(Host);
                AgeTheHostsWallClockCooldowns();
            }
            Finish(run, latePlayer, honest);
            return run;
        }

        static IEnumerable<TestCaseData> FarFirstOwnTicks()
        {
            foreach (string form in new[] { "cold reconnect", "reconnect", "resync", "late join" })
                foreach (int lead in new[] { 300, 1000 })
                    yield return new TestCaseData(form, lead);
        }

        // T1 — a guest whose markers name a first own tick 300 ticks ahead, within the host's future-command window, or
        // 1000, past it, and that sends none of its commands below: the host and the other guests keep verifying, with the
        // same state at the end.
        [TestCaseSource(nameof(FarFirstOwnTicks))]
        public void AGuestThatNamesAFarFirstOwnTick_AndSendsNothingBelowIt_LeavesEveryOtherPeerVerifying(string form, int lead)
        {
            var run = form == "cold reconnect" ? RunAColdReconnect(lead)
                : form == "late join" ? RunALateJoin(lead)
                : RunInSession(form, lead);
            Assert.Greater(run.FirstOwnTick, run.JoinTick, $"precondition: the host took a marker naming a tick past the catch-up's join tick {run}");
            Assert.Greater(run.CommandsDropped, 0, $"precondition: the guest's commands below the tick it named were dropped {run}");
            Assert.LessOrEqual(run.HostLag, MostLag, $"the host's verified tick behind its current tick at the end {run}");
            Assert.LessOrEqual(run.OthersLag, MostLag, $"the other guests' verified tick behind their current tick at the end {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the host and the other guests hold different states for at the end {run}");
        }

        static IEnumerable<TestCaseData> HonestMarkersPastTheJoinTick()
        {
            yield return new TestCaseData("cold reconnect", 10);
            yield return new TestCaseData("cold reconnect", 40);
            yield return new TestCaseData("reconnect", 20);
            yield return new TestCaseData("reconnect", 40);
        }

        // T2 — a guest whose own marker names a tick past the catch-up's join tick, as a restarted app's does past the
        // commands the host holds of it, or a reconnect's held up past it: the watchdog does not take it for dropped.
        [TestCaseSource(nameof(HonestMarkersPastTheJoinTick))]
        public void AnHonestMarkerPastTheJoinTick_LeavesThePlayerToItsOwnCommands(string form, int holdOrStall)
        {
            var run = form == "cold reconnect" ? RunAColdReconnect(0, holdOrStall) : RunInSession(form, 0, holdOrStall);
            Assert.Greater(run.FirstOwnTick, run.JoinTick, $"precondition: the guest's marker names a tick past the catch-up's join tick {run}");
            Assert.AreEqual(0, run.Activations, $"the quorum-miss watchdog took the guest for dropped {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.LessOrEqual(run.HostLag, MostLag, $"the host's verified tick behind its current tick at the end {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the host and the other guests hold different states for at the end {run}");
        }

        sealed class CallRun
        {
            public string Form;
            public int Calls;
            public bool CalledBeforeTheMarker;
            public int MostHostLag, Activations, EndTicksDiffering, Desyncs;

            public override string ToString()
                => $"[{Form}] calls {Calls} called while catching up before the marker {CalledBeforeTheMarker} most host lag {MostHostLag} " +
                   $"watchdog activations {Activations} end ticks differing {EndTicksDiffering} desync {Desyncs}";
        }

        // A late joiner (join delay 10) or a restarted app that comes back 10 frames after g1 drops at frame 40, on a link of
        // 3 frames, the catch-up running `speed` ticks a frame, its loop stopped for `hold` frames once it connects. In its
        // first frame after the hold ("once"), or in every frame while it catches up ("every"), the game calls InputCommand
        // on it, as a handler outside the input poll does. 600 frames follow.
        CallRun RunACallDuringTheCatchup(string form, int speed, int hold, string call)
        {
            bool cold = form == "cold reconnect";
            Start(cold ? 120 : JoinDelayTicks, speed);
            var run = new CallRun { Form = $"{form} speed {speed} hold {hold} call {call}" };
            TestPeer target;
            if (cold)
            {
                var old = G1;
                for (int i = 0; i < DropFrame; i++)
                    _h.Tick();
                old.Transport.Disconnect();
                for (int i = 0; i < 10; i++)
                    _h.Tick();
                target = _h.ColdReconnectGuest(old, new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            }
            else
                target = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int targetPlayer = target.LocalPlayerId;
            SendInputs(target);
            target.Transport.LinkLatencyFrames = LateLink;
            var peers = _h.AllPeers.ToList();
            var watched = new Run();
            foreach (var peer in peers)
                Watch(peer, watched);

            void FrameEnd()
            {
                AgeTheHostsWallClockCooldowns();
                run.MostHostLag = Math.Max(run.MostHostLag, Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick);
            }
            for (int i = 1; i <= hold; i++)
            {
                TickWithout(target);
                FrameEnd();
            }
            for (int f = 1; f <= LateJoinFrames; f++)
            {
                bool catchingUp = _h.IsCatchingUp(target);
                if ((call == "once" && f == 1) || (call == "every" && catchingUp))
                {
                    if (run.Calls == 0)
                    {
                        var entry = CatchupOf(Host, targetPlayer);
                        run.CalledBeforeTheMarker = catchingUp && entry != null && !entry.CompletionReceived;
                    }
                    var command = CommandPool.Get<ColdReconnectACommand>();
                    command.Seq = CalledSeqBase + run.Calls++;
                    target.Engine.InputCommand(command);
                }
                _h.Tick();
                FrameEnd();
            }
            run.Activations = _log.Messages.Count(m => m.Contains("[PresumedDrop] Activated quorum-miss watchdog") && ParseInt(m, "playerId=") == targetPlayer);
            run.EndTicksDiffering = EndTicksDiffering(peers, EndTicksCompared);
            run.Desyncs = watched.Desyncs;
            return run;
        }

        static IEnumerable<TestCaseData> CallsDuringTheCatchup()
        {
            yield return new TestCaseData("late join", 2, 120, "once");
            yield return new TestCaseData("late join", 2, 160, "once");
            yield return new TestCaseData("late join", 3, 160, "once");
            yield return new TestCaseData("late join", 2, 160, "every");
            yield return new TestCaseData("cold reconnect", 2, 120, "once");
        }

        // T8 — a guest on which the game calls InputCommand while it catches up, before its marker reaches the host: the
        // host keeps standing in for it until its marker, the quorum-miss watchdog does not take it for dropped, and the host
        // keeps verifying. Desyncs are not asserted: the called command lands on a tick the host has run its stand-in at.
        [TestCaseSource(nameof(CallsDuringTheCatchup))]
        public void ACommandCalledWhileCatchingUp_LeavesTheStandInOnUntilTheMarker(string form, int speed, int hold, string call)
        {
            var run = RunACallDuringTheCatchup(form, speed, hold, call);
            Assert.IsTrue(run.CalledBeforeTheMarker, $"precondition: the game called InputCommand while the guest caught up, before its marker reached the host {run}");
            Assert.AreEqual(0, run.Activations, $"the quorum-miss watchdog took the guest for dropped {run}");
            Assert.LessOrEqual(run.MostHostLag, MostLagWithACall, $"the host's verified tick behind its current tick {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        // T6 — the watchdog's catch-up check and the stand-in pass allocate nothing, over a reconnect's catch-up whose marker
        // named a tick past its join tick, over one whose guest's command has reached the host after its marker, and over one
        // whose marker named its join tick.
        [Test]
        public void TheCatchupCheck_AndTheStandInPass_AllocateNothing()
        {
            Start(120);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int latePeerId = late.Transport.LocalPeerId;
            int latePlayer = late.LocalPlayerId;
            Assert.IsTrue(Catchups(Host).TryGetValue(latePeerId, out var entry), "precondition: the host runs a catch-up for the late joiner");
            var inCatchup = (Func<int, bool>)IsPlayerInActiveCatchupMethod.CreateDelegate(typeof(Func<int, bool>), Host.NetworkService);
            var standIn = (Action)InjectCatchupPlayerInputsMethod.CreateDelegate(typeof(Action), Host.NetworkService);
            entry.IsReconnect = true;
            entry.CompletionReceived = true;

            var transport = TransportField.GetValue(Host.NetworkService);
            var logger = ServiceLoggerField.GetValue(Host.NetworkService);
            TransportField.SetValue(Host.NetworkService, new FakeTransport());
            ServiceLoggerField.SetValue(Host.NetworkService, null);
            try
            {
                bool any = false;
                void Round()
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        any |= inCatchup(latePlayer);
                        standIn();
                    }
                }

                entry.FirstOwnTick = entry.JoinTick + 50;
                entry.OwnCommandHeard = false;
                any = false;
                Round();
                long pastTheJoinTick = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 5; i++)
                        Round();
                });
                Assert.IsFalse(any, "precondition: the watchdog takes the player once its marker named a tick past its join tick");

                entry.FirstOwnTick = entry.JoinTick;
                entry.OwnCommandHeard = true;
                any = false;
                Round();
                long heard = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 5; i++)
                        Round();
                });
                Assert.IsFalse(any, "precondition: the watchdog takes the player once its own command reached the host after its marker");

                entry.OwnCommandHeard = false;
                any = false;
                Round();
                long atTheJoinTick = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 5; i++)
                        Round();
                });
                Assert.IsTrue(any, "precondition: the watchdog passes by a reconnect's catch-up whose marker named its join tick");

                Assert.AreEqual(0, pastTheJoinTick, "bytes allocated over a catch-up whose marker named a tick past its join tick");
                Assert.AreEqual(0, heard, "bytes allocated over a catch-up whose guest's command reached the host");
                Assert.AreEqual(0, atTheJoinTick, "bytes allocated over a catch-up whose marker named its join tick");
            }
            finally
            {
                TransportField.SetValue(Host.NetworkService, transport);
                ServiceLoggerField.SetValue(Host.NetworkService, logger);
            }
        }
    }
}
