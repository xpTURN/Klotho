using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest goes on from one full state, and only one: when a corrective reset reaches it late, when the
    /// state takes long to arrive, when it is ahead of the host, and when another guest's commands are late. A mismatch
    /// of two sync hashes is not reported while the hash is still being sent again.
    /// </summary>
    [TestFixture]
    public class P2PResyncRecoveryTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const long FrameMs = 25;
        const int HoldFrames = 100;
        const int LeadMargin = 10;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo ResyncStateField = typeof(KlothoEngine).GetField("_resyncState", Priv);
        static readonly FieldInfo HeldReliableField = typeof(KlothoEngine).GetField("_heldReliableCommands", Priv);
        static readonly FieldInfo EventCollectorField = typeof(KlothoEngine).GetField("_eventCollector", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo DeferredRequestsField = typeof(KlothoNetworkService).GetField("_deferredFullStateRequests", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo AwaitsStandInEndField = typeof(KlothoEngine).GetField("_awaitsStandInEnd", Priv);
        static readonly FieldInfo StandInEndsOutstandingField = typeof(KlothoNetworkService).GetField("_standInEndsOutstanding", Priv);
        static readonly FieldInfo SyncHashesField = typeof(KlothoNetworkService).GetField("_syncHashes", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly MethodInfo HandleStandInEndMethod = typeof(KlothoNetworkService).GetMethod("HandleStandInEnd", Priv);
        static readonly MethodInfo HandleSyncHashMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleSyncHashMessage", Priv);
        static readonly FieldInfo SimConfigField = typeof(KlothoEngine).GetField("_simConfig", Priv);
        static readonly MethodInfo AnswerMethod = typeof(KlothoNetworkService).GetMethod("AnswerFullStateRequest", Priv);
        static readonly MethodInfo ServeDeferredMethod = typeof(KlothoNetworkService).GetMethod("ServeDeferredFullStateRequests", Priv);
        static readonly MethodInfo ReceiveMessageMethod = typeof(TestTransport).GetMethod("ReceiveMessage", Priv | BindingFlags.Public);

        public class EachTickEvent : SimulationEvent
        {
            public override int EventTypeId => 9_990_241;
            public override EventMode Mode => EventMode.Synced;
        }

        LogCapture _log;
        KlothoTestHarness _h;
        List<TestPeer> _all;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        int _frame, _desyncs, _resyncs;
        // The frames, counted from the event, at which the host served g1 a state, and their ticks.
        readonly List<int> _served = new List<int>();
        readonly List<int> _servedTicks = new List<int>();
        // What the host had run each tick before a state it served with.
        readonly List<Dictionary<int, string>> _servedWith = new List<Dictionary<int, string>>();
        readonly List<int> _issued = new List<int>();
        readonly Dictionary<TestPeer, Dictionary<int, string>> _ran = new Dictionary<TestPeer, Dictionary<int, string>>();
        readonly Dictionary<TestPeer, IReliableCommandHandle> _handles = new Dictionary<TestPeer, IReliableCommandHandle>();
        readonly HashSet<TestPeer> _ranItsOwn = new HashSet<TestPeer>();

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var member in new MemberInfo[] { SnapshotsField, ResyncStateField, HeldReliableField, EventCollectorField,
                LastResyncResponseTimeField, DeferredRequestsField, LastCorrectiveResetMsField, LastResyncFailureReportMsField,
                StandInEndsOutstandingField, AwaitsStandInEndField, SyncHashesField, RequestResyncMethod, CorrectiveResetMethod, HandleStandInEndMethod,
                HandleSyncHashMessageMethod, SimConfigField, AnswerMethod, ServeDeferredMethod, ReceiveMessageMethod })
                Assert.IsNotNull(member, "a reflected member is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── A run ──

        static Dictionary<int, long> States(TestPeer p) => (Dictionary<int, long>)SnapshotsField.GetValue(p.Simulation);
        static bool Waits(TestPeer p) => ResyncStateField.GetValue(p.Engine).ToString() != "None";
        static int Held(TestPeer p) => ((List<ICommand>)HeldReliableField.GetValue(p.Engine)).Count;
        static List<int> ReliablesRun(TestPeer p) => p.Simulation.Participants.Where(x => x >= 10000).OrderBy(x => x).ToList();
        int At => _frame - EventFrame;

        // g1's link is `link` frames long and g2's 1. The peers place their inputs as far ahead as the longer link needs.
        // Without `standsIn` the host does not stand in for a guest it does not hear, and without `resets` it does not reset
        // the match for one that gave its resync up.
        void Start(int link, int window = 50, bool extraDelay = true, bool standsIn = true, bool resets = true)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            var config = new SimulationConfig { CatchupMaxTicksPerFrame = 5, MaxRollbackTicks = window };
            if (!standsIn)
                config.QuorumMissDropTicks = 0;
            if (!resets)
            {
                config.CorrectiveResetMaxAttempts = 0;
                config.AutoAbortOnRecoveryExhausted = false;
            }
            _h.WithSimulationConfig(config);
            _h.WithParticipantTracking(trackReliableCommands: true);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();

            _all = _h.AllPeers.ToList();
            _issued.Clear();
            _handles.Clear();
            _ranItsOwn.Clear();
            _ran.Clear();
            _served.Clear();
            _servedTicks.Clear();
            _servedWith.Clear();
            _frame = _desyncs = _resyncs = 0;
            G1.Transport.LinkLatencyFrames = link;
            G2.Transport.LinkLatencyFrames = 1;
            foreach (var peer in _all)
                Wire(peer, extraDelay ? 2 * link + 2 : 0);
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                _served.Add(At);
                int servedTick = Host.Engine.LastServedFullStateTick;
                _servedTicks.Add(servedTick);
                _servedWith.Add(_ran[Host].Where(r => r.Key < servedTick).ToDictionary(r => r.Key, r => r.Value));
            };
            while (_frame < EventFrame)
                Frame();
        }

        void Wire(TestPeer p, int delay)
        {
            p.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
            int seq = p.LocalPlayerId * 100000;
            p.Engine.OnPreTick += tick =>
            {
                var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                c.Seq = seq++;
                p.Engine.InputCommand(c);
            };
            p.Engine.OnDesyncDetected += (l, r) => _desyncs++;
            var ran = _ran[p] = new Dictionary<int, string>();
            p.Engine.OnMatchReset += r =>
            {
                p.Simulation.AlignTick(p.Engine.CurrentTick);
                if (p != Host)
                    ran.Clear();
            };
            p.Engine.OnResyncCompleted += t =>
            {
                p.Simulation.AlignTick(p.Engine.CurrentTick);
                _resyncs++;
                ran.Clear();
            };
            p.Simulation.OnTickCommands = (tick, commands) =>
            {
                ran[tick] = string.Join("/", commands.OrderBy(c => c.PlayerId).ThenBy(c => c.CommandTypeId).Select(Describe));
                if (commands.Any(c => c is IReliableCommand && c.PlayerId == p.LocalPlayerId))
                    _ranItsOwn.Add(p);
            };
        }

        static string Describe(ICommand c)
            => c.PlayerId + ":" + (c is EmptyCommand ? "-" : c is IReliableCommand r ? "r" + r.SequenceNumber
                : c is ColdReconnectContinuousCommand k ? k.Seq.ToString() : c.GetType().Name);

        void Issue(TestPeer p)
        {
            var handle = p.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
            _handles[p] = handle;
            _issued.Add(TestSimulation.ReliableCommandParticipant(p.LocalPlayerId, ((ReliableCommandHandle)handle).AssignedSeq));
        }

        static void Ask(TestPeer p) => RequestResyncMethod.Invoke(p.Engine, null);

        // One frame; `standing` stands still.
        void Frame(TestPeer standing = null)
        {
            _frame++;
            foreach (var p in _ranItsOwn)
            {
                if (_handles.TryGetValue(p, out var handle))
                    handle.Confirm();
            }
            _ranItsOwn.Clear();
            if (standing != null)
                _h.TickExcept(standing);
            else
                _h.Tick();
            // The host's cooldowns are wall-clock: one frame of the harness ages them by its time.
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= FrameMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(Host.Engine);
                if (stamp > 0)
                    field.SetValue(Host.Engine, stamp - FrameMs);
            }
        }

        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
                Frame();
        }

        // Runs `count` frames and returns those at whose end g1 waited for a state.
        int FramesWaited(int count)
        {
            int waited = 0;
            for (int i = 0; i < count; i++)
            {
                Frame();
                if (Waits(G1))
                    waited++;
            }
            return waited;
        }

        // What reaches `to` from `from` waits until the action returned is called, and then comes at once.
        Action HoldUp(TestPeer to, TestPeer from)
        {
            var queue = new List<(int, byte[])>();
            bool letGo = false;
            int fromId = from.Transport.LocalPeerId;
            to.Transport.DropIncoming = (peerId, data) =>
            {
                if (letGo || peerId != fromId)
                    return false;
                queue.Add((peerId, (byte[])data.Clone()));
                return true;
            };
            return () =>
            {
                letGo = true;
                foreach (var (peerId, data) in queue)
                    ReceiveMessageMethod.Invoke(to.Transport, new object[] { peerId, data });
                to.Transport.DropIncoming = null;
            };
        }

        // Every full state for g1 keeps its link busy for `frames` frames, and what follows it waits behind it.
        void FullStatesTake(int frames)
        {
            var queue = new List<(int Due, int From, byte[] Data)>();
            int busyUntil = -1;
            bool releasing = false;
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (releasing)
                    return false;
                bool state = data.Length > 0 && data[0] == (byte)NetworkMessageType.FullState;
                if (!state && busyUntil <= _frame && queue.Count == 0)
                    return false;
                busyUntil = Math.Max(busyUntil, _frame) + (state ? frames : 0);
                queue.Add((busyUntil, from, (byte[])data.Clone()));
                return true;
            };
            _beforeFrame = () =>
            {
                releasing = true;
                while (queue.Count > 0 && queue[0].Due <= _frame + 1)
                {
                    var (_, from, data) = queue[0];
                    queue.RemoveAt(0);
                    ReceiveMessageMethod.Invoke(G1.Transport, new object[] { from, data });
                }
                releasing = false;
            };
        }

        Action _beforeFrame;

        void ResetTheMatch()
        {
            LastCorrectiveResetMsField.SetValue(Host.Engine, 0L);
            CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.CurrentTick });
            Host.Simulation.AlignTick(Host.Engine.CurrentTick);
        }

        // ── What a run comes to ──

        string Outcome() => $"desyncs {_desyncs}, resyncs {_resyncs}, served at [{string.Join(",", _served)}] ticks [{string.Join(",", _servedTicks)}], " +
            string.Join(", ", _all.Select(p => $"p{p.LocalPlayerId} at {p.CurrentTick} verified {p.Engine.LastVerifiedTick} ran [{string.Join(",", ReliablesRun(p))}]"));

        void AssertThePeersAgree()
        {
            Assert.AreEqual(0, _desyncs, $"desyncs — {Outcome()}");
            int upTo = _all.Min(p => p.Engine.LastVerifiedTick);
            Assert.Greater(upTo, Host.CurrentTick - 60, $"the peers verify to the end — {Outcome()}");
            foreach (var p in _all)
                Assert.AreEqual(States(Host)[upTo], States(p)[upTo], $"p{p.LocalPlayerId}'s state at tick {upTo} — {Outcome()}");
            var differing = new List<string>();
            for (int t = EventFrame / 2; t <= upTo; t++)
            {
                foreach (var p in _all)
                {
                    if (_ran[p].TryGetValue(t, out var ran) && _ran[Host].TryGetValue(t, out var hosts) && ran != hosts)
                        differing.Add($"tick {t}: p{p.LocalPlayerId} [{ran}], the host [{hosts}]");
                }
            }
            Assert.IsEmpty(differing.Take(4), $"{differing.Count} ticks run differently — {Outcome()}");
            foreach (var with in _servedWith)
            {
                var since = with.Where(r => _ran[Host][r.Key] != r.Value).Select(r => $"tick {r.Key}: [{r.Value}], then [{_ran[Host][r.Key]}]").ToList();
                Assert.IsEmpty(since.Take(4), $"{since.Count} ticks the host ran again with other commands after it served the state after them — {Outcome()}");
            }
        }

        void AssertEachReliableRanOnce()
        {
            var expected = _issued.OrderBy(x => x).ToList();
            foreach (var p in _all)
                Assert.AreEqual(expected, ReliablesRun(p), $"the commands p{p.LocalPlayerId} ran — {Outcome()}");
        }

        int Dropped => _log.Entries.Count(e => e.Message.Contains("not in Requested state"));
        int Skipped => _log.Entries.Count(e => e.Message.Contains("apply skipped"));

        // ── A corrective reset that comes late ──

        // g1's link is cut for `cut` frames, and the host resets the match `when` frames into it. Everything sent meanwhile
        // comes at once.
        [Test]
        public void AResetHeldUpWithTheLink_LeavesTheGuestFollowingTheHost(
            [Values(1, 4, 8)] int link, [Values(44, 56, 64, 72, 88)] int cut, [Values(1, 5, 15)] int when)
        {
            Start(link);
            var down = HoldUp(G1, Host);
            var up = HoldUp(Host, G1);
            Frames(when);
            ResetTheMatch();
            Frames(cut - when);
            down();
            up();
            Frames(700);

            AssertThePeersAgree();
            Assert.AreEqual(0, Dropped, $"the states the guest asked for and dropped — {Outcome()}");
        }

        // The reset comes near the end of the cut, or after it, and the guest issues reliable commands all the while.
        [Test]
        public void TheReliableCommandsIssuedAroundALateReset_RunOnceOnEveryPeer(
            [Values(1, 4, 8)] int link, [Values(52, 60, 75)] int cut, [Values(-5, -1, 1, 4, 8, 12)] int resetAfterTheCut)
        {
            Start(link);
            var down = HoldUp(G1, Host);
            var up = HoldUp(Host, G1);
            for (int f = 0; f < cut + 600; f++)
            {
                if (f == cut)
                {
                    down();
                    up();
                }
                if (f == cut + resetAfterTheCut)
                    ResetTheMatch();
                if (f == 3 || new[] { -10, 1, 3, 6, 11, 18, 30 }.Contains(f - cut))
                    Issue(G1);
                Frame();
            }

            AssertThePeersAgree();
            AssertEachReliableRanOnce();
            Assert.AreEqual(0, Dropped, $"the states the guest asked for and dropped — {Outcome()}");
        }

        [Test]
        public void AResetWhoseCommandsTheGuestHolds_AsksForNoState([Values(1, 4, 8)] int link, [Values(0, 10, 20)] int behind)
        {
            Start(link);
            for (int i = 0; i < behind; i++)
                Frame(G1);
            ResetTheMatch();
            Frames(200);

            Assert.AreEqual(0, G1.Engine.ResyncRequestTotalCount, $"the states the guest asked for — {Outcome()}");
            AssertThePeersAgree();
        }

        // ── A state that takes long to arrive ──

        [Test]
        public void AStateThatComesLate_IsFollowedByNoOther([Values(4, 8)] int link, [Values(205, 240, 400, 550)] int frames, [Values(50, 300)] int window)
        {
            Start(link, window);
            FullStatesTake(frames);
            Ask(G1);
            int released = -1, applied = -1;
            G1.Engine.OnResyncCompleted += t => applied = At;
            while (At < 2400)
            {
                if (At == 40)
                    Issue(G1);
                _beforeFrame();
                Frame();
                if (applied >= 0 && released < 0 && Held(G1) == 0)
                    released = At;
            }

            Assert.AreEqual(1, _served.Count, $"the states the host served — {Outcome()}");
            Assert.AreEqual(1, _resyncs, $"the resyncs — {Outcome()}");
            AssertThePeersAgree();
            AssertEachReliableRanOnce();
            Assert.LessOrEqual(released - applied, HoldFrames + 1, "the frames the guest held its reliable command for after the state");
        }

        // A guest that asks again after it went on from a state is served again.
        [Test]
        public void ARequestAfterTheStateArrived_IsAnswered([Values(1, 8)] int link, [Values(60, 250)] int frames)
        {
            Start(link);
            FullStatesTake(frames);
            Ask(G1);
            int asked = -1;
            while (At < 1600)
            {
                if (asked < 0 && _resyncs == 1 && !Waits(G1) && At >= _served[0] + frames + 100)
                {
                    asked = At;
                    Ask(G1);
                }
                _beforeFrame();
                Frame();
            }

            Assert.AreEqual(2, _served.Count, $"the states the host served — {Outcome()}");
            Assert.AreEqual(2, _resyncs, $"the resyncs — {Outcome()}");
            AssertThePeersAgree();
        }

        // The state comes after the guest has given the resync up, and the guest does not take it. The host does not hold the
        // guest's next request for that state.
        [Test]
        public void AGuestThatGaveTheResyncUp_IsAnsweredWhenItAsksAgain([Values(1, 8)] int link, [Values(620, 700)] int frames)
        {
            Start(link, resets: false);
            FullStatesTake(frames);
            int gaveUp = -1;
            G1.Engine.OnResyncFailed += () => gaveUp = At;
            Ask(G1);
            while (Dropped == 0 && At < 900)
            {
                _beforeFrame();
                Frame();
            }
            Assert.That(gaveUp, Is.InRange(600, frames), $"precondition: the frame the guest gave up in — {Outcome()}");
            Assert.AreEqual(1, Dropped, $"precondition: the state came after that — {Outcome()}");
            Assert.AreEqual(0, _resyncs, $"precondition: the guest took no state — {Outcome()}");
            G1.Transport.DropIncoming = null;
            int served = _served.Count, asked = At;
            Ask(G1);
            Frames(300);

            Assert.Greater(_served.Count, served, $"the states the host served after frame {asked} — {Outcome()}");
            Assert.GreaterOrEqual(_resyncs, 1, $"the resyncs — {Outcome()}");
            int upTo = _all.Min(p => p.Engine.LastVerifiedTick);
            Assert.Greater(upTo, Host.CurrentTick - 60, $"the peers verify to the end — {Outcome()}");
            Assert.AreEqual(States(Host)[upTo], States(G1)[upTo], $"the guest's state at tick {upTo} — {Outcome()}");
        }

        // ── The end of the host's stand-ins for a guest far behind ──

        [Test]
        public void AStandInEndWithinTheWindowOfTheNewestCommandHeld_IsTaken([Values(0, 1)] int past)
        {
            Start(1);
            for (int i = 0; i < 90; i++)
                Frame(G1);
            G1.NetworkService.Update();
            int newest = new[] { Host.LocalPlayerId, G2.LocalPlayerId }.Max(id => ((KlothoEngine)G1.Engine).NewestBufferedTickOf(id));
            Assert.Greater(newest, G1.CurrentTick + 80, "precondition: the guest is far behind the host");
            StandInEndsOutstandingField.SetValue(G1.NetworkService, 1);

            HandleStandInEndMethod.Invoke(G1.NetworkService, new object[]
            {
                new CatchupCompleteMessage { PlayerId = G1.LocalPlayerId, FirstOwnTick = newest + 50 + LeadMargin + past }
            });

            Assert.AreEqual(past, _log.Entries.Count(e => e.Message.Contains("Dropped the host's stand-in end")));
        }

        // The guest's loop stands still for `stood` frames from the frame the host serves it in, so the host's stand-ins end
        // further ahead than the guest may lead. The host goes on without waiting for it, and the guest's own commands run
        // again once they reach the host in time.
        [Test]
        public void AGuestFarBehindTheEndOfTheStandIns_LeavesTheHostVerifying([Values(1, 4, 8, 12)] int link, [Values(80, 100, 120, 160)] int stood)
        {
            Start(link);
            Ask(G1);
            while (_served.Count == 0)
                Frame();
            for (int i = 0; i < stood; i++)
                Frame(G1);
            Frames(2 * link + 2);
            int most = 0, ownAgain = -1, told = Host.Engine.LastVerifiedTick;
            for (int i = 0; i < 700; i++)
            {
                Frame();
                most = Math.Max(most, Host.CurrentTick - Host.Engine.LastVerifiedTick);
                for (; told < Host.Engine.LastVerifiedTick; told++)
                {
                    if (ownAgain < 0 && !_ran[Host][told].Split('/').Contains(G1.LocalPlayerId + ":-"))
                        ownAgain = i;
                }
            }

            Assert.LessOrEqual(most, 25 + 2 * link + 2, $"the ticks the host's verified tick was behind — {Outcome()}");
            Assert.AreEqual(1, _resyncs, $"the resyncs — {Outcome()}");
            AssertThePeersAgree();
            Assert.That(ownAgain, Is.InRange(0, 400), "the frame the host runs the guest's own commands again in");
        }

        // The guest asks for a state again while it goes on filling its slots: it waits for the end of the stand-ins of
        // the next one too.
        [Test]
        public void AGuestFarBehindThatAsksAgain_WaitsForTheNextEnd([Values(4, 8)] int link)
        {
            Start(link);
            Ask(G1);
            while (_served.Count == 0)
                Frame();
            for (int i = 0; i < 120; i++)
                Frame(G1);
            Frames(2 * link + 100);
            Ask(G1);
            while (_resyncs < 2 && At < 600)
                Frame();
            Assert.AreEqual(2, _resyncs, $"precondition: the guest took a second state — {Outcome()}");
            for (int i = 0; i < 2 * link - 1; i++)
            {
                Assert.IsTrue((bool)AwaitsStandInEndField.GetValue(G1.Engine), $"{i} frames after the second state, the guest waits for the end of the stand-ins");
                Frame();
            }
            Frames(400);

            AssertThePeersAgree();
        }

        // ── A guest ahead of the host ──

        // The host loses `lost` frames, so the guest runs ahead of it by as many, and asks for a state.
        [Test]
        public void AGuestAheadOfTheHost_GoesOnFromTheFirstState([Values(1, 2, 4, 8)] int link, [Values(0, 2, 4, 10)] int lost, [Values] bool extraDelay)
        {
            Start(link, extraDelay: extraDelay);
            var told = new Dictionary<int, int>();
            var verified = new List<int>();
            G1.Simulation.EventRaiser = (ISimulationEventRaiser)EventCollectorField.GetValue(G1.Engine);
            G1.Simulation.OnAfterTickRaise = (tick, raiser) => raiser.RaiseEvent(new EachTickEvent());
            G1.Engine.OnSyncedEvent += (tick, evt) => told[tick] = told.TryGetValue(tick, out int n) ? n + 1 : 1;
            G1.Engine.OnFrameVerified += verified.Add;
            for (int i = 0; i < lost; i++)
                Frame(Host);
            Frames(60);
            Ask(G1);
            int stood = 0;
            for (int i = 0; i < 500; i++)
            {
                Frame();
                if (Waits(G1))
                    stood++;
            }

            Assert.AreEqual(0, Skipped, $"the states the guest passed over — {Outcome()}");
            Assert.LessOrEqual(stood, 30, "the frames the guest waited");
            Assert.AreEqual(1, _served.Count, $"the states the host served — {Outcome()}");
            Assert.IsEmpty(told.Where(t => t.Value > 1).Select(t => t.Key).Take(4), "the ticks whose event the guest was told twice");
            Assert.IsEmpty(verified.GroupBy(t => t).Where(g => g.Count() > 1).Select(g => g.Key).Take(4), "the ticks the guest verified twice");
            AssertThePeersAgree();
        }

        // The host stands in for g2, and the guest has verified the ticks filled so.
        [Test]
        public void AGuestAheadWhileTheHostStandsInForAnother_GoesOnFromTheFirstState([Values(1, 4)] int link, [Values(4, 10)] int lost)
        {
            Start(link);
            HoldUp(Host, G2);
            Frames(60);
            for (int i = 0; i < lost; i++)
                Frame(Host);
            Ask(G1);
            int stood = 0;
            for (int i = 0; i < 400; i++)
            {
                Frame();
                if (Waits(G1))
                    stood++;
            }

            Assert.AreEqual(0, Skipped, $"the states the guest passed over — {Outcome()}");
            Assert.LessOrEqual(stood, 30, "the frames the guest waited");
        }

        [Test]
        public void AGuestBehindTheHost_IsAnsweredAtOnce([Values(1, 4, 8)] int link, [Values(6, 20)] int behind)
        {
            Start(link);
            for (int i = 0; i < behind; i++)
                Frame(G1);
            int asked = At;
            Ask(G1);
            Frames(300);

            Assert.AreEqual(asked + link, _served[0], $"the frame the host answered in — {Outcome()}");
            AssertThePeersAgree();
        }

        // The guest is ahead of the ticks the host has verified, and has verified no further itself: g2's commands have not
        // reached the host.
        [Test]
        public void WhereAnotherPlayersCommandsAreMissing_TheGuestIsAnsweredAtOnce([Values(1, 4)] int link, [Values(16, 22)] int late)
        {
            Start(link);
            var g2 = HoldUp(Host, G2);
            Frames(late);
            int asked = At;
            Ask(G1);
            Frames(20);
            g2();
            Frames(300);

            Assert.AreEqual(asked + link, _served[0], $"the frame the host answered in — {Outcome()}");
            AssertThePeersAgree();
        }

        // ── Another guest's late commands ──

        // Each message of g2's reaches the host `late` frames late from the event on, in order, for 90 frames; then the link
        // is as before.
        [Test]
        public void AStateServedWhileAnotherGuestsCommandsAreLate_StaysTheHosts(
            [Values(1, 4, 8)] int link, [Values(30, 36, 40, 44)] int late, [Values(50, 60, 75)] int asked, [Values] bool extraDelay)
        {
            Start(link, extraDelay: extraDelay);
            var queue = new List<(int Due, int From, byte[] Data)>();
            bool releasing = false;
            int from = G2.Transport.LocalPeerId;
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                if (releasing || peerId != from || At >= 90 && queue.Count == 0)
                    return false;
                queue.Add((At < 90 ? _frame + late : _frame, peerId, (byte[])data.Clone()));
                return true;
            };
            while (At < 700)
            {
                if (At == asked)
                    Ask(G1);
                releasing = true;
                while (queue.Count > 0 && queue[0].Due <= _frame)
                {
                    var (_, peerId, data) = queue[0];
                    queue.RemoveAt(0);
                    ReceiveMessageMethod.Invoke(Host.Transport, new object[] { peerId, data });
                }
                releasing = false;
                Frame();
            }
            TestContext.WriteLine(Outcome());

            AssertThePeersAgree();
        }

        // Only the guest that asks is missing, further back than half the window: the host serves its current tick, and the
        // ticks it filled for that guest stay as they are.
        [Test]
        public void WhereOnlyTheRequestersCommandsAreMissing_TheHostServesItsCurrentTick([Values(1, 4)] int link, [Values(40, 60)] int stood)
        {
            Start(link, standsIn: false);
            for (int i = 0; i < stood; i++)
                Frame(G1);
            int current = -1;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) => current = Host.CurrentTick;
            Ask(G1);
            Frames(400);

            Assert.AreEqual(current, _servedTicks[0], $"the tick served — {Outcome()}");
            AssertThePeersAgree();
        }

        // The host stands in for g2 and hears nothing of the guest that asks either: the commands it filled for g2 are not
        // g2's, which come once the state is served.
        [Test]
        public void AStateServedWhileTheHostStandsInForAnotherGuest_StaysTheHosts(
            [Values(1, 4)] int link, [Values(8, 12)] int before, [Values(30, 32)] int stood, [Values(0, 4)] int after)
        {
            Start(link, window: 40);
            var g2 = HoldUp(Host, G2);
            Frames(before);
            for (int i = 0; i < stood; i++)
                Frame(G1);
            Ask(G1);
            Frames(link + 1 + after);
            g2();
            Frames(600);

            AssertThePeersAgree();
        }

        // The guest that asks stood still, and g2's commands reach the host late as well: the state is the host's at the end of
        // its verified ticks, and the ticks the guest did not send commands for in time are the host's.
        [Test]
        public void AStateServedFarBehindTheHost_LeavesNoCommandPastTheRollbackWindow(
            [Values(1, 4, 8)] int link, [Values(10, 24, 36, 44)] int stood, [Values(30, 44)] int late, [Values] bool standsIn)
        {
            Start(link, standsIn: standsIn);
            var g2 = HoldUp(Host, G2);
            for (int i = 0; i < late; i++)
            {
                if (i == late - 2)
                    Ask(G1);
                Frame(i >= late - 2 - stood && i < late - 2 ? G1 : null);
            }
            Frames(link);
            g2();
            Frames(600);
            TestContext.WriteLine(Outcome());

            AssertThePeersAgree();
            Assert.AreEqual(1, _resyncs, $"the resyncs — {Outcome()}");
        }

        // ── A late joiner ──

        // A player that has not joined yet has no commands: the host waits for none of its.
        [Test]
        public void APlayerThatHasNotJoinedYet_IsNotWaitedFor([Values(4, 10)] int lost)
        {
            Start(1);
            for (int i = 0; i < lost; i++)
                Frame(Host);
            _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
            Frames(3);
            Ask(G1);
            int stood = 0;
            for (int i = 0; i < 400; i++)
            {
                Frame();
                if (Waits(G1))
                    stood++;
            }

            Assert.AreEqual(0, Skipped, $"the states the guest passed over — {Outcome()}");
            Assert.LessOrEqual(stood, 30, "the frames the guest waited");
        }

        // ── Another player's join ──

        // g1's commands of `held` frames and its request reach the host in one frame, `past` ticks after the tick another
        // player joins at: the host's verified ticks end below that tick, where it holds no command of the player.
        [Test]
        public void AGuestHeardAtOnceAfterAnotherJoined_GoesOnFromTheFirstState(
            [Values(1, 4)] int link, [Values(10, 16)] int held, [Values(1, 2, 4, 6)] int past, [Values] bool extraDelay)
        {
            Start(link, extraDelay: extraDelay);
            Frames(20);
            var joiner = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
            int join = ((KlothoEngine)Host.Engine).JoinTickOf(joiner.LocalPlayerId);
            while (Host.CurrentTick < join + past - held)
                Frame();
            var letGo = HoldUp(Host, G1);
            Frames(held - link);
            Ask(G1);
            Frames(link);
            letGo();
            int resets = 0;
            Host.Engine.OnMatchReset += r => resets++;
            int stood = FramesWaited(400);

            Assert.AreEqual(0, Skipped, $"the states the guest passed over — {Outcome()}");
            Assert.LessOrEqual(stood, 40, "the frames the guest waited");
            Assert.AreEqual(1, _resyncs, $"the states it went on from — {Outcome()}");
            Assert.AreEqual(0, resets, "the resets of the match");
            AssertThePeersAgree();
        }

        // Another guest's commands are late, so the host's verified ticks end far back when a player joins. No peer runs a
        // command of that player before the tick it joins at.
        [Test]
        public void APlayerThatJoinsWhileAnotherIsLate_RunsWhatTheOthersRun(
            [Values(1, 4)] int link, [Values(28, 36, 44)] int late, [Values(1, 10)] int after, [Values] bool standsIn)
        {
            Start(link, standsIn: standsIn);
            var letGo = HoldUp(Host, G2);
            Frames(late);
            _h.WithParticipantTracking(trackReliableCommands: true);
            var joiner = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
            Wire(joiner, 0);
            _all.Add(joiner);
            Frames(after);
            int join = ((KlothoEngine)Host.Engine).JoinTickOf(joiner.LocalPlayerId);
            Assert.Greater(join, 0, "precondition: the player has joined");
            letGo();
            Frames(400);

            string its = joiner.LocalPlayerId + ":";
            foreach (var p in _all)
            {
                var before = _ran[p].Where(r => r.Key < join && r.Value.Split('/').Any(x => x.StartsWith(its))).Select(r => r.Key).ToList();
                Assert.IsEmpty(before.Take(4), $"{before.Count} ticks before {join} at which p{p.LocalPlayerId} ran a command of the player");
            }
            AssertThePeersAgree();
        }

        // ── A state the guest passes over all the same ──

        // The host answers a guest that has verified past the state it serves. The guest waits on, and its next request is
        // answered.
        [TestCase(1, 4)]
        [TestCase(1, 10)]
        [TestCase(4, 10)]
        [TestCase(8, 10)]
        public void AGuestThatPassesOverTheStateItWaitsFor_IsAnsweredWhenItAsksAgain(int link, int lost)
        {
            Start(link);
            for (int i = 0; i < lost; i++)
                Frame(Host);
            Frames(60);
            var deferred = (Dictionary<int, int>)DeferredRequestsField.GetValue(Host.NetworkService);
            int peer = PeerIdOf(G1), failed = 0, resets = 0, stood = 0, othersStood = 0, hostsLead = 0;
            G1.Engine.OnResyncFailed += () => failed++;
            Host.Engine.OnMatchReset += r => resets++;
            Ask(G1);
            Frames(link);
            Assert.IsTrue(deferred.TryGetValue(peer, out int asked), "precondition: the host holds the request");
            deferred.Remove(peer);
            AnswerMethod.Invoke(Host.NetworkService, new object[] { peer, asked });
            for (int i = 0; i < 700; i++)
            {
                int host = Host.CurrentTick, g2 = G2.CurrentTick;
                Frame();
                if (Waits(G1))
                    stood++;
                if (Skipped == 1 && _served.Count == 1)
                    Assert.IsFalse((bool)AwaitsStandInEndField.GetValue(G1.Engine), $"{i} frames after the answer, the guest that passed over the state waits for the end of the host's stand-ins");
                if (Host.CurrentTick == host || G2.CurrentTick == g2)
                    othersStood++;
                hostsLead = Math.Max(hostsLead, Host.CurrentTick - Host.Engine.LastVerifiedTick);
            }

            Assert.AreEqual(1, Skipped, $"precondition: the guest passed over the first state — {Outcome()}");
            Assert.LessOrEqual(stood, 230, "the frames the guest waited: until its request timed out and the next was answered");
            Assert.AreEqual(2, _served.Count, $"the states the host served — {Outcome()}");
            Assert.AreEqual(0, failed, "the times the guest gave the resync up");
            Assert.AreEqual(0, resets, "the resets of the match");
            Assert.AreEqual(0, othersStood, "the frames at which another peer ran no tick");
            Assert.Less(hostsLead, 50, "the ticks the host ran past its verified ones");
            AssertThePeersAgree();
        }

        // ── A state in the frame of a reset ──

        // The host resets the match `when` frames into a cut of g1's link, and g1 asks for a state `ask` frames later. Both
        // reach it at once as the link comes back.
        [Test]
        public void AStateThatComesInTheFrameOfAReset_IsFollowedByNoOther(
            [Values(8, 12, 16)] int link, [Values(90, 110)] int cut, [Values(1, 4)] int when, [Values(62, 78)] int ask)
        {
            Start(link);
            int resets = 0, statesSince = 0;
            G1.Engine.OnMatchReset += r => { resets++; statesSince = 0; };
            G1.Engine.OnResyncCompleted += t => statesSince++;
            var letGo = HoldUp(G1, Host);
            for (int f = 0; f < cut; f++)
            {
                if (f == when)
                    ResetTheMatch();
                if (f == when + ask)
                    Ask(G1);
                Frame();
            }
            letGo();
            int stood = FramesWaited(500);

            Assert.AreEqual(1, resets, "precondition: the reset reached the guest");
            Assert.AreEqual(1, statesSince, $"the states the guest went on from after the reset — {Outcome()}");
            Assert.LessOrEqual(stood, 2 * link + 4, "the frames it waited");
            AssertThePeersAgree();
        }

        // ── A state that does not match its hash ──

        // The first state g1 is served does not match its hash, and one mismatch is enough for the next request.
        [Test]
        public void AStateThatDoesNotMatchItsHash_IsFollowedByTheNextAnswer([Values(1, 8)] int link)
        {
            Start(link, resets: false);
            ((SimulationConfig)SimConfigField.GetValue(G1.Engine)).DesyncThresholdForResync = 1;
            var serializer = new MessageSerializer();
            bool altered = false;
            G1.Transport.DropIncoming = (from, data) =>
            {
                if (altered || data.Length == 0 || data[0] != (byte)NetworkMessageType.FullState)
                    return false;
                altered = true;
                var message = (FullStateResponseMessage)serializer.Deserialize(data, data.Length);
                message.StateHash ^= 1;
                using (var s = serializer.SerializePooled(message))
                    ReceiveMessageMethod.Invoke(G1.Transport, new object[] { from, s.Data.Take(s.Length).ToArray() });
                return true;
            };
            Ask(G1);
            int stood = FramesWaited(400);

            Assert.IsTrue(altered, "precondition: a state reached the guest");
            Assert.AreEqual(2, G1.Engine.ResyncRequestTotalCount, "the times the guest asked");
            Assert.AreEqual(2, _served.Count, $"the states the host served — {Outcome()}");
            Assert.AreEqual(1, _resyncs, $"the states that matched — {Outcome()}");
            Assert.LessOrEqual(stood, 100, "the frames the guest waited: the host's cooldown of 2 s, and the way of the state");
        }

        // ── A request after the marker ──

        // The answer's catch-up goes on while the host verifies nothing. Its marker has come, so the next request is answered.
        [Test]
        public void ARequestAfterTheMarker_IsAnsweredThoughTheCatchUpGoesOn([Values(1, 4)] int link)
        {
            Start(link, standsIn: false);
            Ask(G1);
            while (_served.Count == 0)
                Frame();
            var g2 = HoldUp(Host, G2);
            Frames(100);
            Assert.AreEqual(1, _resyncs, "precondition: the guest went on from the first state");
            Ask(G1);
            Frames(30);

            Assert.AreEqual(2, _served.Count, $"the states the host served — {Outcome()}");
            g2();
        }

        // ── A sync hash that is sent again ──

        static void SendHash(TestPeer to, TestPeer of, int tick, long hash, int fromPeerId)
            => HandleSyncHashMessageMethod.Invoke(to.NetworkService, new object[] { new SyncHashMessage { Tick = tick, PlayerId = of.LocalPlayerId, Hash = hash }, fromPeerId });

        // The newest tick the host has g1's hash for, and that hash.
        (int tick, long hash) NewestHash()
        {
            var hashes = (IDictionary)SyncHashesField.GetValue(Host.NetworkService);
            var g1s = hashes.Keys.Cast<ValueTuple<int, int>>().Where(k => k.Item2 == G1.LocalPlayerId).OrderByDescending(k => k.Item1).First();
            return (g1s.Item1, ((ValueTuple<long, long>)hashes[g1s]).Item1);
        }

        int PeerIdOf(TestPeer g) => g.Transport.LocalPeerId;

        [Test]
        public void AMismatchWhoseHashKeepsComingAnew_IsNotReportedOnceTheLastAgrees([Values(3, 8, 15)] int every, [Values(17, 30, 48)] int frames)
        {
            Start(1);
            var (tick, hash) = NewestHash();
            for (int f = 0; f <= frames; f++)
            {
                if (f % every == 0)
                    SendHash(Host, G1, tick, hash + 1 + f, PeerIdOf(G1));
                Frame();
            }
            SendHash(Host, G1, tick, hash, PeerIdOf(G1));
            Frames(60);

            Assert.AreEqual(0, _desyncs, "desyncs");
        }

        [Test]
        public void AMismatchThatStays_IsReportedWhenItsHashStopsComing([Values(0, 8, 24)] int frames)
        {
            Start(1);
            var (tick, hash) = NewestHash();
            int reported = -1;
            Host.NetworkService.OnDesyncDetected += (remote, t, l, r) => { if (reported < 0 && t == tick) reported = At; };
            int last = 0;
            for (int f = 0; f <= frames; f += 8)
            {
                SendHash(Host, G1, tick, hash + 1, PeerIdOf(G1));
                last = At;
                Frames(f + 8 <= frames ? 8 : 40);
            }

            Assert.That(reported - last, Is.InRange(KlothoNetworkService.SyncHashMismatchConfirmTicks, KlothoNetworkService.SyncHashMismatchConfirmTicks + 2));
        }

        // Each tick's mismatch has its own time.
        [Test]
        public void AMismatchThatStays_IsReportedWhileAnotherTicksHashKeepsComing()
        {
            Start(1);
            var (tick, hash) = NewestHash();
            Frames(20);
            var (later, laterHash) = NewestHash();
            Assert.Greater(later, tick, "precondition: a later tick");
            int reported = -1;
            Host.NetworkService.OnDesyncDetected += (remote, t, l, r) => { if (reported < 0 && t == tick) reported = At; };
            int sent = At;
            SendHash(Host, G1, tick, hash + 1, PeerIdOf(G1));
            for (int i = 0; i < 6; i++)
            {
                SendHash(Host, G1, later, laterHash + 1 + i, PeerIdOf(G1));
                Frames(6);
            }

            Assert.That(reported - sent, Is.InRange(KlothoNetworkService.SyncHashMismatchConfirmTicks, KlothoNetworkService.SyncHashMismatchConfirmTicks + 2));
        }

        // ── Allocation ──

        [Test]
        public void ARequestTheHostHolds_AllocatesNothing()
        {
            Start(4);
            for (int i = 0; i < 6; i++)
                Frame(Host);
            var deferred = (Dictionary<int, int>)DeferredRequestsField.GetValue(Host.NetworkService);
            deferred[PeerIdOf(G1)] = Host.CurrentTick + 40;
            var serve = (Action)ServeDeferredMethod.CreateDelegate(typeof(Action), Host.NetworkService);
            serve();
            Assert.AreEqual(1, deferred.Count, "precondition: the host holds the request");

            Assert.AreEqual(0, AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 2000; i++)
                    serve();
            }));
        }
    }
}
