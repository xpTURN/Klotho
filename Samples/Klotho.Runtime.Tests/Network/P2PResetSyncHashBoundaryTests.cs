using System;
using System.Collections;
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
    /// Peer-to-peer — the two boundaries a corrective reset at tick T leaves behind.
    /// Hashes: a peer may have hashed a check tick before the reset reached it, and that hash can arrive after the
    /// reset. The host drops a guest's hash for any tick up to the last one the host had sent an input for, and a
    /// guest drops the host's hash for any tick before T. So a hash from before the reset is never compared, while a
    /// divergence that starts after the reset is still reported.
    /// Inputs: a guest that was ahead is moved back behind inputs it has already sent. Its first input after the reset
    /// goes to the tick after the last one sent, and the commands already sent stay as every peer holds them.
    /// The sessions here are a host and two guests (G1, G2) with a check tick every 20 ticks.
    /// </summary>
    [TestFixture]
    public class P2PResetSyncHashBoundaryTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int CheckInterval = 20;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo LastSentField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo MatchedSyncTickField = typeof(KlothoEngine).GetField("_lastMatchedSyncTick", Priv);
        static readonly FieldInfo SyncHashesField = typeof(KlothoNetworkService).GetField("_syncHashes", Priv);
        static readonly FieldInfo SpectatorBootstrappedField = typeof(KlothoEngine).GetField("_spectatorBootstrapped", Priv);
        static readonly FieldInfo SpectatorConfirmedTickField = typeof(KlothoEngine).GetField("_spectatorLastConfirmedTick", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly MethodInfo HandleSyncHashMethod = typeof(KlothoNetworkService).GetMethod("HandleSyncHashMessage", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        SimulationConfig _simulationConfig;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        Dictionary<TestPeer, List<int>> _desyncTicks;

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);
        static int LastSent(KlothoEngine engine) => (int)LastSentField.GetValue(engine);
        static int MatchedSyncTick(KlothoEngine engine) => (int)MatchedSyncTickField.GetValue(engine);

        // Does `holder` hold the sync hash of `ofPlayer` for `tick`?
        static bool HoldsHash(TestPeer holder, int tick, int ofPlayer)
        {
            foreach (var key in ((IDictionary)SyncHashesField.GetValue(holder.NetworkService)).Keys)
            {
                var (hashTick, playerId) = ((int, int))key;
                if (hashTick == tick && playerId == ofPlayer)
                    return true;
            }
            return false;
        }

        void Start(int g1LinkLatencyFrames = 0)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _simulationConfig = new SimulationConfig();
            Assert.AreEqual(CheckInterval, _simulationConfig.SyncCheckInterval, "precondition: the check interval these ticks assume");
            _h = new KlothoTestHarness(_log).WithSimulationConfig(_simulationConfig);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Simulation.UseDeterministicHash = true;
                // The test simulation's full state carries no tick.
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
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
        void RunExcept(TestPeer frozen, int frames, Action eachFrame = null)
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
                eachFrame?.Invoke();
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

        // The ticks each peer's network service reports a desync for, in order.
        void WatchDesyncs()
        {
            _desyncTicks = new Dictionary<TestPeer, List<int>>();
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                _desyncTicks[p] = new List<int>();
                p.NetworkService.OnDesyncDetected += (player, tick, local, remote) => _desyncTicks[p].Add(tick);
            }
        }

        string Desyncs(TestPeer peer) => $"[{string.Join(",", _desyncTicks[peer])}]";

        #region Hashes from before the reset

        // G1's state is off and the host is held for three frames, so G1 verifies and hashes check tick 40 on its own
        // before the host resets at T. Tick 40 is at or after T and within the inputs the host had sent.
        [TestCase(38)]
        [TestCase(40)]
        public void AGuestsHashFromBeforeTheReset_ForATickAtOrAfterTheResetTick_IsNotADesync(int resetTick)
        {
            const int checkTick = 40;
            Start();
            while (Host.Engine.CurrentTick < resetTick) Run(1);
            G1.Simulation.DivergeState();
            WatchDesyncs();
            RunExcept(Host, 3);

            int hostLastSent = LastSent(Host.Engine);
            Assert.IsTrue(HoldsHash(G1, checkTick, G1.LocalPlayerId), "precondition: G1 hashed the check tick before the reset");
            Assert.LessOrEqual(resetTick, checkTick, "precondition: the check tick is at or after the reset tick");
            Assert.LessOrEqual(checkTick, hostLastSent, "precondition: the host had sent an input for the check tick");
            Assert.AreEqual(0, _desyncTicks[Host].Count, "precondition: no desync on the host before the reset");

            Assert.AreEqual(resetTick, CorrectiveReset());
            int lowestAnchor = int.MaxValue;
            Run(60, () => lowestAnchor = Math.Min(lowestAnchor, MatchedSyncTick(Host.Engine)));

            Assert.AreEqual(0, _desyncTicks[Host].Count, $"desyncs on the host after the reset: {Desyncs(Host)}");
            Assert.GreaterOrEqual(lowestAnchor, resetTick, "the host's recovery anchor stays at or after the reset tick");
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), "errors after the reset");
            Assert.Greater(Host.Engine.LastVerifiedTick, resetTick + 40, "the host keeps verifying");
        }

        // G1's hash for check tick 40 is still on its way to the host when the host resets at T = 42.
        [Test]
        public void AGuestsHashFromBeforeTheReset_ForATickBeforeTheResetTick_IsNotADesync()
        {
            const int checkTick = 40;
            Start(g1LinkLatencyFrames: 2);
            while (G1.Engine.CurrentTick < 30) Run(1);
            G1.Simulation.DivergeState();
            WatchDesyncs();
            for (int i = 0; i < 200 && G1.Engine.LastVerifiedTick < checkTick; i++) Run(1);
            Run(1);

            Assert.IsTrue(HoldsHash(G1, checkTick, G1.LocalPlayerId), "precondition: G1 hashed the check tick");
            Assert.IsFalse(HoldsHash(Host, checkTick, G1.LocalPlayerId), "precondition: that hash has not reached the host");
            Assert.AreEqual(0, _desyncTicks[Host].Count, "precondition: no desync on the host before the reset");

            int resetTick = CorrectiveReset();
            Assert.Greater(resetTick, checkTick, "precondition: the check tick is before the reset tick");
            int lowestAnchor = int.MaxValue;
            Run(72, () => lowestAnchor = Math.Min(lowestAnchor, MatchedSyncTick(Host.Engine)));

            Assert.AreEqual(0, _desyncTicks[Host].Count, $"desyncs on the host after the reset: {Desyncs(Host)}");
            Assert.GreaterOrEqual(lowestAnchor, resetTick, "the host's recovery anchor stays at or after the reset tick");
        }

        // G1 diverges right after it has applied the reset at T = 38. Check tick 40 is within the ticks the host
        // leaves uncompared, so G1 reports it at 40 against the host's hash and the host at the next check tick.
        [Test]
        public void ADivergenceThatStartsAfterTheReset_IsStillReported()
        {
            Start();
            while (Host.Engine.CurrentTick < 38) Run(1);
            RunExcept(Host, 3);
            WatchDesyncs();
            bool applied = false, diverged = false;
            G1.Engine.OnMatchReset += r => applied = true;
            G1.Engine.OnPreTick += tick =>
            {
                if (applied && !diverged)
                {
                    diverged = true;
                    G1.Simulation.DivergeState();
                }
            };
            int hostLastSent = LastSent(Host.Engine);

            int resetTick = CorrectiveReset();
            Assert.LessOrEqual(resetTick, 40, "precondition: check tick 40 is at or after the reset tick");
            Assert.LessOrEqual(40, hostLastSent, "precondition: the host had sent an input for check tick 40");
            Run(70);

            Assert.IsTrue(diverged, "precondition: G1 diverged after applying the reset");
            Assert.Greater(_desyncTicks[G1].Count, 0, "G1 reports the divergence");
            Assert.AreEqual(40, _desyncTicks[G1][0], $"the first tick G1 reports: {Desyncs(G1)}");
            Assert.Greater(_desyncTicks[Host].Count, 0, "the host reports the divergence");
            Assert.AreEqual(60, _desyncTicks[Host][0], $"the first tick the host reports: {Desyncs(Host)}");
        }

        // A reset at T = 41: no check tick falls between T and the last input the host had sent.
        [Test]
        public void TheFirstCheckTickAfterTheReset_IsComparedAndRaisesTheAnchor()
        {
            Start();
            while (Host.Engine.CurrentTick < 41) Run(1);
            RunExcept(Host, 3);
            WatchDesyncs();
            int hostLastSent = LastSent(Host.Engine);

            int resetTick = CorrectiveReset();
            Assert.Less(hostLastSent, 60, "precondition: the next check tick is past the inputs the host had sent");
            Assert.Greater(resetTick, 40, "precondition: the previous check tick is before the reset tick");
            Assert.AreEqual(resetTick, MatchedSyncTick(Host.Engine), "precondition: the anchor is the reset tick");
            for (int i = 0; i < 200 && Host.Engine.LastVerifiedTick < 64; i++) Run(1);
            Run(4);

            Assert.AreEqual(60, MatchedSyncTick(Host.Engine), "the host's recovery anchor after check tick 60 matched");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(0, _desyncTicks[peer].Count, $"desyncs on player {peer.LocalPlayerId}: {Desyncs(peer)}");
        }

        // The ticks a reset leaves uncompared belong to its session: a service that has left the room keeps the
        // host's hash for one of them again.
        [Test]
        public void LeavingTheRoom_EndsTheTicksTheResetLeftUncompared()
        {
            const int tickBeforeTheReset = 41;
            Start();
            while (Host.Engine.CurrentTick < 45) Run(1);
            int resetTick = CorrectiveReset();
            Run(4);
            Assert.Less(tickBeforeTheReset, resetTick, "precondition: the tick is before the reset tick");
            Assert.IsFalse(HoldsHash(G1, tickBeforeTheReset, Host.LocalPlayerId), "precondition: G1 holds no host hash for the tick");

            DeliverHostHash(G1, tickBeforeTheReset);
            Assert.IsFalse(HoldsHash(G1, tickBeforeTheReset, Host.LocalPlayerId), "a host hash for a tick before the reset is dropped");

            G1.NetworkService.LeaveRoom();
            DeliverHostHash(G1, tickBeforeTheReset);
            Assert.IsTrue(HoldsHash(G1, tickBeforeTheReset, Host.LocalPlayerId), "after leaving the room the same hash is kept");
        }

        void DeliverHostHash(TestPeer to, int tick)
        {
            var message = new SyncHashMessage { Tick = tick, PlayerId = Host.LocalPlayerId, Hash = 1L };
            HandleSyncHashMethod.Invoke(to.NetworkService, new object[] { message, 0 });
        }

        #endregion

        #region The first input after the reset moved a guest back

        sealed class FirstInput
        {
            public int ResetTick;
            public int LastSent;                    // G1's last sent tick when it applied the reset
            public int Tick = -1;                   // the tick the host received G1's input for
            public int HostVerifiedWhenItArrived = -1;
            public Type[] AtLastSent;               // G1's command at LastSent on host, G1, G2
            public Type[] AfterLastSent;            // and at LastSent + 1
            public Type SpectatorAtLastSent, SpectatorAfterLastSent;
        }

        // The host is held for four frames so that G1 is ahead, then resets. G1 presses once after applying the reset:
        // on its first tick, or with `whenTheTargetReachesTheLastSentTick` on the tick whose input would land exactly
        // on the last tick it had sent.
        FirstInput ResetThatMovesG1Back_ThenItsFirstInput(int resetAtHostTick, int g1LinkLatencyFrames, bool withSpectator,
            bool whenTheTargetReachesTheLastSentTick = false, int emptyInputThisManyTicksEarlier = 0)
        {
            Start(g1LinkLatencyFrames);
            Spectator spectator = null;
            Action each = null;
            if (withSpectator)
            {
                spectator = new Spectator(_log);
                each = spectator.Update;
                for (int i = 0; i < 200 && !spectator.Bootstrapped; i++) Run(1, each);
                Assert.IsTrue(spectator.Bootstrapped, "precondition: the spectator is following");
            }
            while (Host.Engine.CurrentTick < resetAtHostTick) Run(1, each);
            RunExcept(Host, 4, each);
            WatchDesyncs();

            var result = new FirstInput();
            int delay = _simulationConfig.InputDelayTicks;
            bool applied = false, pressed = false;
            int tickWhenApplied = -1, emptyInputAt = -1;
            G1.Engine.OnMatchReset += r =>
            {
                applied = true;
                result.LastSent = LastSent(G1.Engine);
                tickWhenApplied = G1.Engine.CurrentTick;
            };
            G1.Engine.OnPreTick += tick =>
            {
                if (!applied || pressed)
                    return;
                int target = G1.Engine.CurrentTick + delay + G1.Engine.RecommendedExtraDelay;
                if (emptyInputThisManyTicksEarlier > 0)
                {
                    if (emptyInputAt < 0)
                    {
                        Assert.Less(target, result.LastSent, "precondition: the empty input would land before the last sent tick");
                        emptyInputAt = tick;
                        var empty = CommandPool.Get<EmptyCommand>();
                        empty.PlayerId = G1.LocalPlayerId;
                        G1.Engine.InputCommand(empty);
                        Assert.AreEqual(result.LastSent, LastSent(G1.Engine), "precondition: the empty input stayed at the last sent tick");
                    }
                    if (tick < emptyInputAt + emptyInputThisManyTicksEarlier)
                        return;
                }
                if (whenTheTargetReachesTheLastSentTick && target < result.LastSent)
                    return;
                if (whenTheTargetReachesTheLastSentTick)
                    Assert.AreEqual(result.LastSent, target, "precondition: the input would land on the last sent tick");
                else
                    Assert.Less(target, result.LastSent, "precondition: the input would land before the last sent tick");
                pressed = true;
                G1.Engine.InputCommand(CommandPool.Get<CorrectiveResetProbeACommand>());
            };
            Host.NetworkService.OnCommandReceived += c =>
            {
                if (c.PlayerId == G1.LocalPlayerId && c is CorrectiveResetProbeACommand && result.Tick < 0)
                {
                    result.Tick = c.Tick;
                    result.HostVerifiedWhenItArrived = Host.Engine.LastVerifiedTick;
                }
            };

            result.ResetTick = CorrectiveReset();
            for (int i = 0; i < 120; i++)
            {
                Run(1, each);
                if (!applied)
                    continue;
                int last = result.LastSent;
                if (result.AtLastSent == null && _h.AllPeers.All(p => p.Engine.LastVerifiedTick >= last + 3))
                {
                    result.AtLastSent = _h.AllPeers.Select(p => CommandType(p.Engine, last)).ToArray();
                    result.AfterLastSent = _h.AllPeers.Select(p => CommandType(p.Engine, last + 1)).ToArray();
                }
                if (spectator != null && result.SpectatorAfterLastSent == null
                    && (int)SpectatorConfirmedTickField.GetValue(spectator.Engine) >= last + 3)
                {
                    result.SpectatorAtLastSent = CommandType(spectator.Engine, last);
                    result.SpectatorAfterLastSent = CommandType(spectator.Engine, last + 1);
                }
            }

            Assert.IsTrue(applied, "precondition: G1 applied the reset");
            Assert.LessOrEqual(tickWhenApplied + delay, result.LastSent, "precondition: the reset moved G1 back behind its sent inputs");
            Assert.IsTrue(pressed, "precondition: G1 pressed after the reset");
            Assert.IsNotNull(result.AtLastSent, "precondition: every peer verified past the last sent tick");
            return result;

            Type CommandType(KlothoEngine engine, int tick) => Buffer(engine).GetCommand(tick, G1.LocalPlayerId)?.GetType();
        }

        void AssertTheInputWentToTheTickAfterTheLastSent(FirstInput input)
        {
            Assert.AreEqual(input.LastSent + 1, input.Tick, "the tick of G1's input");
            var empty = Enumerable.Repeat(typeof(EmptyCommand), 3).ToArray();
            var pressed = Enumerable.Repeat(typeof(CorrectiveResetProbeACommand), 3).ToArray();
            CollectionAssert.AreEqual(empty, input.AtLastSent, "G1's command at its last sent tick on host, G1, G2");
            CollectionAssert.AreEqual(pressed, input.AfterLastSent, "G1's command at the tick after on host, G1, G2");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(0, _desyncTicks[peer].Count, $"desyncs on player {peer.LocalPlayerId}: {Desyncs(peer)}");
        }

        // G1's link is 10 frames late, so the host has already verified G1's last sent tick on the empty input there
        // by the time the input arrives. That tick is a check tick.
        [TestCase(false)]
        [TestCase(true)]
        public void FirstInputAfterTheResetMovedAGuestBack_WithACheckTickAsItsLastSentTick_DoesNotDesync(bool whenTheTargetReachesTheLastSentTick)
        {
            var input = ResetThatMovesG1Back_ThenItsFirstInput(resetAtHostTick: 67, g1LinkLatencyFrames: 10, withSpectator: false,
                whenTheTargetReachesTheLastSentTick);

            Assert.AreEqual(0, input.LastSent % CheckInterval, "precondition: G1's last sent tick is a check tick");
            Assert.GreaterOrEqual(input.HostVerifiedWhenItArrived, input.LastSent, "precondition: the host had verified G1's last sent tick");
            AssertTheInputWentToTheTickAfterTheLastSent(input);
        }

        // An empty input the game sends itself is not the first input: it stays at the last sent tick, where one is
        // held already, and the pressed input two ticks later is the one that goes to the tick after. That tick is a
        // check tick, which the host would have verified on the empty input had that gone there.
        [Test]
        public void AnEmptyInputAfterTheResetMovedAGuestBack_LeavesTheTickAfterToTheFirstPressedInput()
        {
            var input = ResetThatMovesG1Back_ThenItsFirstInput(resetAtHostTick: 66, g1LinkLatencyFrames: 10, withSpectator: false,
                emptyInputThisManyTicksEarlier: 2);

            Assert.AreEqual(0, (input.LastSent + 1) % CheckInterval, "precondition: the tick after G1's last sent tick is a check tick");
            AssertTheInputWentToTheTickAfterTheLastSent(input);
        }

        // The spectator's input batches end on odd ticks, and a batch it already has is not sent again.
        [Test]
        public void FirstInputAfterTheResetMovedAGuestBack_WithABatchEndAsItsLastSentTick_ReachesTheSpectator()
        {
            var input = ResetThatMovesG1Back_ThenItsFirstInput(resetAtHostTick: 68, g1LinkLatencyFrames: 10, withSpectator: true);

            Assert.AreEqual(1, input.LastSent % 2, "precondition: G1's last sent tick ends a spectator batch");
            Assert.GreaterOrEqual(input.HostVerifiedWhenItArrived, input.LastSent, "precondition: the host had verified G1's last sent tick");
            AssertTheInputWentToTheTickAfterTheLastSent(input);
            Assert.AreEqual(typeof(EmptyCommand), input.SpectatorAtLastSent, "the spectator's copy of G1's command at its last sent tick");
            Assert.AreEqual(typeof(CorrectiveResetProbeACommand), input.SpectatorAfterLastSent, "the spectator's copy at the tick after");
        }

        // G1 presses on every tick, so its last sent tick holds a pressed input, which no later input replaces. It
        // presses B up to the reset and after it A once, then B again.
        [Test]
        public void FirstInputAfterTheResetMovedAGuestBack_WithAPressedInputAtItsLastSentTick_GoesToTheTickAfter()
        {
            Start(g1LinkLatencyFrames: 10);
            int delay = _simulationConfig.InputDelayTicks;
            bool applied = false, pressedA = false;
            int lastSent = -1, sentPastOwnTick = -1;
            G1.Engine.OnMatchReset += r =>
            {
                applied = true;
                lastSent = LastSent(G1.Engine);
            };
            G1.Engine.OnPreTick += tick =>
            {
                if (applied && !pressedA)
                {
                    pressedA = true;
                    G1.Engine.InputCommand(CommandPool.Get<CorrectiveResetProbeACommand>());
                }
                else
                    G1.Engine.InputCommand(CommandPool.Get<CorrectiveResetProbeBCommand>());
                if (applied && sentPastOwnTick < 0 && tick == lastSent + 5)
                    sentPastOwnTick = LastSent(G1.Engine) - (tick + delay + G1.Engine.RecommendedExtraDelay);
            };
            while (Host.Engine.CurrentTick < 70) Run(1);
            RunExcept(Host, 4);
            WatchDesyncs();

            CorrectiveReset();
            Type[] atLastSent = null, afterLastSent = null;
            for (int i = 0; i < 120; i++)
            {
                Run(1);
                if (applied && atLastSent == null && _h.AllPeers.All(p => p.Engine.LastVerifiedTick >= lastSent + 3))
                {
                    atLastSent = _h.AllPeers.Select(p => Buffer(p.Engine).GetCommand(lastSent, G1.LocalPlayerId)?.GetType()).ToArray();
                    afterLastSent = _h.AllPeers.Select(p => Buffer(p.Engine).GetCommand(lastSent + 1, G1.LocalPlayerId)?.GetType()).ToArray();
                }
            }

            Assert.IsTrue(pressedA, "precondition: G1 pressed A after the reset");
            Assert.IsNotNull(atLastSent, "precondition: every peer verified past the last sent tick");
            CollectionAssert.AreEqual(Enumerable.Repeat(typeof(CorrectiveResetProbeBCommand), 3).ToArray(), atLastSent,
                "G1's command at its last sent tick on host, G1, G2");
            CollectionAssert.AreEqual(Enumerable.Repeat(typeof(CorrectiveResetProbeACommand), 3).ToArray(), afterLastSent,
                "G1's command at the tick after on host, G1, G2");
            Assert.AreEqual(0, sentPastOwnTick, "ticks by which G1's input is sent past its own tick, once G1 is past its last sent tick");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(0, _desyncTicks[peer].Count, $"desyncs on player {peer.LocalPlayerId}: {Desyncs(peer)}");
        }

        // No peer is ahead of the host here, so the reset moves nobody back.
        [Test]
        public void FirstInputAfterAResetThatMovedNobodyBack_GoesToItsOwnTick()
        {
            Start();
            while (Host.Engine.CurrentTick < 63) Run(1);
            WatchDesyncs();
            int delay = _simulationConfig.InputDelayTicks;
            bool applied = false, pressed = false;
            int target = -1, lastSentWhenPressed = -1, received = -1;
            G1.Engine.OnMatchReset += r => applied = true;
            G1.Engine.OnPreTick += tick =>
            {
                if (!applied || pressed)
                    return;
                pressed = true;
                target = G1.Engine.CurrentTick + delay + G1.Engine.RecommendedExtraDelay;
                lastSentWhenPressed = LastSent(G1.Engine);
                G1.Engine.InputCommand(CommandPool.Get<CorrectiveResetProbeACommand>());
            };
            Host.NetworkService.OnCommandReceived += c =>
            {
                if (c.PlayerId == G1.LocalPlayerId && c is CorrectiveResetProbeACommand && received < 0)
                    received = c.Tick;
            };

            CorrectiveReset();
            Run(40);

            Assert.IsTrue(pressed, "precondition: G1 pressed after the reset");
            Assert.Greater(target, lastSentWhenPressed, "precondition: the input's own tick is past the last sent tick");
            Assert.AreEqual(target, received, "the tick of G1's input");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(0, _desyncTicks[peer].Count, $"desyncs on player {peer.LocalPlayerId}: {Desyncs(peer)}");
        }

        #endregion

        sealed class Spectator
        {
            public readonly TestTransport Transport = new TestTransport();
            public readonly SpectatorService Service = new SpectatorService();
            public readonly TestSimulation Simulation = new TestSimulation { UseDeterministicHash = true };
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
                        Simulation.AlignTick(tick);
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
