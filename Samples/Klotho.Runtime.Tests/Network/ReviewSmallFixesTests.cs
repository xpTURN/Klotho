using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// Session edges of a peer-to-peer engine: Stop clears this session's own-command, late-join and catch-up state;
    /// the verified chain does not require this peer's own commands below its late-join command floor; an in-session
    /// resync's CatchupComplete goes with the full state that is applied, not one the retreat guard skips, or goes when
    /// the guest gives the resync up; a late joiner that left before its join tick is not required or predicted there.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class ReviewSmallFixesTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static FieldInfo EF(string n) => typeof(KlothoEngine).GetField(n, Priv);
        static readonly MethodInfo RosterAtMethod = typeof(KlothoEngine).GetMethod("RosterAt", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo HandleFullStateResponseMethod = typeof(KlothoNetworkService).GetMethod("HandleFullStateResponse", Priv);
        static readonly MethodInfo TryAdvanceChainMethod = typeof(KlothoEngine).GetMethod("TryAdvanceVerifiedChain", Priv);
        static readonly FieldInfo ExpectingResyncField = typeof(KlothoNetworkService).GetField("_expectingResyncFullState", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        int _seqBase;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void Start(int guests, SimulationConfig sim = null, Func<SessionConfig> session = null)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            if (sim != null) _h.WithSimulationConfig(sim);
            if (session != null) _h.WithSessionConfig(session);
            _h.CreateHost(4);
            for (int i = 0; i < guests; i++)
                _h.AddGuest();
            foreach (var p in _h.AllPeers)
                p.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _seqBase = 0;
        }

        void SendInputs(TestPeer peer)
        {
            int n = 0;
            int b = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                var a = CommandPool.Get<ColdReconnectACommand>();
                a.Seq = b + n++;
                peer.Engine.InputCommand(a);
            };
        }

        void AgeResponseCooldown()
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(_h.Host.NetworkService);
            foreach (var k in responses.Keys.ToList()) responses[k] -= 25;
        }

        static List<int> RosterAt(KlothoEngine e, int tick) => new List<int>((List<int>)RosterAtMethod.Invoke(e, new object[] { tick }));

        // ── late joiner gone before its join tick ───────────────────────────

        (int joined, int joinTick, TestPeer late) LateJoinThenLeave(bool prediction, int guestLink)
        {
            Start(2, sim: new SimulationConfig { UsePrediction = prediction }, session: () => new SessionConfig { LateJoinDelayTicks = 60, ReconnectTimeoutMs = 1 });
            var host = _h.Host;
            _h.Guests[0].Transport.LinkLatencyFrames = guestLink;
            foreach (var p in _h.AllPeers) SendInputs(p);
            int joinTick = -1, joined = -1;
            host.NetworkService.OnLateJoinPlayerAdded += (pid, jt) => { joined = pid; joinTick = jt; };
            var late = _h.AddLateJoinGuest();
            for (int i = 0; i < 200 && joined < 0; i++) _h.Tick();
            Assert.That(joined, Is.GreaterThanOrEqualTo(0), "precondition: the host took the late joiner");
            for (int i = 0; i < 10; i++) _h.Tick();
            Assert.That(host.CurrentTick, Is.LessThan(joinTick), "precondition: the late joiner leaves before its join tick");
            Assert.That(RosterAt(host.Engine, joinTick), Does.Contain(joined), "precondition: a listed late joiner is in the roster at its join tick");
            _h.DisconnectPeer(late);
            late.Transport.Disconnect();
            System.Threading.Thread.Sleep(5);
            return (joined, joinTick, late);
        }

        [TestCase(0)]
        [TestCase(4)]
        public void LateJoinerGoneBeforeItsJoinTick_WithoutPrediction_TheSessionGoesOn(int guestLink)
        {
            var (joined, joinTick, late) = LateJoinThenLeave(false, guestLink);
            int desync = 0;
            foreach (var p in _h.AllPeers) if (p != late) p.Engine.OnDesyncDetected += (a, b) => desync++;
            for (int i = 0; i < 400; i++) _h.TickExcept(late);
            var host = _h.Host;
            var g1 = _h.Guests[0];
            Assert.That(host.NetworkService.Players.Any(p => p.PlayerId == joined), Is.False, "precondition: the session no longer lists it");
            Assert.That(host.CurrentTick, Is.GreaterThan(joinTick + 300), "host");
            Assert.That(g1.CurrentTick, Is.GreaterThan(joinTick + 300), "guest");
            Assert.That(g1.Engine.LastVerifiedTick, Is.GreaterThan(joinTick + 200), "guest verified");
            Assert.That(desync, Is.Zero);
        }

        [Test]
        public void LateJoinerGoneBeforeItsJoinTick_WithPrediction_TheSessionGoesOn()
        {
            var (joined, joinTick, late) = LateJoinThenLeave(true, 0);
            int desync = 0;
            foreach (var p in _h.AllPeers) if (p != late) p.Engine.OnDesyncDetected += (a, b) => desync++;
            for (int i = 0; i < 400; i++) _h.TickExcept(late);
            Assert.That(_h.Host.CurrentTick, Is.GreaterThan(joinTick + 300));
            Assert.That(_h.Guests[0].CurrentTick, Is.GreaterThan(joinTick + 300));
            Assert.That(desync, Is.Zero);
        }

        [Test]
        public void ListedLateJoiner_IsInTheRosterAtItsJoinTick()
        {
            Start(2, sim: new SimulationConfig { UsePrediction = false }, session: () => new SessionConfig { LateJoinDelayTicks = 60 });
            var host = _h.Host;
            foreach (var p in _h.AllPeers) SendInputs(p);
            int joinTick = -1, joined = -1;
            host.NetworkService.OnLateJoinPlayerAdded += (pid, jt) => { joined = pid; joinTick = jt; };
            var late = _h.AddLateJoinGuest();
            for (int i = 0; i < 200 && joined < 0; i++) _h.Tick();
            Assert.That(joined, Is.GreaterThanOrEqualTo(0), "precondition");
            for (int i = 0; i < 10; i++) _h.Tick();
            Assert.That(host.CurrentTick, Is.LessThan(joinTick), "precondition");
            Assert.That(RosterAt(host.Engine, joinTick), Does.Contain(joined), "host");
            Assert.That(RosterAt(_h.Guests[0].Engine, joinTick), Does.Contain(joined), "guest");
            Assert.That(RosterAt(host.Engine, joinTick - 1), Does.Not.Contain(joined), "before the join tick");
        }

        // ── in-session resync marker ────────────────────────────────────────

        TestPeer StartResync(int link)
        {
            Start(2, sim: new SimulationConfig { CatchupMaxTicksPerFrame = 5 }, session: () => new SessionConfig { LateJoinDelayTicks = 10 });
            foreach (var p in _h.AllPeers) p.Transport.LinkLatencyFrames = link;
            foreach (var p in _h.AllPeers) SendInputs(p);
            // The test simulation's full state carries no tick: every peer sets it to the engine's tick after a state
            // replaces its own, so its snapshots are keyed as the other peers' are.
            foreach (var p in _h.AllPeers)
            {
                var q = p;
                q.Engine.OnResyncCompleted += t => q.Simulation.AlignTick(q.Engine.CurrentTick);
                q.Engine.OnMatchReset += r => q.Simulation.AlignTick(q.Engine.CurrentTick);
            }
            for (int i = 0; i < 60; i++) _h.Tick();
            _log.Clear();
            return _h.Guests[0];
        }

        List<int> MarkerFirstOwnTicks(int peerId)
        {
            const string key = "firstOwnTick=";
            return _log.Entries.Where(e => e.Message.Contains("Guest catch-up ended: peerId=" + peerId + ","))
                .Select(e => { int s = e.Message.IndexOf(key) + key.Length; int t = e.Message.IndexOf(',', s); return int.Parse(e.Message.Substring(s, t - s)); })
                .ToList();
        }

        // The guest's tick just after each full state it applied (the engine handles the event first).
        List<int> RecordAppliedTicks(TestPeer g)
        {
            var applied = new List<int>();
            var stateField = EF("_resyncState");
            g.NetworkService.OnFullStateReceived += (t, d, h, k) =>
            {
                if (stateField.GetValue(g.Engine).ToString() != "Requested")
                    applied.Add(g.Engine.CurrentTick);
            };
            return applied;
        }

        [TestCase(0)]
        [TestCase(4)]
        [TestCase(8)]
        public void SkippedResyncState_KeepsTheWait_EachStateHasItsMarker(int link)
        {
            var g1 = StartResync(link);
            int g1Peer = g1.Transport.LocalPeerId;
            int staleTick = g1.Engine.LastVerifiedTick;
            var (data, hash) = g1.Simulation.SerializeFullStateWithHash();
            RequestResyncMethod.Invoke(g1.Engine, null);
            var applied = RecordAppliedTicks(g1);
            HandleFullStateResponseMethod.Invoke(g1.NetworkService, new object[] { new FullStateResponseMessage { Tick = staleTick, StateData = data, StateHash = hash, KindEnum = FullStateKind.Unicast, NewestHeldTick = staleTick } });
            Assert.That(EF("_resyncState").GetValue(g1.Engine).ToString(), Is.EqualTo("Requested"), "precondition: the retreat guard skipped the stale state");
            Assert.That(applied, Is.Empty, "precondition");
            Assert.That((bool)ExpectingResyncField.GetValue(g1.NetworkService), Is.True, "the guest still awaits its state");
            int skippedAt = g1.Engine.CurrentTick;
            int desync = 0;
            foreach (var p in _h.AllPeers) p.Engine.OnDesyncDetected += (a, b) => desync++;
            for (int f = 0; f < 300; f++)
            {
                AgeResponseCooldown();
                _h.Tick();
            }
            var markers = MarkerFirstOwnTicks(g1Peer);
            Assert.That(applied.Count, Is.EqualTo(1), "precondition: the requested state was applied");
            Assert.That(markers, Is.EqualTo(new[] { skippedAt, applied[0] }), "a marker for the skipped state, and one for the applied state");
            Assert.That(desync, Is.Zero);
        }

        [TestCase(0)]
        [TestCase(4)]
        [TestCase(8)]
        public void Resync_SendsOneMarker_AtTheAppliedTick(int link)
        {
            var g1 = StartResync(link);
            int g1Peer = g1.Transport.LocalPeerId;
            var applied = RecordAppliedTicks(g1);
            RequestResyncMethod.Invoke(g1.Engine, null);
            for (int f = 0; f < 300; f++)
            {
                AgeResponseCooldown();
                _h.Tick();
            }
            var markers = MarkerFirstOwnTicks(g1Peer);
            Assert.That(applied.Count, Is.EqualTo(1), "precondition");
            Assert.That(markers, Is.EqualTo(new[] { applied[0] }));
        }

        // ── resync given up ─────────────────────────────────────────────────

        // The guest asks for a resync and gives it up at once: the host registers its catch-up and answers, and the
        // guest drops the answer. With noReset the host's corrective reset is on cooldown and does not come.
        TestPeer StartGiveUp(int link, bool noReset)
        {
            Start(2, sim: new SimulationConfig { CatchupMaxTicksPerFrame = 5, ResyncMaxRetries = 1 }, session: () => new SessionConfig { LateJoinDelayTicks = 10 });
            foreach (var p in _h.AllPeers) p.Transport.LinkLatencyFrames = link;
            foreach (var p in _h.AllPeers) SendInputs(p);
            for (int i = 0; i < 60; i++) _h.Tick();
            _log.Clear();
            var g1 = _h.Guests[0];
            if (noReset)
                EF("_lastCorrectiveResetMs").SetValue(_h.Host.Engine, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000);
            RequestResyncMethod.Invoke(g1.Engine, null);
            EF("_resyncState").SetValue(g1.Engine, Enum.ToObject(EF("_resyncState").FieldType, 0));
            RequestResyncMethod.Invoke(g1.Engine, null);
            Assert.That(_log.Entries.Count(e => e.Message.Contains("max retry count exceeded")), Is.EqualTo(1), "precondition: the guest gave the resync up");
            return g1;
        }

        bool HostRunsCatchup(int peerId) => ((IDictionary)LateJoinCatchupsField.GetValue(_h.Host.NetworkService)).Contains(peerId);

        [TestCase(0)]
        [TestCase(4)]
        [TestCase(8)]
        public void GivenUpResync_WithoutCorrectiveReset_EndsTheHostCatchup(int link)
        {
            var g1 = StartGiveUp(link, noReset: true);
            int g1Peer = g1.Transport.LocalPeerId;
            for (int f = 0; f < 300; f++) _h.Tick();
            Assert.That(_log.Entries.Count(e => e.Message.Contains("[CorrectiveReset] broadcast")), Is.Zero, "precondition: no corrective reset");
            Assert.That(MarkerFirstOwnTicks(g1Peer).Count, Is.EqualTo(1), "one marker");
            Assert.That(HostRunsCatchup(g1Peer), Is.False, "the host's catch-up ended");
            int hostVerified = _h.Host.Engine.LastVerifiedTick;
            for (int f = 0; f < 400; f++) _h.TickExcept(g1);
            Assert.That(_h.Host.Engine.LastVerifiedTick - hostVerified, Is.GreaterThan(300), "the watchdog takes the silent guest");
        }

        [Test]
        public void GivenUpResync_WithCorrectiveReset_SendsOneMarker()
        {
            var g1 = StartGiveUp(0, noReset: false);
            int g1Peer = g1.Transport.LocalPeerId;
            int desync = 0;
            foreach (var p in _h.AllPeers) p.Engine.OnDesyncDetected += (a, b) => desync++;
            for (int f = 0; f < 300; f++) _h.Tick();
            Assert.That(_log.Entries.Count(e => e.Message.Contains("[CorrectiveReset] broadcast")), Is.EqualTo(1), "precondition: the corrective reset came");
            Assert.That(MarkerFirstOwnTicks(g1Peer).Count, Is.EqualTo(1), "one marker");
            Assert.That(HostRunsCatchup(g1Peer), Is.False, "the host's catch-up ended");
            Assert.That(desync, Is.Zero);
        }

        // ── verified chain below the command floor ──────────────────────────

        [TestCase(10)]
        [TestCase(1)]
        public void VerifiedChain_PassesTicksBelowOwnCommandFloor(int floor)
        {
            var net = new StubNet();
            var engine = new KlothoEngine(new SimulationConfig(), new SessionConfig());
            engine.Initialize(new StubSimulation(), net, null);
            engine.SetLateJoinCommandFloor(floor);
            var ids = (List<int>)EF("_activePlayerIds").GetValue(engine);
            ids.Clear();
            ids.Add(0);
            ids.Add(StubNet.Local);
            var buffer = (InputBuffer)EF("_inputBuffer").GetValue(engine);
            for (int t = 0; t < 15; t++)
                buffer.AddCommand(new EmptyCommand { PlayerId = 0, Tick = t });
            typeof(KlothoEngine).GetProperty("CurrentTick").SetValue(engine, 15);
            EF("_lastVerifiedTick").SetValue(engine, -1);
            Assert.That(buffer.JoinTickOf(StubNet.Local), Is.EqualTo(int.MinValue), "precondition: the buffer does not hold this peer's join");
            int breaks = 0;
            engine.OnChainAdvanceBreak += () => breaks++;
            TryAdvanceChainMethod.Invoke(engine, null);
            Assert.That(engine.LastVerifiedTick, Is.EqualTo(floor - 1), "verified up to the tick before the floor");
            Assert.That(breaks, Is.EqualTo(1), "one break, at the floor");
        }

        // ── Stop ────────────────────────────────────────────────────────────

        [Test]
        public void Stop_ClearsTheSessionState()
        {
            Start(1);
            var g = _h.Guests[0];
            var e = g.Engine;
            SendInputs(g);
            for (int i = 0; i < 60; i++) _h.Tick();
            EF("_lateJoinCommandFloorTick").SetValue(e, 500);
            EF("_sentTickAtCorrectiveReset").SetValue(e, 77);
            EF("_lateJoinPrefillEndTick").SetValue(e, 90);
            EF("_pendingLateJoinActivation").SetValue(e, true);
            EF("_followWindowOpen").SetValue(e, true);
            EF("_followWindowWarm").SetValue(e, true);
            EF("_followWindowElapsedMs").SetValue(e, 12f);
            EF("_followWindowTickCreditMs").SetValue(e, 3f);
            EF("_followWindowQuota").SetValue(e, 4);
            EF("_catchupMatchOpen").SetValue(e, true);
            ((List<ICommand>)EF("_catchupMatchHeld").GetValue(e)).Add(new EmptyCommand());
            ((List<bool>)EF("_catchupMatchTaken").GetValue(e)).Add(true);
            Assert.That((int)EF("_lastSentCmdTick").GetValue(e), Is.GreaterThan(0), "precondition: this peer sent commands");
            Assert.That((int)EF("_lastOwnSlotTick").GetValue(e), Is.GreaterThan(0), "precondition: this peer filled its slots");

            e.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(EF("_lastSentCmdTick").GetValue(e), Is.EqualTo(int.MinValue), "last sent tick");
                Assert.That(EF("_lastOwnSlotTick").GetValue(e), Is.EqualTo(int.MinValue), "last own slot tick");
                Assert.That(EF("_pendingLateJoinActivation").GetValue(e), Is.False, "pending late-join activation");
                Assert.That(EF("_sentTickAtCorrectiveReset").GetValue(e), Is.EqualTo(-1), "sent tick at corrective reset");
                Assert.That(EF("_lateJoinCommandFloorTick").GetValue(e), Is.EqualTo(0), "late-join floor");
                Assert.That(EF("_lateJoinPrefillEndTick").GetValue(e), Is.EqualTo(int.MinValue), "prefill end");
                Assert.That(EF("_followWindowOpen").GetValue(e), Is.False, "follow window open");
                Assert.That(EF("_followWindowWarm").GetValue(e), Is.False, "follow window warm");
                Assert.That(EF("_followWindowElapsedMs").GetValue(e), Is.EqualTo(0f), "follow window elapsed");
                Assert.That(EF("_followWindowTickCreditMs").GetValue(e), Is.EqualTo(0f), "follow window credit");
                Assert.That(EF("_followWindowQuota").GetValue(e), Is.EqualTo(0), "follow window quota");
                Assert.That(EF("_catchupMatchOpen").GetValue(e), Is.False, "catchup match open");
                Assert.That((List<ICommand>)EF("_catchupMatchHeld").GetValue(e), Is.Empty, "catchup match held");
                Assert.That((List<bool>)EF("_catchupMatchTaken").GetValue(e), Is.Empty, "catchup match taken");
            });
        }

        [Test]
        public void Stop_ClearsAResyncInFlightAndTheSystemCommandFloor()
        {
            Start(1);
            var e = _h.Guests[0].Engine;
            for (int i = 0; i < 30; i++) _h.Tick();
            EF("_resyncState").SetValue(e, Enum.ToObject(EF("_resyncState").FieldType, 1));
            EF("_resyncElapsedMs").SetValue(e, 1234f);
            EF("_resyncRetryCount").SetValue(e, 2);
            EF("_expectingFullState").SetValue(e, true);
            EF("_lastFullStateApplied").SetValue(e, true);
            EF("_lateSystemCommandFloorTick").SetValue(e, 900);

            e.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(EF("_resyncState").GetValue(e).ToString(), Is.EqualTo("None"), "resync state");
                Assert.That(EF("_resyncElapsedMs").GetValue(e), Is.EqualTo(0f), "resync elapsed");
                Assert.That(EF("_resyncRetryCount").GetValue(e), Is.EqualTo(0), "resync retries");
                Assert.That(EF("_expectingFullState").GetValue(e), Is.False, "expecting a full state");
                Assert.That(EF("_lastFullStateApplied").GetValue(e), Is.False, "last full state applied");
                Assert.That(EF("_lateSystemCommandFloorTick").GetValue(e), Is.EqualTo(int.MinValue), "late system command floor");
            });
        }

        // ── stubs ───────────────────────────────────────────────────────────

        private sealed class StubSimulation : ISimulation
        {
            public int CurrentTick => 0;
            public void Initialize() { }
            public void Tick(List<ICommand> commands) { }
            public void Rollback(int targetTick) { }
            public void SaveSnapshot() { }
            public int GetNearestRollbackTick(int targetTick) => -1;
            public long GetStateHash() => 0;
            public void Reset() { }
            public void RestoreFromFullState(byte[] stateData) { }
            public byte[] SerializeFullState() => Array.Empty<byte>();
            public (byte[] data, long hash) SerializeFullStateWithHash() => (Array.Empty<byte>(), 0);
            public void EmitSyncEvents() { }
            public void OnPlayerJoined(int playerId, int tick) { }
#pragma warning disable 67
            public event Action<int> OnPlayerJoinedNotification;
#pragma warning restore 67
        }

