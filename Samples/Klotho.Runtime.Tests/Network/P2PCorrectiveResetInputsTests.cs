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
    [KlothoSerializable(9407)]
    public partial class CorrectiveResetProbeACommand : CommandBase { }

    [KlothoSerializable(9408)]
    public partial class CorrectiveResetProbeBCommand : CommandBase { }

    /// <summary>
    /// Peer-to-peer corrective reset — the host broadcasts its state at tick T and applies it itself. Every peer keeps
    /// the commands it holds at T and later: the inputs the players already sent for those ticks and a pending
    /// PlayerJoinCommand. The host and every guest, a late joiner and a spectator keep verifying, the join runs once,
    /// and a guest whose input differs from frame to frame does not desync.
    /// </summary>
    [TestFixture]
    public class P2PCorrectiveResetInputsTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 6;
        const int FramesAfterReset = 300;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo ActiveIdsField = typeof(KlothoEngine).GetField("_activePlayerIds", Priv);
        static readonly FieldInfo SpectatorBootstrappedField = typeof(KlothoEngine).GetField("_spectatorBootstrapped", Priv);
        static readonly FieldInfo SpectatorConfirmedTickField = typeof(KlothoEngine).GetField("_spectatorLastConfirmedTick", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        Dictionary<TestPeer, int> _desyncs;

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static string Roster(KlothoEngine engine) => string.Join(",", (List<int>)ActiveIdsField.GetValue(engine));

        static int JoinsAt(KlothoEngine engine, int tick)
            => Buffer(engine).GetCommandList(tick).Count(c => c is PlayerJoinCommand);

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

        void Start(bool hashCommands, int g1LinkLatencyFrames = 0, SimulationConfig simulationConfig = null)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            if (simulationConfig != null)
                _h.WithSimulationConfig(simulationConfig);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            Host.Simulation.UseDeterministicHash = hashCommands;
            G1.Simulation.UseDeterministicHash = hashCommands;
            G2.Simulation.UseDeterministicHash = hashCommands;
            _h.StartPlaying();
            G1.Transport.LinkLatencyFrames = g1LinkLatencyFrames;
            Run(20);
            _log.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        void Run(int frames, Action eachFrame = null)
        {
            for (int i = 0; i < frames; i++)
            {
                _h.Tick();
                eachFrame?.Invoke();
            }
        }

        // Frames in which `frozen` neither receives nor runs.
        void RunExcept(TestPeer frozen, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                TestTransport.AdvanceFrame();
                foreach (var p in _h.AllPeers)
                    if (p != frozen && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                        p.NetworkService.Update();
                foreach (var p in _h.AllPeers)
                    if (p != frozen && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                        p.Engine.Update(0.025f);
            }
        }

        // Corrective reset at the host's current tick; returns that tick.
        int CorrectiveReset()
        {
            int tick = Host.Engine.CurrentTick;
            Assert.IsTrue((bool)CorrectiveResetMethod.Invoke(Host.Engine, new object[] { tick }),
                "precondition: the host broadcast a corrective reset");
            return tick;
        }

        void WatchDesyncs()
        {
            _desyncs = new Dictionary<TestPeer, int>();
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                _desyncs[p] = 0;
                p.Engine.OnDesyncDetected += (local, remote) => _desyncs[p]++;
            }
        }

        // Each of the peer's frames sends one of two command types in turn, so an input made again for a tick it
        // already sent differs from the first.
        static void SendInputsThatDiffer(TestPeer peer)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                ICommand command = (n++ % 2 == 0)
                    ? (ICommand)CommandPool.Get<CorrectiveResetProbeACommand>()
                    : CommandPool.Get<CorrectiveResetProbeBCommand>();
                peer.Engine.InputCommand(command);
            };
        }

        // Runs the session on and requires the host to keep verifying past the reset tick and every peer to end within
        // a few ticks of it.
        void AssertEveryPeerFollowsTheHost(int resetTick, int frames = FramesAfterReset)
        {
            Run(frames);
            int hostVerified = Host.Engine.LastVerifiedTick;
            Assert.GreaterOrEqual(hostVerified, resetTick + frames / 2,
                $"the host stopped verifying after the reset at {resetTick}: it has ticks {DescribeAround(Host.Engine, hostVerified + 1)}");
            var peers = _h.AllPeers.ToList();
            for (int i = 0; i < peers.Count; i++)
            {
                var engine = peers[i].Engine;
                Assert.GreaterOrEqual(engine.LastVerifiedTick, hostVerified - FollowSlackTicks,
                    $"peer {i} (player {engine.LocalPlayerId}) stopped verifying after the reset at {resetTick}: " +
                    $"it has ticks {DescribeAround(engine, engine.LastVerifiedTick + 1)}, the host verified {hostVerified}");
            }
        }

        static string DescribeAround(KlothoEngine engine, int tick)
            => string.Join(" ; ", Enumerable.Range(tick, 2).Select(t =>
                $"t{t}=[{string.Join(" ", Buffer(engine).GetCommandList(t).Select(c => $"{c.CommandTypeId}:{c.PlayerId}"))}]"));

        void AssertNoErrors()
        {
            var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), "errors: " + string.Join(" | ", errors));
        }

        int CountLog(string text) => _log.Entries.Count(e => e.Message.Contains(text));

        // ── Every peer keeps verifying ──

        [TestCase(0)]
        [TestCase(3)]
        public void EveryPeer_FollowsTheHost_AfterACorrectiveReset(int g1LinkLatencyFrames)
        {
            Start(hashCommands: true, g1LinkLatencyFrames);
            int matchResets = 0;
            G1.Engine.OnMatchReset += reason => matchResets++;
            int resyncsBefore = G1.Engine.ResyncRequestTotalCount;

            int resetTick = CorrectiveReset();

            AssertEveryPeerFollowsTheHost(resetTick);
            Assert.AreEqual(1, matchResets, "the guest did not reset its match exactly once");
            Assert.AreEqual(resyncsBefore, G1.Engine.ResyncRequestTotalCount, "the guest requested a resync after the reset");
            AssertNoErrors();
        }

        // Its input reaches two ticks further ahead than the host's, so at the reset it has sent input the host's own
        // lead does not reach.
        [TestCase(0, false)]
        [TestCase(3, true)]
        public void AGuestWhoseLeadIsLongerThanTheHosts_FollowsTheHost_AfterACorrectiveReset(int g1LinkLatencyFrames, bool hashCommands)
        {
            Start(hashCommands, g1LinkLatencyFrames);
            G2.Engine.ApplyExtraDelay(2, ExtraDelaySource.DynamicPush);
            Assert.AreEqual(2, G2.Engine.RecommendedExtraDelay, "precondition: the extra delay applied");
            Assert.AreEqual(0, Host.Engine.RecommendedExtraDelay, "precondition: the host's lead is the shorter one");
            Run(20);

            int resetTick = CorrectiveReset();

            AssertEveryPeerFollowsTheHost(resetTick);
            AssertNoErrors();
        }

        // The guests ran three frames the host did not, so the inputs they sent for those ticks had not reached it.
        [Test]
        public void TheGuests_FollowTheHost_WhenTheHostWasBehindThemAtACorrectiveReset()
        {
            Start(hashCommands: true);
            RunExcept(Host, 3);
            Assert.Greater(G1.Engine.CurrentTick, Host.Engine.CurrentTick, "precondition: the guests are ahead of the host");

            int resetTick = CorrectiveReset();

            AssertEveryPeerFollowsTheHost(resetTick);
            AssertNoErrors();
        }

        [Test]
        public void AGuestThatWasBehind_FollowsTheHost_AfterACorrectiveReset()
        {
            Start(hashCommands: true);
            RunExcept(G1, 3);
            Assert.Less(G1.Engine.CurrentTick, Host.Engine.CurrentTick, "precondition: the guest is behind the host");

            int resetTick = CorrectiveReset();

            AssertEveryPeerFollowsTheHost(resetTick);
            AssertNoErrors();
        }

        // The reset moves a guest's tick back, so its next input lands on the last tick it already sent. The other
        // peers hold the input it sent first; the guest keeps that one too.
        [Test]
        public void InputsThatDiffer_DoNotDesyncAGuest_AcrossACorrectiveReset()
        {
            Start(hashCommands: true, g1LinkLatencyFrames: 3);
            SendInputsThatDiffer(Host);
            SendInputsThatDiffer(G1);
            SendInputsThatDiffer(G2);
            Run(20);
            WatchDesyncs();

            int resetTick = CorrectiveReset();

            AssertEveryPeerFollowsTheHost(resetTick);
            Assert.AreEqual("0,0,0", string.Join(",", _h.AllPeers.Select(p => _desyncs[p])), "a peer detected a desync");
            AssertNoErrors();
        }

        // ── A pending join ──

        [Test]
        public void APendingJoin_RunsOnEveryPeer_AfterACorrectiveReset()
        {
            Start(hashCommands: false);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host placed the join");
            Run(1);
            int g1Joins = 0, g2Joins = 0;
            G1.Simulation.OnPlayerJoinedNotification += id => g1Joins++;
            G2.Simulation.OnPlayerJoinedNotification += id => g2Joins++;

            int resetTick = CorrectiveReset();
            Assert.Less(resetTick, joinTick, "precondition: the reset comes before the join tick");
            Assert.AreEqual(1, JoinsAt(Host.Engine, joinTick), "the host does not hold the join after the reset");

            AssertEveryPeerFollowsTheHost(resetTick);
            Assert.AreEqual(1, g1Joins, "a guest did not run the join exactly once");
            Assert.AreEqual(1, g2Joins, "a guest did not run the join exactly once");
            Assert.AreEqual(Roster(Host.Engine), Roster(G1.Engine), "the guest's roster differs from the host's");
            Assert.AreEqual(Roster(Host.Engine), Roster(late.Engine), "the late joiner's roster differs from the host's");
            AssertNoErrors();
        }

        // The host serves a resyncing guest and a late joiner through catch-ups still registered when the reset comes.
        [TestCase(0)]
        [TestCase(3)]
        public void APeerWithARegisteredCatchUp_KeepsThePendingJoin_AndFollowsTheHost_AfterACorrectiveReset(int g1LinkLatencyFrames)
        {
            Start(hashCommands: false, g1LinkLatencyFrames);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host placed the join");
            int g1Joins = 0;
            G1.Simulation.OnPlayerJoinedNotification += id => g1Joins++;
            Run(1);
            RequestResyncMethod.Invoke(G1.Engine, null);
            for (int i = 0; i < 10 && _h.GetLateJoinCatchupsCount() < 2; i++)
                Run(1);
            Assert.AreEqual(2, _h.GetLateJoinCatchupsCount(), "precondition: the host serves both peers through a catch-up");

            int resetTick = CorrectiveReset();
            Assert.Less(resetTick, joinTick, "precondition: the reset comes before the join tick");

            AssertEveryPeerFollowsTheHost(resetTick);
            Assert.AreEqual(1, g1Joins, "the resyncing guest did not run the join exactly once");
            Assert.AreEqual(Roster(Host.Engine), Roster(G1.Engine), "the resyncing guest's roster differs from the host's");
            Assert.AreEqual(Roster(Host.Engine), Roster(late.Engine), "the late joiner's roster differs from the host's");
            AssertNoErrors();
        }

        // ── A spectator ──

        [Test]
        public void ASpectator_FollowsTheHost_AfterACorrectiveReset()
        {
            Start(hashCommands: false);
            var spectator = new Spectator(_log);
            for (int i = 0; i < 200 && !spectator.Bootstrapped; i++)
            {
                _h.Tick();
                spectator.Update();
            }
            Assert.IsTrue(spectator.Bootstrapped, "precondition: the spectator bootstrapped");
            for (int i = 0; i < 30; i++)
            {
                _h.Tick();
                spectator.Update();
            }

            int resetTick = CorrectiveReset();
            for (int i = 0; i < FramesAfterReset; i++)
            {
                _h.Tick();
                spectator.Update();
            }

            int hostVerified = Host.Engine.LastVerifiedTick;
            Assert.GreaterOrEqual(hostVerified, resetTick + FramesAfterReset / 2, $"the host stopped verifying after the reset at {resetTick}");
            Assert.GreaterOrEqual((int)SpectatorConfirmedTickField.GetValue(spectator.Engine), hostVerified - FollowSlackTicks,
                $"the spectator stopped confirming after the reset at {resetTick}; the host verified {hostVerified}");
        }

        // ── The first batch after the reset ──

        // The host batches its verified inputs for spectators and catch-ups every two ticks; a batch ends on an odd tick.
        const int BatchTicks = 2;

        Spectator StartSpectator()
        {
            var spectator = new Spectator(_log);
            for (int i = 0; i < 200 && !spectator.Bootstrapped; i++)
            {
                _h.Tick();
                spectator.Update();
            }
            Assert.IsTrue(spectator.Bootstrapped, "precondition: the spectator bootstrapped");
            Run(30, spectator.Update);
            return spectator;
        }

        void RunToHostTick(bool odd, Action eachFrame = null)
        {
            for (int i = 0; i < 4 && (Host.Engine.CurrentTick % BatchTicks == 1) != odd; i++)
                Run(1, eachFrame);
            Assert.AreEqual(odd, Host.Engine.CurrentTick % BatchTicks == 1, "precondition: the parity of the host's tick");
        }

        // Corrective reset at the host's current tick; returns that tick and records the batches the host makes after it.
        int CorrectiveResetRecordingBatches(List<(int start, int count)> batches, Action eachFrame = null)
        {
            _log.Clear();
            int resetTick = CorrectiveReset();
            Host.Engine.OnVerifiedInputBatchReady += (start, count, data, length) => batches.Add((start, count));
            Run(20, eachFrame);
            Assert.GreaterOrEqual(Host.Engine.LastVerifiedTick, resetTick + 4, "precondition: the host verified past the reset tick");
            Assert.IsNotEmpty(batches, "precondition: the host made a batch after the reset");
            return resetTick;
        }

        // An odd reset tick ends a batch whose first tick the host no longer holds.
        [Test]
        public void ACorrectiveResetAtAnOddTick_LeavesNoBatchSerializationWarning_WithASpectator()
        {
            Start(hashCommands: false);
            var spectator = StartSpectator();
            RunToHostTick(odd: true, spectator.Update);

            CorrectiveResetRecordingBatches(new List<(int start, int count)>(), spectator.Update);

            Assert.AreEqual(0, CountLog("FireBatch Serialization failed"), "the host could not build a batch after the reset");
        }

        [Test]
        public void TheFirstBatchAfterACorrectiveResetAtAnOddTick_StartsAtTheResetTick()
        {
            Start(hashCommands: false);
            var spectator = StartSpectator();
            RunToHostTick(odd: true, spectator.Update);
            var batches = new List<(int start, int count)>();

            int resetTick = CorrectiveResetRecordingBatches(batches, spectator.Update);

            Assert.AreEqual((resetTick, 1), batches[0], "the first batch after the reset is not the reset tick alone");
            Assert.GreaterOrEqual((int)SpectatorConfirmedTickField.GetValue(spectator.Engine), Host.Engine.LastVerifiedTick - FollowSlackTicks,
                $"the spectator stopped confirming after the reset at {resetTick}; the host verified {Host.Engine.LastVerifiedTick}");
        }

        [Test]
        public void ACorrectiveResetAtAnOddTick_LeavesNoBatchSerializationWarning_WithARegisteredCatchUp()
        {
            Start(hashCommands: false);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: false);
            int joinTick = FindJoinTick(Host.Engine);
            Assert.GreaterOrEqual(joinTick, 0, "precondition: the host placed the join");
            Run(1);
            RunToHostTick(odd: true);
            Assert.GreaterOrEqual(_h.GetLateJoinCatchupsCount(), 1, "precondition: the host serves the late joiner through a catch-up");

            int resetTick = CorrectiveResetRecordingBatches(new List<(int start, int count)>());
            Assert.Less(resetTick, joinTick, "precondition: the reset comes before the join tick");

            Assert.AreEqual(0, CountLog("FireBatch Serialization failed"), "the host could not build a batch after the reset");
            AssertEveryPeerFollowsTheHost(resetTick);
        }

        // An even reset tick starts a batch.
        [Test]
        public void TheFirstBatchAfterACorrectiveResetAtAnEvenTick_IsAWholeBatchFromTheResetTick()
        {
            Start(hashCommands: false);
            var spectator = StartSpectator();
            RunToHostTick(odd: false, spectator.Update);
            var batches = new List<(int start, int count)>();

            int resetTick = CorrectiveResetRecordingBatches(batches, spectator.Update);

            Assert.AreEqual(0, CountLog("FireBatch Serialization failed"), "the host could not build a batch after the reset");
            Assert.AreEqual((resetTick, BatchTicks), batches[0], "the first batch after the reset is not the two ticks from the reset tick");
        }

        // ── Reached through the recovery ladder ──

        // The guest's state hash disagrees until its first full state that does not match, so the sync check sends it
        // to a resync, the resync's state does not match, and the guest reports the failure to the host.
        [Test]
        public void ACorrectiveResetReachedThroughAFailedResync_LeavesEveryPeerFollowingTheHost()
        {
            Start(hashCommands: false);
            long agreedHash = Host.Simulation.StateHash;
            int applyMismatches = 0;
            G1.Simulation.StateHash = agreedHash + 1;
            G1.Engine.OnHashMismatch += (tick, local, remote) =>
            {
                applyMismatches++;
                G1.Simulation.StateHash = agreedHash;
            };
            int resetTick = -1;
            for (int i = 0; i < 2000 && resetTick < 0; i++)
            {
                _h.Tick();
                if (CountLog("[CorrectiveReset] broadcast") > 0)
                    resetTick = Host.Engine.CurrentTick;
            }
            Assert.GreaterOrEqual(resetTick, 0, "precondition: the host broadcast a corrective reset");
            Assert.AreEqual(1, applyMismatches, "precondition: the guest's resync state did not match once");

            AssertEveryPeerFollowsTheHost(resetTick);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EveryPeer_FollowsTheHost_AfterASecondCorrectiveReset(bool hashCommands)
        {
            Start(hashCommands, simulationConfig: new SimulationConfig { CorrectiveResetCooldownMs = 0 });
            G1.NetworkService.SendResyncFailureReport(G1.Engine.CurrentTick, ResyncFailureReason.ApplyMismatch, 1, 2);
            Run(150);
            Assert.AreEqual(1, CountLog("[CorrectiveReset] broadcast"), "precondition: the host broadcast the first reset");
            _log.Clear();

            int reportedAt = Host.Engine.CurrentTick;
            G1.NetworkService.SendResyncFailureReport(G1.Engine.CurrentTick, ResyncFailureReason.ApplyMismatch, 1, 2);

            AssertEveryPeerFollowsTheHost(reportedAt);
            Assert.AreEqual(1, CountLog("[CorrectiveReset] broadcast"), "precondition: the host broadcast the second reset");
            AssertNoErrors();
        }

        sealed class Spectator
        {
            public readonly TestTransport Transport = new TestTransport();
            public readonly SpectatorService Service = new SpectatorService();
            public readonly TestSimulation Simulation = new TestSimulation();
            public KlothoEngine Engine;

            public bool Bootstrapped => Engine != null && (bool)SpectatorBootstrappedField.GetValue(Engine);

            public Spectator(IKLogger logger)
            {
                var factory = new CommandFactory();
                Service.Initialize(Transport, factory, null, logger);
                ISimulationConfig simulationConfig = null;
                Service.OnSimulationConfigReceived += c => simulationConfig = c;
                Service.OnSessionConfigReceived += sessionConfig =>
                {
                    var engine = new KlothoEngine(simulationConfig, sessionConfig);
                    engine.Initialize(Simulation, logger);
                    engine.SetCommandFactory(factory);
                    Engine = engine;
                    Service.SetEngine(engine);
                    Service.OnSpectatorStarted += info => engine.StartSpectator(info);
                    Service.OnConfirmedInputReceived += (tick, cmd) => engine.ReceiveConfirmedCommand(cmd);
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
