using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer late joiner's slots begin at its join tick. No peer takes a command of the late joiner for an
    /// earlier tick, whoever sent it and whenever it arrives, and no peer requires or predicts the late joiner there;
    /// the late joiner neither sends one nor takes its own. An app restarted to reconnect before its join tick learns the
    /// join tick from the host's reconnect accept, and does the same.
    /// </summary>
    [TestFixture]
    public class P2PSlotsFromJoinTickTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 5;
        const int ShortJoinDelayTicks = 10;
        const int LongJoinDelayTicks = 120;
        const int HoldFrames = 60;
        const int CatchupMaxTicksPerFrame = 5;
        const int QuorumMissDropTicks = 20;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo PendingCommandsField = typeof(KlothoEngine).GetField("_pendingCommands", Priv);
        static readonly FieldInfo ActivePlayerIdsField = typeof(KlothoEngine).GetField("_activePlayerIds", Priv);
        static readonly FieldInfo CommandFloorField = typeof(KlothoEngine).GetField("_lateJoinCommandFloorTick", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo IsCatchingUpField = typeof(KlothoEngine).GetField("_isCatchingUp", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly MethodInfo HandleCommandReceivedMethod = typeof(KlothoEngine).GetMethod("HandleCommandReceived", Priv);
        static readonly MethodInfo RosterAtMethod = typeof(KlothoEngine).GetMethod("RosterAt", Priv);
        static readonly MethodInfo HandleVerifiedStateReceivedMethod = typeof(KlothoEngine).GetMethod("HandleVerifiedStateReceived", Priv);

        // Runs kept for the tests that read the same form.
        static readonly Dictionary<string, LateJoinRun> Runs = new Dictionary<string, LateJoinRun>();
        static readonly Dictionary<string, ReconnectRun> ReconnectRuns = new Dictionary<string, ReconnectRun>();

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        int _seqBase;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, PendingCommandsField, ActivePlayerIdsField, CommandFloorField,
                         LastSentCmdTickField, IsCatchingUpField, LastTransportReconnectField, LastResyncResponseTimeField,
                         LastCorrectiveResetMsField, LastResyncFailureReportMsField })
                Assert.IsNotNull(field, "a reflected field is missing");
            foreach (var method in new[] { HandleCommandReceivedMethod, RosterAtMethod, HandleVerifiedStateReceivedMethod })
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

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static bool Holds(TestPeer holder, int playerId, int tick) => Buffer(holder.Engine).HasCommandForTick(tick, playerId);

        static int LastSentCmdTick(TestPeer peer) => (int)LastSentCmdTickField.GetValue(peer.Engine);

        static int CommandFloor(TestPeer peer) => (int)CommandFloorField.GetValue(peer.Engine);

        static List<int> ActivePlayerIds(TestPeer peer) => (List<int>)ActivePlayerIdsField.GetValue(peer.Engine);

        static List<int> RosterAt(TestPeer peer, int tick) => new List<int>((List<int>)RosterAtMethod.Invoke(peer.Engine, new object[] { tick }));

        static void Receive(TestPeer peer, ICommand command) => HandleCommandReceivedMethod.Invoke(peer.Engine, new object[] { command });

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

        static string Name(ICommand c)
        {
            switch (c)
            {
                case ColdReconnectACommand a: return $"A{a.Seq}";
                case ColdReconnectBCommand b: return $"B{b.Seq}";
                case EmptyCommand _: return "E";
                default: return c.GetType().Name;
            }
        }

        // The player's commands at `tick` in the peer's buffer.
        static string Slot(TestPeer peer, int tick, int playerId)
        {
            var parts = new List<string>();
            foreach (var c in Buffer(peer.Engine).GetCommandList(tick))
            {
                if (c.PlayerId == playerId && !(c is PlayerJoinCommand))
                    parts.Add(Name(c));
            }
            parts.Sort(StringComparer.Ordinal);
            return string.Join(" ", parts);
        }

        static ColdReconnectACommand CommandOf(int playerId, int tick)
        {
            var command = CommandPool.Get<ColdReconnectACommand>();
            command.PlayerId = playerId;
            command.Tick = tick;
            command.Seq = tick;
            return command;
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
        void Start(bool tracking, int joinDelayTicks, int quorumMissDropTicks)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig { CatchupMaxTicksPerFrame = CatchupMaxTicksPerFrame, QuorumMissDropTicks = quorumMissDropTicks };
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = joinDelayTicks });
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

        // Each pre-tick: A and B in turn ("alt") or nothing ("none"). `record` keeps each input's target tick.
        void SendInputs(TestPeer peer, string mode, List<int> targets = null)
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
                targets?.Add(peer.Engine.CurrentTick + peer.Engine.InputDelay + peer.Engine.RecommendedExtraDelay);
                peer.Engine.InputCommand(command);
            };
        }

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

        // A link that carries messages `latency` frames late keeps verification a round trip (2 × latency) further behind
        // the host's current tick.
        bool Follows(TestPeer peer, int latency)
            => peer.Engine.LastVerifiedTick >= Host.Engine.CurrentTick - FollowSlackTicks - 2 * latency && peer.Engine.State == KlothoState.Running;

        static string Describe(TestPeer peer) => $"p{peer.LocalPlayerId} verified {peer.Engine.LastVerifiedTick} current {peer.Engine.CurrentTick} {peer.Engine.State}";

        // ── A late joiner and its links ──

        sealed class LateJoinRun
        {
            public string Form;
            public int FullStateTick, JoinTick, CatchupEndTick = -1, HostTickAtDrop = -1;
            public bool CatchingUpAtDrop;
            public bool JoinHeldAtTheCatchupEnd;
            public bool LateHeldItselfInItsRosterBeforeTheJoinTick;
            public int LatePredictedItselfBeforeTheJoinTick;
            public int LateSentBelowTheJoinTick;
            public int HostFilledBelowTheJoinTick, HostFilled;
            public int SlotsRunBeforeTheJoinTickFirst, SlotsRunBeforeTheJoinTickLast, TicksCheckedBeforeTheJoinTick;
            public string Example;
            public int ResyncRequests;
            public string Stopped = "";

            public bool Follows => Stopped.Length == 0;

            public override string ToString()
                => $"[{Form}] F {FullStateTick} J {JoinTick} C {CatchupEndTick} drop@{HostTickAtDrop} ran<J {SlotsRunBeforeTheJoinTickFirst}/{SlotsRunBeforeTheJoinTickLast} of {TicksCheckedBeforeTheJoinTick} " +
                   $"selfPredicted<J {LatePredictedItselfBeforeTheJoinTick} lateSent<J {LateSentBelowTheJoinTick} hostFilled<J {HostFilledBelowTheJoinTick}/{HostFilled} resync {ResyncRequests} stopped [{Stopped}]{(Example != null ? " " + Example : "")}";
        }

        static string FormKey(bool tracking, int joinDelay, int hold, int lateLatency, int g1Latency, string inputs, int dropFrame, bool reconnect)
            => $"tracking {tracking} join delay {joinDelay} hold {hold} late latency {lateLatency} g1 latency {g1Latency} {inputs}" +
               (dropFrame > 0 ? $" drop {dropFrame}{(reconnect ? " back" : " gone")}" : "");

        // The late joiner (join delay `joinDelay`) is held back for `hold` frames after its full state, and its link and
        // g1's carry their messages late. With `dropFrame`, the late joiner's link fails at that frame and comes back at
        // once (`reconnect`) or never. Records, per peer and tick in the window every peer verified, whether the peer ran a
        // command of the late joiner there, at its first and its last run of the tick.
        LateJoinRun RunALateJoin(bool tracking, int joinDelay, int hold, int lateLatency, int g1Latency, string inputs,
            int dropFrame = 0, bool reconnect = false, int frames = 400, bool ageCooldowns = false, bool losesWhatCameBeforeTheSession = false)
        {
            string key = FormKey(tracking, joinDelay, hold, lateLatency, g1Latency, inputs, dropFrame, reconnect)
                + (losesWhatCameBeforeTheSession ? " losing what came before the session" : "");
            if (Runs.TryGetValue(key, out var cached))
                return cached;

            Start(tracking, joinDelay, QuorumMissDropTicks);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, inputs);
            _h.DropMessagesBeforeBuild = losesWhatCameBeforeTheSession;
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            SendInputs(late, inputs);
            int lateId = late.LocalPlayerId;
            var run = new LateJoinRun { Form = key, FullStateTick = late.Engine.CurrentTick, JoinTick = FindJoinTick(Host.Engine) };
            Assert.Greater(run.JoinTick, run.FullStateTick, "precondition: the host holds the join command, ahead of the full state");

            var peers = new List<TestPeer> { Host, G1, G2, late };
            var first = peers.ToDictionary(p => p, p => new Dictionary<int, bool>());
            var last = peers.ToDictionary(p => p, p => new Dictionary<int, bool>());
            var resyncsBefore = peers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            foreach (var peer in peers)
            {
                var p = peer;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Simulation.OnTickCommands = (tick, commands) =>
                {
                    bool ran = commands.Any(c => c.PlayerId == lateId && !(c is PlayerJoinCommand));
                    if (!first[p].ContainsKey(tick))
                        first[p][tick] = ran;
                    last[p][tick] = ran;
                };
            }
            late.Engine.OnCatchupComplete += () =>
            {
                if (run.CatchupEndTick >= 0)
                    return;
                run.CatchupEndTick = late.Engine.CurrentTick;
                run.JoinHeldAtTheCatchupEnd = FindJoinTick(late.Engine) == run.JoinTick;
            };
            var serializer = new MessageSerializer();
            int latePeerId = late.Transport.LocalPeerId;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (peerId == latePeerId && serializer.Deserialize(data, length) is CommandMessage message
                    && message.PlayerId == lateId && message.Tick < run.JoinTick)
                    run.LateSentBelowTheJoinTick++;
            };
            Host.NetworkService.OnCommandReceived += command =>
            {
                if (late.Transport.IsConnected || command.PlayerId != lateId || !(command is EmptyCommand))
                    return;
                run.HostFilled++;
                if (command.Tick < run.JoinTick)
                    run.HostFilledBelowTheJoinTick++;
            };
            G1.Transport.LinkLatencyFrames = g1Latency;
            late.Transport.LinkLatencyFrames = lateLatency;

            for (int i = 0; i < hold; i++)
                TickWithout(late);
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == dropFrame)
                {
                    run.HostTickAtDrop = Host.Engine.CurrentTick;
                    run.CatchingUpAtDrop = _h.IsCatchingUp(late);
                    late.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(late.NetworkService, reconnect ? 0L : long.MaxValue / 4);
                }
                _h.Tick();
                if (dropFrame > 0)
                    RunWhileDisconnected(late);
                if (ageCooldowns)
                    AgeTheHostsWallClockCooldowns();
                if (late.Engine.CurrentTick < run.JoinTick && ActivePlayerIds(late).Contains(lateId))
                    run.LateHeldItselfInItsRosterBeforeTheJoinTick = true;
                foreach (var c in (List<ICommand>)PendingCommandsField.GetValue(late.Engine))
                {
                    if (c.PlayerId == lateId && c.Tick < run.JoinTick)
                        run.LatePredictedItselfBeforeTheJoinTick++;
                }
            }

            int verified = peers.Min(p => p.Engine.LastVerifiedTick);
            for (int t = run.FullStateTick; t < run.JoinTick && t <= verified; t++)
            {
                run.TicksCheckedBeforeTheJoinTick++;
                var ranFirst = peers.Where(p => first[p].TryGetValue(t, out bool ran) && ran).ToList();
                var ranLast = peers.Where(p => last[p].TryGetValue(t, out bool ran) && ran).ToList();
                if (ranFirst.Count > 0)
                    run.SlotsRunBeforeTheJoinTickFirst++;
                if (ranLast.Count > 0)
                    run.SlotsRunBeforeTheJoinTickLast++;
                if ((ranFirst.Count > 0 || ranLast.Count > 0) && run.Example == null)
                    run.Example = $"t{t} first [{string.Join(",", ranFirst.Select(p => "p" + p.LocalPlayerId))}] last [{string.Join(",", ranLast.Select(p => "p" + p.LocalPlayerId))}]";
            }
            run.ResyncRequests = peers.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]);
            run.Stopped = string.Join(", ", peers.Where(p => !Follows(p, Math.Max(lateLatency, g1Latency))).Select(Describe));

            Runs[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        static void AssertNoSlotsBeforeTheJoinTick(LateJoinRun run)
        {
            Assert.Greater(run.TicksCheckedBeforeTheJoinTick, 0, $"precondition: every peer verified a tick before the join tick {run}");
            Assert.AreEqual(0, run.SlotsRunBeforeTheJoinTickFirst, $"ticks before the join tick at which a peer first ran a command of the late joiner {run}");
            Assert.AreEqual(0, run.SlotsRunBeforeTheJoinTickLast, $"ticks before the join tick at which a peer last ran a command of the late joiner {run}");
        }

        static void AssertKeepsVerifying(LateJoinRun run)
        {
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.IsTrue(run.Follows, $"a peer does not follow the host {run}");
        }

        // The late joiner's link, g1's or both carry messages late.
        static IEnumerable<TestCaseData> LateLinks()
        {
            foreach (bool tracking in new[] { false, true })
            {
                foreach (int joinDelay in new[] { ShortJoinDelayTicks, LongJoinDelayTicks })
                {
                    foreach (var (lateLatency, g1Latency) in new[] { (0, 3), (3, 0), (3, 3) })
                    {
                        foreach (string inputs in new[] { "none", "alt" })
                            yield return new TestCaseData(tracking, joinDelay, lateLatency, g1Latency, inputs);
                    }
                }
            }
        }

        // T1 — the empty commands the late joiner sends as its catch-up ends, with its link or g1's carrying messages late.
        [TestCaseSource(nameof(LateLinks))]
        public void ALateJoinersSlotsBeforeItsJoinTick_RunOnNoPeer_WhenALinkCarriesThemLate(bool tracking, int joinDelay, int lateLatency, int g1Latency, string inputs)
        {
            var run = RunALateJoin(tracking, joinDelay, hold: 0, lateLatency, g1Latency, inputs);

            Assert.Less(run.CatchupEndTick, run.JoinTick, $"precondition: the catch-up ended before the join tick {run}");
            AssertNoSlotsBeforeTheJoinTick(run);
            AssertKeepsVerifying(run);
        }

        // T2 — a catch-up as long as the 60 frames the late joiner was held back.
        [Test]
        public void ALateJoinersSlotsBeforeItsJoinTick_RunOnNoPeer_AfterALongCatchup(
            [Values(false, true)] bool tracking,
            [Values(0, 3)] int lateLatency,
            [Values(0, 3)] int g1Latency,
            [Values("none", "alt")] string inputs)
        {
            var run = RunALateJoin(tracking, LongJoinDelayTicks, HoldFrames, lateLatency, g1Latency, inputs);

            Assert.GreaterOrEqual(run.CatchupEndTick - run.FullStateTick, HoldFrames, $"precondition: the catch-up covers the frames the late joiner was held back {run}");
            Assert.Less(run.CatchupEndTick, run.JoinTick, $"precondition: the catch-up ended before the join tick {run}");
            AssertNoSlotsBeforeTheJoinTick(run);
            AssertKeepsVerifying(run);
        }

        // T4 — the late joiner's link fails during its catch-up, before its join tick, and comes back; g1's link carries
        // messages late, so the host's fills for the late joiner reach g1 after it ran their ticks.
        [Test]
        public void ALateJoinersSlotsBeforeItsJoinTick_RunOnNoPeer_WhenItsLinkFailsBeforeIt(
            [Values(false, true)] bool tracking,
            [Values(3, 6)] int g1Latency,
            [Values("none", "alt")] string inputs)
        {
            var run = RunALateJoin(tracking, LongJoinDelayTicks, HoldFrames, 0, g1Latency, inputs, dropFrame: 10, reconnect: true, frames: 420, ageCooldowns: true);

            Assert.Less(run.HostTickAtDrop, run.JoinTick, $"precondition: the link failed before the join tick {run}");
            Assert.IsTrue(run.CatchingUpAtDrop, $"precondition: the late joiner was catching up when its link failed {run}");
            AssertNoSlotsBeforeTheJoinTick(run);
            AssertKeepsVerifying(run);
        }

        // T5 — a simulation that does not report participants keeps the late joiner in its own roster before its join
        // tick: it neither runs nor predicts itself there, including when its buffer does not hold the join as its
        // catch-up ends.
        [Test]
        public void ALateJoinerThatKeepsItselfInItsRoster_NeitherRunsNorPredictsItselfBeforeItsJoinTick()
        {
            var runs = new List<LateJoinRun>();
            foreach (int joinDelay in new[] { ShortJoinDelayTicks, LongJoinDelayTicks })
            {
                foreach (var (lateLatency, g1Latency) in new[] { (0, 3), (3, 0), (3, 3) })
                {
                    foreach (string inputs in new[] { "none", "alt" })
                        runs.Add(RunALateJoin(false, joinDelay, 0, lateLatency, g1Latency, inputs, losesWhatCameBeforeTheSession: true));
                }
            }
            foreach (int g1Latency in new[] { 3, 6 })
            {
                foreach (string inputs in new[] { "none", "alt" })
                    runs.Add(RunALateJoin(false, LongJoinDelayTicks, HoldFrames, 0, g1Latency, inputs, dropFrame: 10, reconnect: true, frames: 420, ageCooldowns: true, losesWhatCameBeforeTheSession: true));
            }

            Assert.IsTrue(runs.Any(r => !r.JoinHeldAtTheCatchupEnd), "precondition: in some run the late joiner's buffer does not hold the join as its catch-up ends");
            foreach (var run in runs)
            {
                Assert.IsTrue(run.LateHeldItselfInItsRosterBeforeTheJoinTick, $"precondition: the late joiner's roster holds itself before the join tick {run}");
                AssertNoSlotsBeforeTheJoinTick(run);
                Assert.AreEqual(0, run.LatePredictedItselfBeforeTheJoinTick, $"the late joiner predicted itself before the join tick {run}");
                Assert.IsTrue(run.Follows, $"a peer does not follow the host {run}");
            }
        }

        // T8 — what the late joiner sends from the end of its catch-up starts at its join tick, and the host's fills for a
        // late joiner whose link failed before its join tick, and that does not come back, start there too.
        [TestCase(ShortJoinDelayTicks, 0)]
        [TestCase(LongJoinDelayTicks, 0)]
        [TestCase(LongJoinDelayTicks, HoldFrames)]
        public void ALateJoinerSendsNothingBeforeItsJoinTick_AsItsCatchupEnds(int joinDelay, int hold)
        {
            var run = RunALateJoin(false, joinDelay, hold, 3, 0, "alt");

            Assert.Less(run.CatchupEndTick, run.JoinTick, $"precondition: the catch-up ended before the join tick {run}");
            Assert.AreEqual(0, run.LateSentBelowTheJoinTick, $"commands the late joiner sent for a tick before its join tick {run}");
        }

        [Test]
        public void TheHostFillsALateJoinerWhoseLinkFailedBeforeItsJoinTick_FromItsJoinTick(
            [Values(false, true)] bool tracking,
            [Values(3, 6)] int g1Latency,
            [Values("none", "alt")] string inputs)
        {
            var run = RunALateJoin(tracking, LongJoinDelayTicks, HoldFrames, 0, g1Latency, inputs, dropFrame: 10, reconnect: false, frames: 420, ageCooldowns: true);

            Assert.Less(run.HostTickAtDrop, run.JoinTick, $"precondition: the link failed before the join tick {run}");
            Assert.Greater(run.HostFilled, 0, $"precondition: the host filled the late joiner while its link was down {run}");
            Assert.AreEqual(0, run.HostFilledBelowTheJoinTick, $"empty commands the host filled in for a tick before the join tick {run}");
        }

        // ── A late joiner that reconnects before its join tick ──

        sealed class ReconnectRun
        {
            public string Form;
            public int JoinTick = -1, HostTickAtDrop = -1, FullStateTick = int.MinValue, Floor = int.MinValue;
            public bool PeerHeldItsJoinTick;
            public int InputsAimedBelowTheJoinTick;
            public int SentBelowTheJoinTick, RealsSentBelowTheJoinTick;
            public int LateArrivalsBelowTheJoinTick, ReachedAGuestAfterItRanTheTick;
            public int MismatchLast, MismatchLastAtTheJoinTick, ResyncRequests;
            public string Example;
            public string Stopped = "";

            public bool Follows => Stopped.Length == 0;

            public override string ToString()
                => $"[{Form}] J {JoinTick} drop@{HostTickAtDrop} FS {FullStateTick} floor {Floor} aimed<J {InputsAimedBelowTheJoinTick} sent<J {SentBelowTheJoinTick} (real {RealsSentBelowTheJoinTick}) " +
                   $"late<J {LateArrivalsBelowTheJoinTick} reached a guest late<J {ReachedAGuestAfterItRanTheTick} mismatch {MismatchLast} (at J {MismatchLastAtTheJoinTick}) resync {ResyncRequests} stopped [{Stopped}]{(Example != null ? " " + Example : "")}";
        }

        // A late joiner (join delay 120) held back for 60 frames, so it has a catch-up ahead of it, loses its link at
        // `dropFrame` and comes back `hold` frames later: a new app through a connection (cold), or the same app within the
        // session. g2's and the late joiner's links carry their messages late. Records what each peer last verified the
        // late joiner's slots as, the join tick's slot apart, the late joiner's commands the host takes from its link
        // once it comes back, and those for a tick before its join tick that reach a guest after it ran the tick. Within
        // the session, once the late joiner comes back, each guest is handed a command of the late joiner for each tick
        // before the join tick right after it ran the tick.
        ReconnectRun RunALateJoinerThatReconnects(bool tracking, int dropFrame, int hold, int g2Latency, int lateLatency, bool cold, int frames = 600)
        {
            string key = $"{(cold ? "cold" : "within the session")} tracking {tracking} drop {dropFrame} hold {hold} g2 latency {g2Latency} late latency {lateLatency}";
            if (ReconnectRuns.TryGetValue(key, out var cached))
                return cached;

            Start(tracking, LongJoinDelayTicks, 0);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt");
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            SendInputs(late, "alt");
            int lateId = late.LocalPlayerId;
            var run = new ReconnectRun { Form = key, JoinTick = FindJoinTick(Host.Engine) };
            Assert.Greater(run.JoinTick, 0, "precondition: the host holds the join command");

            var seen = new Dictionary<TestPeer, int>();
            var lastSlot = new Dictionary<TestPeer, Dictionary<int, string>>();
            void Watch(TestPeer peer)
            {
                var p = peer;
                seen[p] = p.Engine.LastVerifiedTick;
                lastSlot[p] = new Dictionary<int, string>();
                p.Engine.OnMatchReset += r =>
                {
                    p.Simulation.AlignTick(p.Engine.CurrentTick);
                    seen[p] = p.Engine.LastVerifiedTick;
                };
                p.Engine.OnResyncCompleted += t =>
                {
                    p.Simulation.AlignTick(p.Engine.CurrentTick);
                    seen[p] = p.Engine.LastVerifiedTick;
                };
            }
            void Track()
            {
                foreach (var p in _h.AllPeers)
                {
                    if (!seen.ContainsKey(p) || !p.Transport.IsConnected)
                        continue;
                    int verified = p.Engine.LastVerifiedTick;
                    if (verified < seen[p])
                    {
                        seen[p] = verified;
                        continue;
                    }
                    for (int t = seen[p] + 1; t <= verified; t++)
                        lastSlot[p][t] = Slot(p, t, lateId);
                    seen[p] = verified;
                }
            }
            foreach (var peer in _h.AllPeers)
                Watch(peer);
            var resyncsBefore = _h.AllPeers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            var known = new HashSet<int>(_h.AllPeers.Select(p => p.Transport.LocalPeerId));
            var serializer = new MessageSerializer();
            int latePeerId = late.Transport.LocalPeerId;
            bool reconnected = false;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                bool fromTheLateJoiner = cold ? !known.Contains(peerId) : peerId == latePeerId;
                if (!fromTheLateJoiner)
                    return;
                if (!(serializer.Deserialize(data, length) is CommandMessage message) || message.PlayerId != lateId || message.Tick >= run.JoinTick)
                    return;
                if (Host.Engine.CurrentTick > message.Tick)
                    run.LateArrivalsBelowTheJoinTick++;
                if (reconnected)
                {
                    run.SentBelowTheJoinTick++;
                    var command = new SpanReader(message.CommandDataSpan);
                    if (_commandFactory.DeserializeCommandRaw(ref command) is ICommand decoded && !(decoded is EmptyCommand))
                        run.RealsSentBelowTheJoinTick++;
                }
            };

            int hostPeerId = Host.Transport.LocalPeerId;
            foreach (var guest in new[] { G1, G2 })
            {
                var g = guest;
                g.Transport.OnDataReceived += (peerId, data, length) =>
                {
                    if (peerId == hostPeerId && serializer.Deserialize(data, length) is CommandMessage message
                        && message.PlayerId == lateId && message.Tick < run.JoinTick && g.Engine.CurrentTick > message.Tick)
                        run.ReachedAGuestAfterItRanTheTick++;
                };
            }
            for (int i = 0; i < HoldFrames; i++)
            {
                TickWithout(late);
                Track();
            }
            G2.Transport.LinkLatencyFrames = g2Latency;
            late.Transport.LinkLatencyFrames = lateLatency;
            var current = late;
            var targets = new List<int>();
            var injectedUpTo = new Dictionary<TestPeer, int> { [G1] = int.MinValue, [G2] = int.MinValue };
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == dropFrame)
                {
                    run.HostTickAtDrop = Host.Engine.CurrentTick;
                    late.Transport.Disconnect();
                    if (!cold)
                        LastTransportReconnectField.SetValue(late.NetworkService, long.MaxValue / 4);
                }
                if (frame == dropFrame + hold)
                {
                    reconnected = true;
                    if (cold)
                    {
                        var transport = new TestTransport();
                        current = _h.ColdReconnectGuest(late, transport, insideConnectionCallback: false, deterministicHash: true);
                        run.FullStateTick = current.Engine.CurrentTick;
                        run.Floor = CommandFloor(current);
                        run.PeerHeldItsJoinTick = FindJoinTick(current.Engine) == run.JoinTick;
                        Watch(current);
                        SendInputs(current, "alt", targets);
                        transport.LinkLatencyFrames = lateLatency;
                    }
                    else
                    {
                        LastTransportReconnectField.SetValue(late.NetworkService, 0L);
                    }
                }
                AgeTheHostsWallClockCooldowns();
                _h.Tick();
                if (!cold)
                    RunWhileDisconnected(late);
                if (!cold && reconnected)
                {
                    foreach (var guest in new[] { G1, G2 })
                    {
                        int ran = guest.Engine.CurrentTick - 1;
                        if (ran < run.JoinTick && ran > injectedUpTo[guest] && Buffer(guest.Engine).JoinTickOf(lateId) == run.JoinTick)
                        {
                            Receive(guest, CommandOf(lateId, ran));
                            injectedUpTo[guest] = ran;
                            run.ReachedAGuestAfterItRanTheTick++;
                        }
                    }
                }
                Track();
            }

            run.InputsAimedBelowTheJoinTick = targets.Count(t => t < run.JoinTick);
            foreach (var kv in lastSlot[current])
            {
                if (lastSlot[Host].TryGetValue(kv.Key, out var host) && host != kv.Value)
                {
                    if (kv.Key == run.JoinTick)
                    {
                        run.MismatchLastAtTheJoinTick++;
                        continue;
                    }
                    run.MismatchLast++;
                    run.Example = run.Example ?? $"t{kv.Key} host [{host}] late joiner [{kv.Value}]";
                }
            }
            run.ResyncRequests = _h.AllPeers.Sum(p => p.Engine.ResyncRequestTotalCount - (resyncsBefore.TryGetValue(p, out int before) ? before : 0));
            run.Stopped = string.Join(", ", _h.AllPeers.Where(p => !Follows(p, Math.Max(g2Latency, lateLatency))).Select(Describe));

            ReconnectRuns[key] = run;
            _h.Reset();
            _h = null;
            TestTransport.Reset();
            return run;
        }

        static readonly ICommandFactory _commandFactory = new CommandFactory();

        // T6 — the forms in which a late joiner that reconnected within the session before its join tick desynced the
        // others: its slots before the join tick reached them after they ran those ticks.
        [TestCase(false, 1, 10, 3, 0)]
        [TestCase(false, 5, 2, 0, 3)]
        [TestCase(true, 30, 0, 0, 0)]
        [TestCase(true, 30, 0, 0, 3)]
        [TestCase(true, 30, 0, 3, 0)]
        [TestCase(true, 30, 0, 3, 3)]
        [TestCase(true, 30, 2, 0, 0)]
        [TestCase(true, 30, 2, 0, 3)]
        [TestCase(true, 30, 2, 3, 0)]
        [TestCase(true, 30, 2, 3, 3)]
        public void ALateJoinerReconnectedWithinTheSessionBeforeItsJoinTick_KeepsEveryPeerVerifying(bool tracking, int dropFrame, int hold, int g2Latency, int lateLatency)
        {
            var run = RunALateJoinerThatReconnects(tracking, dropFrame, hold, g2Latency, lateLatency, cold: false);

            Assert.Less(run.HostTickAtDrop, run.JoinTick, $"precondition: the link failed before the join tick {run}");
            Assert.Greater(run.ReachedAGuestAfterItRanTheTick, 0, $"precondition: a command of the late joiner for a tick before its join tick reached a guest after it ran the tick {run}");
            Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
            Assert.AreEqual(0, run.MismatchLast, $"the late joiner's slots other than at the join tick differ from the host's at the last verification {run}");
            Assert.IsTrue(run.Follows, $"a peer does not follow the host {run}");
        }

        // T11 · T8 — a late joiner whose app restarts before its join tick: the new app holds the join tick from the host's
        // accept, as its command floor and its own join tick.
        [Test]
        public void ALateJoinersNewApp_BeforeItsJoinTick_HoldsItsJoinTick_AndKeepsEveryPeerVerifying(
            [Values(false, true)] bool tracking,
            [Values(1, 5, 30)] int dropFrame)
        {
            var runs = new List<ReconnectRun>();
            foreach (int hold in new[] { 0, 2, 10 })
            {
                foreach (int g2Latency in new[] { 0, 3 })
                {
                    foreach (int lateLatency in new[] { 0, 3 })
                        runs.Add(RunALateJoinerThatReconnects(tracking, dropFrame, hold, g2Latency, lateLatency, cold: true));
                }
            }

            foreach (var run in runs)
            {
                Assert.Less(run.HostTickAtDrop, run.JoinTick, $"precondition: the link failed before the join tick {run}");
                Assert.Less(run.FullStateTick, run.JoinTick, $"precondition: the new app's full state is before the join tick {run}");
                Assert.Greater(run.InputsAimedBelowTheJoinTick, 0, $"precondition: the new app made inputs that aim before the join tick {run}");
                Assert.AreEqual(run.JoinTick, run.Floor, $"the new app's command floor {run}");
                Assert.AreEqual(0, run.RealsSentBelowTheJoinTick, $"inputs the new app sent for a tick before the join tick {run}");
                Assert.AreEqual(0, run.SentBelowTheJoinTick, $"commands the new app sent for a tick before the join tick {run}");
                Assert.AreEqual(0, run.ResyncRequests, $"resync requests {run}");
                Assert.AreEqual(0, run.MismatchLast, $"the late joiner's slots other than at the join tick differ from the host's at the last verification {run}");
                Assert.IsTrue(run.Follows, $"a peer does not follow the host {run}");
            }
        }

        // ── The engine ──

        // A late joiner whose join reached g1, before its join tick.
        TestPeer ALateJoinerWhoseJoinReachedG1(bool tracking, int joinDelay)
        {
            Start(tracking, joinDelay, QuorumMissDropTicks);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int joinTick = FindJoinTick(Host.Engine);
            for (int i = 0; i < 200 && FindJoinTick(G1.Engine) != joinTick; i++)
                _h.Tick();
            Assert.Less(late.Engine.CurrentTick, joinTick, "precondition: the late joiner is before its join tick");
            return late;
        }

        // T7 (a) — on arrival and in a catch-up.
        [Test]
        public void ACommandOfAPlayerBeforeItsJoinTick_IsNotTaken_OnArrivalOrInACatchup()
        {
            var late = ALateJoinerWhoseJoinReachedG1(false, LongJoinDelayTicks);
            int lateId = late.LocalPlayerId;
            int joinTick = FindJoinTick(Host.Engine);
            Assert.AreEqual(joinTick, FindJoinTick(G1.Engine), "precondition: g1 holds the join at the host's join tick");

            Receive(G1, CommandOf(lateId, joinTick - 1));
            G1.Engine.ReceiveConfirmedCommand(CommandOf(lateId, joinTick - 2));
            Receive(G1, CommandOf(lateId, joinTick));
            G1.Engine.ReceiveConfirmedCommand(CommandOf(lateId, joinTick + 1));

            Assert.IsFalse(Holds(G1, lateId, joinTick - 1), "a command that arrived for the tick before the join tick");
            Assert.IsFalse(Holds(G1, lateId, joinTick - 2), "a command a catch-up brought for a tick before the join tick");
            Assert.IsTrue(Holds(G1, lateId, joinTick), "a command that arrived for the join tick");
            Assert.IsTrue(Holds(G1, lateId, joinTick + 1), "a command a catch-up brought for the tick after the join tick");
        }

        // T7 (a) — the own command of a late joiner that holds its join tick, as an app restarted to reconnect does, and
        // the players' rosters around the join tick.
        [Test]
        public void ALateJoinersOwnCommandBeforeItsJoinTick_IsNotTaken_AndNoRosterHoldsItThere()
        {
            var late = ALateJoinerWhoseJoinReachedG1(false, LongJoinDelayTicks);
            int lateId = late.LocalPlayerId;
            int joinTick = FindJoinTick(Host.Engine);
            Buffer(late.Engine).SetJoinTick(lateId, joinTick);
            CommandFloorField.SetValue(late.Engine, 0);

            Receive(late, CommandOf(lateId, joinTick - 1));
            Receive(late, CommandOf(lateId, joinTick));

            Assert.IsFalse(Holds(late, lateId, joinTick - 1), "its own command for the tick before the join tick");
            Assert.IsTrue(Holds(late, lateId, joinTick), "its own command for the join tick");
            foreach (var peer in new[] { Host, G1, late })
            {
                var active = ActivePlayerIds(peer);
                if (!active.Contains(lateId))
                    continue;
                CollectionAssert.DoesNotContain(RosterAt(peer, joinTick - 1), lateId, $"p{peer.LocalPlayerId}'s roster for the tick before the join tick");
                CollectionAssert.Contains(RosterAt(peer, joinTick), lateId, $"p{peer.LocalPlayerId}'s roster for the join tick");
            }
            Assert.Contains(lateId, ActivePlayerIds(late), "precondition: the late joiner keeps itself in its roster before its join tick");
        }

        // T7 (c) — a player that joined at the start, and one that reconnected within the session, have no join tick.
        [Test]
        public void ACommandOfAPlayerWithNoJoinTick_IsTakenAtAnyTick()
        {
            var late = ALateJoinerWhoseJoinReachedG1(false, LongJoinDelayTicks);
            int g2 = G2.LocalPlayerId;
            int tick = G1.Engine.CurrentTick + 30;
            Assert.AreEqual(int.MinValue, Buffer(G1.Engine).JoinTickOf(g2), "precondition: g2 has no join tick");
            Assert.Less(tick, FindJoinTick(Host.Engine), "precondition: the tick is before the late joiner's join tick");
            Assert.IsFalse(Holds(G1, g2, tick), "precondition: g1 holds nothing of g2's there");

            Receive(G1, CommandOf(g2, tick));

            Assert.IsTrue(Holds(G1, g2, tick), "g2's command");
            CollectionAssert.Contains(RosterAt(G1, tick), g2, "g1's roster");
        }

        // T7 (d) — before its buffer holds its join, the late joiner's own join tick is its command floor.
        [Test]
        public void ALateJoinerThatDoesNotYetHoldItsJoin_TakesItsCommandFloorForItsJoinTick()
        {
            Start(false, LongJoinDelayTicks, QuorumMissDropTicks);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int lateId = late.LocalPlayerId;
            int joinTick = FindJoinTick(Host.Engine);
            Assert.AreEqual(-1, FindJoinTick(late.Engine), "precondition: the late joiner does not hold its join");
            Assert.AreEqual(joinTick, CommandFloor(late), "precondition: the command floor is the host's join tick");
            Assert.Contains(lateId, ActivePlayerIds(late), "precondition: the late joiner keeps itself in its roster");

            Receive(late, CommandOf(lateId, joinTick - 1));
            Receive(late, CommandOf(lateId, joinTick));

            Assert.IsFalse(Holds(late, lateId, joinTick - 1), "its own command for the tick before the floor");
            Assert.IsTrue(Holds(late, lateId, joinTick), "its own command for the floor");
            CollectionAssert.DoesNotContain(RosterAt(late, joinTick - 1), lateId, "its roster for the tick before the floor");
            CollectionAssert.Contains(RosterAt(late, joinTick), lateId, "its roster for the floor");
        }

        // T7 (e) — after its catch-up, the late joiner sends no automatic empty input for a tick before its join tick, and
        // its first input goes to the join tick.
        [Test]
        public void ALateJoinersAutomaticEmptyInputBeforeItsJoinTick_IsNotSent_AndItsFirstInputGoesToTheJoinTick()
        {
            Start(false, LongJoinDelayTicks, QuorumMissDropTicks);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int lateId = late.LocalPlayerId;
            int joinTick = FindJoinTick(Host.Engine);
            int sentBelow = 0, sent = 0;
            late.NetworkService.OnCommandReceived += command =>
            {
                if (command.PlayerId != lateId || command is ISystemCommand)
                    return;
                sent++;
                if (command.Tick < joinTick)
                    sentBelow++;
            };
            int catchUpEndTick = -1;
            late.Engine.OnCatchupComplete += () => catchUpEndTick = late.Engine.CurrentTick;
            for (int i = 0; i < 200 && catchUpEndTick < 0; i++)
                _h.Tick();
            for (int i = 0; i < 20; i++)
                _h.Tick();

            Assert.GreaterOrEqual(catchUpEndTick, 0, "precondition: the catch-up ended");
            Assert.Less(late.Engine.CurrentTick + late.Engine.InputDelay + late.Engine.RecommendedExtraDelay, joinTick,
                "precondition: the late joiner's automatic empty input aims before its join tick");
            Assert.AreEqual(0, sentBelow, "commands the late joiner sent for a tick before its join tick");
            Assert.Less(LastSentCmdTick(late), 0, "the late joiner issued an input");

            var first = CommandPool.Get<ColdReconnectACommand>();
            late.Engine.InputCommand(first);
            Assert.AreEqual(joinTick, first.Tick, "the late joiner's first input");
        }

        // T10 — a server-driven client stores the server's commands as they come.
        [Test]
        public void AServerDrivenClientInACatchup_TakesAPlayersCommandBeforeItsJoinTick()
        {
            var simulation = new TestSimulation();
            var engine = new KlothoEngine(new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 25, MaxRollbackTicks = 50 }, new SessionConfig());
            engine.Initialize(simulation, new LogCapture());
            engine.SetCommandFactory(_commandFactory);
            IsCatchingUpField.SetValue(engine, true);
            const int playerId = 3, joinTick = 10;
            var join = CommandPool.Get<PlayerJoinCommand>();
            join.Tick = joinTick;
            join.JoinedPlayerId = playerId;

            HandleVerifiedStateReceivedMethod.Invoke(engine, new object[] { 1, new List<ICommand> { join, CommandOf(playerId, joinTick - 5) }, 0L });

            Assert.AreEqual(joinTick, Buffer(engine).JoinTickOf(playerId), "precondition: the client holds the player's join tick");
            Assert.IsTrue(Buffer(engine).HasCommandForTick(joinTick - 5, playerId), "the player's command before its join tick");
        }
    }
}
