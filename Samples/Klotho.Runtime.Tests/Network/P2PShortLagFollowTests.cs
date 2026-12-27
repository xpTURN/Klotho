using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest a few ticks behind the host — its loop stood still a moment, it joined or restarted into a
    /// running match, it took a full state, or its clock runs slow — follows the host until it is level with it, whatever
    /// the other guests' links are and whether or not inputs are pressed. It reads its lag from the ticks the host sends and
    /// its own link, so it does so once it has measured its round trip to the host; until then a short lag opens no window.
    /// It slows down only for a lead over the host, so the throttle does not pull it back while it follows. It does not end
    /// ahead of the host when its link changes, the host stands still, or its own loop does while it follows.
    /// </summary>
    [TestFixture]
    public class P2PShortLagFollowTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const float TickSeconds = 0.025f;
        // The match runs this many frames before the event, in which every guest measures its round trip.
        const int FramesBefore = 160;
        const int FramesAfter = 800;
        // The frames at the end the lag, the lead and the late rollbacks are read in.
        const int LateFrames = 200;
        // A late joiner or a restarted app stands still this many frames before its first one.
        const int LoadFrames = 20;
        // The frames g1's link is down before its transport tries again.
        const int DownFrames = 20;
        // The lag the window opens at, and the most that may stay.
        const int LeastLag = 3;
        const int MostEndLag = 2;
        // The frames after a stall of at most six in which the guest makes it up, and after a longer one.
        const int MostFramesToFollow = 70;
        const int MostFramesToFollowLonger = 110;
        const float SlowClock = 0.999f;
        // The most a pressing guest may run ahead of the host once its link or a loop changed.
        const int MostEndLead = 2;

        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo HostRttSmootherField = typeof(KlothoNetworkService).GetField("_hostRttSmoother", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo BaselineExtraDelayField = typeof(KlothoEngine).GetField("_baselineExtraDelay", Priv);
        static readonly FieldInfo FollowWindowOpenField = typeof(KlothoEngine).GetField("_followWindowOpen", Priv);
        static readonly FieldInfo FollowWindowElapsedField = typeof(KlothoEngine).GetField("_followWindowElapsedMs", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly MethodInfo SampleAdvantageFrameMethod = typeof(KlothoEngine).GetMethod("SampleAdvantageFrame", Priv);
        static readonly MethodInfo OpenFollowWindowWhenFarBehindMethod = typeof(KlothoEngine).GetMethod("OpenFollowWindowWhenFarBehind", Priv);
        static readonly MethodInfo CloseFollowWindowMethod = typeof(KlothoEngine).GetMethod("CloseFollowWindow", Priv);
        static readonly MethodInfo ReceiveMessageMethod = typeof(TestTransport).GetMethod("ReceiveMessage", Priv);

        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        int _framesATick;
        int _frame;
        int _seqBase;
        TestPeer _slowClock;
        // The peer whose loop stood still and gets the time back in its next frame, and how much.
        TestPeer _stoodStill;
        float _timeBack;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { LastTransportReconnectField, LastResyncResponseTimeField, HostRttSmootherField, LastCorrectiveResetMsField,
                         LastResyncFailureReportMsField, BaselineExtraDelayField, FollowWindowOpenField, FollowWindowElapsedField })
                Assert.IsNotNull(field, "a reflected field is missing");
            foreach (var method in new[] { RequestResyncMethod, SampleAdvantageFrameMethod, OpenFollowWindowWhenFarBehindMethod, CloseFollowWindowMethod, ReceiveMessageMethod })
                Assert.IsNotNull(method, "a reflected method is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            _slowClock = null;
            _stoodStill = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        sealed class Run
        {
            public string Form;
            public int LagAfterEvent, MostLag = int.MinValue, LeastLag = int.MaxValue, MostAhead = int.MinValue;
            public int LaterMostLag = int.MinValue, LaterLeastLag = int.MaxValue;
            public int LateRollbacks, Desyncs, MostOpens, TicksInAFrameMost, LastFrameBehind;
            public bool KnowsItsRoundTrip;
            // The longest the guest's smoothed round trip read its link, against the link then; whether its window was open.
            public int ReadTooLong = int.MinValue;
            public bool InTheWindow;
            public int Swing => LaterMostLag - LaterLeastLag;
            public override string ToString() =>
                $"[{Form}] lag after the event {LagAfterEvent}, at the end {LeastLag} to {MostLag}, most ahead of the host {MostAhead}, " +
                $"in the later half {LaterLeastLag} to {LaterMostLag}, behind until frame {LastFrameBehind}, late rollbacks {LateRollbacks}, " +
                $"desyncs {Desyncs}, most window opens of a guest {MostOpens}, ticks in a frame {TicksInAFrameMost}, " +
                $"knows its round trip {KnowsItsRoundTrip}, reads its link too long by {ReadTooLong}, in the window {InTheWindow}";
        }

        // Every guest's commands reach the others through the host. `framesATick` frames to a tick interval of time.
        void Start(int peers, int framesATick = 1)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(new LogCapture());
            // A DEBUG build runs a long frame whole, as a Release build does.
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, TickDriftWarnMultiplier = 0 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 10 });
            _h.AgeGuestPingClocks = true;
            _h.CreateHost(5);
            for (int i = 1; i < peers; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
            {
                peer.Simulation.UseDeterministicHash = true;
                peer.Transport.ForwardGuestBroadcasts = false;
            }
            _h.StartPlaying();
            _framesATick = framesATick;
            _frame = 0;
            _seqBase = 0;
            for (int i = 0; i < 20; i++)
                Frame();
        }

        // A tick interval of time: `framesATick` frames. A peer in `still` runs nothing, as a peer whose loop stops, and does
        // not get the time back. The guest on the slow clock measures a thousandth less.
        void Frame(ICollection<TestPeer> still = null)
        {
            _frame++;
            float step = TickSeconds / _framesATick;
            for (int i = 0; i < _framesATick; i++)
            {
                _h.AgeGuestPings(step);
                TestTransport.AdvanceFrame();
                var running = _h.AllPeers.Where(p => still == null || !still.Contains(p)).ToList();
                foreach (var peer in running)
                {
                    if (!_h.IsCatchingUp(peer))
                        peer.NetworkService.Update();
                }
                foreach (var peer in running)
                {
                    if (peer.Phase == SessionPhase.Playing)
                        peer.Engine.Update((peer == _slowClock ? step * SlowClock : step) + TimeBack(peer));
                }
            }
            AgeTheHostsWallClockCooldowns();
        }

        float TimeBack(TestPeer peer)
        {
            if (peer != _stoodStill)
                return 0f;
            _stoodStill = null;
            return _timeBack;
        }

        // `peer` stands still `frames` frames and gets the time back in its next one.
        void StandStill(TestPeer peer, int frames)
        {
            for (int i = 0; i < frames; i++)
                Frame(new[] { peer });
            _stoodStill = peer;
            _timeBack = frames * TickSeconds;
        }

        void AgeTheHostsWallClockCooldowns()
        {
            const long tickMs = 25;
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= tickMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(Host.Engine);
                if (stamp > 0)
                    field.SetValue(Host.Engine, stamp - tickMs);
            }
        }

        // Each pre-tick: A and B in turn ("alt"), the same for 60 frames in every 120 ("burst"), or nothing ("none").
        void SendInputs(TestPeer peer, string inputs)
        {
            if (inputs == "none")
                return;
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                if (inputs == "burst" && _frame / 60 % 2 == 1)
                    return;
                CommandBase command;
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

        void Watch(TestPeer peer, Run run, Func<bool> late)
        {
            peer.Engine.OnDesyncDetected += (local, remote) => run.Desyncs++;
            peer.Engine.OnResyncCompleted += tick => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnMatchReset += reason => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnRollbackExecuted += (from, to) => { if (late()) run.LateRollbacks++; };
        }

        static bool IsAPong(int from, byte[] data) => data.Length > 0 && data[0] == (byte)NetworkMessageType.Pong;

        // g1 on a link of `link` frames, every other guest on one of `othersLink`, and every peer's extra delay the longer
        // round trip. After the event `ev` — g1's loop stands still `stall` frames ("stall"), or every guest's ("stallAll"); a
        // guest joins ("join"); g1's app restarts ("restart"); g1 takes a resync ("resync") or reconnects within the session
        // ("reconnect"), held up `stall` frames before its first frame with the state; or nothing ("none") — the match runs
        // `after` frames, and the lag read is the guest's of the event. With `linkReadOff` every guest reads its link that many
        // ticks too long; with `jitter` g1's link takes up to that many frames more, changing every frame.
        Run RunAnEvent(string ev, int peers, int link, int othersLink, string inputs, int stall = 0, int framesATick = 1,
            int after = FramesAfter, int? linkReadOff = null, int jitter = 0, bool slowClock = false, bool pings = true)
        {
            Start(peers, framesATick);
            var run = new Run { Form = $"{ev} peers {peers} link {link} others' link {othersLink} {inputs} stall {stall} frames a tick {framesATick}" };
            var guest = _h.Guests[0];
            foreach (var other in _h.Guests)
                other.Transport.LinkLatencyFrames = (other == guest ? link : othersLink) * framesATick;
            int extraDelay = Math.Min(2 * Math.Max(link, othersLink) + 2, 25);
            bool late = false;
            foreach (var peer in _h.AllPeers)
            {
                BaselineExtraDelayField.SetValue(peer.Engine, extraDelay);
                SendInputs(peer, inputs);
                Watch(peer, run, () => late);
            }
            if (linkReadOff != null || !pings)
            {
                foreach (var other in _h.Guests)
                {
                    other.Transport.DropIncoming = IsAPong;
                    HostRttSmootherField.SetValue(other.NetworkService,
                        linkReadOff is int off ? RoundTripReadAs((other == guest ? link : othersLink) + 1 + off) : null);
                }
            }
            for (int i = 0; i < FramesBefore; i++)
                Frame();

            int stillFor = stall;
            ICollection<TestPeer> still = null;
            if (ev == "stall" || ev == "stallAll")
                still = ev == "stall" ? new[] { guest } : _h.Guests.ToArray();
            else if (ev == "join" || ev == "restart")
            {
                var transport = new TestTransport();
                if (ev == "join")
                    guest = _h.ConnectLateJoinGuest(transport, insideConnectionCallback: false, deterministicHash: true);
                else
                {
                    guest.Transport.Disconnect();
                    for (int i = 0; i < DownFrames; i++)
                        Frame(new[] { guest });
                    guest = _h.ColdReconnectGuest(guest, transport, insideConnectionCallback: false, deterministicHash: true);
                }
                transport.ForwardGuestBroadcasts = false;
                transport.LinkLatencyFrames = link * framesATick;
                BaselineExtraDelayField.SetValue(guest.Engine, extraDelay);
                SendInputs(guest, inputs);
                Watch(guest, run, () => late);
                still = new[] { guest };
                stillFor = LoadFrames;
            }
            else if (ev == "resync" || ev == "reconnect")
            {
                bool applied = false;
                guest.Engine.OnResyncCompleted += tick => applied = true;
                if (ev == "resync")
                    RequestResyncMethod.Invoke(guest.Engine, null);
                else
                {
                    guest.NetworkService.OnReconnected += () => BaselineExtraDelayField.SetValue(guest.Engine, extraDelay);
                    guest.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(guest.NetworkService, long.MaxValue / 4);
                    for (int i = 0; i < DownFrames; i++)
                        Frame();
                    LastTransportReconnectField.SetValue(guest.NetworkService, 0L);
                }
                for (int i = 0; i < 200 && !applied; i++)
                    Frame();
                Assert.IsTrue(applied, $"precondition: the guest applied the state {run}");
                still = new[] { guest };
            }
            for (int i = 0; i < stillFor; i++)
                Frame(still);
            for (int i = 0; i < 200 && (_h.IsCatchingUp(guest) || guest.Phase != SessionPhase.Playing); i++)
                Frame();
            Assert.IsFalse(_h.IsCatchingUp(guest) || guest.Phase != SessionPhase.Playing, $"precondition: the guest is in the match {run}");
            run.LagAfterEvent = Host.Engine.CurrentTick - guest.Engine.CurrentTick;

            if (slowClock)
                _slowClock = guest;
            var random = new Random(7);
            var guests = _h.Guests.ToList();
            var elapsed = Enumerable.Repeat(float.MaxValue, guests.Count).ToArray();
            var opens = new int[guests.Count];
            for (int frame = 1; frame <= after; frame++)
            {
                late = frame > after - LateFrames;
                // A frame shorter at most, so the messages of the link keep their order.
                if (jitter > 0)
                    guest.Transport.LinkLatencyFrames = Math.Max(link + random.Next(0, jitter + 1), guest.Transport.LinkLatencyFrames - 1);
                int before = guest.Engine.CurrentTick;
                Frame();
                run.TicksInAFrameMost = Math.Max(run.TicksInAFrameMost, guest.Engine.CurrentTick - before);
                int lag = Host.Engine.CurrentTick - guest.Engine.CurrentTick;
                run.MostAhead = Math.Max(run.MostAhead, -lag);
                if (lag > MostEndLag)
                    run.LastFrameBehind = frame;
                if (frame > after / 2)
                {
                    run.LaterMostLag = Math.Max(run.LaterMostLag, lag);
                    run.LaterLeastLag = Math.Min(run.LaterLeastLag, lag);
                }
                if (late)
                {
                    run.MostLag = Math.Max(run.MostLag, lag);
                    run.LeastLag = Math.Min(run.LeastLag, lag);
                }
                // A window that opens starts its time over, also one that closed and opened again in one frame.
                for (int i = 0; i < guests.Count; i++)
                {
                    bool open = (bool)FollowWindowOpenField.GetValue(guests[i].Engine);
                    float time = open ? (float)FollowWindowElapsedField.GetValue(guests[i].Engine) : float.MaxValue;
                    if (open && time < elapsed[i])
                        opens[i]++;
                    elapsed[i] = time;
                }
            }
            run.MostOpens = opens.Max();
            run.KnowsItsRoundTrip = guest.NetworkService.TryGetHostRoundTripMs(out _);
            return run;
        }

        static int SmoothedLinkOf(TestPeer guest)
        {
            var smoother = (PlayerRttSmoother)HostRttSmootherField.GetValue(guest.NetworkService);
            return smoother != null && smoother.TryGetSmoothedRtt(out int ms) ? ms / 50 + 1 : 0;
        }

        // g1 on a link of `link` frames, the other guests on one of a frame, and every peer's extra delay the longest round
        // trip. After `phase` frames more — a guest's ping goes out every 40 — the change `ev`: g1's link goes to `linkAfter`
        // ("faster"); it is `linkAfter` for `stop` frames and comes back ("slow"); the host stands still `stop` frames and gets
        // the time back ("hostStop"); or g1 reconnects within the session over a link of `linkAfter` with the first
        // `answersLost` answers to its pings lost ("reconnect"). Or a guest joins on `link` and, `phase` frames after its
        // window opens, stands still `stop` frames and gets the time back ("stopInWindow") or its link goes to `linkAfter`
        // ("fasterInWindow"). Or g1's link takes up to `jitter` frames more, changing every frame, and g1 stands still `stop`
        // frames ("stallOnJitter"). A link gets faster a frame each frame, so its messages keep their order.
        Run RunAChange(string ev, int peers, int link, int linkAfter, string inputs, int stop = 0, int phase = 0, int answersLost = 0,
            int jitter = 0)
        {
            Start(peers);
            var run = new Run { Form = $"{ev} peers {peers} link {link} after {linkAfter} {inputs} stop {stop} phase {phase} answers lost {answersLost}" };
            var guest = _h.Guests[0];
            foreach (var other in _h.Guests)
                other.Transport.LinkLatencyFrames = other == guest ? link : 1;
            int extraDelay = Math.Min(2 * Math.Max(link, linkAfter) + 2, 25);
            bool late = false;
            void Set(TestPeer peer)
            {
                BaselineExtraDelayField.SetValue(peer.Engine, extraDelay);
                SendInputs(peer, inputs);
                Watch(peer, run, () => late);
            }
            foreach (var peer in _h.AllPeers)
                Set(peer);
            var random = new Random(8);
            void Shake() => guest.Transport.LinkLatencyFrames = Math.Max(link + random.Next(0, jitter + 1), guest.Transport.LinkLatencyFrames - 1);
            bool inTheWindow = ev == "stopInWindow" || ev == "stallInWindow" || ev == "fasterInWindow";
            for (int i = 0; i < 200 + (inTheWindow ? 0 : phase); i++)
                Frame();
            if (inTheWindow)
            {
                guest = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                guest.Transport.ForwardGuestBroadcasts = false;
                guest.Transport.LinkLatencyFrames = link;
                Set(guest);
                for (int i = 0; i < LoadFrames; i++)
                    Frame(new[] { guest });
                for (int i = 0; i < 400 && !(bool)FollowWindowOpenField.GetValue(guest.Engine); i++)
                    Frame();
                Assert.IsTrue((bool)FollowWindowOpenField.GetValue(guest.Engine), $"precondition: the guest's window opened {run}");
                for (int i = 0; i < phase; i++)
                    Frame();
                run.InTheWindow = (bool)FollowWindowOpenField.GetValue(guest.Engine);
            }
            if (ev == "stallOnJitter")
            {
                for (int i = 0; i < 240 + stop; i++)
                {
                    Shake();
                    Frame(i < 240 ? null : new[] { guest });
                }
            }
            run.LagAfterEvent = Host.Engine.CurrentTick - guest.Engine.CurrentTick;
            run.ReadTooLong = SmoothedLinkOf(guest) - linkAfter;
            int target = linkAfter;
            if (ev == "slow")
            {
                guest.Transport.LinkLatencyFrames = linkAfter;
                for (int i = 0; i < stop; i++)
                    Frame();
                target = link;
            }
            else if (ev == "hostStop" || ev == "stopInWindow")
            {
                StandStill(ev == "hostStop" ? Host : guest, stop);
                target = link;
            }
            else if (ev == "stallInWindow")
            {
                for (int i = 0; i < stop; i++)
                    Frame(new[] { guest });
                for (int i = 0; i < 300 && Host.Engine.CurrentTick - guest.Engine.CurrentTick > MostEndLag; i++)
                {
                    Frame();
                    run.LastFrameBehind = i;
                }
                target = link;
            }
            else if (ev == "reconnect")
            {
                bool applied = false;
                guest.Engine.OnResyncCompleted += tick => applied = true;
                guest.NetworkService.OnReconnected += () => BaselineExtraDelayField.SetValue(guest.Engine, extraDelay);
                guest.Transport.Disconnect();
                LastTransportReconnectField.SetValue(guest.NetworkService, long.MaxValue / 4);
                for (int i = 0; i < DownFrames; i++)
                    Frame();
                guest.Transport.LinkLatencyFrames = linkAfter;
                int toLose = answersLost;
                guest.Transport.DropIncoming = (from, data) => toLose > 0 && IsAPong(from, data) && toLose-- > 0;
                LastTransportReconnectField.SetValue(guest.NetworkService, 0L);
                for (int i = 0; i < 200 && !applied; i++)
                    Frame();
                Assert.IsTrue(applied, $"precondition: the guest applied the state {run}");
            }

            for (int frame = 1; frame <= FramesAfter; frame++)
            {
                late = frame > FramesAfter - LateFrames;
                if (jitter > 0)
                    Shake();
                else if (guest.Transport.LinkLatencyFrames != target)
                    guest.Transport.LinkLatencyFrames += Math.Sign(target - guest.Transport.LinkLatencyFrames);
                int before = guest.Engine.CurrentTick;
                Frame();
                run.TicksInAFrameMost = Math.Max(run.TicksInAFrameMost, guest.Engine.CurrentTick - before);
                if (ev != "reconnect" && guest.Transport.LinkLatencyFrames == target)
                    run.ReadTooLong = Math.Max(run.ReadTooLong, SmoothedLinkOf(guest) - target);
                int lag = Host.Engine.CurrentTick - guest.Engine.CurrentTick;
                run.MostAhead = Math.Max(run.MostAhead, -lag);
                if (late)
                {
                    run.MostLag = Math.Max(run.MostLag, lag);
                    run.LeastLag = Math.Min(run.LeastLag, lag);
                }
            }
            run.KnowsItsRoundTrip = guest.NetworkService.TryGetHostRoundTripMs(out _);
            return run;
        }

        static void AssertNotAhead(Run run)
        {
            Assert.IsTrue(run.KnowsItsRoundTrip, $"precondition: the guest knows its round trip to the host {run}");
            Assert.LessOrEqual(-run.LeastLag, MostEndLead, $"the guest ahead of the host at the end {run}");
            Assert.LessOrEqual(run.MostLag, MostEndLag, $"the guest behind the host at the end {run}");
        }

        // Samples of a round trip a guest reads as a link of `ticks` ticks: half of it, rounded down, and one more.
        static PlayerRttSmoother RoundTripReadAs(int ticks)
        {
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < PlayerRttSmoother.MIN_SAMPLES; i++)
                smoother.OnSample((ticks - 1) * 50);
            return smoother;
        }

        static void AssertFollowed(Run run)
        {
            Assert.IsTrue(run.KnowsItsRoundTrip, $"precondition: the guest knows its round trip to the host {run}");
            Assert.GreaterOrEqual(run.LagAfterEvent, LeastLag, $"precondition: the guest behind the host after the event {run}");
            Assert.LessOrEqual(run.MostLag, MostEndLag, $"the guest behind the host at the end {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // Peers, g1's link, the other guests' link.
        static readonly (int Peers, int Link, int OthersLink)[] Shapes =
        {
            (2, 1, 1), (2, 12, 1), (3, 4, 8), (3, 12, 1), (4, 8, 1), (4, 1, 8), (4, 12, 8),
        };

        static IEnumerable<TestCaseData> Stalls()
        {
            foreach (var (peers, link, others) in Shapes)
                foreach (string inputs in new[] { "alt", "burst", "none" })
                    foreach (int stall in new[] { 3, 6, 10, 19 })
                        yield return new TestCaseData(peers, link, others, inputs, stall);
        }

        // T1 — a guest whose loop stood still a few ticks makes them up within a few seconds, a tick more a frame at the most:
        // pressing, resting, or both in turn. While the peers press it does not run past the host, and no peer rolls back at
        // the end.
        [TestCaseSource(nameof(Stalls))]
        public void AShortStall_IsMadeUp(int peers, int link, int othersLink, string inputs, int stall)
        {
            var run = RunAnEvent("stall", peers, link, othersLink, inputs, stall);
            AssertFollowed(run);
            Assert.LessOrEqual(run.LastFrameBehind, stall <= 6 ? MostFramesToFollow : MostFramesToFollowLonger, $"the last frame the guest was behind the host in {run}");
            Assert.LessOrEqual(run.TicksInAFrameMost, 2, $"ticks the guest ran in a frame {run}");
            if (inputs != "alt")
                return;
            Assert.LessOrEqual(run.MostAhead, 0, $"the guest ahead of the host {run}");
            Assert.AreEqual(0, run.LateRollbacks, $"rollbacks in the last frames {run}");
        }

        static IEnumerable<TestCaseData> EventsOf(string[] events, int[] stalls)
        {
            foreach (string ev in events)
                foreach (var (peers, link, others) in Shapes)
                    foreach (string inputs in new[] { "alt", "burst" })
                        foreach (int stall in stalls)
                            yield return new TestCaseData(ev, peers, link, others, inputs, stall);
        }

        static IEnumerable<TestCaseData> Joins() => EventsOf(new[] { "join", "restart" }, new[] { 0 });

        // T2 — a guest that joins a running match, or whose app restarts into it, ends its catch-up a link behind the host and
        // makes that up.
        [TestCaseSource(nameof(Joins))]
        public void AGuestThatJoinsARunningMatch_DoesNotStayBehind(string ev, int peers, int link, int othersLink, string inputs, int stall)
            => AssertFollowed(RunAnEvent(ev, peers, link, othersLink, inputs, stall));

        static IEnumerable<TestCaseData> FullStates() => EventsOf(new[] { "resync", "reconnect" }, new[] { 10 });

        // T3 — a guest that takes a full state in the match ends level with the host, also with the other guests on longer
        // links than its own.
        [TestCaseSource(nameof(FullStates))]
        public void AGuestThatTakesAFullState_DoesNotStayBehind(string ev, int peers, int link, int othersLink, string inputs, int stall)
            => AssertFollowed(RunAnEvent(ev, peers, link, othersLink, inputs, stall));

        static IEnumerable<TestCaseData> StallsOfEveryGuest()
        {
            foreach (var (peers, link, others) in Shapes.Where(s => s.Peers > 2))
                foreach (string inputs in new[] { "alt", "burst" })
                    foreach (int stall in new[] { 6, 19 })
                        yield return new TestCaseData(peers, link, others, inputs, stall);
        }

        // T4 — guests that stood still together are level with one another and behind the host: they make it up.
        [TestCaseSource(nameof(StallsOfEveryGuest))]
        public void AStallOfEveryGuest_IsMadeUp(int peers, int link, int othersLink, string inputs, int stall)
            => AssertFollowed(RunAnEvent("stallAll", peers, link, othersLink, inputs, stall));

        static readonly int[] PingPhases = { 0, 5, 10, 15, 20, 25, 30, 35 };

        // T12 — a pressing guest whose link gets faster stays level with the host, whenever its pings go out: its round trip's
        // median still reads the slower link for two pings or three.
        [Test]
        public void ALinkThatGetsFaster_LeavesTheGuestLevel([Values(2, 4)] int peers, [Values(5, 12, 20)] int link,
            [ValueSource(nameof(PingPhases))] int phase)
        {
            var run = RunAChange("faster", peers, link, link == 5 ? 1 : 2, "alt", phase: phase);
            Assert.GreaterOrEqual(run.ReadTooLong, LeastLag, $"precondition: the smoothed round trip read the slower link {run}");
            AssertNotAhead(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // T12 — so does one whose link was slow a few seconds and came back.
        [Test]
        public void ALinkSlowForAWhile_LeavesTheGuestLevel([Values(2, 3)] int peers, [Values(6, 10)] int slowLink,
            [Values(130, 170)] int frames, [Values(0, 13, 26, 39)] int phase)
        {
            var run = RunAChange("slow", peers, 2, slowLink, "alt", stop: frames, phase: phase);
            Assert.GreaterOrEqual(run.ReadTooLong, LeastLag, $"precondition: the smoothed round trip read the slower link {run}");
            AssertNotAhead(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        static IEnumerable<TestCaseData> HostStops()
        {
            foreach (int peers in new[] { 2, 3, 4 })
                foreach (string inputs in new[] { "alt", "burst" })
                {
                    // One answer held up, and three or more: the newest sample alone reads the first long, the median the others.
                    yield return new TestCaseData(peers, 2, 20, inputs, 19);
                    foreach (int phase in new[] { 0, 19 })
                    {
                        yield return new TestCaseData(peers, 2, 100, inputs, phase);
                        yield return new TestCaseData(peers, 2, 140, inputs, phase);
                        yield return new TestCaseData(peers, 8, 140, inputs, phase);
                    }
                }
        }

        // T13 — a host that stood still answers its guests' pings late, and their round trips read long: a guest does not end
        // ahead of it. A stop past the rollback window may take a resync; only the lead and the lag are asserted.
        [TestCaseSource(nameof(HostStops))]
        public void AHostThatStoodStill_LeavesNoGuestAhead(int peers, int link, int stop, string inputs, int phase)
            => AssertNotAhead(RunAChange("hostStop", peers, link, link, inputs, stop: stop, phase: phase));

        // T14 — a guest that reconnects over a faster link measures it anew, also with the answers to its first pings lost.
        [Test]
        public void AReconnectOverAFasterLink_LeavesTheGuestLevel([Values(2, 3, 4)] int peers, [Values(8, 12)] int link,
            [Values("alt", "burst")] string inputs, [Values(0, 2)] int answersLost, [Values(0, 17)] int phase)
        {
            var run = RunAChange("reconnect", peers, link, link == 8 ? 1 : 2, inputs, phase: phase, answersLost: answersLost);
            Assert.GreaterOrEqual(run.ReadTooLong, LeastLag, $"precondition: the guest's round trip was the slower link's {run}");
            AssertNotAhead(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // T15 — a guest whose loop stands still while it follows, and takes the time back in one frame, does not make up what
        // that frame ran.
        [Test]
        public void AStopWhileTheGuestFollows_LeavesItLevel([Values(2, 3, 4)] int peers, [Values(2, 6)] int link,
            [Values("alt", "burst")] string inputs, [Values(30, 40)] int stop, [Values(1, 8)] int phase)
        {
            var run = RunAChange("stopInWindow", peers, link, link, inputs, stop: stop, phase: phase);
            Assert.IsTrue(run.InTheWindow, $"precondition: the guest's window open when it stood still {run}");
            Assert.GreaterOrEqual(run.TicksInAFrameMost, stop, $"precondition: the guest ran the time in one frame {run}");
            AssertNotAhead(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // One whose loop stands still while it follows, and loses the time, makes it up in the window it is in: the lag it
        // reads next goes past what is left of the first one's by more than its link.
        [Test]
        public void AStallWhileTheGuestFollows_IsMadeUpInTheSameWindow([Values(2, 3, 4)] int peers, [Values(2, 6)] int link,
            [Values(30, 40)] int stall, [Values(8, 20)] int phase)
        {
            var run = RunAChange("stallInWindow", peers, link, link, "alt", stop: stall, phase: phase);
            Assert.IsTrue(run.InTheWindow, $"precondition: the guest's window open when it stood still {run}");
            Assert.LessOrEqual(run.LastFrameBehind, MostFramesToFollowLonger, $"the last frame the guest was behind the host in {run}");
            AssertNotAhead(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // T16 — nor does a link that gets faster while the guest follows leave it ahead: until the next ping it reads the
        // slower one, and a window takes no more ticks than the lag it read first unless a later one is longer by more than
        // the link.
        [Test]
        public void ALinkThatGetsFasterWhileTheGuestFollows_LeavesItLevel([Values(5, 8, 12)] int link,
            [Values(0, 4, 8, 12, 16, 20, 24, 28, 32, 36)] int phase)
        {
            var run = RunAChange("fasterInWindow", 2, link, link == 5 ? 1 : 2, "alt", phase: phase);
            Assert.GreaterOrEqual(run.ReadTooLong, LeastLag, $"precondition: the smoothed round trip read the slower link {run}");
            AssertNotAhead(run);
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // T17 — on a link that changes every frame, which reads short by its shorter samples, a stall is still made up to within
        // the lag the window opens at.
        [Test]
        public void AStallOnAnUnsteadyLink_IsMadeUp([Values(2, 3)] int peers, [Values(2, 8)] int link, [Values(4, 8)] int jitter,
            [Values("alt", "burst")] string inputs, [Values(4, 10)] int stall)
        {
            var run = RunAChange("stallOnJitter", peers, link, link, inputs, stop: stall, jitter: jitter);
            Assert.IsTrue(run.KnowsItsRoundTrip, $"precondition: the guest knows its round trip to the host {run}");
            Assert.GreaterOrEqual(run.LagAfterEvent, LeastLag, $"precondition: the guest behind the host after the stall {run}");
            Assert.LessOrEqual(run.MostLag, LeastLag, $"the guest behind the host at the end {run}");
            Assert.LessOrEqual(-run.LeastLag, MostEndLead, $"the guest ahead of the host at the end {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        static IEnumerable<TestCaseData> Undisturbed()
        {
            foreach (var (peers, link, others) in Shapes)
                foreach (string inputs in new[] { "alt", "burst", "none" })
                    foreach (int jitter in new[] { 0, 4 })
                        yield return new TestCaseData(peers, link, others, inputs, jitter);
        }

        // T5 · T6 — with nothing to make up the window does not open over and over, and a guest that presses and rests in turn
        // does not swing around the host, on a steady link and on one that changes every frame.
        [TestCaseSource(nameof(Undisturbed))]
        public void WithNothingToMakeUp_TheGuestStaysLevel(int peers, int link, int othersLink, string inputs, int jitter)
        {
            var run = RunAnEvent("none", peers, link, othersLink, inputs, after: 3000, jitter: jitter);
            Assert.IsTrue(run.KnowsItsRoundTrip, $"precondition: the guest knows its round trip to the host {run}");
            Assert.LessOrEqual(run.MostOpens, 3, $"times a guest's window opened {run}");
            Assert.LessOrEqual(run.Swing, 3, $"the guest's swing around the host {run}");
            Assert.LessOrEqual(run.MostLag, MostEndLag, $"the guest behind the host at the end {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }

        // T7 — a guest that has not measured its round trip does not open the window for a short lag.
        [TestCase(2, 1)] [TestCase(3, 4)] [TestCase(4, 8)]
        public void AGuestWithNoRoundTrip_OpensNoWindowForAShortLag(int peers, int link)
        {
            var run = RunAnEvent("stall", peers, link, 1, "alt", stall: 10, pings: false);
            Assert.IsFalse(run.KnowsItsRoundTrip, $"precondition: the guest has no round trip to the host {run}");
            Assert.GreaterOrEqual(run.LagAfterEvent, LeastLag, $"precondition: the guest behind the host after the event {run}");
            Assert.AreEqual(0, run.MostOpens, $"times a guest's window opened {run}");
        }

        // T7 — nor does it take its own commands, held up on the way to the host, for a lag of its own and run past the host.
        [Test]
        public void AGuestWithNoRoundTrip_DoesNotReadItsHeldCommandsAsItsLag([Values(30, 44)] int heldFrames)
        {
            Start(2);
            var guest = _h.Guests[0];
            guest.Transport.DropIncoming = IsAPong;
            HostRttSmootherField.SetValue(guest.NetworkService, null);
            foreach (var peer in _h.AllPeers)
                SendInputs(peer, "alt");
            for (int i = 0; i < 60; i++)
                Frame();
            bool holding = true;
            var held = new List<(int, byte[])>();
            Host.Transport.DropIncoming = (from, data) =>
            {
                if (holding)
                    held.Add((from, data));
                return holding;
            };
            int framesOpen = 0, mostAhead = int.MinValue;
            for (int i = 0; i < 200; i++)
            {
                if (i == heldFrames)
                {
                    holding = false;
                    foreach (var (from, data) in held)
                        ReceiveMessageMethod.Invoke(Host.Transport, new object[] { from, data });
                }
                Frame();
                if ((bool)FollowWindowOpenField.GetValue(guest.Engine))
                    framesOpen++;
                mostAhead = Math.Max(mostAhead, guest.Engine.CurrentTick - Host.Engine.CurrentTick);
            }
            Assert.IsFalse(guest.NetworkService.TryGetHostRoundTripMs(out _), "precondition: the guest has no round trip to the host");
            Assert.AreEqual(0, framesOpen, "frames the guest's window was open");
            Assert.LessOrEqual(mostAhead, 0, "ticks the guest ran ahead of the host at the most");
        }

        static IEnumerable<TestCaseData> MisreadLinks()
        {
            foreach (var (peers, link, others) in Shapes)
                foreach (int off in new[] { -2, -1, 1, 2, 3 })
                    foreach (string inputs in new[] { "alt", "burst" })
                    {
                        if (Math.Min(link, others) + 1 + off >= 1)
                            yield return new TestCaseData(peers, link, others, inputs, off);
                    }
        }

        // T8 — a link read a few ticks too long leaves the guest that much ahead at the most and one read too short that much
        // behind, with no rollbacks at the end while the peers press.
        [TestCaseSource(nameof(MisreadLinks))]
        public void ALinkReadWrong_LeavesTheGuestNoFurtherOff(int peers, int link, int othersLink, string inputs, int off)
        {
            var run = RunAnEvent("stall", peers, link, othersLink, inputs, stall: 10, linkReadOff: off);
            Assert.IsTrue(run.KnowsItsRoundTrip, $"precondition: the guest has a round trip to the host {run}");
            Assert.LessOrEqual(run.MostLag, off < 0 ? 4 : MostEndLag, $"the guest behind the host at the end {run}");
            Assert.LessOrEqual(-run.LeastLag, 4, $"the guest ahead of the host at the end {run}");
            if (inputs == "alt")
                Assert.AreEqual(0, run.LateRollbacks, $"rollbacks in the last frames {run}");
        }

        // T9 — with five frames to a tick interval the guest follows as with one.
        [Test]
        public void AShortStall_IsMadeUp_WithSeveralFramesATick([Values(6, 19)] int stall, [Values("alt", "none")] string inputs,
            [Values(3, 4)] int peers)
        {
            var run = RunAnEvent("stall", peers, 4, 8, inputs, stall, framesATick: 5);
            AssertFollowed(run);
        }

        // T9 — reading the lag every tick and opening the window for it allocate nothing.
        [Test]
        public void ReadingTheLag_AllocatesNothing()
        {
            RunAnEvent("stall", 4, 4, 8, "alt", stall: 0, after: LateFrames);
            var engine = _h.Guests[0].Engine;
            var sample = (Action)Delegate.CreateDelegate(typeof(Action), engine, SampleAdvantageFrameMethod);
            var open = (Action)Delegate.CreateDelegate(typeof(Action), engine, OpenFollowWindowWhenFarBehindMethod);
            var close = (Action)Delegate.CreateDelegate(typeof(Action), engine, CloseFollowWindowMethod);
            for (int i = 0; i < 10; i++)
                Frame(new[] { _h.Guests[0] });
            _h.Guests[0].NetworkService.Update();
            var timeSync = (TimeSyncService)engine.TimeSyncService;
            timeSync.ResetAdvantageSamples();
            int samplesAtOpen = 0;
            void Read()
            {
                for (int i = 0; i < 400; i++)
                {
                    sample();
                    int samples = timeSync.SampleCount;
                    open();
                    // Opening the window clears the samples.
                    if (timeSync.SampleCount == 0)
                    {
                        samplesAtOpen = samples;
                        close();
                    }
                }
            }
            long bytes = AllocProbe.SmallestWindow(Read);
            Assert.AreEqual(TimeSyncService.FRAME_WINDOW_SIZE, samplesAtOpen, "precondition: the window opened on a full window of samples");
            Assert.AreEqual(0, bytes, "bytes allocated");
        }

        static IEnumerable<TestCaseData> SlowClocks()
        {
            foreach (var (peers, link, others) in Shapes)
                foreach (string inputs in new[] { "alt", "none" })
                    yield return new TestCaseData(peers, link, others, inputs);
        }

        // T9 — the samples of the host's lead cover the last full window, the upper median is read of them where the mean is
        // lower, and they go with the other samples.
        [Test]
        public void TheHostsSamples_CoverAWindowAndAreClearedWithTheOthers()
        {
            var timeSync = new TimeSyncService();
            for (int clear = 0; clear < 2; clear++)
            {
                for (int i = 0; i < TimeSyncService.FRAME_WINDOW_SIZE; i++)
                    timeSync.AdvanceHostFrame(100f);
                for (int i = 0; i < TimeSyncService.FRAME_WINDOW_SIZE; i++)
                    timeSync.AdvanceHostFrame(i % 2 == 0 ? 2f : 4f);
                Assert.AreEqual(2 * TimeSyncService.FRAME_WINDOW_SIZE, timeSync.HostSampleCount, "samples kept after two windows");
                Assert.AreEqual(4f, timeSync.HostLead, "the lead read in the last window");
                if (clear == 0)
                    timeSync.ResetAdvantageSamples();
                else
                    timeSync.Reset();
                Assert.AreEqual(0, timeSync.HostSampleCount, "samples after the clear");
                Assert.AreEqual(0f, timeSync.HostLead, "the lead after the clear");
                timeSync.AdvanceHostFrame(5f);
                Assert.AreEqual(5f, timeSync.HostLead, "the lead of the first sample after the clear");
            }
        }

        // T10 — a guest whose clock runs a thousandth slow falls behind a tick every thousand frames: it is never further
        // behind than the lag the window opens at.
        [TestCaseSource(nameof(SlowClocks))]
        public void AGuestOnASlowClock_KeepsUpWithTheHost(int peers, int link, int othersLink, string inputs)
        {
            var run = RunAnEvent("none", peers, link, othersLink, inputs, after: 6000, slowClock: true);
            Assert.IsTrue(run.KnowsItsRoundTrip, $"precondition: the guest knows its round trip to the host {run}");
            Assert.LessOrEqual(run.LaterMostLag, LeastLag, $"the guest behind the host at the most {run}");
            Assert.LessOrEqual(run.Swing, 4, $"the guest's swing around the host {run}");
            Assert.AreEqual(0, run.Desyncs, $"desyncs {run}");
        }
    }
}
