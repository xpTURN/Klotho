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
    /// Peer-to-peer host's proxy fills for a player whose link failed, and a late joiner before its join tick. A guest
    /// whose link fails for good with commands in flight for ticks the host had passed on a prediction of it leaves no
    /// hole: the host fills those slots, sealed, in the frame it learns of the drop, and every other peer keeps
    /// verifying. A late joiner is in the roster from its join tick on: no peer's verified chain waits for it at an
    /// earlier tick, even after a rollback below that tick, and the host's quorum-miss watchdog neither presumes it
    /// dropped nor fills it there. Every peer knows the join tick from the moment it stores the join command.
    /// </summary>
    [TestFixture]
    public class P2PHostProxyFillTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 5;
        const int LongJoinDelayTicks = 120;
        const int ShortJoinDelayTicks = 10;
        const int CatchupMaxTicksPerFrame = 5;
        const int QuorumMissDropTicks = 20;
        const int CatchupDistanceFrames = 60;
        const int GuestPauseAfterFrame = 40;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        TestPeer _late;
        int _frame;
        Dictionary<TestPeer, int> _desyncs;
        Dictionary<TestPeer, List<(int Frame, int From, int To)>> _rollbacks;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, LastSentCmdTickField, LastTransportReconnectField,
                         LastResyncResponseTimeField, LastCorrectiveResetMsField, LastResyncFailureReportMsField })
                Assert.IsNotNull(field, "a reflected field is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
            _late = null;
            CommandPool.ClearAll();
        }

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static int LastSentCmdTick(TestPeer peer) => (int)LastSentCmdTickField.GetValue(peer.Engine);

        static bool Holds(TestPeer holder, int playerId, int tick) => Buffer(holder.Engine).HasCommandForTick(tick, playerId);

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

        // The player's empty slots in the holder's buffer between its verified tick and its current tick.
        static List<int> HolesBelowTheCurrentTick(TestPeer holder, int playerId)
        {
            var holes = new List<int>();
            for (int t = holder.Engine.LastVerifiedTick + 1; t < holder.Engine.CurrentTick; t++)
            {
                if (!Holds(holder, playerId, t))
                    holes.Add(t);
            }
            return holes;
        }

        // The host's resync, corrective-reset and failure-report cooldowns run on the wall clock and a peer's retries on
        // frames. Each call moves the host's stamps back by one frame's time, so a retry meets the cooldown as it would
        // in a real match.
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

        // (playerId, stallTick) of each player the host's quorum-miss watchdog presumed dropped.
        List<(int PlayerId, int StallTick)> PresumedDrops()
        {
            var drops = new List<(int, int)>();
            foreach (var entry in _log.Entries)
            {
                if (!entry.Message.Contains("Activated quorum-miss"))
                    continue;
                drops.Add((int.Parse(Between(entry.Message, "playerId=", ",")), int.Parse(Between(entry.Message, "stallTick=", ","))));
            }
            return drops;
        }

        static string Between(string s, string after, string before)
        {
            int i = s.IndexOf(after, StringComparison.Ordinal) + after.Length;
            int j = s.IndexOf(before, i, StringComparison.Ordinal);
            return j < 0 ? s.Substring(i) : s.Substring(i, j - i);
        }

        // Host and two guests with the command hash on, 20 ticks in.
        void Start(int lateJoinDelayTicks, int quorumMissDropTicks, int catchupMaxTicksPerFrame)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig();
            if (catchupMaxTicksPerFrame > 0)
                config.CatchupMaxTicksPerFrame = catchupMaxTicksPerFrame;
            config.QuorumMissDropTicks = quorumMissDropTicks;
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = lateJoinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
            _frame = 0;
        }

        void Watch()
        {
            _desyncs = new Dictionary<TestPeer, int>();
            _rollbacks = new Dictionary<TestPeer, List<(int, int, int)>>();
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                _desyncs[p] = 0;
                _rollbacks[p] = new List<(int, int, int)>();
                p.Engine.OnDesyncDetected += (local, remote) => _desyncs[p]++;
                p.Engine.OnRollbackExecuted += (from, to) => _rollbacks[p].Add((_frame, from, to));
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
        }

        // Each pre-tick: A and B in turn ("alt") or nothing ("none").
        static void SendInputs(TestPeer peer, string mode)
        {
            if (mode == "none")
                return;
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                ICommand command = n++ % 2 == 1
                    ? (ICommand)CommandPool.Get<OwnSentTickBCommand>()
                    : CommandPool.Get<OwnSentTickACommand>();
                peer.Engine.InputCommand(command);
            };
        }

        // One frame in which the held peers neither receive nor run.
        void TickWithout(TestPeer held, TestPeer alsoHeld = null)
        {
            TestTransport.AdvanceFrame();
            foreach (var p in _h.AllPeers)
                if (p != held && p != alsoHeld && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                    p.NetworkService.Update();
            foreach (var p in _h.AllPeers)
                if (p != held && p != alsoHeld && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                    p.Engine.Update(0.025f);
        }

        // Frames in which the late joiner neither receives nor runs, so it has a catch-up ahead of it.
        void HoldBackTheLateJoiner()
        {
            for (int i = 0; i < CatchupDistanceFrames; i++)
                TickWithout(_late);
        }

        // A peer whose link failed while its app runs on: its engine keeps going and its service drives the
        // reconnect in the session.
        void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!_h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        static void FailTheLink(TestPeer peer, bool reconnect)
        {
            peer.Transport.Disconnect();
            LastTransportReconnectField.SetValue(peer.NetworkService, reconnect ? 0L : long.MaxValue / 4);
        }

        bool Follows(TestPeer peer, int slack = FollowSlackTicks)
            => peer.Engine.LastVerifiedTick >= Host.Engine.CurrentTick - slack && peer.Engine.State == KlothoState.Running;

        static string Describe(TestPeer peer)
            => $"p{peer.LocalPlayerId} verified {peer.Engine.LastVerifiedTick} current {peer.Engine.CurrentTick} {peer.Engine.State}";

        void AssertFollow(int slack, params TestPeer[] peers)
        {
            foreach (var peer in peers)
            {
                Assert.AreEqual(KlothoState.Running, peer.Engine.State, $"{Describe(peer)} (host current {Host.Engine.CurrentTick})");
                Assert.IsTrue(Follows(peer, slack), $"{Describe(peer)} does not follow the host's current {Host.Engine.CurrentTick}");
            }
        }

        // ── A guest whose link fails with commands in flight ──

        // Each fill the host broadcasts for `playerId`, with the frame and the host's current tick at the time.
        List<(int Frame, int Tick, int HostCurrent)> RecordTheHostsFills(int playerId)
        {
            var fills = new List<(int, int, int)>();
            Host.NetworkService.OnCommandReceived += command =>
            {
                if (command is EmptyCommand && command.PlayerId == playerId)
                    fills.Add((_frame, command.Tick, Host.Engine.CurrentTick));
            };
            return fills;
        }

        sealed class GuestDrop
        {
            public int Frame;
            public List<int> HolesAtDrop;
            public bool HolesHeldAndSealedAfterTheDropFrame;
        }

        // g1's link carries its commands `latency` frames late. It is held after frame 40 for `pauseFrames` frames, so the
        // host runs on predicting it, and its link fails in the `resumeFrames`-th frame after that, with its commands in
        // flight for ticks the host has passed.
        GuestDrop RunAPausedGuestsDrop(int latency, int pauseFrames, int resumeFrames, bool reconnect, int frames)
        {
            Start(LongJoinDelayTicks, QuorumMissDropTicks, CatchupMaxTicksPerFrame);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt");
            Watch();
            G1.Transport.LinkLatencyFrames = latency;
            int g1 = G1.LocalPlayerId;
            var drop = new GuestDrop { Frame = GuestPauseAfterFrame + pauseFrames + resumeFrames };
            for (_frame = 1; _frame <= frames; _frame++)
            {
                if (_frame == drop.Frame)
                {
                    drop.HolesAtDrop = HolesBelowTheCurrentTick(Host, g1);
                    Assert.IsNotEmpty(drop.HolesAtDrop, "precondition: the host lacks g1's commands below its current tick when g1's link fails");
                    FailTheLink(G1, reconnect);
                }
                if (_frame > GuestPauseAfterFrame && _frame <= GuestPauseAfterFrame + pauseFrames)
                    TickWithout(G1);
                else
                {
                    _h.Tick();
                    RunWhileDisconnected(G1);
                }
                if (_frame == drop.Frame)
                    drop.HolesHeldAndSealedAfterTheDropFrame = drop.HolesAtDrop.All(t => Holds(Host, g1, t) && Host.Engine.IsCommandSealed(t, g1));
            }
            return drop;
        }

        [TestCase(2, 10, 1)]
        [TestCase(5, 10, 2)]
        public void APausedGuestWhoseLinkFailsForGood_LeavesTheOthersVerifying(int latency, int pauseFrames, int resumeFrames)
        {
            RunAPausedGuestsDrop(latency, pauseFrames, resumeFrames, reconnect: false, frames: 400);

            AssertFollow(FollowSlackTicks, Host, G2);
            Assert.AreEqual(0, _desyncs[Host], "host desyncs");
            Assert.AreEqual(0, _desyncs[G2], "g2 desyncs");
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), string.Join(" | ", _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(2)));
        }

        [Test]
        public void APausedGuestWhoseLinkFailsForGood_DoesNotEndTheMatch()
        {
            RunAPausedGuestsDrop(latency: 2, pauseFrames: 10, resumeFrames: 1, reconnect: false, frames: 2700);

            AssertFollow(FollowSlackTicks, Host, G2);
        }

        [TestCase(2, 10, 1)]
        [TestCase(5, 10, 2)]
        public void TheSlotsInFlightWhenAGuestsLinkFails_AreFilledSealedInThatFrame(int latency, int pauseFrames, int resumeFrames)
        {
            var drop = RunAPausedGuestsDrop(latency, pauseFrames, resumeFrames, reconnect: false, frames: GuestPauseAfterFrame + pauseFrames + resumeFrames + 20);

            Assert.IsTrue(drop.HolesHeldAndSealedAfterTheDropFrame,
                $"the host's slots of g1 [{string.Join(",", drop.HolesAtDrop)}] are not all filled and sealed after the frame its link failed");
        }

        // The six forms in which g1 comes back: the slots filled for it hold, and it sends on after them. A peer verifies
        // what reaches it over its link, so g1 runs `latency` ticks behind.
        [TestCase(2, 6, 1)]
        [TestCase(2, 6, 2)]
        [TestCase(2, 10, 1)]
        [TestCase(2, 10, 3)]
        [TestCase(3, 10, 2)]
        [TestCase(5, 10, 2)]
        public void APausedGuestWhoseLinkFails_Reconnected_KeepsVerifying(int latency, int pauseFrames, int resumeFrames)
        {
            var drop = RunAPausedGuestsDrop(latency, pauseFrames, resumeFrames, reconnect: true, frames: 400);

            Assert.IsTrue(drop.HolesHeldAndSealedAfterTheDropFrame, "the slots in flight are filled and sealed in the frame g1's link failed");
            AssertFollow(FollowSlackTicks + latency, Host, G1, G2);
            Assert.AreEqual(0, _h.AllPeers.Sum(p => _desyncs[p]), "desyncs");
        }

        // With no command in flight below the host's current tick, the host fills only the window ahead, each slot once.
        [Test]
        public void AGuestDroppedWithNothingInFlight_IsFilledFromTheCurrentTickOnly()
        {
            const int dropFrame = 40;
            Start(LongJoinDelayTicks, QuorumMissDropTicks, CatchupMaxTicksPerFrame);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt");
            Watch();
            int g1 = G1.LocalPlayerId;
            var fills = RecordTheHostsFills(g1);
            for (_frame = 1; _frame <= dropFrame + 60; _frame++)
            {
                if (_frame == dropFrame)
                {
                    Assert.IsEmpty(HolesBelowTheCurrentTick(Host, g1), "precondition: the host holds g1's commands up to its current tick");
                    FailTheLink(G1, reconnect: false);
                }
                _h.Tick();
                RunWhileDisconnected(G1);
            }

            Assert.IsNotEmpty(fills, "precondition: the host filled g1 after its link failed");
            var below = fills.Where(f => f.Tick < f.HostCurrent).ToList();
            Assert.IsEmpty(below, $"fills below the host's current tick: {string.Join(" ", below.Select(f => $"f{f.Frame}:{f.Tick}<{f.HostCurrent}"))}");
            var twice = fills.GroupBy(f => f.Tick).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.IsEmpty(twice, $"slots broadcast more than once: [{string.Join(",", twice)}]");
        }

        // The late joiner, past its join tick, takes link latency 2 and extra delay 1 at frame 100, and its link fails for
        // good at frame 120 with a command in flight below the host's current tick. The late joiner's own state diverges at
        // tick 100 in this form for a cause outside this test, so desyncs are not counted.
        [TestCase("alt")]
        [TestCase("none")]
        public void ALateJoinerWhoseLinkFailsForGood_LeavesTheOthersVerifying(string inputs)
        {
            const int applyFrame = 100, dropFrame = 120;
            Start(LongJoinDelayTicks, QuorumMissDropTicks, CatchupMaxTicksPerFrame);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, inputs);
            _late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            SendInputs(_late, inputs);
            Watch();
            HoldBackTheLateJoiner();
            int joinTick = FindJoinTick(Host.Engine);
            int late = _late.LocalPlayerId;
            for (_frame = 1; _frame <= 420; _frame++)
            {
                if (_frame == applyFrame)
                {
                    _late.Engine.ApplyExtraDelay(1, ExtraDelaySource.DynamicPush);
                    _late.Transport.LinkLatencyFrames = 2;
                }
                if (_frame == dropFrame)
                {
                    Assert.Greater(LastSentCmdTick(_late), joinTick, "precondition: the late joiner sends past its join tick");
                    Assert.IsNotEmpty(HolesBelowTheCurrentTick(Host, late), "precondition: the host lacks the late joiner's commands below its current tick when its link fails");
                    FailTheLink(_late, reconnect: false);
                }
                _h.Tick();
                RunWhileDisconnected(_late);
            }

            AssertFollow(FollowSlackTicks, Host, G1, G2);
        }

        // ── A late joiner before its join tick ──

        sealed class LateJoin
        {
            public int FullStateTick;
            public int JoinTick;
            public int FirstHeldTick = -1;
            public int CrossingFrame = -1;
            public int HostVerifiedAfterTheCrossing = int.MinValue;
            public List<int> JoinTicksSeen = new List<int>();
        }

        bool Crosses(LateJoin join, (int Frame, int From, int To) rollback)
            => join.FirstHeldTick >= 0 && rollback.From > join.JoinTick && rollback.To < join.FirstHeldTick;

        // The late joiner (join delay 10) takes its full state with the state word flipped (`divergedState`) or as sent,
        // and its link carries its commands `latency` frames late; g2 sends `g2Inputs` in place of `inputs`, and its link
        // carries them `g2Latency` frames late. The host rolls back from past the join tick to below the late joiner's
        // first command. Records that rollback and the host's verified tick in the frame after it.
        LateJoin RunALateJoinRolledBackBelowItsJoinTick(bool divergedState, int latency, string inputs, int quorumMissDropTicks, int frames,
            string g2Inputs = null, int g2Latency = 0)
        {
            Start(ShortJoinDelayTicks, quorumMissDropTicks, 0);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, peer == G2 && g2Inputs != null ? g2Inputs : inputs);
            if (divergedState)
                _h.OnLateJoinBuild = (payload, simulation) => payload.FullStateData[0] ^= 0x5A;
            _late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int late = _late.LocalPlayerId;
            var join = new LateJoin { FullStateTick = _late.Engine.CurrentTick, JoinTick = FindJoinTick(Host.Engine) };
            Assert.Greater(join.JoinTick, join.FullStateTick, "precondition: the host accepted the late joiner with a join tick ahead");
            if (divergedState)
                Assert.GreaterOrEqual(_late.Engine.ResyncHashMismatchCount, 1, "precondition: the late joiner's full state hash does not match");
            SendInputs(_late, inputs);
            _late.Transport.LinkLatencyFrames = latency;
            G2.Transport.LinkLatencyFrames = g2Latency;
            if (divergedState)
            {
                // The host hears no other guest's sync hash from the late joiner's full state on, so it cannot tell that
                // the late joiner diverged and not itself, and runs the rung-1 rollback of its desyncs with the late joiner
                // (a host that heard another guest match at a tick skips it).
                var serializer = new MessageSerializer();
                int fullStateTick = join.FullStateTick;
                Host.Transport.DropIncoming = (from, data) =>
                    data.Length > 0 && data[0] == (byte)NetworkMessageType.SyncHash
                    && serializer.Deserialize(data) is SyncHashMessage hash && hash.PlayerId != late && hash.Tick >= fullStateTick;
            }
            Watch();
            for (_frame = 1; _frame <= frames; _frame++)
            {
                _h.Tick();
                AgeTheHostsWallClockCooldowns();
                if (join.FirstHeldTick < 0)
                {
                    for (int t = join.FullStateTick - 2; t <= Host.Engine.CurrentTick; t++)
                    {
                        if (Holds(Host, late, t))
                        {
                            join.FirstHeldTick = t;
                            break;
                        }
                    }
                }
                if (join.CrossingFrame < 0)
                {
                    foreach (var rollback in _rollbacks[Host])
                    {
                        if (Crosses(join, rollback))
                        {
                            join.CrossingFrame = rollback.Frame;
                            break;
                        }
                    }
                }
                if (join.CrossingFrame >= 0 && _frame == join.CrossingFrame + 1)
                    join.HostVerifiedAfterTheCrossing = Host.Engine.LastVerifiedTick;
            }
            Assert.GreaterOrEqual(join.CrossingFrame, 0,
                $"precondition: the host rolls back from past join tick {join.JoinTick} to below the late joiner's first command {join.FirstHeldTick}");
            return join;
        }

        // The late joiner's state diverges, so the host rolls back to below its first command and catches the late joiner
        // up with a resync. The late joiner's own resyncs and the host's desyncs are that recovery, not counted here.
        [TestCase("none")]
        [TestCase("alt")]
        public void ALateJoinerFromADivergedFullState_IsNotWaitedForBeforeItsJoinTick(string inputs)
        {
            var join = RunALateJoinRolledBackBelowItsJoinTick(divergedState: true, latency: 0, inputs, QuorumMissDropTicks, frames: 600);
            int late = _late.LocalPlayerId;

            Assert.GreaterOrEqual(join.HostVerifiedAfterTheCrossing, join.FirstHeldTick,
                "the host's verified chain does not pass the ticks before the late joiner's first command in the frame after the rollback");
            var belowTheJoinTick = PresumedDrops().Where(d => d.PlayerId == late && d.StallTick < join.JoinTick).ToList();
            Assert.IsEmpty(belowTheJoinTick, $"the late joiner is presumed dropped before its join tick {join.JoinTick}: stallTick {string.Join(",", belowTheJoinTick.Select(d => d.StallTick))}");
            foreach (var guest in new[] { G1, G2 })
            {
                Assert.AreEqual(0, _desyncs[guest], $"p{guest.LocalPlayerId} desyncs");
                Assert.AreEqual(0, guest.Engine.ResyncRequestTotalCount, $"p{guest.LocalPlayerId} resync requests");
            }
            AssertFollow(FollowSlackTicks, Host, G1, G2, _late);
        }

        [Test]
        public void ALateJoinerFromADivergedFullState_WithoutTheWatchdog_IsNotWaitedForBeforeItsJoinTick()
        {
            RunALateJoinRolledBackBelowItsJoinTick(divergedState: true, latency: 0, "none", quorumMissDropTicks: 0, frames: 600);

            AssertFollow(FollowSlackTicks, Host, G1, G2, _late);
        }

        // The late joiner's commands reach the others late, and g2's, which change every tick, too: the guests roll back
        // from past the join tick to below the late joiner's first command, and each walks its verified chain over those
        // ticks without it. No peer takes a command of the late joiner before its join tick, so another guest's late
        // commands bring the rollback — with "none" only g2's change, so g2 has none to roll back for.
        [TestCase("none")]
        [TestCase("alt")]
        public void GuestsRolledBackBelowALateJoinersJoinTick_KeepVerifying(string inputs)
        {
            var join = RunALateJoinRolledBackBelowItsJoinTick(divergedState: false, latency: 3, inputs, QuorumMissDropTicks, frames: 600,
                g2Inputs: "alt", g2Latency: 5);

            foreach (var guest in new[] { G1, G2 })
                Assert.AreEqual(0, guest.Engine.ResyncRequestTotalCount, $"p{guest.LocalPlayerId} resync requests");
            AssertFollow(FollowSlackTicks, Host, G1, G2, _late);
            foreach (var guest in inputs == "none" ? new[] { G1 } : new[] { G1, G2 })
                Assert.IsTrue(_rollbacks[guest].Any(r => Crosses(join, r)),
                    $"p{guest.LocalPlayerId} has no rollback from past join tick {join.JoinTick} to below {join.FirstHeldTick}");
        }

        // While the late joiner (join delay 120) is held back and has sent nothing of its own, g1 stops sending for 30
        // frames on a live link, so the host's verified chain stops below the join tick and the quorum-miss watchdog runs.
        [Test]
        public void ALateJoinerHeldBack_IsNotPresumedDroppedBeforeItsJoinTick()
        {
            const int holdFrames = CatchupDistanceFrames, pauseFrom = 10, pauseFrames = 30;
            Start(LongJoinDelayTicks, QuorumMissDropTicks, CatchupMaxTicksPerFrame);
            _late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int late = _late.LocalPlayerId;
            int fullStateTick = _late.Engine.CurrentTick;
            int joinTick = FindJoinTick(Host.Engine);
            Watch();
            var sealedBelowTheJoinTick = new SortedSet<int>();
            int firstStallTick = int.MinValue;
            bool lateHeldTheFirstStallTick = false;
            for (_frame = 1; _frame <= 460; _frame++)
            {
                int firstHeldBefore = int.MaxValue;
                for (int t = fullStateTick; t < joinTick; t++)
                {
                    if (Holds(Host, late, t))
                    {
                        firstHeldBefore = t;
                        break;
                    }
                }
                bool hold = _frame <= holdFrames;
                bool pause = _frame >= pauseFrom && _frame < pauseFrom + pauseFrames;
                if (hold || pause)
                    TickWithout(hold ? _late : null, pause ? G1 : null);
                else
                    _h.Tick();
                if (firstStallTick == int.MinValue && PresumedDrops().Count > 0)
                {
                    firstStallTick = PresumedDrops()[0].StallTick;
                    lateHeldTheFirstStallTick = firstHeldBefore <= firstStallTick;
                }
                for (int t = fullStateTick; t < joinTick; t++)
                {
                    if (Host.Engine.IsCommandSealed(t, late))
                        sealedBelowTheJoinTick.Add(t);
                }
            }

            Assert.Less(firstStallTick, joinTick, "precondition: the watchdog runs at a stall tick before the join tick");
            Assert.IsFalse(lateHeldTheFirstStallTick, "precondition: the late joiner had sent nothing for the first stall tick");
            var presumedBelow = PresumedDrops().Where(d => d.PlayerId == late && d.StallTick < joinTick).ToList();
            Assert.IsEmpty(presumedBelow, $"the late joiner is presumed dropped before its join tick {joinTick}: stallTick {string.Join(",", presumedBelow.Select(d => d.StallTick))}");
            Assert.IsEmpty(sealedBelowTheJoinTick, $"the host filled the late joiner's slots before its join tick {joinTick}: [{string.Join(",", sealedBelowTheJoinTick)}]");
            Assert.AreEqual(0, _desyncs[G1], "g1 desyncs");
            Assert.AreEqual(0, _desyncs[G2], "g2 desyncs");
        }

        // ── The join tick ──

        // The host writes the join tick when it accepts the late joiner, every other peer when the join command reaches
        // it, and all hold the same tick.
        [Test]
        public void TheJoinTick_IsKnownOnEveryPeerOnceItHoldsTheJoin()
        {
            Start(LongJoinDelayTicks, QuorumMissDropTicks, CatchupMaxTicksPerFrame);
            _late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int late = _late.LocalPlayerId;
            int joinTick = FindJoinTick(Host.Engine);
            Assert.Greater(joinTick, 0, "precondition: the host holds the join command");
            Assert.AreEqual(joinTick, Host.Engine.JoinTickOf(late), "the host's join tick at its accept");

            var arrived = new HashSet<TestPeer>();
            for (_frame = 1; _frame <= 200; _frame++)
            {
                _h.Tick();
                foreach (var peer in new[] { G1, G2, _late })
                {
                    if (FindJoinTick(peer.Engine) >= 0)
                        arrived.Add(peer);
                    if (arrived.Contains(peer))
                        Assert.AreEqual(joinTick, peer.Engine.JoinTickOf(late), $"frame {_frame}: p{peer.LocalPlayerId}'s join tick once it holds the join");
                    else
                        Assert.AreEqual(int.MinValue, peer.Engine.JoinTickOf(late), $"frame {_frame}: p{peer.LocalPlayerId}'s join tick before the join reaches it");
                }
            }
            Assert.AreEqual(3, arrived.Count, "precondition: the join reaches every peer");
            foreach (var peer in _h.AllPeers)
            {
                foreach (var other in _h.AllPeers.Where(p => p != _late))
                    Assert.AreEqual(int.MinValue, peer.Engine.JoinTickOf(other.LocalPlayerId), $"p{peer.LocalPlayerId}'s join tick of p{other.LocalPlayerId}, in the roster from the start");
            }
        }

        // Through the host's rollbacks below the join tick and the late joiner's resyncs, each of which applies a full state
        // and clears its input buffer.
        [Test]
        public void TheJoinTick_OutlivesRollbacksAndFullStates()
        {
            var join = RunALateJoinRolledBackBelowItsJoinTick(divergedState: true, latency: 0, "none", QuorumMissDropTicks, frames: 600);

            Assert.Greater(_late.Engine.ResyncRequestTotalCount, 0, "precondition: the late joiner applied a resync full state");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(join.JoinTick, peer.Engine.JoinTickOf(_late.LocalPlayerId), $"p{peer.LocalPlayerId}'s join tick");
        }

        [Test]
        public void TheJoinTick_IsGoneAfterStop()
        {
            Start(LongJoinDelayTicks, QuorumMissDropTicks, CatchupMaxTicksPerFrame);
            _late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            int late = _late.LocalPlayerId;
            Assert.AreNotEqual(int.MinValue, Host.Engine.JoinTickOf(late), "precondition: the host holds the join tick");

            Host.Engine.Stop();

            Assert.AreEqual(int.MinValue, Host.Engine.JoinTickOf(late));
        }

        [Test]
        public void AReconnectedGuest_HasNoJoinTick()
        {
            RunAPausedGuestsDrop(latency: 2, pauseFrames: 10, resumeFrames: 1, reconnect: true, frames: 200);

            Assert.IsTrue(G1.Transport.IsConnected, "precondition: g1 reconnected");
            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(int.MinValue, peer.Engine.JoinTickOf(G1.LocalPlayerId), $"p{peer.LocalPlayerId}'s join tick of g1");
        }

        static PlayerJoinCommand Join(int tick, int joinedPlayerId)
        {
            var c = CommandPool.Get<PlayerJoinCommand>();
            c.Tick = tick;
            c.PlayerId = 0;
            c.JoinedPlayerId = joinedPlayerId;
            c.Entitlement = null;
            return c;
        }

        static EmptyCommand Empty(int tick, int playerId)
        {
            var c = CommandPool.Get<EmptyCommand>();
            c.Tick = tick;
            c.PlayerId = playerId;
            return c;
        }

        [Test]
        public void ASecondJoinOfThePlayer_OnTheTick_LeavesTheJoinTick_OnAnotherTick_ReplacesIt()
        {
            var buffer = new InputBuffer();
            buffer.AddCommand(Join(tick: 30, joinedPlayerId: 3));
            buffer.AddCommand(Join(tick: 30, joinedPlayerId: 3));
            Assert.AreEqual(30, buffer.JoinTickOf(3));

            buffer.AddCommand(Join(tick: 80, joinedPlayerId: 3));
            Assert.AreEqual(80, buffer.JoinTickOf(3), "a new join of the id");
            Assert.AreEqual(int.MinValue, buffer.JoinTickOf(2), "a player with no join");
        }

        [Test]
        public void TheJoinTick_OutlivesClear_AndIsGoneAfterClearJoinTicks()
        {
            var buffer = new InputBuffer();
            buffer.AddCommand(Join(tick: 30, joinedPlayerId: 3));

            buffer.Clear();
            Assert.AreEqual(30, buffer.JoinTickOf(3), "after Clear");

            buffer.ClearJoinTicks();
            Assert.AreEqual(int.MinValue, buffer.JoinTickOf(3), "after ClearJoinTicks");
        }

        [Test]
        public void TheChain_DoesNotRequireALateJoinerBeforeItsJoinTick()
        {
            var buffer = new InputBuffer();
            var roster = new List<int> { 0, 1, 3 };
            buffer.AddCommand(Join(tick: 30, joinedPlayerId: 3));
            foreach (int tick in new[] { 29, 30 })
            {
                buffer.AddCommand(Empty(tick, 0));
                buffer.AddCommand(Empty(tick, 1));
            }

            Assert.IsTrue(buffer.HasAllJoinedCommands(29, roster), "before the join tick");
            Assert.IsFalse(buffer.HasAllJoinedCommands(30, roster), "at the join tick");
            buffer.AddCommand(Empty(30, 3));
            Assert.IsTrue(buffer.HasAllJoinedCommands(30, roster), "at the join tick with the late joiner's command");
            Assert.IsFalse(buffer.HasAllJoinedCommands(28, roster), "a tick with no command");
        }
    }
}