#pragma warning disable 67
        private sealed class StubNet : IKlothoNetworkService
        {
            public const int Local = 1;
            public SessionPhase Phase => SessionPhase.Playing;
            public SharedTimeClock SharedClock => default;
            public int PlayerCount => 0;
            public int SpectatorCount => 0;
            public int PendingLateJoinCatchupCount => 0;
            public bool AllPlayersReady => true;
            public int LocalPlayerId => Local;
            public bool IsHost => false;
            public int RandomSeed => 0;
            public IReadOnlyList<IPlayerInfo> Players { get; } = new List<IPlayerInfo>();

            public void Initialize(INetworkTransport transport, ICommandFactory commandFactory, IKLogger logger) { }
            public void CreateRoom(string roomName, int maxPlayers) { }
            public void JoinRoom(string roomName) { }
            public void LeaveRoom(bool keepReconnectCredentials = false) { }
            public void SetReady(bool ready) { }
            public void SendCommand(ICommand command) { }
            public void RequestCommandsForTick(int tick) { }
            public void SendSyncHash(int tick, long hash, long cmdHash) { }
            public void SendResyncFailureReport(int tick, ResyncFailureReason reason, long localHash, long remoteHash) { }
            public void BroadcastMatchAbort(byte reason) { }
            public void InvalidateLocalSyncHashes(int fromTick) { }
            public void InvalidateSyncHashes(int fromTick) { }
            public void Update() { }
            public void FlushSendQueue() { }
            public void ClearOldData(int tick) { }
            public void SendPlayerConfig(int playerId, PlayerConfigBase playerConfig) { }
            public void SetLocalTick(int tick) { }
            public void SetLocalAdvantage(int advantage) { }
            public void SendFullStateRequest(int currentTick) { }
            public void SendFullStateResponse(int peerId, int tick, byte[] stateData, long stateHash) { }
            public void BroadcastFullState(int tick, byte[] stateData, long stateHash, FullStateKind kind = FullStateKind.Unicast) { }

            public event Action OnGameStart;
            public event Action<long> OnCountdownStarted;
            public event Action<IPlayerInfo> OnPlayerJoined;
            public event Action<IPlayerInfo> OnPlayerLeft;
            public event Action<ICommand> OnCommandReceived;
            public event Action<int, int, long, long> OnDesyncDetected;
            public event Action<int, int> OnResyncFailureReported;
            public event Action<int> OnMatchAbortReceived;
            public event Action<int, int, bool> OnSyncHashCompared;
            public event Action<int, int, int> OnFrameAdvantageReceived;
            public event Action<int> OnLocalPlayerIdAssigned;
            public event Action<int, int> OnFullStateRequested;
            public event Action<int, byte[], long, FullStateKind> OnFullStateReceived;
            public event Action<IPlayerInfo> OnPlayerDisconnected;
            public event Action<IPlayerInfo> OnPlayerReconnected;
            public event Action OnReconnecting;
            public event Action<ReconnectRejectReason> OnReconnectFailed;
            public event Action OnReconnected;
            public event Action<int, int> OnLateJoinPlayerAdded;
            public event Action<SessionPhase> OnPhaseChanged;
            public event Action<int> OnPlayerCountChanged;
            public event Action<bool> OnAllPlayersReadyChanged;
        }
#pragma warning restore 67
    }
}
