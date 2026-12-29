using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer late joiner's catch-up ends when the late joiner tells the host it has (CatchupComplete): until
    /// then the host keeps sending it confirmed inputs and standing in for it. A late joiner whose loop stopped after its
    /// full state follows the host once it runs again, and every peer runs the late joiner's slots alike, its join tick's
    /// included. A catch-up that cannot outrun the host ends on its own. An app restarted to reconnect does the same, and
    /// the host stands in for a late joiner that reconnects within the session from its join tick only.
    /// </summary>
    [TestFixture]
    public class P2PLateJoinCatchupFollowTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int JoinDelayTicks = 10;
        const int LongJoinDelayTicks = 120;
        const int HoldFramesBeforeTheJoinTick = 60;
        const int CatchupMaxTicksPerFrame = 5;
        const int QuorumMissDropTicks = 20;
        const int Frames = 600;
        const int NoProgressFrames = 3;
        const byte ProxyTimingFlag = 1;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo BaselineExtraDelayField = typeof(KlothoEngine).GetField("_baselineExtraDelay", Priv);
        static readonly FieldInfo IsCatchingUpField = typeof(KlothoEngine).GetField("_isCatchingUp", Priv);
        static readonly FieldInfo CatchupLastConfirmedTickField = typeof(KlothoEngine).GetField("_catchupLastConfirmedTick", Priv);
        static readonly FieldInfo CatchupSmallestGapField = typeof(KlothoEngine).GetField("_catchupSmallestGap", Priv);
        static readonly FieldInfo CatchupFramesWithoutProgressField = typeof(KlothoEngine).GetField("_catchupFramesWithoutProgress", Priv);
        static readonly FieldInfo SpectatorBootstrappedField = typeof(KlothoEngine).GetField("_spectatorBootstrapped", Priv);
        static readonly FieldInfo StateSnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly MethodInfo SendCatchupCompleteMethod = typeof(KlothoNetworkService).GetMethod("SendCatchupComplete", Priv);
        static readonly MethodInfo HandleCatchupCompleteMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCatchupCompleteMessage", Priv);
        static readonly MethodInfo HandleCatchupUpdateMethod = typeof(KlothoEngine).GetMethod("HandleCatchupUpdate", Priv);

        static readonly ICommandFactory _commandFactory = new CommandFactory();

        // Runs kept for the tests that read the same form.
        static readonly Dictionary<string, HeldRun> Runs = new Dictionary<string, HeldRun>();

        LogCapture _log;
        KlothoTestHarness _h;
        Spectator _spectator;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        int _seqBase;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, BaselineExtraDelayField, IsCatchingUpField, CatchupLastConfirmedTickField,
                         CatchupSmallestGapField, CatchupFramesWithoutProgressField, SpectatorBootstrappedField, StateSnapshotsField,
                         LateJoinCatchupsField, TransportField, ServiceLoggerField, LastTransportReconnectField, LastResyncResponseTimeField,
                         LastCorrectiveResetMsField, LastResyncFailureReportMsField })
                Assert.IsNotNull(field, "a reflected field is missing");
            foreach (var method in new[] { HandleDataReceivedMethod, SendCatchupCompleteMethod, HandleCatchupCompleteMessageMethod, HandleCatchupUpdateMethod })
                Assert.IsNotNull(method, "a reflected method is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            _spectator = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // The lag a late joiner held back after its full state is left with once it runs again: the catch-up's end
        // threshold and the ticks its link keeps it behind.
        static int LagBound(int lateLatency) => 8 + lateLatency;

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static Dictionary<int, LateJoinCatchupInfo> Catchups(TestPeer host) => (Dictionary<int, LateJoinCatchupInfo>)LateJoinCatchupsField.GetValue(host.NetworkService);

        static int FindJoinTick(KlothoEngine engine)
        {
            var byTick = (Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(engine));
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

        // Host and two guests with the command hash on, 20 ticks in.
        void Start(bool tracking, int joinDelayTicks, int catchupMaxTicksPerFrame = CatchupMaxTicksPerFrame, int quorumMissDropTicks = QuorumMissDropTicks)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = catchupMaxTicksPerFrame, QuorumMissDropTicks = quorumMissDropTicks });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = joinDelayTicks, MaxSpectators = 4 });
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
            _log.Clear();
            _seqBase = 0;
        }

        // Each pre-tick: A and B in turn ("alt") or nothing ("none").
        void SendInputs(TestPeer peer, string mode)
        {
            if (mode == "none")
                return;
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                ICommand command;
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

        void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!_h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        static string Describe(TestPeer peer) => $"p{peer.LocalPlayerId} verified {peer.Engine.LastVerifiedTick} current {peer.Engine.CurrentTick} {peer.Engine.State}";

        // ── A late joiner held back after its full state ──

        sealed class HeldRun
        {
            public string Form;
            public int FullStateTick, JoinTick, CatchupEndTick = -1, HostTickAtTheCatchupEnd = -1, CatchupEndFrame = -1;
            public bool LateBehindTheHostAtTheCatchupEnd;
            public int Desyncs, ResyncRequests, PresumedDrops;
            public int Lag;
            public int LastSplits;
            public string LastSplitExample;
            public string JoinSlot = "";
            public bool JoinSlotSplit;
            public int MarkersAtTheHost;
            public bool EntryLeft;
            public int NewestProxyBeforeTheMarker = int.MinValue;
            public int HostTickAtTheFirstOwnCommand = int.MinValue;
            public int Overlaps;
            public int LongestRunWithoutANewSmallestGap;
            public bool PrefillPastTheHeadEnd;
            public bool LinkFailedDuringTheHold;
            public string SpectatorState = "";
            public string Stopped = "";

            public bool Follows => Stopped.Length == 0;

            public override string ToString()
                => $"[{Form}] F {FullStateTick} J {JoinTick} C {CatchupEndTick}@f{CatchupEndFrame} host@C {HostTickAtTheCatchupEnd} desync {Desyncs} resync {ResyncRequests} presumed {PresumedDrops} lag {Lag} " +
                   $"lastSplit {LastSplits}{(LastSplitExample != null ? " " + LastSplitExample : "")} J [{JoinSlot}] markers {MarkersAtTheHost} entryLeft {EntryLeft} " +
                   $"proxy<marker {NewestProxyBeforeTheMarker} host@first own {HostTickAtTheFirstOwnCommand} overlaps {Overlaps} noProgressRun {LongestRunWithoutANewSmallestGap} prefill>head {PrefillPastTheHeadEnd} " +
                   $"spectator [{SpectatorState}] stopped [{Stopped}]";
        }

        static string FormKey(bool tracking, int hold, int lateLatency, string inputs, int speed, bool roundTripExtraDelay, bool spectator, int linkFailsAtHoldFrame)
            => $"tracking {tracking} hold {hold} late latency {lateLatency} {inputs} speed {speed}{(roundTripExtraDelay ? " round-trip extra delay" : "")}" +
               $"{(spectator ? " spectator" : "")}{(linkFailsAtHoldFrame > 0 ? $" link fails at hold frame {linkFailsAtHoldFrame}" : "")}";

        // A late joiner (join delay 10) whose loop stops for `hold` frames after its full state, its link carrying its
        // messages `lateLatency` frames late; with `roundTripExtraDelay`, its extra delay covers the link's round trip, as
        // a link measured at the accept gives it. With `linkFailsAtHoldFrame`, its link fails for good at that frame of the
        // hold. Records, per peer and tick the peers verified, the late joiner's slot as each peer last ran it; the host's
        // stand-ins for the late joiner as g1 receives them, against the late joiner's catch-up end marker and its own
        // commands as they reach the host.
        HeldRun RunAHeldLateJoin(bool tracking, int hold, int lateLatency, string inputs, int speed = CatchupMaxTicksPerFrame,
            bool roundTripExtraDelay = false, bool spectator = false, int linkFailsAtHoldFrame = 0)
        {
            string key = FormKey(tracking, hold, lateLatency, inputs, speed, roundTripExtraDelay, spectator, linkFailsAtHoldFrame);
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            Start(tracking, JoinDelayTicks, speed);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, inputs);
            if (spectator)
            {
                _spectator = new Spectator(_log, new TestSimulation { UseDeterministicHash = true });
                for (int i = 0; i < 200 && !_spectator.Bootstrapped; i++)
                {
                    _h.Tick();
                    _spectator.Update();
                }
                Assert.IsTrue(_spectator.Bootstrapped, "precondition: the spectator started");
            }
            _log.Clear();
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            SendInputs(late, inputs);
            int lateId = late.LocalPlayerId;
            int latePeerId = late.Transport.LocalPeerId;
            int hostPeerId = Host.Transport.LocalPeerId;
            var run = new HeldRun { Form = key, FullStateTick = late.Engine.CurrentTick, JoinTick = FindJoinTick(Host.Engine) };
            Assert.Greater(run.JoinTick, run.FullStateTick, "precondition: the host holds the join command, ahead of the full state");

            var peers = new List<TestPeer> { Host, G1, G2, late };
            var ranLast = peers.ToDictionary(p => p, p => new Dictionary<int, int>());
            var spectatorRanLast = new Dictionary<int, int>();
            var resyncsBefore = peers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            void RecordRuns(TestSimulation simulation, Dictionary<int, int> last)
            {
                simulation.OnTickCommands = (tick, commands) =>
                {
                    int type = -1;
                    foreach (var c in commands)
                    {
                        if (c.PlayerId == lateId && !(c is PlayerJoinCommand))
                            type = c.CommandTypeId;
                    }
                    last[tick] = type;
                };
            }
            foreach (var peer in peers)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                RecordRuns(p.Simulation, ranLast[p]);
            }
            if (_spectator != null)
                RecordRuns(_spectator.Simulation, spectatorRanLast);

            int frame = 0;
            int delays = 0;
            late.Engine.OnCatchupComplete += () =>
            {
                if (run.CatchupEndTick >= 0)
                    return;
                run.CatchupEndTick = late.Engine.CurrentTick;
                run.CatchupEndFrame = frame;
                run.HostTickAtTheCatchupEnd = Host.Engine.CurrentTick;
                run.LateBehindTheHostAtTheCatchupEnd = Host.Engine.CurrentTick > late.Engine.CurrentTick;
                delays = late.Engine.InputDelay + late.Engine.RecommendedExtraDelay;
            };
            var ownEmpties = new List<(int Frame, int Tick)>();
            late.NetworkService.OnCommandReceived += command =>
            {
                if (command.PlayerId == lateId && command is EmptyCommand)
                    ownEmpties.Add((frame, command.Tick));
            };
            var serializer = new MessageSerializer();
            bool markerAtTheHost = false;
            int newestProxy = int.MinValue;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (peerId != latePeerId)
                    return;
                var message = serializer.Deserialize(data, length);
                if (message is CatchupCompleteMessage)
                {
                    run.MarkersAtTheHost++;
                    markerAtTheHost = true;
                }
                else if (message is CommandMessage command && command.PlayerId == lateId)
                {
                    if (command.Tick >= run.JoinTick && run.HostTickAtTheFirstOwnCommand == int.MinValue)
                        run.HostTickAtTheFirstOwnCommand = Host.Engine.CurrentTick;
                    var reader = new SpanReader(command.CommandDataSpan);
                    if (command.Tick <= newestProxy && !(_commandFactory.DeserializeCommandRaw(ref reader) is EmptyCommand))
                        run.Overlaps++;
                }
            };
            G1.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (peerId != hostPeerId || !(serializer.Deserialize(data, length) is CommandMessage command)
                    || command.PlayerId != lateId || (command.TimingFlags & ProxyTimingFlag) == 0)
                    return;
                newestProxy = Math.Max(newestProxy, command.Tick);
                if (!markerAtTheHost)
                    run.NewestProxyBeforeTheMarker = Math.Max(run.NewestProxyBeforeTheMarker, command.Tick);
            };
            late.Transport.LinkLatencyFrames = lateLatency;
            if (roundTripExtraDelay)
                BaselineExtraDelayField.SetValue(late.Engine, 2 * lateLatency + 2);

            void Scan()
            {
                foreach (var e in _log.Entries)
                {
                    if (e.Message.Contains("[PresumedDrop] Activated quorum-miss watchdog") && ParseInt(e.Message, "playerId=") == lateId)
                        run.PresumedDrops++;
                }
                _log.Clear();
            }

            for (int i = 1; i <= hold; i++)
            {
                if (i == linkFailsAtHoldFrame)
                {
                    late.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(late.NetworkService, long.MaxValue / 4);
                    run.LinkFailedDuringTheHold = true;
                }
                TickWithout(late);
                _spectator?.Update();
                AgeTheHostsWallClockCooldowns();
                Scan();
            }
            int smallestGap = int.MaxValue, runWithoutProgress = 0;
            for (frame = 1; frame <= Frames; frame++)
            {
                bool catchingUp = late.Transport.IsConnected && _h.IsCatchingUp(late);
                _h.Tick();
                _spectator?.Update();
                AgeTheHostsWallClockCooldowns();
                Scan();
                if (catchingUp)
                {
                    int gap = Host.Engine.LastVerifiedTick - late.Engine.CurrentTick;
                    if (gap < smallestGap)
                    {
                        smallestGap = gap;
                        runWithoutProgress = 0;
                    }
                    else
                    {
                        runWithoutProgress++;
                        run.LongestRunWithoutANewSmallestGap = Math.Max(run.LongestRunWithoutANewSmallestGap, runWithoutProgress);
                    }
                }
            }

            var running = run.LinkFailedDuringTheHold ? new List<TestPeer> { Host, G1, G2 } : peers;
            run.Lag = Host.Engine.CurrentTick - late.Engine.CurrentTick;
            run.ResyncRequests = running.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]);
            run.EntryLeft = Catchups(Host).ContainsKey(latePeerId);
            if (run.CatchupEndFrame >= 0)
            {
                int headEnd = Math.Max(run.CatchupEndTick, run.JoinTick) + delays - 1;
                run.PrefillPastTheHeadEnd = ownEmpties.Any(e => e.Frame == run.CatchupEndFrame && e.Tick > headEnd);
            }

            var runs = running.Select(p => ranLast[p]).ToList();
            int verified = running.Min(p => p.Engine.LastVerifiedTick);
            if (_spectator != null)
            {
                runs.Add(spectatorRanLast);
                verified = Math.Min(verified, _spectator.Engine.LastVerifiedTick);
            }
            string Cell(int t) => string.Join(",", runs.Select(r => r.TryGetValue(t, out int v) ? v.ToString() : "?"));
            for (int t = run.FullStateTick; t <= verified; t++)
            {
                var values = runs.Select(r => r.TryGetValue(t, out int v) ? v : (int?)null).ToList();
                if (values.Any(v => v == null) || values.Distinct().Count() == 1)
                    continue;
                run.LastSplits++;
                run.LastSplitExample = run.LastSplitExample ?? $"t{t} [{Cell(t)}]";
                if (t == run.JoinTick)
                    run.JoinSlotSplit = true;
            }
            run.JoinSlot = Cell(run.JoinTick);

            int lag = LagBound(lateLatency);
            run.Stopped = string.Join(", ", running.Where(p => p.Engine.LastVerifiedTick < Host.Engine.CurrentTick - lag - 2 * lateLatency || p.Engine.State != KlothoState.Running).Select(Describe));
            if (_spectator != null)
            {
                int commonTick = Math.Min(Host.Engine.LastVerifiedTick, _spectator.Engine.LastVerifiedTick);
                bool hostHas = ((Dictionary<int, long>)StateSnapshotsField.GetValue(Host.Simulation)).TryGetValue(commonTick, out long hostState);
                bool spectatorHas = ((Dictionary<int, long>)StateSnapshotsField.GetValue(_spectator.Simulation)).TryGetValue(commonTick, out long spectatorState);
                run.SpectatorState = $"verified {_spectator.Engine.LastVerifiedTick} current {_spectator.Engine.CurrentTick} state at {commonTick} " +
                                     (hostHas && spectatorHas ? (hostState == spectatorState ? "same" : "differs") : "missing");
                if (_spectator.Engine.LastVerifiedTick < Host.Engine.CurrentTick - lag - 2 * lateLatency)
                    run.Stopped += (run.Stopped.Length > 0 ? ", " : "") + "spectator";
            }

            Runs[key] = run;
            _h.Reset();
            _h = null;
            _spectator = null;
            TestTransport.Reset();
            return run;
        }

        static void AssertNoDesync(HeldRun run)
        {
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.AreEqual(0, run.PresumedDrops, $"the quorum-miss watchdog took the late joiner for dropped {run}");
        }

        static void AssertTheHostWasPastTheJoinTick(HeldRun run)
        {
            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"precondition: the late joiner's catch-up ended {run}");
            Assert.Greater(run.HostTickAtTheCatchupEnd, run.JoinTick, $"precondition: the host was past the join tick as the late joiner's catch-up ended {run}");
        }

        static IEnumerable<TestCaseData> HoldSweep()
        {
            foreach (bool tracking in new[] { false, true })
            {
                foreach (int hold in new[] { 10, 20, 40, 60, 70 })
                {
                    foreach (int lateLatency in new[] { 0, 3 })
                    {
                        foreach (string inputs in new[] { "none", "alt" })
                            yield return new TestCaseData(tracking, hold, lateLatency, inputs);
                    }
                }
            }
        }

        // T1 — a late joiner held back after its full state follows the host once it runs again, and every peer runs its
        // slots alike.
        [TestCaseSource(nameof(HoldSweep))]
        public void ALateJoinerHeldBackAfterItsFullState_FollowsTheHost_AndEveryPeerRunsItsSlotsAlike(bool tracking, int hold, int lateLatency, string inputs)
        {
            var run = RunAHeldLateJoin(tracking, hold, lateLatency, inputs);

            AssertTheHostWasPastTheJoinTick(run);
            AssertNoDesync(run);
            Assert.LessOrEqual(run.Lag, LagBound(lateLatency), $"the late joiner's lag behind the host {run}");
            Assert.IsTrue(run.Follows, $"a peer does not follow the host {run}");
            Assert.AreEqual(0, run.LastSplits, $"ticks the peers last ran with the late joiner's slot differing {run}");
        }

        static readonly int[] LateLinks = { 10, 12, 15 };

        // T2 — no hold, the late joiner's link carrying its messages far behind: its first own command reaches the host
        // after the host ran its join tick.
        [Test]
        public void ALateJoinerOnALateLink_KeepsEveryPeerInStep([ValueSource(nameof(LateLinks))] int lateLatency)
        {
            var run = RunAHeldLateJoin(false, 0, lateLatency, "alt");

            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"precondition: the late joiner's catch-up ended {run}");
            Assert.Greater(run.HostTickAtTheFirstOwnCommand, run.JoinTick, $"precondition: the late joiner's first own command reached the host after it ran the join tick {run}");
            AssertNoDesync(run);
        }

        [Test]
        public void ALateJoinerOnALateLink_IsStoodInForPastItsCatchupEndBeforeItsMarkerArrives()
        {
            var runs = LateLinks.Select(lateLatency => RunAHeldLateJoin(false, 0, lateLatency, "alt")).ToList();

            Assert.IsTrue(runs.Any(r => r.CatchupEndTick >= 0 && r.NewestProxyBeforeTheMarker >= r.CatchupEndTick),
                $"precondition: in some run the host stood in for the late joiner at or past the end of its catch-up before its marker arrived: {string.Join(" | ", runs)}");
        }

        static IEnumerable<TestCaseData> RoundTripSweep()
        {
            foreach (int hold in new[] { 20, 40 })
            {
                foreach (int lateLatency in new[] { 6, 10, 15 })
                {
                    foreach (string inputs in new[] { "none", "alt" })
                        yield return new TestCaseData(hold, lateLatency, inputs);
                }
            }
        }

        // T3 — held back, on a link whose round trip its extra delay covers: the host's stand-ins still in flight as the
        // late joiner's marker travels meet the late joiner's own commands, and every peer still runs its slots alike.
        [TestCaseSource(nameof(RoundTripSweep))]
        public void ALateJoinerHeldBackOnALateLink_FollowsTheHost_AndEveryPeerRunsItsSlotsAlike(int hold, int lateLatency, string inputs)
        {
            var run = RunAHeldLateJoin(false, hold, lateLatency, inputs, roundTripExtraDelay: true);

            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"precondition: the late joiner's catch-up ended {run}");
            AssertNoDesync(run);
            Assert.LessOrEqual(run.Lag, LagBound(lateLatency), $"the late joiner's lag behind the host {run}");
            Assert.AreEqual(0, run.LastSplits, $"ticks the peers last ran with the late joiner's slot differing {run}");
        }

        // The late joiner sends empty commands only until the host has told it the last tick it stood in for.
        [Test]
        public void ALateJoinerHeldBackOnALateLink_SendsNoCommandOfItsOwnForATickTheHostStoodInFor()
        {
            var runs = RoundTripSweep().Select(c => RunAHeldLateJoin(false, (int)c.Arguments[0], (int)c.Arguments[1], (string)c.Arguments[2], roundTripExtraDelay: true)).ToList();

            Assert.IsTrue(runs.Any(r => r.CatchupEndTick >= 0 && r.NewestProxyBeforeTheMarker >= r.CatchupEndTick),
                "precondition: in some run the host stood in for the late joiner at or past the end of its catch-up before its marker arrived");
            Assert.IsEmpty(runs.Where(r => r.Overlaps > 0).Select(r => $"{r.Form} overlaps {r.Overlaps}"), "the late joiner's own commands that reached the host for a tick the host stood in for");
        }

        // T4 — every peer runs the late joiner's join tick slot alike.
        [Test]
        public void ALateJoinersJoinTickSlot_RunsAlikeOnEveryPeer([Values(10, 15, 20)] int hold, [Values("none", "alt")] string inputs)
        {
            var run = RunAHeldLateJoin(false, hold, 0, inputs);

            AssertTheHostWasPastTheJoinTick(run);
            Assert.IsFalse(run.JoinSlotSplit, $"the peers last ran the join tick's slot differing {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        static IEnumerable<TestCaseData> SlowCatchups()
        {
            foreach (var (speed, holds) in new[] { (1, new[] { 9, 20 }), (2, new[] { 9, 20, 40 }), (3, new[] { 9, 20, 40 }) })
            {
                foreach (int hold in holds)
                {
                    foreach (int lateLatency in new[] { 0, 3 })
                    {
                        foreach (string inputs in new[] { "none", "alt" })
                            yield return new TestCaseData(speed, hold, lateLatency, inputs);
                    }
                }
            }
        }

        // T6 — a catch-up whose speed cannot outrun the host ends on its own, and the host's catch-up for it ends.
        [TestCaseSource(nameof(SlowCatchups))]
        public void ACatchupThatCannotOutrunTheHost_Ends(int speed, int hold, int lateLatency, string inputs)
        {
            var run = RunAHeldLateJoin(false, hold, lateLatency, inputs, speed);

            Assert.GreaterOrEqual(run.CatchupEndTick, 0, $"the late joiner's catch-up did not end {run}");
            Assert.IsFalse(run.EntryLeft, $"the host's catch-up for the late joiner did not end {run}");
            Assert.LessOrEqual(run.Lag, hold + LagBound(lateLatency), $"the late joiner's lag behind the host {run}");
        }

        [Test]
        public void ACatchupThatCannotOutrunTheHost_MakesNoProgressForFramesInARow()
        {
            var runs = SlowCatchups().Where(c => (int)c.Arguments[0] == 1)
                .Select(c => RunAHeldLateJoin(false, (int)c.Arguments[1], (int)c.Arguments[2], (string)c.Arguments[3], 1)).ToList();

            Assert.IsTrue(runs.Any(r => r.LongestRunWithoutANewSmallestGap >= NoProgressFrames),
                $"precondition: in some run at speed 1 the late joiner's gap to the host's verified tick did not shrink for {NoProgressFrames} frames in a row: {string.Join(" | ", runs.Select(r => $"{r.Form} run {r.LongestRunWithoutANewSmallestGap}"))}");
        }

        // T7 — a late joiner behind the host, with an input every tick, tells the host its catch-up has ended.
        [Test]
        public void ALateJoinerBehindTheHostWithAnInputEveryTick_EndsTheHostsCatchup([Values(20, 40)] int hold)
        {
            var run = RunAHeldLateJoin(false, hold, 3, "alt");

            Assert.IsTrue(run.LateBehindTheHostAtTheCatchupEnd, $"precondition: the late joiner was behind the host as its catch-up ended {run}");
            Assert.AreEqual(1, run.MarkersAtTheHost, $"the late joiner's catch-up end markers that reached the host {run}");
            Assert.IsFalse(run.EntryLeft, $"the host's catch-up for the late joiner did not end {run}");
            AssertNoDesync(run);
            Assert.AreEqual(0, run.LastSplits, $"ticks the peers last ran with the late joiner's slot differing {run}");
        }

        // T8 — the late joiner's link fails for good while it is held back: the host ends its catch-up, and the others
        // keep verifying.
        [Test]
        public void ALateJoinerWhoseLinkFailsWhileItIsHeldBack_EndsTheHostsCatchup([Values(20, 40)] int hold, [Values("none", "alt")] string inputs)
        {
            var run = RunAHeldLateJoin(false, hold, 0, inputs, linkFailsAtHoldFrame: hold / 2);

            Assert.IsTrue(run.LinkFailedDuringTheHold, $"precondition: the link failed while the late joiner was held back {run}");
            Assert.IsFalse(run.EntryLeft, $"the host's catch-up for the late joiner did not end {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.IsTrue(run.Follows, $"a peer does not follow the host {run}");
        }

        // T10 — a spectator, with a late joiner held back after its full state.
        [Test]
        public void ASpectator_WithALateJoinerHeldBack_FollowsTheHost([Values(20, 40)] int hold, [Values("none", "alt")] string inputs)
        {
            var run = RunAHeldLateJoin(false, hold, 0, inputs, spectator: true);

            AssertTheHostWasPastTheJoinTick(run);
            AssertNoDesync(run);
            Assert.IsTrue(run.Follows, $"a peer or the spectator does not follow the host {run}");
            StringAssert.EndsWith("same", run.SpectatorState, $"the spectator's state against the host's {run}");
            Assert.AreEqual(0, run.LastSplits, $"ticks the peers and the spectator last ran with the late joiner's slot differing {run}");
        }

        // T14 — the late joiner's own slots it held from the host's catch-up move its first own tick past them, and the
        // empty inputs it sends as its catch-up ends reach that far past them.
        [Test]
        public void ALateJoinerThatHoldsItsOwnSlotsAsItsCatchupEnds_KeepsEveryPeerInStep([Values(0, 3)] int lateLatency)
        {
            var run = RunAHeldLateJoin(false, 20, lateLatency, "alt", speed: 1);

            Assert.IsTrue(run.PrefillPastTheHeadEnd, $"precondition: the empty inputs the late joiner sent as its catch-up ended reach past its current tick's and join tick's {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // ── A late joiner that reconnects within the session before its join tick ──

        // T5 — a late joiner (join delay 120) held back for 60 frames loses its link at frame 30 and comes back `hold`
        // frames later within the session, before its join tick: the host stands in for it from its join tick only.
        [Test]
        public void ALateJoinerReconnectedWithinTheSessionBeforeItsJoinTick_IsStoodInForFromItsJoinTickOnly(
            [Values(false, true)] bool tracking,
            [Values(0, 2)] int hold,
            [Values(0, 3)] int lateLatency)
        {
            Start(tracking, LongJoinDelayTicks, quorumMissDropTicks: 0);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt");
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            SendInputs(late, "alt");
            int lateId = late.LocalPlayerId;
            int joinTick = FindJoinTick(Host.Engine);
            Assert.Greater(joinTick, 0, "precondition: the host holds the join command");
            int hostPeerId = Host.Transport.LocalPeerId;
            var serializer = new MessageSerializer();
            int below = 0, from = 0;
            G1.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (peerId != hostPeerId || !(serializer.Deserialize(data, length) is CommandMessage command)
                    || command.PlayerId != lateId || (command.TimingFlags & ProxyTimingFlag) == 0)
                    return;
                if (command.Tick < joinTick)
                    below++;
                else
                    from++;
            };
            for (int i = 0; i < HoldFramesBeforeTheJoinTick; i++)
                TickWithout(late);
            late.Transport.LinkLatencyFrames = lateLatency;
            const int dropFrame = 30;
            int hostTickAtTheReturn = -1;
            for (int frame = 1; frame <= 420; frame++)
            {
                if (frame == dropFrame)
                {
                    late.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(late.NetworkService, long.MaxValue / 4);
                }
                if (frame == dropFrame + hold)
                {
                    LastTransportReconnectField.SetValue(late.NetworkService, 0L);
                    hostTickAtTheReturn = Host.Engine.CurrentTick;
                }
                AgeTheHostsWallClockCooldowns();
                _h.Tick();
                RunWhileDisconnected(late);
            }

            string form = $"join tick {joinTick} host at the return {hostTickAtTheReturn} stand-ins below the join tick {below} from it {from}";
            Assert.Less(hostTickAtTheReturn, joinTick, $"precondition: the late joiner came back before its join tick {form}");
            Assert.IsTrue(late.Transport.IsConnected, $"precondition: the late joiner came back {form}");
            Assert.AreEqual(0, below, $"stand-ins the host sent for the late joiner before its join tick {form}");
        }

        // ── An app restarted to reconnect that stops after its full state ──

        sealed class ColdRun
        {
            public string Form;
            public int HostTickAtTheReturn = -1, HostVerifiedAtTheStallEnd = int.MinValue;
            public int Desyncs, ResyncRequests, PresumedDrops, Lag;
            public string Stopped = "";

            public override string ToString()
                => $"[{Form}] host at the return {HostTickAtTheReturn} host verified at the stall end {HostVerifiedAtTheStallEnd} desync {Desyncs} resync {ResyncRequests} presumed {PresumedDrops} lag {Lag} stopped [{Stopped}]";
        }

        // g1's link fails at frame 30; two frames later a new app reconnects through a connection, with its extra delay
        // covering its link's round trip, and its loop stops for `stall` frames after it takes the full state.
        ColdRun RunAColdReconnectThatStalls(int stall, int link, string inputs)
        {
            Start(false, JoinDelayTicks);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, inputs);
            var run = new ColdRun { Form = $"stall {stall} link {link} {inputs}" };
            var old = G1;
            var g2 = G2;
            int playerId = old.LocalPlayerId;
            old.Transport.LinkLatencyFrames = link;
            var resyncsBefore = new Dictionary<TestPeer, int>();
            void Watch(TestPeer peer)
            {
                var p = peer;
                resyncsBefore[p] = p.Engine.ResyncRequestTotalCount;
                p.Engine.OnDesyncDetected += (l, r) => run.Desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            Watch(Host);
            Watch(g2);
            TestPeer current = old;
            int stallLeft = -1;
            for (int frame = 1; frame <= 500; frame++)
            {
                if (frame == 30)
                    old.Transport.Disconnect();
                if (frame == 32)
                {
                    var transport = new TestTransport();
                    current = _h.ColdReconnectGuest(old, transport, insideConnectionCallback: false, deterministicHash: true);
                    Watch(current);
                    SendInputs(current, inputs);
                    transport.LinkLatencyFrames = link;
                    BaselineExtraDelayField.SetValue(current.Engine, 2 * link + 2);
                    run.HostTickAtTheReturn = Host.Engine.CurrentTick;
                    stallLeft = stall;
                }
                if (stallLeft > 0)
                {
                    TickWithout(current);
                    if (--stallLeft == 0)
                        run.HostVerifiedAtTheStallEnd = Host.Engine.LastVerifiedTick;
                }
                else
                {
                    _h.Tick();
                    AgeTheHostsWallClockCooldowns();
                }
                foreach (var e in _log.Entries)
                {
                    if (e.Message.Contains("[PresumedDrop] Activated quorum-miss watchdog") && ParseInt(e.Message, "playerId=") == playerId)
                        run.PresumedDrops++;
                }
                _log.Clear();
            }
            var peers = new List<TestPeer> { Host, current, g2 };
            run.ResyncRequests = peers.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]);
            run.Lag = Host.Engine.CurrentTick - current.Engine.CurrentTick;
            int slack = LagBound(link) + 2 * link;
            run.Stopped = string.Join(", ", peers.Where(p => p.Engine.LastVerifiedTick < Host.Engine.CurrentTick - slack || p.Engine.State != KlothoState.Running).Select(Describe));
            return run;
        }

        // T13 — the new app follows the host once its loop runs again, and every peer keeps verifying.
        [Test]
        public void ANewAppThatStopsAfterItsFullState_FollowsTheHost(
            [Values(40, 60)] int stall,
            [Values(0, 3, 10)] int link,
            [Values("none", "alt")] string inputs)
        {
            var run = RunAColdReconnectThatStalls(stall, link, inputs);

            Assert.Greater(run.HostVerifiedAtTheStallEnd, run.HostTickAtTheReturn, $"precondition: the host verified past its tick at the reconnect while the new app stopped {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.AreEqual(0, run.PresumedDrops, $"the quorum-miss watchdog took the player for dropped {run}");
            Assert.LessOrEqual(run.Lag, LagBound(link), $"the new app's lag behind the host {run}");
            Assert.IsTrue(run.Stopped.Length == 0, $"a peer does not follow the host {run}");
        }

        // ── The marker ──

        static void Deliver(TestPeer to, int fromPeer, NetworkMessageBase msg)
        {
            var serializer = new MessageSerializer();
            byte[] data;
            int length;
            using (var serialized = serializer.SerializePooled(msg))
            {
                length = serialized.Length;
                data = new byte[length];
                System.Buffer.BlockCopy(serialized.Data, 0, data, 0, length);
            }
            HandleDataReceivedMethod.Invoke(to.NetworkService, new object[] { fromPeer, data, length });
        }

        // T9 — a marker naming another player than the sender's, or from a peer the host runs no catch-up for, is
        // dropped, logged once per peer; the late joiner's own is taken.
        [Test]
        public void ACatchupEndMarkerNamingAnotherPlayer_OrFromAPeerWithNoCatchup_IsDropped()
        {
            Start(false, LongJoinDelayTicks);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int latePeerId = late.Transport.LocalPeerId;
            int g1PeerId = G1.Transport.LocalPeerId;
            Assert.IsTrue(Catchups(Host).TryGetValue(latePeerId, out var entry), "precondition: the host runs a catch-up for the late joiner");
            Assert.IsFalse(Catchups(Host).ContainsKey(g1PeerId), "precondition: the host runs no catch-up for g1");
            int droppedBefore = Host.NetworkService.DroppedInboundMessageCount;
            _log.Clear();

            for (int i = 0; i < 2; i++)
            {
                Deliver(Host, latePeerId, new CatchupCompleteMessage { PlayerId = G1.LocalPlayerId, FirstOwnTick = entry.JoinTick + 50 });
                Deliver(Host, g1PeerId, new CatchupCompleteMessage { PlayerId = G1.LocalPlayerId, FirstOwnTick = entry.JoinTick + 50 });
            }

            Assert.AreEqual(4, Host.NetworkService.DroppedInboundMessageCount - droppedBefore, "markers dropped");
            Assert.IsFalse(entry.CompletionReceived, "the late joiner's catch-up took a marker naming another player");
            Assert.IsFalse(Catchups(Host).ContainsKey(g1PeerId), "a catch-up for g1");
            foreach (int peerId in new[] { latePeerId, g1PeerId })
            {
                Assert.AreEqual(1, _log.Entries.Count(e => e.Message.Contains("Dropped CatchupComplete") && e.Message.Contains($"peerId={peerId} ")),
                    $"warnings for the markers from peer {peerId}");
            }

            Deliver(Host, latePeerId, new CatchupCompleteMessage { PlayerId = late.LocalPlayerId, FirstOwnTick = entry.JoinTick + 7 });

            Assert.IsTrue(entry.CompletionReceived, "the late joiner's own marker");
            Assert.AreEqual(entry.JoinTick + 7, entry.FirstOwnTick, "the first own tick the late joiner's marker names");
        }

        // T11 — sending the marker, taking and answering it, and counting the frames a catch-up makes no progress in, allocate nothing.
        [Test]
        public void TheCatchupEndMarker_AndTheNoProgressCount_AllocateNothing()
        {
            Start(false, LongJoinDelayTicks);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int latePeerId = late.Transport.LocalPeerId;
            Assert.IsTrue(Catchups(Host).TryGetValue(latePeerId, out var entry), "precondition: the host runs a catch-up for the late joiner");
            var send = (Action<int, bool>)SendCatchupCompleteMethod.CreateDelegate(typeof(Action<int, bool>), late.NetworkService);
            var take = (Action<CatchupCompleteMessage, int>)HandleCatchupCompleteMessageMethod.CreateDelegate(typeof(Action<CatchupCompleteMessage, int>), Host.NetworkService);
            var message = new CatchupCompleteMessage { PlayerId = late.LocalPlayerId, FirstOwnTick = entry.JoinTick };

            // An engine catching up with no confirmed tick yet: each update counts a frame without progress and runs nothing.
            var engine = new KlothoEngine(new SimulationConfig { TickIntervalMs = 25, MaxRollbackTicks = 50 }, new SessionConfig());
            engine.Initialize(new TestSimulation(), _log);
            engine.SetCommandFactory(_commandFactory);
            IsCatchingUpField.SetValue(engine, true);
            CatchupLastConfirmedTickField.SetValue(engine, -1);
            CatchupSmallestGapField.SetValue(engine, int.MaxValue);
            CatchupFramesWithoutProgressField.SetValue(engine, 0);
            var count = (Action)HandleCatchupUpdateMethod.CreateDelegate(typeof(Action), engine);

            var transport = TransportField.GetValue(late.NetworkService);
            var logger = ServiceLoggerField.GetValue(Host.NetworkService);
            var hostTransport = TransportField.GetValue(Host.NetworkService);
            TransportField.SetValue(late.NetworkService, new FakeTransport());
            TransportField.SetValue(Host.NetworkService, new FakeTransport());
            ServiceLoggerField.SetValue(Host.NetworkService, null);
            try
            {
                void Round()
                {
                    for (int i = 0; i < 100; i++)
                    {
                        send(entry.JoinTick + i, false);
                        take(message, latePeerId);
                        count();
                    }
                }

                Round();
                Assert.IsTrue(entry.CompletionReceived, "precondition: the host took the marker");
                Assert.IsTrue((bool)IsCatchingUpField.GetValue(engine), "precondition: the engine is still catching up");
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 20; i++)
                        Round();
                });
                Assert.GreaterOrEqual((int)CatchupFramesWithoutProgressField.GetValue(engine), NoProgressFrames, "precondition: the engine counted frames without progress");
                Assert.AreEqual(0, bytes, "bytes allocated sending and taking the marker and counting frames without progress");
            }
            finally
            {
                TransportField.SetValue(Host.NetworkService, hostTransport);
                TransportField.SetValue(late.NetworkService, transport);
                ServiceLoggerField.SetValue(Host.NetworkService, logger);
            }
        }

        // ── A spectator ──

        // A peer-to-peer spectator, built as KlothoSession builds one, run once a frame after the peers.
        sealed class Spectator
        {
            public readonly TestTransport Transport = new TestTransport();
            public readonly SpectatorService Service = new SpectatorService();
            public readonly TestSimulation Simulation;
            public KlothoEngine Engine;

            public bool Bootstrapped => Engine != null && (bool)SpectatorBootstrappedField.GetValue(Engine);

            public Spectator(IKLogger logger, TestSimulation simulation)
            {
                Simulation = simulation;
                var factory = new CommandFactory();
                Service.Initialize(Transport, factory, null, logger);
                ISimulationConfig simulationConfig = null;
                Service.OnSimulationConfigReceived += config => simulationConfig = config;
                Service.OnSessionConfigReceived += sessionConfig =>
                {
                    var engine = new KlothoEngine(simulationConfig, sessionConfig);
                    engine.Initialize(Simulation, logger);
                    engine.SetCommandFactory(factory);
                    Engine = engine;
                    Service.SetEngine(engine);
                    Service.OnSpectatorStarted += info => engine.StartSpectator(info);
                    Service.OnConfirmedInputReceived += (tick, command) => engine.ReceiveConfirmedCommand(command);
                    Service.OnTickConfirmed += tick => engine.ConfirmSpectatorTick(tick);
                    Service.OnFullStateReceived += (tick, stateData, _, _) =>
                    {
                        Simulation.RestoreFromFullState(stateData);
                        engine.ResetToTick(tick);
                    };
                };
                Service.Connect("localhost", 7777);
            }

            public void Update()
            {
                Service.Update();
                Engine?.Update(0.025f);
            }
        }
    }
}
