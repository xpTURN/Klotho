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
    /// A peer-to-peer guest that asks for a resync within the session, and whose loop stops before its catch-up end
    /// marker reaches the host: the host's stand-in stops at the join tick, and the quorum-miss watchdog takes the guest
    /// for dropped once a stall at the join tick reaches the end of the rollback window with no marker, so every peer's
    /// verified tick goes on. An honest guest on a slow link sends from the join tick well within that, and is not taken;
    /// nor is one whose full state reaches it late, while its first command reaches the host within the window.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class P2PResyncHeldUpBeforeMarkerTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const int FramesAfter = 300;
        const int EndTicksCompared = 10;
        // MaxRollbackTicks at the defaults: the quorum-miss watchdog takes a resync with no marker once a stall at its join
        // tick has put the host's verified tick this far behind its current tick, the host's last tick run being the join
        // tick plus this less 2.
        const int RollbackWindowTicks = 50;
        // A guest whose loop stops before its marker: the frames it stops for, and the host's verified tick behind its
        // current tick while it stops.
        const int HeldFrames = 150;
        const int MostHostLagWhileHeld = RollbackWindowTicks;
        // A resync whose full state reaches the guest late: the frames run after the event.
        const int FramesAfterAHeldFullState = 600;
        const int FarSeq = 999999;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo LocalTickField = typeof(KlothoNetworkService).GetField("_localTick", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo IsPlayerInActiveCatchupMethod = typeof(KlothoNetworkService).GetMethod("IsPlayerInActiveCatchup", Priv);
        static readonly MethodInfo InjectCatchupPlayerInputsMethod = typeof(KlothoNetworkService).GetMethod("InjectCatchupPlayerInputs", Priv);
        static readonly MethodInfo ReceiveMessageMethod = typeof(TestTransport).GetMethod("ReceiveMessage", Priv);

        // Information and above: the watchdog's activations.
        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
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
                         LastCorrectiveResetMsField, LastResyncFailureReportMsField, LocalTickField, TransportField, ServiceLoggerField })
                Assert.IsNotNull(field, "a reflected field is missing");
            foreach (var method in new[] { RequestResyncMethod, IsPlayerInActiveCatchupMethod, InjectCatchupPlayerInputsMethod, ReceiveMessageMethod })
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

        void Start(int joinDelayTicks)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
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
            _log.Messages.Clear();
        }

        sealed class Run
        {
            public string Form;
            public int RegisteredFrame = -1, MarkerFrame = -1, HoldStart = int.MaxValue;
            public bool MarkerBeforeTheHold;
            public int MostLagInHold, ActivationsInHold, Activations, Desyncs, EndTicksDiffering;

            public override string ToString()
                => $"[{Form}] registered at frame {RegisteredFrame} marker at frame {MarkerFrame} hold from frame {HoldStart} " +
                   $"most host lag in the hold {MostLagInHold} watchdog activations in the hold {ActivationsInHold} in all {Activations} " +
                   $"desyncs {Desyncs} end ticks differing {EndTicksDiffering}";
        }

        // g1's link is `link` frames; g2 sends a command `lead` ticks ahead at the event. resync: g1 asks for a resync within
        // the session at EventFrame; resync2: g1 reconnects at EventFrame, then asks for a resync once its first catch-up's
        // marker has reached the host. The loop of g1 stops for `hold` frames, `wait` frames after the host registers the
        // resync's catch-up (beforeTheMarker), or after the resync's marker reaches the host.
        Run RunAResync(string ev, int link, int lead, int wait, int hold, bool beforeTheMarker)
        {
            Start(120);
            SendInputs(Host);
            SendInputs(G1);
            var run = new Run { Form = $"{ev} link {link} lead {lead} wait {wait} hold {hold}{(beforeTheMarker ? " before the marker" : "")}" };
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            int targetPlayer = G1.LocalPlayerId;
            int extraDelay = Math.Min(2 * link + 2, 25);
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);

            int resync2Frame = -1, activationsAtHold = 0;
            LateJoinCatchupInfo firstEntry = null;
            int frames = EventFrame + 400 + hold + FramesAfter;
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == EventFrame)
                {
                    if (lead > 0)
                        SendAFarCommand(G2, lead);
                    if (ev == "resync")
                        RequestResyncMethod.Invoke(G1.Engine, null);
                    else
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                }
                if (ev == "resync2" && frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                if (frame == resync2Frame)
                {
                    ClearTheHostsResyncCooldowns();
                    RequestResyncMethod.Invoke(G1.Engine, null);
                }
                bool holding = frame >= run.HoldStart && frame < run.HoldStart + hold;
                if (frame == run.HoldStart)
                {
                    activationsAtHold = Activations(targetPlayer);
                    run.MarkerBeforeTheHold = CatchupOf(Host, targetPlayer)?.CompletionReceived ?? true;
                }
                if (holding)
                    _h.TickExcept(G1);
                else
                    _h.Tick();
                RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();
                if (holding)
                    run.MostLagInHold = Math.Max(run.MostLagInHold, Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick);
                if (frame >= EventFrame)
                {
                    var entry = CatchupOf(Host, targetPlayer);
                    if (entry != null && firstEntry == null)
                        firstEntry = entry;
                    if (ev == "resync2" && resync2Frame < 0 && entry != null && entry == firstEntry && entry.CompletionReceived)
                        resync2Frame = frame + 5;
                    bool wanted = entry != null && (ev != "resync2" || (entry != firstEntry && entry.IsInSessionResync));
                    if (wanted && run.RegisteredFrame < 0)
                    {
                        run.RegisteredFrame = frame;
                        if (beforeTheMarker)
                            run.HoldStart = frame + wait;
                    }
                    if (wanted && run.MarkerFrame < 0 && entry.CompletionReceived)
                    {
                        run.MarkerFrame = frame;
                        if (!beforeTheMarker)
                            run.HoldStart = frame + wait;
                    }
                }
                if (frame == run.HoldStart + hold - 1)
                    run.ActivationsInHold = Activations(targetPlayer) - activationsAtHold;
            }
            run.Activations = Activations(targetPlayer);
            run.EndTicksDiffering = EndTicksDiffering(_h.AllPeers.ToList(), EndTicksCompared);
            return run;
        }

        sealed class HeldRun
        {
            public string Form;
            public int FullStatesHeld, RegisteredFrame = -1, MostHostLag, Activations, Desyncs, GuestResyncs, EndTicksDiffering;

            public override string ToString()
                => $"[{Form}] full states held {FullStatesHeld} registered at frame {RegisteredFrame} most host lag {MostHostLag} " +
                   $"watchdog activations {Activations} desyncs {Desyncs} the guest's resyncs {GuestResyncs} end ticks differing {EndTicksDiffering}";
        }

        // g1's link is `link` frames. resync: g1 asks for a resync within the session at EventFrame; resync2: g1 reconnects at
        // EventFrame, then asks for a resync once its first catch-up's marker has reached the host. From the resync on, every
        // full state that reaches g1, and everything after it on the link, is held for `heldFrames` frames and then handed
        // over in order.
        HeldRun RunAResyncWithAHeldFullState(string ev, int link, int heldFrames)
        {
            Start(120);
            SendInputs(Host);
            SendInputs(G1);
            var run = new HeldRun { Form = $"{ev} link {link} full state held {heldFrames} frames" };
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            G1.Engine.OnResyncCompleted += t => run.GuestResyncs++;
            int targetPlayer = G1.LocalPlayerId;
            int extraDelay = Math.Min(2 * link + 2, 25);
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);

            int frame = 0, releaseFrame = -1, resync2Frame = -1;
            bool armed = false, holding = false, releasing = false;
            var held = new List<(int, byte[])>();
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (releasing)
                    return false;
                if (armed && !holding && data.Length > 0 && data[0] == (byte)NetworkMessageType.FullState)
                {
                    holding = true;
                    releaseFrame = frame + heldFrames;
                    run.FullStatesHeld++;
                }
                if (!holding)
                    return false;
                held.Add((from, data));
                return true;
            };
            LateJoinCatchupInfo firstEntry = null;
            for (frame = 1; frame <= EventFrame + FramesAfterAHeldFullState; frame++)
            {
                if (frame == EventFrame)
                {
                    if (ev == "resync")
                    {
                        armed = true;
                        RequestResyncMethod.Invoke(G1.Engine, null);
                    }
                    else
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                }
                if (ev == "resync2" && frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                if (frame == resync2Frame)
                {
                    ClearTheHostsResyncCooldowns();
                    armed = true;
                    RequestResyncMethod.Invoke(G1.Engine, null);
                }
                if (frame == releaseFrame)
                {
                    releasing = true;
                    foreach (var (fromPeer, message) in held)
                        ReceiveMessageMethod.Invoke(G1.Transport, new object[] { fromPeer, message });
                    held.Clear();
                    releasing = false;
                    holding = false;
                }
                _h.Tick();
                RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();
                if (frame >= EventFrame)
                {
                    run.MostHostLag = Math.Max(run.MostHostLag, Host.Engine.CurrentTick - Host.Engine.LastVerifiedTick);
                    var entry = CatchupOf(Host, targetPlayer);
                    if (entry != null && firstEntry == null)
                        firstEntry = entry;
                    if (ev == "resync2" && resync2Frame < 0 && entry != null && entry == firstEntry && entry.CompletionReceived)
                        resync2Frame = frame + 5;
                    if (entry != null && (ev != "resync2" || (entry != firstEntry && entry.IsInSessionResync)) && run.RegisteredFrame < 0)
                        run.RegisteredFrame = frame;
                }
            }
            run.Activations = Activations(targetPlayer);
            run.EndTicksDiffering = EndTicksDiffering(_h.AllPeers.ToList(), EndTicksCompared);
            return run;
        }

        static IEnumerable<TestCaseData> ResyncsWithAHeldFullState(params int[] heldFrames)
        {
            foreach (string ev in new[] { "resync", "resync2" })
                foreach (int link in new[] { 4, 8 })
                    foreach (int held in heldFrames)
                        yield return new TestCaseData(ev, link, held);
        }

        static void AssertAnHonestResync(HeldRun run, string ev)
        {
            Assert.GreaterOrEqual(run.FullStatesHeld, 1, $"precondition: a full state reached the guest late {run}");
            Assert.GreaterOrEqual(run.RegisteredFrame, 0, $"precondition: the host registered the resync's catch-up {run}");
            Assert.AreEqual(0, run.Activations, $"watchdog activations {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(ev == "resync" ? 1 : 2, run.GuestResyncs, $"the guest's resyncs {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        // ── T7: a resync whose full state reaches the guest late, well within the rollback window ──

        static IEnumerable<TestCaseData> FullStatesHeldWellWithinTheWindow() => ResyncsWithAHeldFullState(40, 52);

        [TestCaseSource(nameof(FullStatesHeldWellWithinTheWindow))]
        public void AResyncWhoseFullStateArrivesLate_WellWithinTheRollbackWindow_IsNotTakenByTheWatchdog(string ev, int link, int heldFrames)
            => AssertAnHonestResync(RunAResyncWithAHeldFullState(ev, link, heldFrames), ev);

        // ── T8: a resync whose first command reaches the host at the end of the rollback window ──

        // The guest's first command reaches the host with its verified tick up to MaxRollbackTicks behind its current tick.
        static IEnumerable<TestCaseData> FullStatesHeldToTheEndOfTheWindow() => ResyncsWithAHeldFullState(54, 56);

        [TestCaseSource(nameof(FullStatesHeldToTheEndOfTheWindow))]
        public void AResyncWhoseFullStateArrivesLate_ToTheEndOfTheRollbackWindow_IsNotTakenByTheWatchdog(string ev, int link, int heldFrames)
            => AssertAnHonestResync(RunAResyncWithAHeldFullState(ev, link, heldFrames), ev);

        // ── T3: a resync held up before its marker ──

        static IEnumerable<TestCaseData> ResyncsHeldBeforeTheMarker()
        {
            foreach (int link in new[] { 4, 8 })
            {
                foreach (int lead in new[] { 0, 300 })
                    yield return new TestCaseData("resync", link, lead);
                foreach (int lead in new[] { 100, 300 })
                    yield return new TestCaseData("resync2", link, lead);
            }
        }

        [TestCaseSource(nameof(ResyncsHeldBeforeTheMarker))]
        public void AResyncHeldUpBeforeItsMarker_IsTakenByTheWatchdog_AndTheHostKeepsVerifying(string ev, int link, int lead)
        {
            var run = RunAResync(ev, link, lead, wait: 1, hold: HeldFrames, beforeTheMarker: true);
            Assert.GreaterOrEqual(run.RegisteredFrame, 0, $"precondition: the host registered the resync's catch-up {run}");
            Assert.IsFalse(run.MarkerBeforeTheHold, $"precondition: the guest stopped before its marker reached the host {run}");
            Assert.LessOrEqual(run.MostLagInHold, MostHostLagWhileHeld, $"the host's verified tick behind its current tick while the guest stopped {run}");
            Assert.GreaterOrEqual(run.ActivationsInHold, 1, $"the watchdog took the guest for dropped while it stopped {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        // ── T4: an honest resync on a slow link ──

        static IEnumerable<TestCaseData> SlowResyncs()
        {
            foreach (int link in new[] { 20, 25 })
                foreach (int lead in new[] { 0, 300 })
                {
                    yield return new TestCaseData("resync", link, lead);
                    yield return new TestCaseData("resync2", link, lead);
                }
        }

        [TestCaseSource(nameof(SlowResyncs))]
        public void AResyncOnASlowLink_IsNotTakenByTheWatchdog_AndEndsWithTheSameState(string ev, int link, int lead)
        {
            var run = RunAResync(ev, link, lead, wait: 3, hold: 1, beforeTheMarker: false);
            Assert.GreaterOrEqual(run.RegisteredFrame, 0, $"precondition: the host registered the resync's catch-up {run}");
            Assert.AreEqual(0, run.Activations, $"watchdog activations {run}");
            Assert.AreEqual(0, run.EndTicksDiffering, $"ticks the peers hold different states for at the end {run}");
        }

        // g1 asks for a resync at frame 40 and again as soon as the first completes, inside the host's cooldown; the guest
        // waits for the answer while the host's wall-clock cooldown ages 25 ms a frame. 700 frames.
        [TestCase(12, 1), TestCase(20, 0), TestCase(25, 0)]
        public void AResyncAskedAgainInTheCooldown_OnASlowLink_EndsWithTheSameState(int link, int activations)
        {
            Start(120);
            foreach (var p in _h.AllPeers)
                SendInputs(p);
            G1.Transport.LinkLatencyFrames = link;
            int resyncs = 0, askAgainAt = -1;
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            G1.Engine.OnResyncCompleted += t => resyncs++;
            for (int frame = 1; frame <= 700; frame++)
            {
                if (frame == 40)
                    RequestResyncMethod.Invoke(G1.Engine, null);
                if (resyncs == 1 && askAgainAt < 0)
                {
                    askAgainAt = frame;
                    RequestResyncMethod.Invoke(G1.Engine, null);
                }
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
            }
            string form = $"[link {link}] asked again at frame {askAgainAt} resyncs {resyncs}";
            Assert.GreaterOrEqual(resyncs, 2, $"precondition: the guest's second resync completed {form}");
            Assert.AreEqual(activations, Activations(G1.LocalPlayerId), $"watchdog activations {form}");
            Assert.AreEqual(0, EndTicksDiffering(_h.AllPeers.ToList(), EndTicksCompared), $"ticks the peers hold different states for at the end {form}");
        }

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

        static void SendAFarCommand(TestPeer from, int lead)
        {
            var a = CommandPool.Get<ColdReconnectACommand>();
            a.Seq = FarSeq;
            a.PlayerId = from.LocalPlayerId;
            a.Tick = from.Engine.CurrentTick + from.Engine.InputDelay + from.Engine.RecommendedExtraDelay + lead;
            from.NetworkService.SendCommand(a);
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

        void ClearTheHostsResyncCooldowns()
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] = 0;
        }

        static Dictionary<int, LateJoinCatchupInfo> Catchups(TestPeer host) => (Dictionary<int, LateJoinCatchupInfo>)LateJoinCatchupsField.GetValue(host.NetworkService);

        static LateJoinCatchupInfo CatchupOf(TestPeer host, int playerId)
        {
            foreach (var e in Catchups(host).Values)
                if (e.PlayerId == playerId)
                    return e;
            return null;
        }

        static int ParseInt(string s, string key)
        {
            int k = s.IndexOf(key, StringComparison.Ordinal);
            if (k < 0) return int.MinValue;
            k += key.Length;
            int e = k;
            while (e < s.Length && (char.IsDigit(s[e]) || s[e] == '-')) e++;
            return int.Parse(s.Substring(k, e - k));
        }

        int Activations(int playerId) => _log.Messages.Count(m => m.Contains("[PresumedDrop] Activated") && ParseInt(m, "playerId=") == playerId);

        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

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
                    if (!States(p).TryGetValue(t, out long state)) { differ = true; break; }
                    if (first == null) first = state;
                    else if (first.Value != state) differ = true;
                }
                if (differ) differing++;
            }
            return differing;
        }

        // ── T6: allocation ──

        // The watchdog's catch-up check and the stand-in pass allocate nothing over a resync's catch-up with no marker, within
        // the rollback window from the join tick and past it.
        [Test]
        public void TheCatchupCheck_OverAResyncWithNoMarker_AllocatesNothing()
        {
            Start(120);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int latePeerId = late.Transport.LocalPeerId;
            int latePlayer = late.LocalPlayerId;
            Assert.IsTrue(Catchups(Host).TryGetValue(latePeerId, out var entry), "precondition: the host runs a catch-up for the late joiner");
            var inCatchup = (Func<int, bool>)IsPlayerInActiveCatchupMethod.CreateDelegate(typeof(Func<int, bool>), Host.NetworkService);
            var standIn = (Action)InjectCatchupPlayerInputsMethod.CreateDelegate(typeof(Action), Host.NetworkService);
            entry.IsReconnect = true;
            entry.IsInSessionResync = true;
            entry.CompletionReceived = false;
            entry.OwnCommandHeard = false;
            int localTick = (int)LocalTickField.GetValue(Host.NetworkService);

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

                entry.JoinTick = localTick - (RollbackWindowTicks - 2);
                any = false;
                Round();
                long pastTheWindow = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 5; i++)
                        Round();
                });
                Assert.IsFalse(any, "precondition: the watchdog takes a resync with no marker once a stall at its join tick reaches the end of the rollback window");

                entry.JoinTick = localTick - (RollbackWindowTicks - 2) + 1;
                any = false;
                Round();
                long withinTheWindow = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 5; i++)
                        Round();
                });
                Assert.IsTrue(any, "precondition: the watchdog passes by a resync with no marker within the rollback window from its join tick");

                Assert.AreEqual(0, pastTheWindow, "bytes allocated over a resync with no marker past the rollback window");
                Assert.AreEqual(0, withinTheWindow, "bytes allocated over a resync with no marker within the rollback window");
            }
            finally
            {
                TransportField.SetValue(Host.NetworkService, transport);
                ServiceLoggerField.SetValue(Host.NetworkService, logger);
            }
        }
    }
}
