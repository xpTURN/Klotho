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
    /// Peer-to-peer reliable commands around a full state. A guest holds its own from when it asks for the state, or loses
    /// its link, until it goes on from the state it applied: the host's sequence number, which comes with the state, tells
    /// it which of them the host has, and it sends the others again under their first sequence numbers. Every command so
    /// runs once on every peer, at one tick, whether it was issued before the event, while the guest waited or after, and
    /// also when another command of the same player is on its way, when a second answer to the resync is still to come, when
    /// the resync is given up, when the link is lost again, and when it was down for longer than a resync's retries last. An
    /// app restarted to reconnect numbers its commands on from
    /// the host's sequence number. The host takes no reliable command it could not run any
    /// more, serves a state with every rollback before it run, and takes no slot command the served state has settled.
    /// </summary>
    [TestFixture]
    public class P2PFullStateOwnReliableTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EventFrame = 120;
        const int FramesAfter = 420;
        const long FrameMs = 25;
        const int EndTicksCompared = 11;
        const int ReliableCap = 64;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo ResyncStateField = typeof(KlothoEngine).GetField("_resyncState", Priv);
        static readonly FieldInfo ResyncElapsedField = typeof(KlothoEngine).GetField("_resyncElapsedMs", Priv);
        static readonly FieldInfo ReliableHoldMsField = typeof(KlothoEngine).GetField("_reliableHoldMs", Priv);
        static readonly FieldInfo HeldReliableField = typeof(KlothoEngine).GetField("_heldReliableCommands", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo LastCommandHeardTickField = typeof(KlothoNetworkService).GetField("_lastCommandHeardTick", Priv);
        static readonly FieldInfo ReconnectStateField = typeof(KlothoNetworkService).GetField("_reconnectState", Priv);
        static readonly FieldInfo ReconnectStartTimeField = typeof(KlothoNetworkService).GetField("_reconnectStartTimeMs", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo ReleaseHeldReliableMethod = typeof(KlothoEngine).GetMethod("ReleaseHeldReliableCommands", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);
        static readonly MethodInfo HandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);
        static readonly MethodInfo HandleCatchupCompleteMethod = typeof(KlothoNetworkService).GetMethod("HandleCatchupCompleteMessage", Priv);
        static readonly MethodInfo HandleFullStateRequestMethod = typeof(KlothoNetworkService).GetMethod("HandleFullStateRequest", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        List<TestPeer> _all;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // What a peer does at a frame, counted from the event.
        public enum Do { Resync, Drop, Retry, EndCooldown, Reset }

        // The commands issued, as the participants a run adds, and what came of the run.
        readonly List<int> _issued = new List<int>();
        int _frame, _desyncs, _resets, _guestResyncs;
        readonly Dictionary<TestPeer, IReliableCommandHandle> _handles = new Dictionary<TestPeer, IReliableCommandHandle>();
        readonly HashSet<TestPeer> _ranItsOwn = new HashSet<TestPeer>();

        static InputBuffer Buffer(TestPeer p) => (InputBuffer)InputBufferField.GetValue(p.Engine);
        static int Held(TestPeer p) => ((List<ICommand>)HeldReliableField.GetValue(p.Engine)).Count;
        static bool Requested(TestPeer p) => ResyncStateField.GetValue(p.Engine).ToString() == "Requested";
        static Dictionary<int, long> States(TestPeer p) => (Dictionary<int, long>)SnapshotsField.GetValue(p.Simulation);
        static ICommand NewReliable() => CommandPool.Get<InboundProbeReliableCommand>();

        static List<int> RunOn(IReadOnlyList<int> participants) => participants.Where(p => p >= 10000).OrderBy(p => p).ToList();

        void Start(int peers = 3, bool extraDelay = true, int[] links = null, SimulationConfig config = null)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(config ?? new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 120 });
            _h.WithParticipantTracking(trackReliableCommands: true);
            _h.CreateHost(4);
            for (int i = 1; i < peers; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();

            _all = _h.AllPeers.ToList();
            _issued.Clear(); _handles.Clear(); _ranItsOwn.Clear();
            _frame = _desyncs = _resets = _guestResyncs = 0;
            links ??= new[] { 1 };
            for (int i = 1; i < _all.Count; i++)
                _all[i].Transport.LinkLatencyFrames = links[Math.Min(i - 1, links.Length - 1)];
            _answers = new EveryRequestAnswered(Host);
            int delay = extraDelay ? Math.Min(2 * links.Max() + 2, 25) : 0;
            foreach (var peer in _all)
                Wire(peer, delay);
        }

        void Wire(TestPeer p, int delay)
        {
            p.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
            if (p != Host)
                p.NetworkService.OnReconnected += () => p.Engine.ApplyExtraDelay(delay, ExtraDelaySource.DynamicPush);
            // Every peer presses one continuous command every tick.
            int seq = p.LocalPlayerId * 100000;
            p.Engine.OnPreTick += tick =>
            {
                var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                c.Seq = seq++;
                p.Engine.InputCommand(c);
            };
            p.Engine.OnDesyncDetected += (l, r) => _desyncs++;
            p.Engine.OnMatchReset += r => { _resets++; p.Simulation.AlignTick(p.Engine.CurrentTick); };
            p.Engine.OnResyncCompleted += t =>
            {
                p.Simulation.AlignTick(p.Engine.CurrentTick);
                _guestResyncs++;
            };
            // The game confirms its command as soon as this peer runs it, on a prediction too.
            p.Simulation.OnTickCommands = (tick, commands) =>
            {
                if (commands.Any(c => c is IReliableCommand && c.PlayerId == p.LocalPlayerId))
                    _ranItsOwn.Add(p);
            };
        }

        // The host's cooldown starts anew: it holds the requests that reach it.
        void KeepTheHostsCooldown()
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        static bool IsAnswer(byte[] data, int length)
            => new MessageSerializer().Deserialize(data, length) is FullStateResponseMessage m && m.KindEnum == FullStateKind.Unicast;

        void Issue(TestPeer p)
        {
            var handle = p.Engine.IssueOnce(NewReliable);
            _handles[p] = handle;
            _issued.Add(TestSimulation.ReliableCommandParticipant(p.LocalPlayerId, ((ReliableCommandHandle)handle).AssignedSeq));
        }

        void Act(TestPeer p, Do what)
        {
            switch (what)
            {
                case Do.Resync:
                    RequestResyncMethod.Invoke(p.Engine, null);
                    break;
                case Do.Drop:
                    p.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(p.NetworkService, long.MaxValue / 4);
                    break;
                case Do.Retry:
                    // The request times out and the guest asks again.
                    if (Requested(p))
                        ResyncElapsedField.SetValue(p.Engine, 5000f);
                    break;
                case Do.EndCooldown:
                    ((Dictionary<int, long>)LastResyncResponseTimeField.GetValue(p.NetworkService)).Clear();
                    break;
                case Do.Reset:
                    LastCorrectiveResetMsField.SetValue(p.Engine, 0L);
                    CorrectiveResetMethod.Invoke(p.Engine, new object[] { p.Engine.CurrentTick });
                    break;
            }
        }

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
            foreach (var g in _h.Guests)
            {
                if (g != standing && !g.Transport.IsConnected && g.Phase == SessionPhase.Playing)
                {
                    if (!_h.IsCatchingUp(g))
                        g.NetworkService.Update();
                    g.Engine.Update(0.025f);
                }
            }
            AgeTheHostsWallClock();
        }

        EveryRequestAnswered _answers;

        void AgeTheHostsWallClock()
        {
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= FrameMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(Host.Engine);
                if (stamp > 0)
                    field.SetValue(Host.Engine, stamp - FrameMs);
            }
            _answers.Frame();
        }

        // Runs the frames up to the event and FramesAfter past it. A guest dropped comes back 2 frames later, and tries again
        // every 40 frames until it is. g1 stands still for `stall` frames from the host's first answer to it.
        void Run(Func<int, TestPeer, bool> issues, int stall, params (int At, TestPeer Peer, Do What)[] events)
        {
            int stallLeft = 0;
            bool served = false;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
            {
                if (served || _frame < EventFrame - 1 || peerId != G1.Transport.LocalPeerId)
                    return;
                served = true;
                stallLeft = stall;
            };
            while (_frame < EventFrame + FramesAfter)
            {
                int at = _frame + 1 - EventFrame;
                foreach (var p in _all)
                {
                    if (issues(at, p) && !(p == G1 && stallLeft > 0))
                        Issue(p);
                }
                foreach (var e in events)
                {
                    if (e.At == at)
                        Act(e.Peer, e.What);
                    if (e.What == Do.Drop && at >= e.At + 2 && (at - e.At - 2) % 40 == 0 && !e.Peer.Transport.IsConnected)
                        LastTransportReconnectField.SetValue(e.Peer.NetworkService, 0L);
                }
                if (stallLeft > 0)
                {
                    stallLeft--;
                    Frame(G1);
                }
                else
                    Frame();
            }
        }

        string Outcome() => $"desyncs {_desyncs}, guests' resyncs {_guestResyncs}, issued [{string.Join(",", _issued)}], " +
            string.Join(", ", _all.Select(p => $"p{p.LocalPlayerId} ran [{string.Join(",", RunOn(p.Simulation.Participants))}]")) +
            $", held {string.Join("/", _all.Select(Held))}";

        // Every command issued is in every peer's state once, the peers' states at the last ticks verified agree, and no peer
        // reported a desync.
        void AssertEachRanOnceOnEveryPeer(int guestResyncs)
        {
            AssertEachRanOnceAndThePeersAgree();
            Assert.AreEqual(0, _desyncs, $"desyncs — {Outcome()}");
            Assert.AreEqual(guestResyncs, _guestResyncs, $"the guests' resyncs — {Outcome()}");
        }

        void AssertEachRanOnceAndThePeersAgree()
        {
            var expected = _issued.OrderBy(x => x).ToList();
            foreach (var p in _all)
            {
                Assert.AreEqual(expected, RunOn(p.Simulation.Participants), $"the commands p{p.LocalPlayerId} ran — {Outcome()}");
                Assert.AreEqual(0, Held(p), $"commands p{p.LocalPlayerId} still holds — {Outcome()}");
            }
            int upTo = _all.Min(p => p.Engine.LastVerifiedTick);
            Assert.Greater(upTo, Host.Engine.CurrentTick - 40, $"precondition: the peers verify to the end — {Outcome()}");
            for (int t = upTo - EndTicksCompared + 1; t <= upTo; t++)
            {
                foreach (var p in _all)
                    Assert.AreEqual(States(Host)[t], States(p)[t], $"p{p.LocalPlayerId}'s state at tick {t} — {Outcome()}");
            }
        }

        // ── One command around one full state ──

        static IEnumerable<TestCaseData> AroundAResync()
        {
            foreach (int link in new[] { 1, 4, 8, 12 })
                foreach (int at in new[] { -2, 0, link - 1, link + 1, 2 * link + 1, 2 * link + 6 }.Distinct())
                    yield return new TestCaseData(link, at);
        }

        // A guest's command issued just before it asks for a full state, before the answer or after it.
        [TestCaseSource(nameof(AroundAResync))]
        public void ACommandIssuedAroundAResync_RunsOnceOnEveryPeer(int link, int at)
        {
            Start(links: new[] { link, 1 });
            Run((f, p) => p == G1 && f == at, 0, (0, G1, Do.Resync));

            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        static IEnumerable<TestCaseData> AroundAReconnect()
        {
            foreach (int stall in new[] { 0, 20 })
                foreach (int link in new[] { 1, 4, 8, 12 })
                    foreach (int at in new[] { -link - 4, -link, -4, -1, 1, 3, link + 4, 2 * link + 4 }.Distinct())
                        yield return new TestCaseData(link, at, stall);
        }

        // A guest's command issued around a link loss: one lost with the link, one the host took before it, and one issued
        // while the guest was away. A guest that stands still before it applies the state sends the same.
        [TestCaseSource(nameof(AroundAReconnect))]
        public void ACommandIssuedAroundAReconnect_RunsOnceOnEveryPeer(int link, int at, int stall)
        {
            Start(links: new[] { link, 1 });
            Run((f, p) => p == G1 && f == at, stall, (0, G1, Do.Drop));

            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // A command the game issues as the state is applied, from inside the engine's or the service's callback.
        [Test]
        public void ACommandIssuedFromTheCompletionCallback_RunsOnceOnEveryPeer([Values(Do.Resync, Do.Drop)] Do what, [Values(1, 4, 8, 12)] int link)
        {
            Start(links: new[] { link, 1 });
            if (what == Do.Resync)
                G1.Engine.OnResyncCompleted += t => Issue(G1);
            else
                G1.NetworkService.OnReconnected += () => Issue(G1);
            Run((f, p) => false, 0, (0, G1, what));

            Assert.AreEqual(1, _issued.Count, "precondition: one command from the callback");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // ── More than one command, more than one guest ──

        // The issuers: a peer, or all of them.
        [Test]
        public void CommandsIssuedOverAndOver_EachRunOnceOnEveryPeer([Values(Do.Resync, Do.Drop)] Do what,
            [Values(8, 12)] int link, [Values(0, 1, 2, 3)] int issuer, [Values(23, 30)] int period)
        {
            Start(links: new[] { link, 12 });
            Run((f, p) => (issuer == 3 || p == _all[issuer]) && f > -80 && f < 250 && (f + 80 + 3 * _all.IndexOf(p)) % period == 0,
                0, (0, G1, what));

            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        [Test]
        public void FourPeers_CommandsIssuedOverAndOver_EachRunOnceOnEveryPeer([Values(Do.Resync, Do.Drop)] Do what)
        {
            Start(peers: 4, links: new[] { 12, 12, 4 });
            Run((f, p) => f > -80 && f < 250 && (f + 80 + 3 * _all.IndexOf(p)) % 23 == 0, 0, (0, G1, what));

            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // Two guests take a full state at once: each goes on from the tick it was served.
        [Test]
        public void TwoGuestsResyncAtOnce_EachCommandRunsOnceOnEveryPeer([Values(Do.Resync, Do.Drop)] Do first, [Values(Do.Resync, Do.Drop)] Do second,
            [Values(1, 6)] int apart, [Values(4, 12)] int link)
        {
            Start(links: new[] { link, 4 });
            Run((f, p) => f > -80 && f < 250 && (f + 80 + 3 * _all.IndexOf(p)) % 23 == 0, 0, (0, G1, first), (apart, G2, second));

            AssertEachRanOnceOnEveryPeer(guestResyncs: 2);
        }

        // The commands held go out together, spread over the ticks: a guest that sends more of them for one tick than the
        // host takes is disconnected.
        [Test]
        public void ManyCommandsHeld_GoOutUnderTheCapOfATick([Values(Do.Resync, Do.Drop)] Do what)
        {
            const int Many = ReliableCap + 36;
            Start(links: new[] { 8, 1 });
            int mostHeld = 0, disconnects = -1;
            Run((f, p) =>
            {
                mostHeld = Math.Max(mostHeld, Held(G1));
                if (mostHeld == Many && Held(G1) == 0 && disconnects < 0)
                    disconnects = Host.Transport.DisconnectPeerCallCount;
                if (p == G1 && f == 4)
                    for (int i = 0; i < Many; i++)
                        Issue(G1);
                return false;
            }, 0, (0, G1, what));

            Assert.AreEqual(Many, mostHeld, "precondition: the guest held every command");
            Assert.AreEqual(disconnects, Host.Transport.DisconnectPeerCallCount, "the host disconnected the guest");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // ── A second answer ──

        static IEnumerable<TestCaseData> AroundASecondAnswer()
        {
            foreach (int link in new[] { 4, 8, 12 })
                foreach (int fromTheAnswer in new[] { 2 - link, 0, link / 2, link })
                    yield return new TestCaseData(link, fromTheAnswer);
        }

        // The guest asked again before the first answer, and the host answers the second request once its cooldown has passed,
        // 40 frames after the first. The guest, on from the first by then, takes the second too: a command it sent in between
        // could reach the host after the second state was taken.
        [TestCaseSource(nameof(AroundASecondAnswer))]
        public void ACommandIssuedAroundASecondAnswer_RunsOnceOnEveryPeer(int link, int fromTheAnswer)
        {
            Start(links: new[] { link, 1 });
            int answer = 1 + link + 40;
            Run((f, p) => p == G1 && f == answer + fromTheAnswer, 0, (0, G1, Do.Resync), (1, G1, Do.Retry), (answer, Host, Do.EndCooldown));

            AssertEachRanOnceOnEveryPeer(guestResyncs: 2);
        }

        // The hold of a later resync lasts as long as the first one's did.
        [Test]
        public void ACommandIssuedAroundASecondAnswer_AfterAnEarlierHold_RunsOnceOnEveryPeer([Values(4, 8)] int link)
        {
            Start(links: new[] { link, 1 });
            ReliableHoldMsField.SetValue(G1.Engine, 2400f);
            int answer = 1 + link + 40;
            Run((f, p) => p == G1 && f == answer, 0, (0, G1, Do.Resync), (1, G1, Do.Retry), (answer, Host, Do.EndCooldown));

            AssertEachRanOnceOnEveryPeer(guestResyncs: 2);
        }

        // A guest that has verified past the second answer's tick skips it, and sends no marker for it.
        [Test]
        public void ACommandIssuedBeforeASecondAnswerTheGuestSkips_RunsOnceOnEveryPeer([Values(4, 8, 12)] int link, [Values(1, 6, 22, 80)] int at)
        {
            Start(links: new[] { link, 1 });
            Run((f, p) => p == G1 && f == at, 0, (0, G1, Do.Resync), (1, G1, Do.Retry));

            Assert.IsFalse(G1.Engine.AwaitsResyncAnswer, "precondition: both answers came");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // Three requests inside one cooldown get two answers. The guest still counts one to come, and sends its commands
        // all the same.
        [Test]
        public void ARequestTheHostNeverAnswers_DoesNotKeepTheCommands([Values(4, 12)] int link)
        {
            Start(links: new[] { link, 1 });
            int released = -1;
            int issuedAt = 2 * link + 90;
            Run((f, p) =>
            {
                if (f > issuedAt + 1 && released < 0 && Held(G1) == 0)
                    released = f;
                return p == G1 && f == issuedAt;
            }, 0, (0, G1, Do.Resync), (1, G1, Do.Retry), (2, G1, Do.Retry));

            Assert.IsTrue(G1.Engine.AwaitsResyncAnswer, "precondition: the guest counts an answer that does not come");
            // 2,500 ms after it applied the first answer.
            Assert.That(released, Is.InRange(2 * link + 100, 2 * link + 104), "the frame the guest had sent the command by");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // The answer that does not come is waited for once: after a later resync the commands go out as soon as its state is
        // applied, or a round trip later where that state lies far behind the host.
        [Test]
        public void ARequestTheHostNeverAnswers_DoesNotKeepTheCommandsOfALaterResync([Values(4, 12)] int link)
        {
            Start(links: new[] { link, 1 });
            int later = 2 * link + 170;
            int applied = -1, released = -1;
            G1.Engine.OnResyncCompleted += t => applied = _frame - EventFrame;
            Run((f, p) =>
            {
                if (applied >= later && released < 0 && Held(G1) == 0)
                    released = f - 1;
                return p == G1 && f == later + 1;
            }, 0, (0, G1, Do.Resync), (1, G1, Do.Retry), (2, G1, Do.Retry), (later, G1, Do.Resync));

            Assert.IsTrue(G1.Engine.AwaitsResyncAnswer, "precondition: the guest counts an answer that does not come");
            Assert.That(released, Is.InRange(applied, link == 4 ? applied : applied + 2 * link), "the frame the guest sent the command in, against the one it applied the state in");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 2);
        }

        // An answer that comes after the hold has ended is awaited no more, and the next resync's second answer is waited for
        // as the first resync's was.
        [Test]
        public void ASecondAnswerThatComesAfterTheHold_LeavesTheNextOneWaitedFor([Values(4, 12)] int link)
        {
            const int Late = 160, Later = 250;
            Start(links: new[] { link, 1 });
            int answers = 0, fourth = -1, released = -1;
            bool heldBeforeIt = false;
            G1.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (IsAnswer(data, length) && ++answers == 4)
                    fourth = _frame - EventFrame;
            };
            Run((f, p) =>
            {
                if (f < Late)
                    KeepTheHostsCooldown();
                if (f == Late)
                    Assert.AreEqual((0, 1), (Held(G1), answers), "precondition: the hold ended before the second answer");
                if (fourth < 0)
                    heldBeforeIt = Held(G1) == 1;
                else if (released < 0 && Held(G1) == 0)
                    released = f - 1;
                return p == G1 && (f == 2 || f == Later + 2 * link + 4);
            }, 0, (0, G1, Do.Resync), (1, G1, Do.Retry), (Late, Host, Do.EndCooldown), (Later, G1, Do.Resync), (Later + 1, G1, Do.Retry));

            Assert.IsTrue(heldBeforeIt, "the guest holds the command until the second answer");
            Assert.AreEqual(fourth, released, "the frame the guest sent the command in, against the one the second answer came in");
            AssertEachRanOnceAndThePeersAgree();
        }

        // That late answer is taken as an earlier one is when it is newer than what the guest has verified: here the guest
        // stood still for a while before it came. The host brings the guest the commands after it only.
        [Test]
        public void ASecondAnswerThatComesAfterTheHold_IsApplied([Values(4, 12, 20)] int link)
        {
            const int Late = 240, Still = 60;
            Start(links: new[] { link, 4 });
            for (int f = _frame + 1 - EventFrame; f <= Late + FramesAfter; f++)
            {
                if (f == 0)
                    Act(G1, Do.Resync);
                if (f == 1)
                    Act(G1, Do.Retry);
                if (f == 2 || f == Late + 2 * link + 5)
                    Issue(G1);
                if (f < Late)
                    KeepTheHostsCooldown();
                if (f == Late)
                    Act(Host, Do.EndCooldown);
                if (f == Late - Still)
                    Assert.IsTrue(Held(G1) == 0 && G1.Engine.AwaitsResyncAnswer, "precondition: the hold ended before the second answer");
                Frame(f >= Late - Still && f < Late ? G1 : null);
            }

            AssertEachRanOnceOnEveryPeer(guestResyncs: 2);
        }

        // One long frame is not the time the second answer takes.
        [Test]
        public void ALongFrame_DoesNotEndTheHold()
        {
            Start(links: new[] { 4, 1 });
            Act(G1, Do.Resync);
            Frame();
            Act(G1, Do.Retry);
            Issue(G1);
            for (int i = 0; i < 12; i++)
                Frame();
            Assert.AreEqual(1, _guestResyncs, "precondition: the guest applied the first answer");
            Assert.IsTrue(G1.Engine.AwaitsResyncAnswer, "precondition: the second is still to come");

            ReleaseHeldReliableMethod.Invoke(G1.Engine, new object[] { 60f });

            Assert.AreEqual(1, Held(G1));
        }

        // ── A link down for longer than a request's timeout ──

        // The reconnect brings the state: the guest asks for none meanwhile, and its commands go out as soon as it is back.
        [Test]
        public void TimeoutsWhileTheLinkIsDown_AskForNothing([Values(1, 8)] int link)
        {
            Start(links: new[] { link, 1 });
            int back = -1, released = -1;
            int asked = G1.Engine.ResyncRequestTotalCount;
            G1.NetworkService.OnReconnected += () => back = _frame - EventFrame;
            Run((f, p) =>
            {
                if (back >= 0 && released < 0 && Held(G1) == 0)
                    released = f - 1;
                return p == G1 && f == 2;
            }, 0, (0, G1, Do.Drop), (0, G1, Do.Retry), (1, G1, Do.Retry));

            Assert.AreEqual(asked, G1.Engine.ResyncRequestTotalCount, "the requests for a full state");
            Assert.AreEqual(back, released, "the frame the guest sent the command in, against the one it was back in");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        static IEnumerable<TestCaseData> OnTheNewLink()
        {
            foreach (int lost in new[] { 0, 1 })
                foreach (var (link, at) in new[] { (4, 4), (4, 8), (8, 4), (8, 11), (8, 17), (12, 4), (12, 14), (12, 20) })
                    yield return new TestCaseData(link, at, lost);
        }

        // A timeout that passes on the new link, before the reconnect's state arrives, asks for no second one: the host would
        // go on from that one's tick, and the guest from the first's. `lost` others passed while the link was down.
        [TestCaseSource(nameof(OnTheNewLink))]
        public void ATimeoutBeforeTheReconnectsState_AsksForNoOther(int link, int at, int lost)
        {
            Start(links: new[] { link, 1 });
            int served = 0;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) => served++;
            Run((f, p) =>
            {
                if (p == G1 && f == at)
                    Assert.IsTrue(G1.Transport.IsConnected && Requested(G1), "precondition: the new link is up and the state has not arrived");
                return p == G1 && f == 1;
            }, 0, (0, G1, Do.Drop), (lost, G1, Do.Retry), (at, G1, Do.Retry));

            Assert.AreEqual(1, served, "the states the host served");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // The state takes longer on the way than the accept before it, as a large one does, and what the host sends after it
        // waits behind it.
        [Test]
        public void ATimeoutBetweenTheAcceptAndTheReconnectsState_AsksForNoOther([Values(1, 8)] int link)
        {
            const int OnItsWay = 14;
            Start(links: new[] { link, 1 });
            int served = 0, sent = -1;
            var behind = new List<(int PeerId, byte[] Data)>();
            Host.NetworkService.OnFullStateRequested += (peerId, tick) => served++;
            G1.Transport.DropIncoming = (peerId, data) =>
            {
                if (sent < 0 && !IsAnswer(data, data.Length))
                    return false;
                if (sent < 0)
                    sent = _frame - EventFrame;
                behind.Add((peerId, (byte[])data.Clone()));
                return true;
            };
            Run((f, p) =>
            {
                if (p == G1 && sent >= 0 && f == sent + link + 2)
                {
                    Assert.AreEqual("WaitingForFullState", ReconnectStateField.GetValue(G1.NetworkService).ToString(), "precondition: the accept has arrived");
                    Act(G1, Do.Retry);
                }
                if (p == G1 && sent >= 0 && f == sent + OnItsWay)
                {
                    G1.Transport.DropIncoming = null;
                    foreach (var (peerId, data) in behind)
                        HandleDataReceivedMethod.Invoke(G1.NetworkService, new object[] { peerId, data, data.Length });
                }
                return p == G1 && f == 1;
            }, 0, (0, G1, Do.Drop));

            Assert.AreEqual(1, served, "the states the host served");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // A link down for longer than the resync's retries last, and for less than a reconnect may take.
        [Test]
        public void AGuestBackAfterALongLinkLoss_GoesOnWithTheMatch([Values(1, 8)] int link, [Values(830, 1500)] int down)
        {
            Start(links: new[] { link, 1 });
            Assert.That(down * FrameMs, Is.InRange((new SimulationConfig().ResyncMaxRetries + 1) * 5000, new SessionConfig().ReconnectTimeoutMs), "precondition");
            bool gaveUp = false;
            G1.Engine.OnResyncFailed += () => gaveUp = true;
            for (int f = _frame + 1 - EventFrame; f <= down + FramesAfter; f++)
            {
                if (f == 0)
                    Act(G1, Do.Drop);
                if (f == 2 || f == 400 || f == down + 2 * link + 10)
                    Issue(G1);
                if (f >= down && (f - down) % 40 == 0 && !G1.Transport.IsConnected)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                Frame();
            }

            Assert.IsFalse(gaveUp, "the guest gave the resync up");
            Assert.AreEqual(0, G1.Engine.UnexpectedFullStateDropCount, "states the guest did not take");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 1);
        }

        // Once the reconnect has failed no state comes, and the engine gives the resync up as it does without a reconnect.
        [Test]
        public void AReconnectThatFails_LeavesTheEngineToGiveTheResyncUp()
        {
            Start();
            for (int i = 0; i < 40; i++)
                Frame();
            int gaveUp = 0, failed = 0;
            G1.Engine.OnResyncFailed += () => gaveUp++;
            G1.NetworkService.OnReconnectFailed += reason => failed++;
            Act(G1, Do.Drop);
            Frame();
            ReconnectStartTimeField.SetValue(G1.NetworkService, 0L);
            Frame();
            Assert.Greater(failed, 0, "precondition: the reconnect failed");

            int retries = new SimulationConfig().ResyncMaxRetries;
            for (int i = 0; i < (retries + 1) * 200; i++)
                G1.Engine.Update(0.025f);

            Assert.AreEqual(1, gaveUp);
        }

        // ── The hold ends without the state asked for ──

        // The guest gives the resync up before an answer arrives, and ignores the answers.
        [Test]
        public void ACommandIssuedBeforeAResyncGivenUp_RunsOnceOnEveryPeer([Values(-2, 1, 2, 4, 6)] int at)
        {
            Start(links: new[] { 4, 1 });
            bool gaveUp = false;
            G1.Engine.OnResyncFailed += () => gaveUp = true;
            Run((f, p) => p == G1 && f == at, 0, (0, G1, Do.Resync), (1, G1, Do.Retry), (2, G1, Do.Retry), (3, G1, Do.Retry));

            Assert.IsTrue(gaveUp, "precondition: the guest gave the resync up");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 0);
        }

        // A resync given up after its whole time: the guest's ticks stand hundreds behind the host's, past its rollback
        // window. The command waits for the reset the host answers the report with, whenever it was issued.
        [Test]
        public void ACommandHeldWhenTheResyncTimesOut_RunsOnceOnEveryPeer([Values(1, 8, 20)] int link, [Values(2, 400, 602)] int at)
        {
            Start(links: new[] { link, 1 });
            RunAResyncThatTimesOut(at, hostResets: true, out int back, out int released);

            Assert.Greater(_resets, 0, "precondition: the host reset the match");
            Assert.AreEqual(Math.Max(back, at), released, "the frame the guest sent the command in, against the one it was reset in or the command was issued in");
            AssertEachRanOnceOnEveryPeer(guestResyncs: 0);
        }

        // The host has reset the match a moment ago and does not again: the peers find that they disagree, and the command
        // goes out after the resync that follows, as soon as its state no longer lies far behind the host.
        [Test]
        public void ACommandHeldWhenTheResyncTimesOut_WithoutAReset_RunsOnceOnEveryPeer([Values(2, 602)] int at)
        {
            Start(links: new[] { 1, 1 });
            RunAResyncThatTimesOut(at, hostResets: false, out int back, out int released);

            Assert.AreEqual(0, _resets, "precondition: the host did not reset the match");
            Assert.AreEqual(1, _guestResyncs, $"precondition: one resync followed — {Outcome()}");
            Assert.That(released, Is.InRange(back, back + 2), "the frame the guest sent the command in, against the one it applied the state in");
            AssertEachRanOnceAndThePeersAgree();
        }

        // Here the guest hears where the host's stand-ins for it ended, far ahead of its own ticks, and the peers do not
        // disagree. The command goes out once as long as a request waits, 200 frames, has passed, and the guest catches up
        // with the host, tick by tick.
        [Test]
        public void ACommandHeldWhenTheResyncTimesOut_WithoutAResetOrADesync_RunsOnceOnEveryPeer([Values(8, 20)] int link, [Values(2, 602)] int at)
        {
            Start(links: new[] { link, 1 });
            RunAResyncThatTimesOut(at, hostResets: false, out _, out int released);
            for (int i = 0; i < 300; i++)
                Frame();

            Assert.AreEqual(0, _resets, "precondition: the host did not reset the match");
            Assert.That(released, Is.InRange(799, 801), "the frame the guest sent the command in");
            AssertEachRanOnceAndThePeersAgree();
            Assert.AreEqual(0, _desyncs, Outcome());
        }

        // With no reset and no state after it, the command goes out once as long as a request waits has passed.
        [Test]
        public void ACommandHeldWhenTheResyncTimesOut_GoesOutInTheEnd()
        {
            Start(links: new[] { 4, 1 });
            bool gaveUp = false;
            G1.Engine.OnResyncFailed += () => gaveUp = true;
            G1.Transport.DropIncoming = (peerId, data) => IsAnswer(data, data.Length);
            ReliableHoldMsField.SetValue(G1.Engine, 2400f);
            Act(G1, Do.Resync);
            Issue(G1);
            for (int i = 0; i < 4 && !gaveUp; i++)
            {
                Act(G1, Do.Retry);
                Frame();
            }
            Assert.IsTrue(gaveUp, "precondition: the guest gave the resync up");

            var update = new object[] { 0.025f };
            for (int i = 0; i < 200; i++)
                ReleaseHeldReliableMethod.Invoke(G1.Engine, update);
            Assert.AreEqual(1, Held(G1), "after 5,000 ms");
            ReleaseHeldReliableMethod.Invoke(G1.Engine, update);

            Assert.AreEqual(0, Held(G1), "after one more update");
        }

        // g1 asks for a full state whose answers do not reach it, and gives it up when the last request times out. `back` is
        // the frame it was reset or applied a state in after that, `released` the one it held its command no more after.
        void RunAResyncThatTimesOut(int issueAt, bool hostResets, out int back, out int released)
        {
            int gaveUp = -1, brought = -1;
            released = -1;
            G1.Engine.OnResyncFailed += () => gaveUp = _frame - EventFrame;
            G1.Engine.OnMatchReset += reason => brought = _frame - EventFrame;
            G1.Engine.OnResyncCompleted += tick => brought = _frame - EventFrame;
            G1.Transport.DropIncoming = (peerId, data) => gaveUp < 0 && IsAnswer(data, data.Length);
            for (int f = _frame + 1 - EventFrame; f <= 600 + 2 * FramesAfter; f++)
            {
                if (f == 0)
                    Act(G1, Do.Resync);
                if (f == issueAt)
                    Issue(G1);
                if (!hostResets)
                    LastCorrectiveResetMsField.SetValue(Host.Engine, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                Frame();
                if (f >= issueAt && released < 0 && Held(G1) == 0)
                    released = f;
            }
            back = brought;
            Assert.That(gaveUp, Is.InRange(598, 600), "precondition: the frame the guest gave the resync up in");
        }

        // A corrective reset ends the resync the guest awaits.
        [Test]
        public void ACommandIssuedBeforeACorrectiveReset_RunsOnceOnEveryPeer([Values(4, 8)] int link, [Values(1, 3)] int at)
        {
            Start(links: new[] { link, 1 });
            Run((f, p) => p == G1 && f == at, 0, (0, G1, Do.Resync), (link + 4, Host, Do.Reset));

            Assert.Greater(_resets, 0, "precondition: the reset went out");
            foreach (var p in _all)
            {
                Assert.AreEqual(_issued, RunOn(p.Simulation.Participants), $"the commands p{p.LocalPlayerId} ran — {Outcome()}");
                Assert.AreEqual(0, Held(p), Outcome());
            }
        }

        // The host drops the requests it holds when it resets, so the second answer does not come. The guest cannot tell it
        // from the answer to a request the host takes after the reset, and holds the command for 2,500 ms, 100 frames, after
        // the state it applied.
        [Test]
        public void ACorrectiveResetWhileASecondAnswerIsAwaited_LeavesTheHoldToRunOut([Values(4, 8)] int link)
        {
            Start(links: new[] { link, 1 });
            int applied = -1, reset = -1, released = -1;
            G1.Engine.OnResyncCompleted += t => applied = _frame - EventFrame;
            G1.Engine.OnMatchReset += r => reset = _frame - EventFrame;
            int resetAt = 2 * link + 6;
            Run((f, p) =>
            {
                if (reset >= 0 && released < 0 && Held(G1) == 0)
                    released = f - 1;
                return p == G1 && f == resetAt - 2;
            }, 0, (0, G1, Do.Resync), (1, G1, Do.Retry), (resetAt, Host, Do.Reset));

            Assert.Greater(reset, resetAt, "precondition: the reset reached the guest");
            Assert.Less(applied, reset, "precondition: the guest had applied the first answer");
            Assert.That(released - applied, Is.InRange(99, 101), "the frames the guest held the command for after the state it applied");
            AssertEachRanOnceAndThePeersAgree();
        }

        // The link is lost again while the guest holds a command: it holds it on, with one issued since.
        [Test]
        public void TheLinkLostAgainWhileACommandIsHeld_EachRunsOnceOnEveryPeer([Values(4, 8)] int link, [Values(1, 3)] int again)
        {
            Start(links: new[] { link, 1 });
            int second = 2 + 2 * link + again;
            Run((f, p) => p == G1 && (f == 1 || f == second + 1), 0, (0, G1, Do.Drop), (second, G1, Do.Drop));

            AssertEachRanOnceOnEveryPeer(guestResyncs: _guestResyncs);
        }

        // ── An app restarted to reconnect ──

        // It numbers its reliable commands on from the host's sequence number, whatever the app before it sent, also while
        // it still catches up.
        [Test]
        public void ACommandOfAnAppRestartedToReconnect_RunsOnceOnEveryPeer([Values(0, 1, 3)] int sentBefore, [Values(1, 10, 60)] int at)
        {
            Start(extraDelay: false, links: new[] { 0 });
            for (int i = 0; i < sentBefore; i++)
            {
                Issue(G1);
                for (int f = 0; f < 15; f++)
                    Frame();
            }
            LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
            _h.DisconnectPeer(G1);
            for (int f = 0; f < 20; f++)
                Frame();
            var restarted = _h.ColdReconnectGuest(G1, new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            _all[1] = restarted;
            Wire(restarted, 0);
            for (int f = 1; f <= 300; f++)
            {
                if (f == at)
                    Issue(restarted);
                Frame();
            }

            Assert.AreEqual(sentBefore + 1, _issued.Count);
            AssertEachRanOnceOnEveryPeer(guestResyncs: 0);
        }

        // An engine that stops while it holds commands gives them back to the pool, and its next session starts without them.
        [Test]
        public void StoppedWhileACommandIsHeld_TheGuestGivesItBackToThePool()
        {
            Start(links: new[] { 8, 1 });
            for (int i = 0; i < 40; i++)
                Frame();
            Act(G1, Do.Resync);
            Issue(G1);
            Issue(G1);
            Assert.AreEqual(2, Held(G1), "precondition: the guest holds both");
            var held = ((List<ICommand>)HeldReliableField.GetValue(G1.Engine)).ToList();

            G1.Engine.Stop();

            Assert.AreEqual(0, Held(G1));
            var pooled = new List<ICommand>();
            for (int i = 0; i < 64; i++)
                pooled.Add(NewReliable());
            foreach (var command in held)
                Assert.IsTrue(pooled.Any(c => ReferenceEquals(c, command)), "a held command is back in the pool");
        }

        // ── The host's sequence number ──

        // The answer to a resync and to a reconnect carries the newest sequence number the host has taken of the guest it
        // goes to; one to a guest that has sent none, a late joiner's and a corrective reset's carry none.
        [Test]
        public void TheAnswerToAGuest_CarriesTheNewestSequenceTheHostHasTakenOfIt()
        {
            Start(extraDelay: false, links: new[] { 0 });
            Issue(G2);
            for (int i = 0; i < 2; i++)
            {
                Issue(G1);
                for (int f = 0; f < 15; f++)
                    Frame();
            }
            var toG1 = RecordStatesFor(G1);
            var toG2 = RecordStatesFor(G2);
            Act(G1, Do.Resync);
            Act(G2, Do.Resync);
            for (int f = 0; f < 100; f++)
                Frame();
            Act(G1, Do.Drop);
            Frame();
            LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
            for (int f = 0; f < 100; f++)
                Frame();
            Act(Host, Do.Reset);
            for (int f = 0; f < 20; f++)
                Frame();
            var late = _h.AddLateJoinGuest();
            var toLate = RecordStatesFor(late);
            for (int f = 0; f < 200 && toLate.Count == 0; f++)
                Frame();

            Assert.AreEqual(new[] { 1, 1, -1 }, toG1.Select(s => s.NewestReliableSequence).ToArray(), "a resync, a reconnect and a reset");
            Assert.AreEqual(FullStateKind.CorrectiveReset, toG1[2].KindEnum, "precondition: the third is the reset");
            Assert.AreEqual(new[] { 0, -1 }, toG2.Select(s => s.NewestReliableSequence).ToArray(), "a resync and a reset");
            Assert.AreEqual(-1, toLate[0].NewestReliableSequence, "a late joiner's");
        }

        // ── The host's side ──

        static ICommand At(TestPeer g, ICommand cmd, int tick)
        {
            ((CommandBase)cmd).PlayerId = g.LocalPlayerId;
            ((CommandBase)cmd).Tick = tick;
            return cmd;
        }

        static CommandMessage Message(TestPeer g, ICommand cmd, int tick)
        {
            At(g, cmd, tick);
            var data = new byte[cmd.GetSerializedSize()];
            var writer = new SpanWriter(data);
            cmd.Serialize(ref writer);
            return new CommandMessage { Tick = tick, PlayerId = g.LocalPlayerId, SenderTick = tick, CommandData = data, CommandDataLength = writer.Position };
        }

        void FromGuest(TestPeer g, ICommand cmd, int tick)
            => HandleCommandMessageMethod.Invoke(Host.NetworkService, new object[] { Message(g, cmd, tick), g.Transport.LocalPeerId });

        static ICommand Reliable(int sequence)
        {
            var c = CommandPool.Get<InboundProbeReliableCommand>();
            c.SequenceNumber = sequence;
            return c;
        }

        static ICommand Pressed(int seq)
        {
            var c = CommandPool.Get<ColdReconnectACommand>();
            c.Seq = seq;
            return c;
        }

        static bool HoldsReliable(TestPeer p, int playerId)
            => ((Dictionary<int, List<ICommand>>)SystemCommandsField.GetValue(Buffer(p))).Values.Any(l => l.Any(c => c.PlayerId == playerId && c is IReliableCommand));

        List<FullStateResponseMessage> RecordStatesFor(TestPeer g)
        {
            var states = new List<FullStateResponseMessage>();
            g.Transport.OnDataReceived += (peerId, data, length) =>
            {
                // A serializer per message: a serializer hands back one cached instance per message type.
                if (new MessageSerializer().Deserialize(data, length) is FullStateResponseMessage message)
                    states.Add(message);
            };
            return states;
        }

        // A reliable command for a tick the host has verified leaves a rollback to run; a state asked for in the same frame
        // is served with it run.
        [Test]
        public void ARollbackPendingBeforeTheVerifiedEnd_RunsBeforeTheStateIsServed()
        {
            Start(extraDelay: false, links: new[] { 8, 8 });
            for (int i = 0; i < 40; i++)
                Frame();
            var states = RecordStatesFor(G1);
            int verified = Host.Engine.LastVerifiedTick;
            Assert.That(Host.Engine.CurrentTick - verified, Is.InRange(2, 20), "precondition: the host serves the end of its verified ticks");
            _issued.Add(TestSimulation.ReliableCommandParticipant(G2.LocalPlayerId, 0));
            ForgetTheNewestCommandTicks();
            FromGuest(G2, Reliable(0), verified - 2);
            Assert.IsTrue(HoldsReliable(Host, G2.LocalPlayerId), "precondition: the host took the command");
            HandleFullStateRequestMethod.Invoke(Host.NetworkService, new object[] { G1.Transport.LocalPeerId, new FullStateRequestMessage { RequestTick = verified } });
            Assert.AreEqual(verified + 1, Host.Engine.LastServedFullStateTick, "precondition: served the end of the verified ticks");
            for (int i = 0; i < 10; i++)
                Frame();

            Assert.AreEqual(1, states.Count, "precondition: one state");
            var served = new TestSimulation { UseDeterministicHash = true, TrackParticipants = true };
            served.RestoreFromFullState(states[0].StateData);
            Assert.AreEqual(_issued, RunOn(served.Participants), "the reliable commands in the state served");
        }

        // A rollback to the verified end or later leaves the state served there as it is, and stays pending.
        [Test]
        public void ARollbackPendingAtTheVerifiedEnd_DoesNotRunBeforeTheStateIsServed()
        {
            Start(extraDelay: false, links: new[] { 8, 8 });
            for (int i = 0; i < 40; i++)
                Frame();
            int verified = Host.Engine.LastVerifiedTick;
            int rollbacks = 0;
            Host.Engine.OnRollbackExecuted += (from, to) => rollbacks++;
            ForgetTheNewestCommandTicks();
            FromGuest(G2, Reliable(0), verified + 1);
            Assert.IsTrue(HoldsReliable(Host, G2.LocalPlayerId), "precondition: the host took the command");
            HandleFullStateRequestMethod.Invoke(Host.NetworkService, new object[] { G1.Transport.LocalPeerId, new FullStateRequestMessage { RequestTick = verified } });

            Assert.AreEqual(verified + 1, Host.Engine.LastServedFullStateTick, "precondition: served the end of the verified ticks");
            Assert.AreEqual(0, rollbacks, "rollbacks run before the state was served");
        }

        // Until the guest's CatchupComplete arrives, the host takes its commands from the served tick on only: one for an
        // earlier tick was sent before the guest took the state.
        [Test]
        public void ASlotCommandBelowTheServedTick_IsNotTaken_UntilTheGuestGoesOn([Values(Do.Resync, Do.Drop)] Do servedFor)
        {
            StartWithEmptySlots(out int served, servedFor);
            Assert.IsTrue(Host.Engine.HoldsUnsealedEmpty(served - 1, G1.LocalPlayerId), "precondition: an empty command below the served tick");
            Assert.IsTrue(Host.Engine.HoldsUnsealedEmpty(served, G1.LocalPlayerId), "precondition: an empty command at the served tick");
            var relayed = RecordCommandsFor(G2, G1.LocalPlayerId);
            int lowest = int.MaxValue;
            Host.Engine.OnRollbackExecuted += (from, to) => lowest = Math.Min(lowest, to);

            FromGuest(G1, Pressed(1), served - 1);
            Assert.AreEqual(Host.Engine.CurrentTick, ((int[])LastCommandHeardTickField.GetValue(Host.NetworkService))[G1.LocalPlayerId], "the host still hears from the guest");
            FromGuest(G1, Pressed(2), served);
            Frame();
            Frame();

            Assert.IsInstanceOf<EmptyCommand>(Buffer(Host).GetCommand(served - 1, G1.LocalPlayerId), "the command below the served tick is not taken");
            Assert.IsInstanceOf<ColdReconnectACommand>(Buffer(Host).GetCommand(served, G1.LocalPlayerId), "the command at the served tick is taken");
            Assert.AreEqual(new[] { served }, relayed.ToArray(), "the ticks relayed to the other guest");
            Assert.GreaterOrEqual(lowest, served, "the lowest tick the host rolled back to");
        }

        [Test]
        public void ASlotCommandBelowTheServedTick_IsTaken_OnceTheGuestsCatchupCompleteIsIn()
        {
            StartWithEmptySlots(out int served);
            HandleCatchupCompleteMethod.Invoke(Host.NetworkService, new object[] { new CatchupCompleteMessage { PlayerId = G1.LocalPlayerId, FirstOwnTick = served }, G1.Transport.LocalPeerId });
            Assert.IsTrue(Host.Engine.HoldsUnsealedEmpty(served - 1, G1.LocalPlayerId), "precondition: an empty command below the served tick");

            FromGuest(G1, Pressed(1), served - 1);

            Assert.IsInstanceOf<ColdReconnectACommand>(Buffer(Host).GetCommand(served - 1, G1.LocalPlayerId));
        }

        // The served tick is each guest's own: a state served to another guest later does not move it.
        [Test]
        public void ASlotCommandPastAGuestsServedTick_IsTaken_ThoughAnotherWasServedLater()
        {
            StartWithEmptySlots(out int served);
            for (int i = 0; i < 4; i++)
                Frame(G1);
            HandleFullStateRequestMethod.Invoke(Host.NetworkService, new object[] { G2.Transport.LocalPeerId, new FullStateRequestMessage { RequestTick = G2.Engine.CurrentTick } });
            int later = Host.Engine.LastServedFullStateTick;
            Assert.Greater(later, served + 1, "precondition: the other guest was served a later tick");
            Assert.IsTrue(Host.Engine.HoldsUnsealedEmpty(served + 1, G1.LocalPlayerId), "precondition: an empty command between the two");

            FromGuest(G1, Pressed(1), served + 1);

            Assert.IsInstanceOf<ColdReconnectACommand>(Buffer(Host).GetCommand(served + 1, G1.LocalPlayerId));
        }

        // g1 presses nothing, so the host holds empty commands of it, and has been served a state its CatchupComplete has
        // not come for yet.
        void StartWithEmptySlots(out int served, Do servedFor = Do.Resync)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            _all = _h.AllPeers.ToList();
            for (int i = 0; i < 80; i++)
                Frame();
            if (servedFor == Do.Drop)
            {
                Host.Transport.DropIncoming = (peerId, data) => new MessageSerializer().Deserialize(data, data.Length) is CatchupCompleteMessage;
                Act(G1, Do.Drop);
                Frame();
                LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                for (int i = 0; i < 20 && Host.Engine.LastServedFullStateTick < 0; i++)
                    Frame();
                served = Host.Engine.LastServedFullStateTick;
                Assert.Greater(served, 0, "precondition: the host answered the reconnect");
                return;
            }
            G1.Transport.LinkLatencyFrames = 30;
            for (int i = 0; i < 3; i++)
                Frame();
            HandleFullStateRequestMethod.Invoke(Host.NetworkService, new object[] { G1.Transport.LocalPeerId, new FullStateRequestMessage { RequestTick = G1.Engine.CurrentTick } });
            served = Host.Engine.LastServedFullStateTick;
        }

        static int CommandType(CommandMessage message) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(message.CommandDataSpan);

        static List<int> RecordCommandsFor(TestPeer g, int playerId)
        {
            var ticks = new List<int>();
            g.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is CommandMessage message && message.PlayerId == playerId
                    && CommandType(message) == new ColdReconnectACommand().CommandTypeId)
                    ticks.Add(message.Tick);
            };
            return ticks;
        }

        // The host can no longer roll back to a reliable command more than MaxRollbackTicks behind it: it runs the command at
        // the tick its own next one would go to, and the other guest gets it for that tick. One MaxRollbackTicks behind it
        // runs where it was sent for.
        [Test]
        public void AReliableCommandPastTheRollbackWindow_RunsAtALaterTick()
        {
            Start(extraDelay: false, links: new[] { 1, 0 });
            for (int i = 0; i < 80; i++)
                Frame();
            int window = new SimulationConfig().MaxRollbackTicks;
            int g1 = G1.LocalPlayerId;
            var relays = new List<int>();
            G2.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (new MessageSerializer().Deserialize(data, length) is CommandMessage message && message.PlayerId == g1
                    && CommandType(message) == new InboundProbeReliableCommand().CommandTypeId)
                    relays.Add(message.Tick);
            };
            ForgetTheNewestCommandTicks();
            int edge = Host.Engine.CurrentTick - window;

            FromGuest(G1, Reliable(0), edge);
            G2.Transport.PollEvents();

            Assert.AreEqual(0, Host.NetworkService.MovedReliableCount);
            Assert.AreEqual(new[] { edge }, relays.ToArray(), "the ticks relayed to the other guest");
            Frame();
            Assert.AreEqual(new[] { TestSimulation.ReliableCommandParticipant(g1, 0) }, RunOn(Host.Simulation.Participants).ToArray(), "what the host ran");

            ForgetTheNewestCommandTicks();
            int later = Host.Engine.NextOwnSystemCommandTick;
            FromGuest(G1, Reliable(1), Host.Engine.CurrentTick - window - 1);
            G2.Transport.PollEvents();

            Assert.AreEqual(1, Host.NetworkService.MovedReliableCount);
            Assert.AreEqual(1, Host.Engine.NewestReliableSequenceOf(g1), "the newest sequence number the host has taken");
            Assert.AreEqual(new[] { edge, later }, relays.ToArray(), "the ticks relayed to the other guest");
            Assert.AreEqual(1, Buffer(Host).CountSystemCommands(later, g1), "the host holds it at the later tick");
            Assert.IsTrue(G1.Transport.IsConnected, "the guest stays connected");
        }

        // What the host does with a reliable command below the highest tick it has had from the guest, with a slot command
        // below the served tick, and with a batch command its buffer holds allocates nothing.
        [Test]
        public void TheChecks_AllocateNothing()
        {
            const int Calls = 256;
            StartWithEmptySlots(out int served);
            int past = Host.Engine.CurrentTick - new SimulationConfig().MaxRollbackTicks - 1;
            Assert.Greater(past, 0, "precondition: a tick past the window");
            var reliable = Message(G1, Reliable(0), past);
            var slot = Message(G1, Pressed(1), served - 1);
            var handle = (Action<CommandMessage, int>)HandleCommandMessageMethod.CreateDelegate(typeof(Action<CommandMessage, int>), Host.NetworkService);
            int peerId = G1.Transport.LocalPeerId;
            var buffer = new InputBuffer();
            for (int i = 0; i < 8; i++)
                buffer.AddCommandChecked(At(G1, Reliable(i), 100 + i));
            var again = At(G1, Reliable(3), 103);
            handle(reliable, peerId);
            handle(slot, peerId);

            int dropped = Host.NetworkService.DroppedPastReliableCount;
            long bytes = AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < Calls; i++)
                {
                    handle(reliable, peerId);
                    handle(slot, peerId);
                    buffer.AddCommandChecked(again, confirmed: true);
                }
            });

            Assert.GreaterOrEqual(Host.NetworkService.DroppedPastReliableCount - dropped, Calls, "precondition: the host dropped the reliable command");
            Assert.IsTrue(Host.Engine.HoldsUnsealedEmpty(served - 1, G1.LocalPlayerId), "precondition: the host did not take the slot command");
            Assert.AreEqual(1, buffer.GetCommandList(103).Count, "precondition: the buffer dropped the second one");
            Assert.AreEqual(0, bytes, "bytes");
        }

        void ForgetTheNewestCommandTicks()
            => ((System.Collections.IDictionary)typeof(KlothoNetworkService).GetField("_maxCommandTickByPeer", Priv).GetValue(Host.NetworkService)).Clear();

        // The host runs a command that reaches it past its window at a later tick. A guest that asks for a full state before it
        // hears of that tick runs it once too.
        [Test]
        public void ACommandHeldUpPastTheRollbackWindow_RunsAfterTheNextResync([Values(1, 4)] int link)
        {
            const int HeldUp = 57;
            Start(extraDelay: false, links: new[] { link, 1 });
            CommandMessage heldUp = null;
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                if (heldUp != null || !(new MessageSerializer().Deserialize(data, data.Length) is CommandMessage message)
                    || message.PlayerId != G1.LocalPlayerId || CommandType(message) != new InboundProbeReliableCommand().CommandTypeId)
                    return false;
                heldUp = message;
                return true;
            };
            Run((f, p) =>
            {
                if (p == G1 && f == HeldUp)
                    HandleCommandMessageMethod.Invoke(Host.NetworkService, new object[] { heldUp, G1.Transport.LocalPeerId });
                return p == G1 && f == 0;
            }, 0, (HeldUp, G1, Do.Resync));

            Assert.AreEqual(1, _guestResyncs, $"precondition: one resync — {Outcome()}");
            AssertEachRanOnceAndThePeersAgree();
        }
    }
}
