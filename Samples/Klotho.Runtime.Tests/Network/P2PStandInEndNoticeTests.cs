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
    /// The host answers a guest's catch-up end marker with the last tick it filled for it. Until that answer the guest
    /// sends empty commands and system commands only, and its own commands start at the tick after. A system command sent
    /// meanwhile leaves none of the guest's slots open, and a late joiner's game is told of its activation once the wait has
    /// ended. The guest does not wait for ever, and takes no answer that is not for it.
    /// </summary>
    [TestFixture]
    public class P2PStandInEndNoticeTests : P2PResyncLateArrivalsTests
    {
        const byte ProxyTimingFlag = 1;
        const float WaitMs = 2500f;
        const float WaitMaxMs = 15000f;
        const float FrameSeconds = 0.025f;
        const int WaitFrames = (int)(WaitMs / 25f);
        const int WaitMaxFrames = (int)(WaitMaxMs / 25f);
        const string WaitRanOut = "No answer from the host on its stand-ins";

        static readonly FieldInfo AwaitsStandInEndField = typeof(KlothoEngine).GetField("_awaitsStandInEnd", Priv);
        static readonly FieldInfo ServiceAwaitsStandInEndField = typeof(KlothoNetworkService).GetField("_awaitsStandInEnd", Priv);
        static readonly FieldInfo OwnCommandFloorField = typeof(KlothoEngine).GetField("_ownCommandFloorTick", Priv);
        static readonly FieldInfo ResyncAnswersAwaitedField = typeof(KlothoEngine).GetField("_resyncAnswersAwaited", Priv);
        static readonly FieldInfo PendingActivationField = typeof(KlothoEngine).GetField("_pendingLateJoinActivation", Priv);
        static readonly FieldInfo ViewCallbacksField = typeof(KlothoEngine).GetField("_viewCallbacks", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo SendCatchupCompleteMethod = typeof(KlothoNetworkService).GetMethod("SendCatchupComplete", Priv);
        static readonly MethodInfo HandleStandInEndMethod = typeof(KlothoNetworkService).GetMethod("HandleStandInEnd", Priv);
        static readonly MethodInfo UpdateStandInEndWaitMethod = typeof(KlothoNetworkService).GetMethod("UpdateStandInEndWait", Priv);

        [SetUp]
        public void RequireTheNoticesMembers()
        {
            foreach (var field in new[] { AwaitsStandInEndField, ServiceAwaitsStandInEndField, OwnCommandFloorField, ResyncAnswersAwaitedField, PendingActivationField, ViewCallbacksField, TransportField, ServiceLoggerField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(SendCatchupCompleteMethod, "SendCatchupComplete is missing");
            Assert.IsNotNull(HandleStandInEndMethod, "HandleStandInEnd is missing");
            Assert.IsNotNull(UpdateStandInEndWaitMethod, "UpdateStandInEndWait is missing");
        }

        static bool Awaits(TestPeer guest) => (bool)AwaitsStandInEndField.GetValue(guest.Engine);

        static int OwnFloor(TestPeer guest) => (int)OwnCommandFloorField.GetValue(guest.Engine);

        static void SendTheMarker(TestPeer guest, int firstOwnTick, bool pastLeadCap = false)
            => SendCatchupCompleteMethod.Invoke(guest.NetworkService, new object[] { firstOwnTick, pastLeadCap });

        static void TakeTheAnswer(TestPeer guest, int playerId, int tick)
            => HandleStandInEndMethod.Invoke(guest.NetworkService, new object[] { new CatchupCompleteMessage { PlayerId = playerId, FirstOwnTick = tick } });

        sealed class NoticeRun
        {
            public int MarkerFrame = -1;
            public readonly List<(int Frame, int StandInEnd)> Notices = new List<(int, int)>();
            // The host's fills for g1 as g2 receives them, and the watchdog's activations for g1, by frame.
            public readonly List<(int Frame, int Tick)> Fills = new List<(int, int)>();
            public readonly List<int> ActivationFrames = new List<int>();
            // What the host receives of g1's after g1's marker.
            public readonly List<(int Frame, int Tick, bool Empty)> G1Commands = new List<(int, int, bool)>();
            public int WaitedFrames;
        }

        // Host and two guests with no extra delay, the host and g1 sending an input each tick, g1 on a link of `link`
        // frames. At frame 120 g1 drops and comes back 2 frames later ("reconnect"), or asks for a resync ("resync"); its
        // loop stops for `stall` frames from the frame the host serves it. `eachFrame` runs before each frame.
        NoticeRun RunACatchup(string ev, int link, int stall, int frames, bool keepNotices = true, Action<NoticeRun> eachFrame = null, bool extraDelay = false, bool prediction = true)
        {
            var sim = new SimulationConfig { CatchupMaxTicksPerFrame = 5, UsePrediction = prediction };
            // While this is on, a DEBUG build drops the ticks of a frame past a limit.
            if (!prediction)
                sim.TickDriftWarnMultiplier = 0;
            Start(sim, 120);
            SendInputs(Host);
            SendInputs(G1);
            G1.Transport.LinkLatencyFrames = link;
            if (extraDelay)
            {
                int delay = Math.Min(2 * link + 2, 25);
                foreach (var peer in _h.AllPeers)
                    peer.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
                G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
            }
            var run = new NoticeRun();
            var serializer = new MessageSerializer();
            var factory = new CommandFactory();
            int g1Player = G1.LocalPlayerId;
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (data.Length == 0 || data[0] != (byte)NetworkMessageType.CatchupComplete)
                    return false;
                run.Notices.Add((_frame, ((CatchupCompleteMessage)serializer.Deserialize(data)).FirstOwnTick));
                return !keepNotices;
            };
            Host.Transport.OnDataReceived += (from, data, length) =>
            {
                var message = serializer.Deserialize(data, length);
                if (message is CatchupCompleteMessage)
                {
                    if (run.MarkerFrame < 0)
                        run.MarkerFrame = _frame;
                }
                else if (run.MarkerFrame >= 0 && message is CommandMessage command && command.PlayerId == g1Player)
                {
                    var reader = new SpanReader(command.CommandDataSpan);
                    run.G1Commands.Add((_frame, command.Tick, factory.DeserializeCommandRaw(ref reader) is EmptyCommand));
                }
            };
            G2.Transport.OnDataReceived += (from, data, length) =>
            {
                if (serializer.Deserialize(data, length) is CommandMessage command && command.PlayerId == g1Player
                    && (command.TimingFlags & ProxyTimingFlag) != 0)
                    run.Fills.Add((_frame, command.Tick));
            };
            int stallLeft = 0;
            bool served = false;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || _frame < EventFrame)
                    return;
                served = true;
                stallLeft = stall;
            };
            for (_frame = 1; _frame <= EventFrame + frames; _frame++)
            {
                if (_frame == EventFrame)
                {
                    if (ev == "resync")
                        RequestAResync(G1);
                    else
                    {
                        G1.Transport.Disconnect();
                        LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    }
                }
                if (ev == "reconnect" && _frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                eachFrame?.Invoke(run);
                int activations = _log.Count("[PresumedDrop] Activated");
                if (stallLeft > 0)
                {
                    stallLeft--;
                    _h.TickExcept(G1);
                }
                else
                    TickTheHarness();
                RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();
                if (_log.Count("[PresumedDrop] Activated") > activations)
                    run.ActivationFrames.Add(_frame);
                if (run.MarkerFrame >= 0 && Awaits(G1))
                    run.WaitedFrames++;
            }
            return run;
        }

        static void AssertOneMarkerAndOneNotice(NoticeRun run)
        {
            Assert.GreaterOrEqual(run.MarkerFrame, 0, "precondition: g1's marker reached the host");
            Assert.AreEqual(1, run.Notices.Count, "the host's answers to g1's marker");
        }

        static IEnumerable<TestCaseData> Catchups()
        {
            foreach (string ev in new[] { "reconnect", "resync" })
                foreach (int link in new[] { 1, 8, 15 })
                    foreach (int stall in new[] { 0, 20 })
                        yield return new TestCaseData(ev, link, stall);
        }

        // The answer names the newest tick the host filled for g1, and nothing is filled after it.
        [TestCaseSource(nameof(Catchups))]
        public void TheHost_TellsTheGuestTheLastTickItFilledForIt_AndFillsNoFurther(string ev, int link, int stall)
        {
            var run = RunACatchup(ev, link, stall, 300);

            AssertOneMarkerAndOneNotice(run);
            Assert.IsNotEmpty(run.Fills, "precondition: the host filled ticks for g1");
            Assert.AreEqual(run.Fills.Max(f => f.Tick), run.Notices[0].StandInEnd, "the last tick the host filled for g1");
            Assert.IsEmpty(run.ActivationFrames, "the quorum-miss watchdog's activations");
            Assert.IsEmpty(run.Fills.Where(f => f.Frame > run.MarkerFrame), "the ticks the host filled for g1 after its marker");
        }

        // Every command of g1's the host receives between the marker and the answer is empty. Its first command of its own
        // goes to the tick after both the answer's and its own last empty one, and g1 leaves no tick below it empty-handed.
        [TestCaseSource(nameof(Catchups))]
        public void TheGuest_SendsOnlyEmptiesUntilTheAnswer_ThenItsOwnFromTheTickAfter(string ev, int link, int stall)
        {
            var run = RunACatchup(ev, link, stall, 300);

            AssertOneMarkerAndOneNotice(run);
            int own = run.G1Commands.FindIndex(c => !c.Empty);
            Assert.GreaterOrEqual(own, 0, "precondition: g1's own commands reached the host");
            int standInEnd = run.Notices[0].StandInEnd;
            var empties = run.G1Commands.Take(own).Where(c => c.Empty).Select(c => c.Tick).ToList();
            int first = run.G1Commands[own].Tick;
            Assert.AreEqual(Math.Max(standInEnd, empties.Count > 0 ? empties.Max() : standInEnd) + 1, first, "the tick of g1's first own command");
            Assert.GreaterOrEqual(run.G1Commands[own].Frame, run.Notices[0].Frame + link, "the frame g1's first own command reached the host in");
            foreach (var peer in _h.AllPeers)
            {
                Assert.AreEqual(0, _desyncs[peer], $"desyncs of player {peer.LocalPlayerId}");
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, peer.Engine.CurrentTick - 2 * link - 6, $"player {peer.LocalPlayerId} keeps verifying: {Ticks()}");
            }
            var differing = TicksRunDifferently(Host, G1, standInEnd + 1);
            Assert.IsEmpty(differing, $"the host and g1 ran other commands after the answer's tick: {Describe(Host, G1, differing)}");
        }

        // The host answers a marker it runs no catch-up for, with no tick when it filled none, and the guest goes on.
        [Test]
        public void ACatchupWithNoStandIn_StillGetsAnAnswer([Values(1, 8)] int link)
        {
            Start(new SimulationConfig(), 120);
            SendInputs(G1);
            G1.Transport.LinkLatencyFrames = link;
            var answers = new List<int>();
            var serializer = new MessageSerializer();
            G1.Transport.OnDataReceived += (from, data, length) =>
            {
                if (serializer.Deserialize(data, length) is CatchupCompleteMessage m)
                    answers.Add(m.FirstOwnTick);
            };
            for (int i = 0; i < 20; i++)
                _h.Tick();

            SendTheMarker(G1, G1.Engine.CurrentTick);
            Assert.IsTrue(Awaits(G1), "g1 waits for the answer");
            for (int i = 0; i < 2 * link + 2; i++)
                _h.Tick();

            CollectionAssert.AreEqual(new[] { int.MinValue }, answers, "the host's answers");
            Assert.IsFalse(Awaits(G1), "g1 waits no longer");
            for (int i = 0; i < 100; i++)
                _h.Tick();
            Assert.GreaterOrEqual(Host.Engine.LastVerifiedTick, Host.Engine.CurrentTick - 2 * link - 6, $"the host keeps verifying: {Ticks()}");
            Assert.AreEqual(0, _desyncs.Values.Sum(), "desyncs");
        }

        // An answer for another player, one no marker asked for, and one naming a tick further ahead than a first own tick
        // may lie change nothing; the wait goes on.
        [Test]
        public void AnAnswerForAnotherPlayer_AnUnaskedOne_OrOneTooFarAhead_IsNotTaken()
        {
            Start(new SimulationConfig(), 120);
            G1.Transport.LinkLatencyFrames = 20;
            for (int i = 0; i < 20; i++)
                _h.Tick();
            int bound = G1.Engine.SimulationConfig.MaxRollbackTicks + 10;

            TakeTheAnswer(G1, G1.LocalPlayerId, G1.Engine.CurrentTick + 5);
            Assert.AreEqual(int.MinValue, OwnFloor(G1), "the start of g1's own commands after an answer no marker asked for");

            SendTheMarker(G1, G1.Engine.CurrentTick);
            TakeTheAnswer(G1, G2.LocalPlayerId, G1.Engine.CurrentTick + 5);
            Assert.IsTrue(Awaits(G1), "g1 waits on after an answer for another player");
            TakeTheAnswer(G1, G1.LocalPlayerId, G1.Engine.CurrentTick + bound + 1);
            Assert.IsTrue(Awaits(G1), "g1 waits on after an answer too far ahead");
            Assert.AreEqual(int.MinValue, OwnFloor(G1), "the start of g1's own commands");

            SendTheMarker(G1, G1.Engine.CurrentTick);
            int end = G1.Engine.CurrentTick + bound;
            TakeTheAnswer(G1, G1.LocalPlayerId, end);
            Assert.IsFalse(Awaits(G1), "g1 took an answer at the furthest tick");
            Assert.AreEqual(end + 1, OwnFloor(G1), "the start of g1's own commands");
        }

        // With two markers out, only the answer to the newer one ends the wait.
        [Test]
        public void OnlyTheAnswerToTheNewestMarker_EndsTheWait()
        {
            Start(new SimulationConfig(), 120);
            G1.Transport.LinkLatencyFrames = 20;
            for (int i = 0; i < 20; i++)
                _h.Tick();
            int current = G1.Engine.CurrentTick;
            SendTheMarker(G1, current);
            SendTheMarker(G1, current);

            TakeTheAnswer(G1, G1.LocalPlayerId, current + 5);
            Assert.IsTrue(Awaits(G1), "g1 waits on after the answer to its first marker");
            TakeTheAnswer(G1, G1.LocalPlayerId, current + 9);
            Assert.IsFalse(Awaits(G1), "g1 took the answer to its second marker");
            Assert.GreaterOrEqual(OwnFloor(G1), current + 10, "the start of g1's own commands");
        }

        // A marker sent with the host further ahead than a first own tick may lie: the guest neither waits nor takes the
        // answer, and it ends a wait already on.
        [Test]
        public void AMarkerPastTheLeadCap_NeitherWaitsNorTakesTheAnswer([Values(false, true)] bool afterAnother)
        {
            Start(new SimulationConfig(), 120);
            G1.Transport.LinkLatencyFrames = 20;
            for (int i = 0; i < 20; i++)
                _h.Tick();
            int current = G1.Engine.CurrentTick;
            if (afterAnother)
                SendTheMarker(G1, current);
            SendTheMarker(G1, current, pastLeadCap: true);

            Assert.IsFalse(Awaits(G1), "g1 does not wait");
            for (int i = 0; i < (afterAnother ? 2 : 1); i++)
                TakeTheAnswer(G1, G1.LocalPlayerId, current + 9);
            Assert.AreEqual(int.MinValue, OwnFloor(G1), "the start of g1's own commands");
        }

        // A guest that takes the answer as a message it does not know — an older guest — stays connected and in step.
        [Test]
        public void AnOlderGuest_IgnoresTheAnswer_AndStaysInStep([Values(1, 4)] int link)
        {
            var run = RunACatchup("reconnect", link, 0, 400, keepNotices: false, eachFrame: _ =>
            {
                if (_frame < EventFrame)
                    return;
                ServiceAwaitsStandInEndField.SetValue(G1.NetworkService, false);
                AwaitsStandInEndField.SetValue(G1.Engine, false);
            }, extraDelay: true);

            AssertOneMarkerAndOneNotice(run);
            Assert.IsTrue(G1.Transport.IsConnected, "g1 stays connected");
            Assert.IsEmpty(EndTicksDiffering(_h.AllPeers.ToList()), $"the peers' states at the end: {Ticks()}");
            Assert.GreaterOrEqual(Host.Engine.LastVerifiedTick, Host.Engine.CurrentTick - 2 * link - 6, $"the host keeps verifying: {Ticks()}");
        }

        // A host that sends no answer — an older host: the guest goes on 2.5 seconds after its marker.
        [Test]
        public void AHostThatSendsNoAnswer_TheGuestGoesOnAfterItsWait([Values("reconnect", "resync")] string ev, [Values(1, 8)] int link)
        {
            var run = RunACatchup(ev, link, 0, 500, keepNotices: false, extraDelay: true);

            AssertOneMarkerAndOneNotice(run);
            Assert.AreEqual(1, _log.Count(WaitRanOut), "g1's wait ran out");
            Assert.That(run.WaitedFrames, Is.InRange(WaitFrames - 2 * link - 2, WaitFrames + 1), "the frames g1 waited after its marker reached the host");
            Assert.IsTrue(run.G1Commands.Any(c => !c.Empty), "g1's own commands reach the host again");
            Assert.IsEmpty(EndTicksDiffering(_h.AllPeers.ToList()), $"the peers' states at the end: {Ticks()}");
        }

        // The frames in which the guest awaits the answer to a resync request do not count, up to 15 seconds in all. The
        // wait is as long at any frame rate.
        [Test]
        public void TheWait_DoesNotCountTheFramesAResyncAnswerIsAwaitedIn_UpToALimit([Values(1, 8)] int framesPerTick)
        {
            float frame = FrameSeconds / framesPerTick;
            Start(new SimulationConfig(), 120);
            SendInputs(G1);
            for (int i = 0; i < 20; i++)
                _h.Tick();
            var serializer = new MessageSerializer();
            G1.Transport.DropIncoming = (from, data) => data.Length > 0 && data[0] == (byte)NetworkMessageType.CatchupComplete;
            SendTheMarker(G1, G1.Engine.CurrentTick);
            ResyncAnswersAwaitedField.SetValue(G1.Engine, 1);
            int waited = 0;
            while (Awaits(G1) && waited < 2 * WaitMaxFrames * framesPerTick)
            {
                _h.Tick(frame);
                waited++;
            }
            Assert.AreEqual(WaitMaxFrames * framesPerTick + 1, waited, "the frames of a wait that awaits a resync answer all along");

            SendTheMarker(G1, G1.Engine.CurrentTick);
            for (int i = 0; i < 2 * WaitFrames * framesPerTick; i++)
                _h.Tick(frame);
            Assert.IsTrue(Awaits(G1), "g1 waits on while the answer is awaited");
            ResyncAnswersAwaitedField.SetValue(G1.Engine, 0);
            waited = 0;
            while (Awaits(G1) && waited < 2 * WaitMaxFrames * framesPerTick)
            {
                _h.Tick(frame);
                waited++;
            }
            Assert.AreEqual(WaitFrames * framesPerTick + 1, waited, "the frames of the wait once no answer is awaited");
        }

        // A frame longer than a tick interval counts for one: a hitch does not use up the wait.
        [Test]
        public void TheWait_CountsALongFrameForOneTickInterval()
        {
            const int longFrames = 5;
            Start(new SimulationConfig(), 120);
            for (int i = 0; i < 20; i++)
                _h.Tick();
            G1.Transport.DropIncoming = (from, data) => data.Length > 0 && data[0] == (byte)NetworkMessageType.CatchupComplete;
            SendTheMarker(G1, G1.Engine.CurrentTick);
            for (int i = 0; i < longFrames; i++)
                UpdateStandInEndWaitMethod.Invoke(G1.NetworkService, new object[] { 2f * WaitMaxMs / 1000f });
            Assert.IsTrue(Awaits(G1), "g1 waits on after frames longer than the whole wait");
            int waited = 0;
            while (Awaits(G1) && waited < 2 * WaitMaxFrames)
            {
                _h.Tick();
                waited++;
            }
            Assert.AreEqual(WaitFrames + 1 - longFrames, waited, "the frames of the wait after the long ones");
        }

        // A guest that runs eight frames per tick on a link whose round trip takes more frames than the wait has ticks: it
        // waits for the answer, and no peer ends up in another state.
        [Test]
        public void AtAHighFrameRate_TheGuestWaitsForTheAnswer([Values(12, 15)] int link, [Values(false, true)] bool extraDelay)
        {
            const int framesPerTick = 8;
            Start(new SimulationConfig { CatchupMaxTicksPerFrame = 5 }, 120);
            SendInputs(Host);
            SendInputs(G1);
            G1.Transport.LinkLatencyFrames = link * framesPerTick;
            if (extraDelay)
            {
                int delay = Math.Min(2 * link + 2, 25);
                foreach (var peer in _h.AllPeers)
                    peer.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
                G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
            }
            const float frameSeconds = FrameSeconds / framesPerTick;
            int waited = 0;
            for (int f = 1; f <= (EventFrame + 500) * framesPerTick; f++)
            {
                _frame = (f + framesPerTick - 1) / framesPerTick;
                if (f == EventFrame * framesPerTick)
                {
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                }
                if (f == (EventFrame + 2) * framesPerTick)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                _h.Tick(frameSeconds);
                if (!G1.Transport.IsConnected && G1.Phase == SessionPhase.Playing)
                {
                    if (!_h.IsCatchingUp(G1))
                        G1.NetworkService.Update();
                    G1.Engine.Update(frameSeconds);
                }
                if (f % framesPerTick == 0)
                    AgeTheHostsWallClockCooldowns();
                if (Awaits(G1))
                    waited++;
            }

            Assert.AreEqual(0, _log.Count(WaitRanOut), "g1's wait ran out");
            Assert.Greater(waited, WaitFrames, "precondition: the answer took more frames than the wait has ticks");
            Assert.AreEqual(0, _desyncs.Values.Sum(), "desyncs");
            Assert.IsEmpty(EndTicksDiffering(_h.AllPeers.ToList()), $"the peers' states at the end: {Ticks()}");
        }

        // During the wait an input of the guest's own is not sent, and a reliable command is, and runs on every peer.
        [Test]
        public void DuringTheWait_AnInputIsDropped_AndAReliableCommandRunsOnEveryPeer([Values(4, 8, 11, 12)] int link)
        {
            bool issued = false;
            int inputTick = -1, reliableTick = -1;
            var ranOn = new HashSet<TestPeer>();
            const int seq = 987654;
            bool ranTheInput = false;
            RunACatchup("reconnect", link, 0, 300, eachFrame: run =>
            {
                if (issued || _frame <= EventFrame || !Awaits(G1))
                    return;
                issued = true;
                foreach (var peer in _h.AllPeers)
                {
                    var p = peer;
                    var before = p.Simulation.OnTickCommands;
                    p.Simulation.OnTickCommands = (tick, commands) =>
                    {
                        before(tick, commands);
                        if (commands.Any(c => c is InboundProbeReliableCommand && c.PlayerId == G1.LocalPlayerId))
                            ranOn.Add(p);
                        ranTheInput |= commands.Any(c => c is ColdReconnectACommand a && a.Seq == seq);
                    };
                }
                var input = CommandPool.Get<ColdReconnectACommand>();
                input.Seq = seq;
                G1.Engine.InputCommand(input);
                inputTick = input.Tick;
                G1.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
                reliableTick = G1.Engine.CurrentTick;
            });

            Assert.IsTrue(issued, "precondition: g1 waited for the host's answer");
            Assert.AreEqual(0, inputTick, "the input got no tick");
            Assert.IsFalse(ranTheInput, "the input ran on a peer");
            CollectionAssert.AreEquivalent(_h.AllPeers, ranOn, $"the peers that ran the reliable command issued at tick {reliableTick}");
            Assert.AreEqual(0, _desyncs.Values.Sum(), "desyncs");
        }

        // The ticks at which each peer last ran g1's or a late joiner's one reliable command.
        Dictionary<TestPeer, SortedSet<int>> WatchTheReliable()
            => WatchACommand(c => c is InboundProbeReliableCommand);

        Dictionary<TestPeer, SortedSet<int>> WatchACommand(Func<ICommand, bool> isIt)
        {
            var ranAt = new Dictionary<TestPeer, SortedSet<int>>();
            foreach (var peer in _h.AllPeers)
            {
                var ticks = ranAt[peer] = new SortedSet<int>();
                var before = peer.Simulation.OnTickCommands;
                peer.Simulation.OnTickCommands = (tick, commands) =>
                {
                    before?.Invoke(tick, commands);
                    if (commands.Any(isIt))
                        ticks.Add(tick);
                    else
                        ticks.Remove(tick);
                };
            }
            return ranAt;
        }

        void AssertEveryPeerRanItOnceAndGoesOn(Dictionary<TestPeer, SortedSet<int>> ranAt, int link)
        {
            foreach (var peer in _h.AllPeers)
            {
                Assert.GreaterOrEqual(peer.Engine.LastVerifiedTick, peer.Engine.CurrentTick - 2 * link - 6, $"player {peer.LocalPlayerId} keeps verifying: {Ticks()}");
                Assert.AreEqual(1, ranAt[peer].Count, $"the ticks at which player {peer.LocalPlayerId} ran the command: {string.Join(",", ranAt[peer])}");
                Assert.AreEqual(ranAt[Host].Min, ranAt[peer].Min, $"the tick at which player {peer.LocalPlayerId} ran the command");
            }
            Assert.AreEqual(0, _desyncs.Values.Sum(), "desyncs");
        }

        // A reliable command issued from the guest's own notice that it reconnected or applied its resync, which comes
        // before the marker: the tick it goes to gets the guest's slot too.
        [Test]
        public void AReliableIssuedFromTheNoticeOfTheCatchup_LeavesNoSlotOpen([Values("reconnect", "resync")] string ev, [Values(1, 4, 8, 12)] int link,
            [Values(false, true)] bool extraDelay)
        {
            Dictionary<TestPeer, SortedSet<int>> ranAt = null;
            bool issued = false;
            RunACatchup(ev, link, 0, 500, extraDelay: extraDelay, eachFrame: _ =>
            {
                if (ranAt != null)
                    return;
                ranAt = WatchTheReliable();
                Action issue = () =>
                {
                    if (issued)
                        return;
                    issued = true;
                    G1.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
                };
                if (ev == "resync")
                    G1.Engine.OnResyncCompleted += tick => issue();
                else
                    G1.NetworkService.OnReconnected += issue;
            });

            Assert.IsTrue(issued, "precondition: g1 issued the reliable command");
            AssertEveryPeerRanItOnceAndGoesOn(ranAt, link);
        }

        // A reliable command issued `after` frames past the event while the guest waits, from the last tick of a frame that
        // runs `ticksPerFrame` of them or as that frame's first tick ends.
        [TestCase("reconnect", 4, 2, false, 16, false)] [TestCase("reconnect", 4, 3, true, 16, false)]
        [TestCase("reconnect", 8, 1, false, 31, false)] [TestCase("resync", 4, 3, false, 13, false)] [TestCase("resync", 8, 1, false, 28, false)]
        [TestCase("reconnect", 8, 2, true, 32, true)] [TestCase("reconnect", 12, 2, false, 28, true)] [TestCase("reconnect", 12, 1, false, 36, true)]
        [TestCase("resync", 8, 1, false, 27, true)] [TestCase("resync", 12, 2, false, 32, true)]
        public void AReliableIssuedDuringTheWait_LeavesNoSlotOpen(string ev, int link, int ticksPerFrame, bool extraDelay, int after, bool asTheTickEnds)
        {
            Dictionary<TestPeer, SortedSet<int>> ranAt = null;
            bool issued = false;
            bool waited = false;
            int ticksInFrame = 0;
            RunACatchup(ev, link, 0, 500, extraDelay: extraDelay, eachFrame: _ =>
            {
                ticksInFrame = 0;
                if (ranAt != null)
                    return;
                ranAt = WatchTheReliable();
                _ticksPerBurst = ticksPerFrame;
                Action issue = () =>
                {
                    if (issued || _frame < EventFrame + after)
                        return;
                    issued = true;
                    waited = Awaits(G1);
                    G1.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
                };
                G1.Engine.OnPreTick += tick =>
                {
                    if (++ticksInFrame == ticksPerFrame && !asTheTickEnds)
                        issue();
                };
                G1.Engine.OnTickExecuted += tick =>
                {
                    if (asTheTickEnds)
                        issue();
                };
            });

            Assert.IsTrue(issued && waited, "precondition: g1 issued the reliable command while it waited");
            AssertEveryPeerRanItOnceAndGoesOn(ranAt, link);
        }

        // With prediction off a tick needs the guest's own slot before it runs: a guest that runs several ticks in a frame of
        // its wait has the slot of each.
        [TestCase(4, 8)] [TestCase(8, 8)] [TestCase(8, 12)]
        public void WithPredictionOff_AGuestThatRunsSeveralTicksInAFrameOfItsWait_GoesOn(int link, int ticksPerFrame)
        {
            const int lastFrames = 100;
            var before = new Dictionary<TestPeer, int>();
            RunACatchup("resync", link, 0, 500, prediction: false, eachFrame: _ =>
            {
                _ticksPerBurst = _frame >= EventFrame + 3 && _frame < EventFrame + 60 ? ticksPerFrame : 1;
                if (_frame == EventFrame + 500 - lastFrames)
                {
                    foreach (var peer in _h.AllPeers)
                        before[peer] = peer.Engine.CurrentTick;
                }
            });

            foreach (var peer in _h.AllPeers)
                Assert.GreaterOrEqual(peer.Engine.CurrentTick - before[peer], lastFrames / 2, $"the ticks player {peer.LocalPlayerId} ran in the last {lastFrames} frames: {Ticks()}");
        }

        // The full state of g1's reconnect and the loss of its link reach it in one poll: that reconnect sends no marker, and
        // the next one's answer ends the wait after one round trip.
        [Test]
        public void ALinkLostWithTheFullState_LeavesTheNextWaitItsAnswer([Values(1, 4, 8, 12)] int link, [Values(false, true)] bool extraDelay)
        {
            bool watching = false;
            int reconnects = 0;
            int back = -1;
            int waited = 0;
            RunACatchup("reconnect", link, 0, 600, extraDelay: extraDelay, eachFrame: _ =>
            {
                if (Awaits(G1))
                    waited++;
                if (_frame == back)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                if (watching)
                    return;
                watching = true;
                G1.NetworkService.OnReconnected += () =>
                {
                    if (++reconnects > 1)
                        return;
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                    back = _frame + 2;
                };
            });

            Assert.AreEqual(2, reconnects, "precondition: g1 reconnected again");
            Assert.AreEqual(0, _log.Count(WaitRanOut), "g1's wait ran out");
            Assert.That(waited, Is.InRange(1, 2 * link + 2), "the frames g1 waited");
            Assert.IsEmpty(EndTicksDiffering(_h.AllPeers.ToList()), $"the peers' states at the end: {Ticks()}");
        }

        sealed class ActivationCallbacks : IViewCallbacks
        {
            public Action<IKlothoEngine> Activated;

            public void OnGameStart(IKlothoEngine engine) { }
            public void OnTickExecuted(int tick) { }
            public void OnLateJoinActivated(IKlothoEngine engine) => Activated?.Invoke(engine);
        }

        sealed class JoinRun
        {
            public TestPeer Joiner;
            public int CatchupEndFrame = -1;
            public int WaitedFrames;
            public readonly List<(int Frame, bool LinkUp, bool Waiting)> Activations = new List<(int, bool, bool)>();
        }

        // A guest joins a host and one guest on a link of `link` frames; its loop stops for the first `heldUp` frames. `began`
        // runs once it has connected, and `eachFrame` before each frame.
        JoinRun RunALateJoin(int link, int catchupTicksPerFrame, int heldUp, int frames, Action<JoinRun> began = null, Action<JoinRun> eachFrame = null)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = catchupTicksPerFrame });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 10 });
            _h.CreateHost(4);
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 40; i++)
                _h.Tick();
            var transport = new TestTransport();
            var run = new JoinRun { Joiner = _h.ConnectLateJoinGuest(transport, insideConnectionCallback: false, deterministicHash: true) };
            transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                _desyncs[p] = 0;
                p.Engine.OnDesyncDetected += (local, remote) => _desyncs[p]++;
                p.NetworkService.OnFullStateReceived += (t, d, h, k) => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            run.Joiner.Engine.OnCatchupComplete += () => run.CatchupEndFrame = _frame;
            ViewCallbacksField.SetValue(run.Joiner.Engine, new ActivationCallbacks
            {
                Activated = engine => run.Activations.Add((_frame, transport.IsConnected, Awaits(run.Joiner))),
            });
            began?.Invoke(run);
            for (_frame = 1; _frame <= frames; _frame++)
            {
                eachFrame?.Invoke(run);
                if (_frame <= heldUp)
                    _h.TickExcept(run.Joiner);
                else
                    _h.Tick();
                RunWhileDisconnected(run.Joiner);
                if (Awaits(run.Joiner))
                    run.WaitedFrames++;
            }
            return run;
        }

        // The late joiner's game is told once, after the wait, so that a command it sends there runs on every peer.
        [Test]
        public void ALateJoinersFirstCommand_SentAsItIsActivated_RunsOnEveryPeer([Values(1, 4, 8, 12)] int link)
        {
            const int seq = 4242;
            Dictionary<TestPeer, SortedSet<int>> ranAt = null;
            var run = RunALateJoin(link, 5, 0, 400, began: r =>
            {
                ranAt = WatchACommand(c => c is ColdReconnectACommand a && a.Seq == seq);
                var callbacks = (ActivationCallbacks)ViewCallbacksField.GetValue(r.Joiner.Engine);
                callbacks.Activated += engine =>
                {
                    var command = CommandPool.Get<ColdReconnectACommand>();
                    command.Seq = seq;
                    engine.InputCommand(command);
                };
            });

            Assert.AreEqual(1, run.Activations.Count, "the activations");
            Assert.IsFalse(run.Activations[0].Waiting, "the late joiner waited for the host's answer as it was activated");
            Assert.That(run.Activations[0].Frame, Is.InRange(run.CatchupEndFrame + 1, run.CatchupEndFrame + 2 * link + 2), "the frame of the activation");
            AssertEveryPeerRanItOnceAndGoesOn(ranAt, link);
        }

        // The late joiner loses its link while it still catches up — its catch-up ends without the host — and reconnects.
        JoinRun RunALateJoinThatLosesItsLink(int link, int lostAfter, int down)
        {
            const int heldUp = 60;
            int lostAt = heldUp + 1 + lostAfter;
            bool caughtUp = true;
            var run = RunALateJoin(link, 3, heldUp, 700, eachFrame: r =>
            {
                if (_frame == lostAt)
                {
                    caughtUp = !_h.IsCatchingUp(r.Joiner);
                    r.Joiner.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(r.Joiner.NetworkService, long.MaxValue / 4);
                }
                if (_frame == lostAt + down)
                    LastTransportReconnectField.SetValue(r.Joiner.NetworkService, 0L);
            });
            Assert.IsFalse(caughtUp, "precondition: the late joiner lost its link while it caught up");
            Assert.That(run.CatchupEndFrame, Is.InRange(lostAt, lostAt + down), "precondition: its catch-up ended while the link was down");
            Assert.IsTrue(run.Joiner.Transport.IsConnected, "precondition: it reconnected");
            return run;
        }

        [Test]
        public void ALateJoinerThatLosesItsLinkWhileItCatchesUp_IsActivatedOnceItIsBack([Values(1, 4, 8)] int link, [Values(0, 12)] int lostAfter)
        {
            var run = RunALateJoinThatLosesItsLink(link, lostAfter, 40);

            Assert.AreEqual(1, run.Activations.Count, "the activations");
            Assert.IsTrue(run.Activations[0].LinkUp, "the late joiner's link was up as it was activated");
            Assert.IsFalse(run.Activations[0].Waiting, "the late joiner waited for the host's answer as it was activated");
        }

        // The late joiner's catch-up has ended and it waits for the host's answer when it loses its link.
        [Test]
        public void ALateJoinerThatLosesItsLinkWhileItWaits_IsActivatedOnceItIsBack([Values(1, 4, 8)] int link)
        {
            int lostAt = -1;
            var run = RunALateJoin(link, 5, 0, 400, eachFrame: r =>
            {
                if (lostAt < 0 && Awaits(r.Joiner))
                {
                    lostAt = _frame;
                    r.Joiner.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(r.Joiner.NetworkService, long.MaxValue / 4);
                }
                if (_frame == lostAt + 40)
                    LastTransportReconnectField.SetValue(r.Joiner.NetworkService, 0L);
            });

            Assert.Greater(lostAt, 0, "precondition: the late joiner lost its link while it waited");
            Assert.IsTrue(run.Joiner.Transport.IsConnected, "precondition: it reconnected");
            Assert.AreEqual(1, run.Activations.Count, "the activations");
            Assert.Greater(run.Activations[0].Frame, lostAt + 40, "the frame of the activation");
            Assert.IsTrue(run.Activations[0].LinkUp, "the late joiner's link was up as it was activated");
            Assert.IsFalse(run.Activations[0].Waiting, "the late joiner waited for the host's answer as it was activated");
        }

        // The marker that went out while the link was down gets no answer, and the reconnect's marker gets its own.
        [Test]
        public void AMarkerSentWhileTheLinkWasDown_LeavesTheReconnectsWaitItsAnswer([Values(1, 4, 8)] int link, [Values(0, 12)] int lostAfter)
        {
            var run = RunALateJoinThatLosesItsLink(link, lostAfter, 40);

            Assert.AreEqual(0, _log.Count(WaitRanOut), "the late joiner's wait ran out");
            Assert.Greater(run.WaitedFrames, 0, "precondition: the late joiner waited");
            Assert.IsEmpty(EndTicksDiffering(_h.AllPeers.ToList()), $"the peers' states at the end: {Ticks()}");
        }

        // A session that ends during the wait activates nothing, and leaves no activation to the engine's next session.
        [Test]
        public void ASessionThatEndsDuringTheWait_LeavesNoActivationPending()
        {
            const int link = 8;
            bool pendingBefore = false;
            bool ended = false;
            var run = RunALateJoin(link, 5, 0, 60, eachFrame: r =>
            {
                if (ended || r.CatchupEndFrame < 0)
                    return;
                ended = true;
                pendingBefore = Awaits(r.Joiner) && (bool)PendingActivationField.GetValue(r.Joiner.Engine);
                r.Joiner.Engine.Stop();
            });

            Assert.IsTrue(pendingBefore, "precondition: the late joiner waited, its activation pending");
            Assert.IsFalse((bool)PendingActivationField.GetValue(run.Joiner.Engine), "an activation is pending");
            Assert.IsEmpty(run.Activations, "the activations");
        }

        // g1's loop stops for long enough that the watchdog takes it for dropped: as its marker arrives the host ends that
        // fill too, and the answer covers it. The host fills past the answer's tick only once the watchdog takes g1 again.
        [Test]
        public void TheAnswer_CoversTheWatchdogsFillToo_AndEndsIt([Values(80, 120, 160)] int stall, [Values(1, 4, 8)] int link)
        {
            var run = RunACatchup("resync", link, stall, 400, extraDelay: true);

            Assert.IsNotEmpty(run.Notices, "precondition: the host answered g1's marker");
            int markerFrame = run.MarkerFrame;
            Assert.IsTrue(run.ActivationFrames.Any(f => f < markerFrame), "precondition: the watchdog took g1 for dropped before its marker");
            int standInEnd = run.Notices[0].StandInEnd;
            int nextActivation = run.ActivationFrames.Where(f => f > markerFrame).DefaultIfEmpty(int.MaxValue).Min();
            Assert.AreEqual(run.Fills.Where(f => f.Frame < nextActivation).Max(f => f.Tick), standInEnd, "the last tick the host filled for g1 before the watchdog took it again");
            Assert.IsEmpty(run.Fills.Where(f => f.Frame > markerFrame + 1 && f.Frame < nextActivation),
                "the ticks the host filled for g1 after its marker and before the watchdog took it again");
        }

        // A frame of the wait whose slots are filled, and an answer, allocate nothing.
        [Test]
        public void TheWaitAndTheAnswer_AllocateNothing()
        {
            Start(new SimulationConfig(), 120);
            for (int i = 0; i < 60; i++)
                _h.Tick();
            var service = G1.NetworkService;
            var update = (Action<float>)UpdateStandInEndWaitMethod.CreateDelegate(typeof(Action<float>), service);
            var send = (Action<int, bool>)SendCatchupCompleteMethod.CreateDelegate(typeof(Action<int, bool>), service);
            var take = (Action<CatchupCompleteMessage>)HandleStandInEndMethod.CreateDelegate(typeof(Action<CatchupCompleteMessage>), service);
            int current = G1.Engine.CurrentTick;
            var answer = new CatchupCompleteMessage { PlayerId = G1.LocalPlayerId, FirstOwnTick = current + 5 };
            var transport = TransportField.GetValue(service);
            var logger = ServiceLoggerField.GetValue(service);
            TransportField.SetValue(service, new FakeTransport());
            ServiceLoggerField.SetValue(service, null);
            try
            {
                void Round()
                {
                    for (int i = 0; i < 100; i++)
                    {
                        send(current, false);
                        for (int f = 0; f < 5; f++)
                            update(FrameSeconds);
                        take(answer);
                    }
                }
                Round();
                long bytes = AllocProbe.SmallestWindow(Round);
                Assert.IsFalse(Awaits(G1), "precondition: g1 took the answer");
                Assert.AreEqual(current + 6, OwnFloor(G1), "precondition: g1 took the answer's tick");
                Assert.AreEqual(0, bytes, "bytes allocated by the wait and the answer");
            }
            finally
            {
                TransportField.SetValue(service, transport);
                ServiceLoggerField.SetValue(service, logger);
            }
        }
    }
}
