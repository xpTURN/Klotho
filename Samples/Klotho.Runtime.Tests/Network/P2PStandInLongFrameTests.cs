using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A host that runs several ticks in one frame while the app of a guest it has let in, a player that came back or a
    /// late joiner, does not run: the host stands in for the guest at every one of those ticks, so every other peer goes on
    /// verifying, and the peers that verified a tick ran the same commands there. A tick past the host's rollback window is
    /// confirmed with what the host ran. Nobody moves on the direction the guest held before its link failed. A guest that
    /// resyncs within its session keeps the ticks the host has passed for its own commands.
    /// </summary>
    [TestFixture]
    public class P2PStandInLongFrameTests : P2PResyncLateArrivalsTests
    {
        const string SameApp = "same app", NewApp = "new app", LateJoiner = "late joiner";
        // Ticks a guest stands for, below the time the host stands in for one.
        const int HoldTicks = 160;
        const int LateJoinDelay = 10;
        // The host verifies up to its last tick run, so it is one behind its current tick; a frame of k ticks adds k.
        const int MostLag = 10;
        // The host sends the tick it ran last again in each frame.
        const int MostSendsOfATick = 2;
        // The flag of a command the host sends for another player.
        const byte ProxyTimingFlag = 1;

        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly FieldInfo LocalTickField = typeof(KlothoNetworkService).GetField("_localTick", Priv);
        static readonly MethodInfo InjectCatchupPlayerInputsMethod = typeof(KlothoNetworkService).GetMethod("InjectCatchupPlayerInputs", Priv);

        [SetUp]
        public void RequireTheMembersOfThePass()
        {
            foreach (var field in new[] { LateJoinCatchupsField, TransportField, ServiceLoggerField, LocalTickField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(InjectCatchupPlayerInputsMethod, "InjectCatchupPlayerInputs is missing");
        }

        Dictionary<int, LateJoinCatchupInfo> Catchups => (Dictionary<int, LateJoinCatchupInfo>)LateJoinCatchupsField.GetValue(Host.NetworkService);

        static int Lag(TestPeer peer) => peer.Engine.CurrentTick - peer.Engine.LastVerifiedTick;

        sealed class Run
        {
            public TestPeer Guest;
            public int LetInFrame = -1, MarkersTaken, MostHostLag, MostG2Lag, MostTicksInAFrame, MostSends, Resyncs, PresumedDrops;
            public string End;
            public override string ToString()
                => $"[let in at frame {LetInFrame} markers taken while it stood {MarkersTaken} most ticks in a frame {MostTicksInAFrame} most lag host {MostHostLag} g2 {MostG2Lag} most sends of a tick {MostSends} presumed drops {PresumedDrops} resyncs {Resyncs} end {End}]";
        }

        // At the event frame g1 drops and comes back two frames later, in the same app or in a new one, or a late joiner
        // connects. The guest's loop stops before it runs with the full state the host lets it in with, for `hold` frames.
        // `ticksIn(n)` is the number of ticks the n-th frame of the stop carries.
        Run RunAGuestThatStands(string kind, int hold, Func<int, int> ticksIn, int framesAfter)
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5 }, LateJoinDelay);
            SendInputs(Host);
            SendInputs(G1);
            SendInputs(G2);
            var run = new Run { Guest = G1 };
            var sends = CountSendsToG2(() => run.Guest.LocalPlayerId);
            if (kind != LateJoiner)
                G1.Transport.LinkLatencyFrames = 1;
            for (_frame = 1; run.LetInFrame < 0 || _frame <= run.LetInFrame + hold + framesAfter; _frame++)
            {
                Assert.Less(_frame, 2000, "precondition: the host let the guest in");
                if (_frame == EventFrame && kind != LateJoiner)
                {
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                }
                if (_frame == EventFrame + 2)
                {
                    if (kind == SameApp)
                        LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                    else
                    {
                        run.Guest = kind == NewApp
                            ? _h.ColdReconnectGuest(G1, new TestTransport(), insideConnectionCallback: false, deterministicHash: true)
                            : _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                        Watch(run.Guest);
                        run.LetInFrame = _frame - 1;
                    }
                }
                if (run.LetInFrame == _frame - 1)
                    sends.Clear();
                bool stands = run.LetInFrame >= 0 && _frame > run.LetInFrame && _frame <= run.LetInFrame + hold;
                int before = Host.Engine.CurrentTick;
                if (stands)
                    _h.TickExcept(run.Guest, 0.025f * ticksIn(_frame - run.LetInFrame));
                else
                    _h.Tick();
                RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();
                if (run.LetInFrame < 0 && Catchups.Count > 0)
                    run.LetInFrame = _frame;
                if (stands)
                {
                    Assert.AreEqual(1, Catchups.Count, "precondition: the host runs a catch-up for the guest");
                    run.MarkersTaken = Math.Max(run.MarkersTaken, Catchups.Values.Count(c => c.CompletionReceived));
                    run.MostTicksInAFrame = Math.Max(run.MostTicksInAFrame, Host.Engine.CurrentTick - before);
                    run.MostHostLag = Math.Max(run.MostHostLag, Lag(Host));
                    run.MostG2Lag = Math.Max(run.MostG2Lag, Lag(G2));
                    run.MostSends = sends.Count == 0 ? 0 : sends.Values.Max();
                }
            }
            run.Resyncs = _h.AllPeers.Sum(p => p.Engine.ResyncRequestTotalCount);
            run.PresumedDrops = _log.Count("[PresumedDrop]");
            run.End = Ticks();
            return run;
        }

        // How often the host has sent g2 a command of the player for each tick.
        Dictionary<int, int> CountSendsToG2(Func<int> player)
        {
            var sends = new Dictionary<int, int>();
            var serializer = new MessageSerializer();
            G2.Transport.DropIncoming = (from, data) =>
            {
                if (data[0] == (byte)NetworkMessageType.Command && serializer.Deserialize(data) is CommandMessage command && command.PlayerId == player())
                    sends[command.Tick] = sends.TryGetValue(command.Tick, out int before) ? before + 1 : 1;
                return false;
            };
            return sends;
        }

        void Watch(TestPeer peer)
        {
            _ran[peer] = new Dictionary<int, string>();
            _desyncs[peer] = 0;
            peer.Engine.OnDesyncDetected += (local, remote) => _desyncs[peer]++;
            SendInputs(peer);
        }

        void AssertTheGuestStood(Run run)
        {
            Assert.AreEqual(0, run.MarkersTaken, $"precondition: the guest stood before its catch-up ended {run}");
            Assert.GreaterOrEqual(run.MostTicksInAFrame, 2, $"precondition: the host ran several ticks in a frame {run}");
        }

        void AssertTheOthersRanTheSame(Run run)
        {
            var differing = TicksRunDifferently(Host, G2, 30);
            Assert.IsEmpty(differing, $"ticks the host and g2 ran on other commands {run} {Describe(Host, G2, differing)}");
            Assert.AreEqual(0, _desyncs.Values.Sum(), $"desyncs {run}");
        }

        // Every frame of the host carries two ticks.
        [Test]
        public void AHostOfSeveralTicksAFrame_GoesOnVerifying_WhileAGuestItLetInStands(
            [Values(SameApp, NewApp, LateJoiner)] string kind)
        {
            var run = RunAGuestThatStands(kind, HoldTicks / 2, n => 2, 0);

            AssertTheGuestStood(run);
            Assert.LessOrEqual(run.MostHostLag, MostLag, $"the host went on verifying while the guest stood {run}");
            Assert.LessOrEqual(run.MostG2Lag, MostLag, $"g2 went on verifying while the guest stood {run}");
            Assert.AreEqual(0, run.PresumedDrops, $"the host stood in for the guest, and did not count it as dropped {run}");
            Assert.LessOrEqual(run.MostSends, MostSendsOfATick, $"times the host sent a tick of the guest {run}");
            AssertTheOthersRanTheSame(run);
        }

        // One frame of the host carries several ticks, `after` frames after the host let the guest in. Three ticks one frame
        // after it are ticks the host had filled ahead for the dropped player.
        [Test]
        public void OneLongFrameOfTheHost_LeavesNoTickOfAGuestItLetInEmpty(
            [Values(SameApp, NewApp, LateJoiner)] string kind, [Values(1, 10)] int after, [Values(3, 20)] int ticks)
        {
            var run = RunAGuestThatStands(kind, HoldTicks - ticks, n => n == after ? ticks : 1, 0);

            AssertTheGuestStood(run);
            Assert.LessOrEqual(run.MostHostLag, MostLag + ticks, $"the host went on verifying while the guest stood {run}");
            Assert.LessOrEqual(Lag(Host), MostLag, $"the host verifies up to its current tick {run}");
            Assert.LessOrEqual(Lag(G2), MostLag, $"g2 verifies up to its current tick {run}");
            AssertTheOthersRanTheSame(run);
        }

        // g1 held a direction when its link failed. The host lets it back in a few ticks later, and its app stops.
        [Test]
        public void AGuestThatStandsAfterItCameBack_NoLongerMovesInTheDirectionItHeld([Values(2, 3)] int ticksPerFrame)
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5 }, LateJoinDelay);
            HoldADirection(G1);
            G1.Transport.LinkLatencyFrames = 1;
            for (int i = 0; i < 40; i++)
                _h.Tick();
            int droppedAt = Host.Engine.CurrentTick;
            LetG1BackIn();
            int letInAt = Host.Engine.CurrentTick;
            for (int i = 0; i < 40; i++)
                _h.TickExcept(G1, 0.025f * ticksPerFrame);

            Assert.IsFalse(Catchups.Values.Single().CompletionReceived, "precondition: g1 stood before its catch-up ended");
            foreach (var peer in new[] { Host, G2 })
            {
                var held = _ran[peer].Where(t => t.Value.Contains(nameof(ColdReconnectContinuousCommand))).Select(t => t.Key).OrderBy(t => t).ToList();
                Assert.IsTrue(held.Contains(droppedAt), $"precondition: p{peer.LocalPlayerId} ran g1's direction when the link failed");
                CollectionAssert.IsEmpty(held.Where(t => t > letInAt), $"ticks after g1 was let in at {letInAt} at which p{peer.LocalPlayerId} ran g1's direction");
            }
        }

        static void HoldADirection(TestPeer peer)
        {
            peer.Engine.OnPreTick += tick =>
            {
                var command = CommandPool.Get<ColdReconnectContinuousCommand>();
                command.Seq = 7;
                peer.Engine.InputCommand(command);
            };
        }

        // g2 does not run either, so the host's verified tick stands while the ticks it stands in at grow.
        [Test]
        public void AHostThatWaitsForAnotherGuest_SendsNoTickAgainAndAgain()
        {
            StandInForG1(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = 0 });
            var sends = RunTheHostAlone(40, ticksPerFrame: 2);

            Assert.Greater(Lag(Host), 30, "precondition: the host's verified tick stands");
            Assert.Greater(sends.Count, 30, "precondition: the host stood in for g1");
            Assert.LessOrEqual(sends.Values.Max(), MostSendsOfATick, "times the host sent a tick of g1");
        }

        // g1 does not run from before the late joiner's join tick on, and the late joiner's app stops: the host counts the late
        // joiner as dropped while its verified tick stands below that tick. The player is in no peer's roster there.
        [Test]
        public void AHostThatWaitsForAnotherGuest_SendsNoTickOfALateJoinerBelowItsJoinTick()
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = 0 }, LateJoinDelay);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            var joiner = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            Assert.AreEqual(1, Catchups.Count, "precondition: the host let the late joiner in");
            int joinTick = Catchups.Values.Single().JoinTick;

            var sends = RunTheHostAlone(300, ticksPerFrame: 1, () => joiner.LocalPlayerId);

            Assert.AreEqual(1, _log.Count("[PresumedDrop]"), "precondition: the host counted the late joiner as dropped");
            Assert.Less(Host.Engine.LastVerifiedTick, joinTick - 1, "precondition: the host's verified tick stands below the join tick");
            Assert.AreEqual(joinTick, sends.Keys.Min(), "the first tick of the late joiner the host sent");
        }

        // The host lets g1 back in, and g1's app stops.
        void StandInForG1(SimulationConfig config)
        {
            Start(config, LateJoinDelay);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            G1.Transport.LinkLatencyFrames = 1;
            LetG1BackIn();
        }

        void LetG1BackIn()
        {
            DropAndComeBack(G1);
            for (int i = 0; i < 20 && Catchups.Count == 0; i++)
            {
                _h.Tick();
                RunWhileDisconnected(G1);
            }
            Assert.AreEqual(1, Catchups.Count, "precondition: the host runs a catch-up for g1");
        }

        // How often the host sent each tick of the player, g1 unless given.
        Dictionary<int, int> RunTheHostAlone(int frames, int ticksPerFrame, Func<int> player = null)
        {
            var sends = CountSendsToG2(player ?? (() => G1.LocalPlayerId));
            for (int i = 0; i < frames; i++)
            {
                TestTransport.AdvanceFrame();
                _h.UpdateHost();
                Host.Engine.Update(0.025f * ticksPerFrame);
            }
            return sends;
        }

        // g1 resyncs within its session, and its own commands for the ticks the host has passed are on their way: the host
        // stands in at the tick it ran last only.
        [Test]
        public void AGuestThatResyncsWithinItsSession_KeepsTheTicksTheHostHasPassed()
        {
            const int Link = 4, TicksPerFrame = 3;
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5 }, LateJoinDelay);
            foreach (var peer in _h.AllPeers)
            {
                SendInputs(peer);
                peer.Engine.ApplyExtraDelay(2 * Link + 2, ExtraDelaySource.DynamicPush);
            }
            G1.Transport.LinkLatencyFrames = Link;
            for (int i = 0; i < 40; i++)
                _h.Tick();
            var stoodInAt = StandInsForG1();
            RequestAResync(G1);
            int inSession = 0;
            for (int i = 0; i < 30; i++)
            {
                _h.Tick(0.025f * TicksPerFrame);
                inSession += Catchups.Values.Count(c => c.IsInSessionResync);
            }

            Assert.Greater(inSession, 0, "precondition: the host runs the catch-up of a resync");
            Assert.IsNotEmpty(stoodInAt, "precondition: the host stood in for g1");
            CollectionAssert.IsEmpty(stoodInAt.Where(c => c.Tick < c.HostTick), "ticks the host had passed when it stood in for g1 at them");
            Assert.AreEqual(1, G1.Engine.ResyncRequestTotalCount, "resyncs of g1");
        }

        // The service can open another room.
        [Test]
        public void ARoomThatIsLeft_LeavesNoCatchUpBehind()
        {
            StandInForG1(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });

            Host.NetworkService.LeaveRoom();

            CollectionAssert.IsEmpty(Catchups, "catch-ups of the room before");
        }

        // The ticks at which the host stands in for g1, and its own tick then.
        List<(int Tick, int HostTick)> StandInsForG1()
        {
            var stoodInAt = new List<(int, int)>();
            var serializer = new MessageSerializer();
            G2.Transport.DropIncoming = (from, data) =>
            {
                if (from == 0 && Catchups.Count == 1 && data[0] == (byte)NetworkMessageType.Command && serializer.Deserialize(data) is CommandMessage command
                    && command.PlayerId == G1.LocalPlayerId && (command.TimingFlags & ProxyTimingFlag) != 0)
                    stoodInAt.Add((command.Tick, command.SenderTick));
                return false;
            };
            return stoodInAt;
        }

        // One frame of the host longer than its rollback window learns that g1 dropped and lets it back in. g1 held a
        // direction, so the host ran those ticks on it: the ticks past the window are confirmed with what the host ran.
        [Test]
        public void AFrameLongerThanTheRollbackWindow_ConfirmsTheTicksPastItWithWhatTheHostRan()
        {
            const int Ticks = 100;
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, TickDriftWarnMultiplier = 0 }, 120);
            HoldADirection(G1);
            for (_frame = 1; _frame <= 40; _frame++)
                _h.Tick();
            int g1Player = G1.LocalPlayerId;
            var hostRan = new Dictionary<int, bool>();
            Host.Simulation.OnTickCommands = (tick, commands) => hostRan[tick] = commands.Any(c => c.PlayerId == g1Player && c is ColdReconnectContinuousCommand);
            var sent = new Dictionary<int, bool>();
            var serializer = new MessageSerializer();
            var factory = new CommandFactory();
            G2.Transport.OnDataReceived += (from, data, length) =>
            {
                if (serializer.Deserialize(data, length) is CommandMessage command && command.PlayerId == g1Player)
                {
                    var reader = new SpanReader(command.CommandDataSpan);
                    bool holds = factory.DeserializeCommandRaw(ref reader) is ColdReconnectContinuousCommand;
                    sent[command.Tick] = holds || sent.TryGetValue(command.Tick, out bool before) && before;
                }
            };
            int before = Host.Engine.CurrentTick;

            G1.Transport.Disconnect();
            LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
            RunWhileDisconnected(G1);
            G1.NetworkService.Update();
            _h.TickExcept(G1, 0.025f * Ticks);
            Assert.AreEqual(before + Ticks, Host.Engine.CurrentTick, "precondition: the host ran the long frame");
            Assert.AreEqual(1, _h.GetLateJoinCatchupsCount(), "precondition: the frame let g1 back in");
            for (int i = 0; i < 20; i++)
                _h.TickExcept(G1);

            Assert.IsTrue(hostRan.Any(t => t.Key > before + 1 && t.Key < before + 20 && t.Value), "precondition: the host ran ticks of the long frame on the direction g1 held");
            Assert.LessOrEqual(Lag(Host), MostLag, "the host verifies up to its current tick");
            var differing = hostRan.Where(t => t.Key >= before && t.Key <= Host.Engine.LastVerifiedTick && sent.TryGetValue(t.Key, out bool s) && s != t.Value).Select(t => t.Key).OrderBy(t => t).ToList();
            Assert.IsEmpty(differing, "ticks at which the host ran another command of g1 than the one it sent");
            Assert.AreEqual(0, G2.Engine.ResyncRequestTotalCount, "resyncs of g2");
        }

        // The app runs again: it follows the host, and every peer runs the same commands.
        [Test]
        public void AGuestThatRunsAgain_FollowsTheHostOfSeveralTicksAFrame(
            [Values(SameApp, NewApp, LateJoiner)] string kind, [Values(1, 20)] int hold)
        {
            var run = RunAGuestThatStands(kind, hold, n => 2, 300);

            AssertTheGuestStood(run);
            Assert.IsEmpty(Catchups, $"precondition: the guest has caught up {run}");
            Assert.IsTrue(_h.AllPeers.All(p => Lag(p) <= MostLag), $"every peer verifies up to its current tick {run}");
            CollectionAssert.IsEmpty(EndTicksDiffering(_h.AllPeers.ToList()), $"ticks the peers hold different states for at the end {run}");
            AssertTheOthersRanTheSame(run);
        }

        static void DropAndComeBack(TestPeer guest)
        {
            guest.Transport.Disconnect();
            LastTransportReconnectField.SetValue(guest.NetworkService, 0L);
        }

        // g2's catch-up ends on a tick that the host's stand-in for g1 verifies, inside the pass that stands in. A removal
        // ends a running enumeration of a dictionary on Unity's runtime, and this test makes one do so here.
        [Test]
        public void ACatchUpThatEndsWhileTheHostStandsInForAnother_LeavesTheStandInOn()
        {
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5 }, LateJoinDelay);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            var catchups = Catchups;
            int held = 0, endedInThePass = 0;
            Host.Engine.OnVerifiedInputBatchReady += (from, count, data, length) =>
            {
                if (catchups.Count < held)
                {
                    if (Environment.StackTrace.Contains(InjectCatchupPlayerInputsMethod.Name))
                        endedInThePass++;
                    catchups.EnsureCapacity(catchups.EnsureCapacity(0) + 1);
                }
                held = catchups.Count;
            };
            G1.Transport.LinkLatencyFrames = 1;
            DropAndComeBack(G1);
            for (int i = 0; i < 20 && catchups.Count == 0; i++)
            {
                _h.Tick();
                RunWhileDisconnected(G1);
            }
            Assert.AreEqual(1, catchups.Count, "precondition: the host runs a catch-up for g1");
            for (int i = 0; i < 20; i++)
                _h.TickExcept(G1);
            DropAndComeBack(G2);
            int most = 0;
            for (int i = 0; i < 100; i++)
            {
                _h.TickExcept(G1);
                RunWhileDisconnected(G2);
                most = Math.Max(most, catchups.Count);
            }

            Assert.AreEqual(2, most, "precondition: the host ran a catch-up for each");
            Assert.AreEqual(1, endedInThePass, "precondition: g2's catch-up ended inside the pass");
            CollectionAssert.AreEqual(new[] { G1.LocalPlayerId }, catchups.Values.Select(c => c.PlayerId), "the catch-ups that run on");
            Assert.LessOrEqual(Lag(Host), MostLag, "the host verifies up to its current tick");
            Assert.LessOrEqual(Lag(G2), MostLag, "g2 verifies up to its current tick");
        }

        // The pass over two catch-ups, each with 20 ticks to fill.
        [Test]
        public void TheStandInPass_AllocatesNothing()
        {
            const int Ticks = 20;
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = 0 }, LateJoinDelay);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer);
            G1.Transport.LinkLatencyFrames = 1;
            DropAndComeBack(G1);
            for (int i = 0; i < 20 && Catchups.Count == 0; i++)
            {
                _h.Tick();
                RunWhileDisconnected(G1);
            }
            for (int i = 0; i < 10; i++)
                _h.TickExcept(G1);
            _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            for (int i = 0; i < LateJoinDelay + 2 * Ticks; i++)
            {
                Host.NetworkService.Update();
                Host.Engine.Update(0.025f);
            }
            var players = Catchups.Values.Select(c => c.PlayerId).ToArray();
            Assert.AreEqual(2, players.Length, "precondition: the host runs a catch-up for each");
            int last = (int)LocalTickField.GetValue(Host.NetworkService);
            Assert.Less(Host.Engine.LastVerifiedTick, last - Ticks, "precondition: the host's verified tick stands, on the commands of g2");
            var pass = (Action)InjectCatchupPlayerInputsMethod.CreateDelegate(typeof(Action), Host.NetworkService);
            var buffer = Buffer(Host);
            int filled = 0;
            void Empty() => buffer.ClearAfter(last - Ticks);
            int Held() => players.Sum(p => Enumerable.Range(last - Ticks + 1, Ticks).Count(t => buffer.HasCommandForTick(t, p)));

            var transport = TransportField.GetValue(Host.NetworkService);
            var logger = ServiceLoggerField.GetValue(Host.NetworkService);
            TransportField.SetValue(Host.NetworkService, new FakeTransport());
            ServiceLoggerField.SetValue(Host.NetworkService, null);
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    Empty();
                    pass();
                }
                filled = Held();
                long filling = AllocProbe.SmallestWindow(pass, Empty);
                long held = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 1000; i++)
                        pass();
                });

                Assert.AreEqual(2 * Ticks, filled, "precondition: the pass fills every tick");
                Assert.AreEqual(0, filling, "bytes allocated by a pass that fills them");
                Assert.AreEqual(0, held, "bytes allocated by passes that find them held");
            }
            finally
            {
                TransportField.SetValue(Host.NetworkService, transport);
                ServiceLoggerField.SetValue(Host.NetworkService, logger);
            }
        }
    }
}
