using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer guest reads how far it is from the host from the host's ticks as they reach it, past the ones a
    /// channel that is held up leaves behind, and one that has run ahead of the host comes back while it presses inputs.
    /// </summary>
    [TestFixture]
    public class P2PLeadOverHostTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const float TickSeconds = 0.025f;
        const int FramesBefore = 200;
        const int Window = TimeSyncService.FRAME_WINDOW_SIZE;
        const int MostOff = 2;

        static readonly FieldInfo BaselineExtraDelayField = typeof(KlothoEngine).GetField("_baselineExtraDelay", Priv);
        static readonly FieldInfo RemoteTicksField = typeof(KlothoEngine).GetField("_remoteTicks", Priv);
        static readonly FieldInfo FrameStartTickField = typeof(KlothoEngine).GetField("_frameStartTick", Priv);
        static readonly MethodInfo SampleMethod = typeof(KlothoEngine).GetMethod("SampleAdvantageFrame", Priv);
        static readonly MethodInfo ReceiveMessageMethod = typeof(TestTransport).GetMethod("ReceiveMessage", Priv);
        static readonly FieldInfo FollowWindowOpenField = typeof(KlothoEngine).GetField("_followWindowOpen", Priv);
        static readonly FieldInfo SlowedField = typeof(KlothoEngine).GetField("_slowedForLead", Priv);
        static readonly FieldInfo HostRttSmootherField = typeof(KlothoNetworkService).GetField("_hostRttSmoother", Priv);
        static readonly MethodInfo ScaleMethod = typeof(KlothoEngine).GetMethod("ScaleForLeadOverHost", Priv);
        static readonly MethodInfo MayThrottleMethod = typeof(KlothoEngine).GetMethod("MayThrottle", Priv);
        static readonly FieldInfo PingSequenceField = typeof(KlothoNetworkService).GetField("_pingSequence", Priv);
        static readonly FieldInfo SentPingSequencesField = typeof(KlothoNetworkService).GetField("_sentPingSequences", Priv);
        static readonly FieldInfo SentPingTimesField = typeof(KlothoNetworkService).GetField("_sentPingTimes", Priv);
        static readonly FieldInfo AnsweredPingsField = typeof(KlothoNetworkService).GetField("_lastAnsweredPingSequences", Priv);

        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        int _frame, _framesATick, _seqBase;
        int _slowed;       // the frames g1 was slowed in
        float _hostRate;   // the host's clock against the frames
        readonly List<Action> _links = new List<Action>();

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            _links.Clear();
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // Starts a match with g1 on a link of `link` frames and the other guests on one of `others`, a tick over
        // `framesATick` frames, and runs it until g1 has its round trip to the host and is level with it. `inputs`: "alt"
        // presses every tick, "burst" for 60 frames of every 120, "none" never; "a/b" is a for the host and b for the guests.
        void Start(int peers, int link, int others, string inputs, int framesATick = 1, int window = 50)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(new LogCapture());
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, TickDriftWarnMultiplier = 0, MaxRollbackTicks = window });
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
            _frame = _seqBase = 0;
            _hostRate = 1f;
            foreach (var guest in _h.Guests)
                guest.Transport.LinkLatencyFrames = (guest == G1 ? link : others) * framesATick;
            foreach (var peer in _h.AllPeers)
                Wire(peer, peer == Host ? inputs.Split('/')[0] : inputs.Split('/').Last(), Math.Min(2 * Math.Max(link, others) + 2, 25));
            Frames(FramesBefore);
            Assert.IsTrue(G1.NetworkService.TryGetHostRoundTripMs(out _), "precondition: g1 has its round trip to the host");
            Assert.LessOrEqual(Math.Abs(Lead(G1)), MostOff, "precondition: g1 level with the host");
            _slowed = 0;
        }

        void Wire(TestPeer peer, string inputs, int extraDelay)
        {
            BaselineExtraDelayField.SetValue(peer.Engine, extraDelay);
            peer.Engine.OnResyncCompleted += tick => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnMatchReset += reason => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            int n = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                if (inputs == "none" || inputs == "burst" && _frame / 60 % 2 == 1)
                    return;
                CommandBase command;
                if (n % 2 == 0)
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = n;
                    command = a;
                }
                else
                {
                    var b = CommandPool.Get<ColdReconnectBCommand>();
                    b.Seq = n;
                    command = b;
                }
                n++;
                peer.Engine.InputCommand(command);
            };
        }

        // Runs `count` frames of a tick's time each, with the loop of `still` standing still.
        void Frames(int count, TestPeer still = null)
        {
            for (int i = 0; i < count; i++)
                Frame(still);
        }

        void Frame(TestPeer still = null)
        {
            _frame++;
            float step = TickSeconds / _framesATick;
            for (int i = 0; i < _framesATick; i++)
            {
                _h.AgeGuestPings(step);
                TestTransport.AdvanceFrame();
                foreach (var link in _links)
                    link();
                var running = _h.AllPeers.Where(p => p != still).ToList();
                foreach (var peer in running)
                    if (!_h.IsCatchingUp(peer))
                        peer.NetworkService.Update();
                foreach (var peer in running)
                    if (peer.Phase == SessionPhase.Playing)
                        peer.Engine.Update(peer == Host ? step * _hostRate : step);
                if (SlowedField != null && (bool)SlowedField.GetValue(G1.Engine))
                    _slowed++;
            }
        }

        int Lead(TestPeer guest) => guest.CurrentTick - Host.CurrentTick;

        // What `from` sends to `to` waits: a message of frame f is handed over at the frame `until(f)`, in order. Without
        // `pings`, the pings and pongs do not wait, as on a channel of their own.
        void Hold(TestPeer to, TestPeer from, Func<int, int> until, bool pings)
        {
            var queue = new Queue<(int at, int peer, byte[] data)>();
            int fromId = from.Transport.LocalPeerId;
            bool handing = false;
            to.Transport.DropIncoming = (peerId, data) =>
            {
                if (handing || peerId != fromId)
                    return false;
                if (!pings && (data[0] == (byte)NetworkMessageType.Ping || data[0] == (byte)NetworkMessageType.Pong))
                    return false;
                queue.Enqueue((until(_frame), peerId, (byte[])data.Clone()));
                return true;
            };
            _links.Add(() =>
            {
                handing = true;
                while (queue.Count > 0 && queue.Peek().at <= _frame)
                {
                    var (_, peer, data) = queue.Dequeue();
                    ReceiveMessageMethod.Invoke(to.Transport, new object[] { peer, data });
                }
                handing = false;
            });
        }

        void Read(TestPeer peer, float lead, int samples = 2 * Window)
        {
            var timeSync = (TimeSyncService)peer.Engine.TimeSyncService;
            for (int i = 0; i < samples; i++)
                timeSync.AdvanceHostFrame(lead);
        }

        // What a frame of a tick's 25 ms counts for on `peer`'s clock.
        float Scale(TestPeer peer) => (float)ScaleMethod.Invoke(peer.Engine, new object[] { 25f });

        int LinkTicks(TestPeer guest)
        {
            Assert.IsTrue(guest.NetworkService.TryGetHostRoundTripMs(out int roundTrip), "precondition: the round trip to the host");
            return roundTrip / 50 + 1;
        }

        // T1 — a guest ahead of a host whose loop stood still and got none of the time back comes back within 2 ticks of it
        // while it presses inputs: a tick every 20 frames, after the 80 it reads itself ahead for. It stays there for the
        // next 400 frames.
        [Test]
        public void AGuestAheadOfAHostThatLostTime_ComesBackWhilePressing(
            [Values(2, 3, 4)] int peers, [Values(2, 8)] int link, [Values("alt", "burst")] string inputs, [Values(6, 10, 19)] int stall,
            [Values(1, 4)] int framesATick)
        {
            Start(peers, link, 1, inputs, framesATick);
            Frames(stall, Host);
            Assert.GreaterOrEqual(Lead(G1), 3, "precondition: g1's ticks ahead of the host");
            Frames(2 * Window + 20 * stall + 20);
            Assert.LessOrEqual(Lead(G1), MostOff, "g1's ticks ahead of the host");
            int most = 0;
            for (int i = 0; i < 400; i++)
            {
                Frame();
                most = Math.Max(most, Math.Abs(Lead(G1)));
            }
            Assert.LessOrEqual(most, MostOff, "g1's ticks off the host afterwards");
        }

        // T2 — a guest of a host whose clock runs a thousandth or three slow is never more than 3 ticks ahead of it.
        [Test]
        public void AGuestOfAHostOnASlowClock_StaysWithinThreeTicks(
            [Values(2, 4)] int peers, [Values(2, 8)] int link, [Values("alt", "burst")] string inputs, [Values(0.999f, 0.997f)] float rate)
        {
            Start(peers, link, 1, inputs);
            _hostRate = rate;
            int most = 0;
            for (int i = 0; i < 6000; i++)
            {
                Frame();
                most = Math.Max(most, Lead(G1));
            }
            Assert.LessOrEqual(most, 3, "the most ticks g1 was ahead of the host");
            Assert.LessOrEqual(-Lead(G1), MostOff, "g1's ticks behind the host at the end");
        }

        // T3 — a guest whose messages alone were slow to reach the host runs ahead of it, and comes back within 400 frames
        // once they are as fast as the host's.
        [Test]
        public void AGuestWhoseMessagesWereSlowToReachTheHost_ComesBackOnceTheyAreNot(
            [Values(2, 4)] int peers, [Values(8, 12, 20)] int slower, [Values("alt", "burst")] string inputs)
        {
            Start(peers, 2, 1, inputs);
            int extra = slower;
            Hold(Host, G1, f => f + extra, pings: true);
            Frames(400);
            Assert.GreaterOrEqual(Lead(G1), 3, "precondition: g1's ticks ahead of the host");
            extra = 0;
            Frames(400);
            Assert.LessOrEqual(Lead(G1), MostOff, "g1's ticks ahead of the host");
        }

        // T4 — a guest level with the host is not slowed on a link that shakes by 4 frames or 8.
        [Test]
        public void AGuestLevelWithTheHost_IsNotSlowed_OnALinkThatShakes(
            [Values(2, 8)] int link, [Values(4, 8)] int shake, [Values("alt", "burst", "none")] string inputs)
        {
            Start(2, link, 1, inputs);
            var random = new Random(7);
            for (int i = 0; i < 3000; i++)
            {
                G1.Transport.LinkLatencyFrames = Math.Max(link + random.Next(0, shake + 1), G1.Transport.LinkLatencyFrames - 1);
                Frame();
            }
            Assert.AreEqual(0, _slowed, "the frames g1 was slowed in");
        }

        // T4 — nor as its link gets slower, before the round trip it reads has caught up with it.
        [Test]
        public void AGuestLevelWithTheHost_IsNotSlowed_AsItsLinkGetsSlower(
            [Values(2, 4)] int peers, [Values(5, 8, 12, 20)] int slower, [Values("alt", "none")] string inputs, [Values(0, 13, 26)] int when,
            [Values(1, 4)] int framesATick)
        {
            Start(peers, 2, 1, inputs, framesATick);
            Frames(when);
            for (int i = 0; i < 400; i++)
            {
                if (G1.Transport.LinkLatencyFrames < slower * framesATick)
                    G1.Transport.LinkLatencyFrames += framesATick;
                Frame();
            }
            Assert.AreEqual(0, _slowed, "the frames g1 was slowed in");
            Assert.LessOrEqual(Math.Abs(Lead(G1)), MostOff, "g1's ticks off the host");
        }

        // T4 — nor while no message of the host's reaches it.
        [Test]
        public void AGuestThatHearsNothing_IsNotSlowed([Values(100, 180)] int cut, [Values("alt", "none")] string inputs)
        {
            Start(3, 2, 1, inputs);
            int back = _frame + cut;
            Hold(G1, Host, f => Math.Max(f, back), pings: true);
            Frames(cut - 1);
            Assert.AreEqual(0, _slowed, "the frames g1 was slowed in");
        }

        // T5 — a guest is slowed by a twentieth when every one of its last 80 samples of the host reads it 3 ticks ahead or
        // more; one that reads 2 is enough not to. It is not with the follow window open, with time sync off, with no live
        // remote peer or without its round trip to the host, and the host never is.
        [Test]
        public void OnlyAGuestThatReadsItsLeadInEverySample_IsSlowed()
        {
            Assert.IsNotNull(ScaleMethod, "ScaleForLeadOverHost is missing");
            Start(3, 2, 1, "alt");
            var timeSync = (TimeSyncService)G1.Engine.TimeSyncService;
            int link = LinkTicks(G1);
            timeSync.ResetAdvantageSamples();
            Read(G1, -20f, 2 * Window - 1);
            Assert.AreEqual(25f, Scale(G1), "one sample short");
            Read(G1, -20f, 1);
            Assert.AreEqual(23.75f, Scale(G1), 1e-4f, "with 80 samples");
            Read(G1, -3f - link, 1);
            Assert.AreEqual(23.75f, Scale(G1), 1e-4f, "with one sample 3 ahead");
            timeSync.ResetAdvantageSamples();
            Assert.AreEqual(25f, Scale(G1), "after a clear");
            Read(G1, -20f, 2 * Window - 1);
            Read(G1, -2f - link, 1);
            Assert.AreEqual(25f, Scale(G1), "with one sample 2 ahead");
            Read(G1, -20f);
            Assert.AreEqual(23.75f, Scale(G1), 1e-4f, "with 80 samples again");
            FollowWindowOpenField.SetValue(G1.Engine, true);
            Assert.AreEqual(25f, Scale(G1), "with the follow window open");
            FollowWindowOpenField.SetValue(G1.Engine, false);
            G1.Engine.DisableTimeSync();
            Assert.AreEqual(25f, Scale(G1), "with time sync off");
            G1.Engine.EnableTimeSync();
            Read(G1, -20f);
            Assert.AreEqual(25f, Scale(G1), "with no live remote peer");
            Frames(1);
            Read(G1, -20f);
            Assert.AreEqual(23.75f, Scale(G1), 1e-4f, "once the peers are heard");
            var smoother = HostRttSmootherField.GetValue(G1.NetworkService);
            HostRttSmootherField.SetValue(G1.NetworkService, null);
            Assert.AreEqual(25f, Scale(G1), "without a round trip to the host");
            HostRttSmootherField.SetValue(G1.NetworkService, smoother);
            Read(Host, -20f);
            Assert.AreEqual(25f, Scale(Host), "on the host");
        }

        // T5 — the link a lead is read with is the longer of the two round trips, the smoothed one and the newest.
        [Test]
        public void ALeadIsRead_WithTheLongerOfTheTwoRoundTrips([Values(100, 400)] int smoothed, [Values(100, 400)] int latest)
        {
            Assert.IsNotNull(ScaleMethod, "ScaleForLeadOverHost is missing");
            Start(3, 2, 1, "alt");
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < PlayerRttSmoother.BUFFER_SIZE; i++)
                smoother.OnSample(smoothed);
            smoother.OnSample(latest);
            HostRttSmootherField.SetValue(G1.NetworkService, smoother);
            int link = Math.Max(smoothed, latest) / 50 + 1;
            Read(G1, -2f - link);
            Assert.AreEqual(25f, Scale(G1), "2 ticks ahead");
            Read(G1, -3f - link);
            Assert.AreEqual(23.75f, Scale(G1), 1e-4f, "3 ticks ahead");
        }

        // T6 — a guest slowed from 3 ticks ahead on is slowed until it reads itself less than one ahead.
        [Test]
        public void ASlowedGuest_IsSlowedUntilItReadsItselfLessThanATickAhead()
        {
            Assert.IsNotNull(ScaleMethod, "ScaleForLeadOverHost is missing");
            Start(3, 2, 1, "alt");
            int link = LinkTicks(G1);
            var read = new List<string>();
            foreach (float ahead in new[] { 2f, 3f, 2f, 1f, 0f, 1f, 2f, 3f })
            {
                Read(G1, -ahead - link);
                read.Add($"{ahead}:{(Scale(G1) < 25f ? "slowed" : "not")}");
            }
            Assert.AreEqual("2:not 3:slowed 2:slowed 1:slowed 0:not 1:not 2:not 3:slowed", string.Join(" ", read));
        }

        // T7 — a slowed guest runs 95 ticks in 100 frames of a tick's time, while the clock the verified state is drawn at
        // runs with the frames.
        [Test]
        public void TheVerifiedClockOfASlowedGuest_RunsWithTheFrames()
        {
            Start(2, 2, 1, "alt");
            Frames(19, Host);
            Frames(2 * Window + 60);
            double before = VerifiedMs(G1);
            int tick = G1.CurrentTick;
            _slowed = 0;
            Frames(100);
            Assert.AreEqual(100, _slowed, "precondition: the frames g1 was slowed in");
            Assert.AreEqual(95, G1.CurrentTick - tick, "the ticks g1 ran in 100 frames");
            Assert.AreEqual(2500, VerifiedMs(G1) - before, 30, "the time the verified clock ran in 100 frames");
        }

        static double VerifiedMs(TestPeer peer)
        {
            var clock = peer.Engine.RenderClock;
            return clock.VerifiedBaseTick * 25.0 + clock.VerifiedTimeMs;
        }

        // T8 — the host's lead is read past up to half of the samples held up, and follows a lead that jumps before half of
        // them have it. Only the newest 40 count.
        [Test]
        public void TheHostsLead_IsReadPastTheSamplesAHeldUpChannelLeaves()
        {
            var timeSync = new TimeSyncService();
            for (int i = 0; i < Window; i++)
                timeSync.AdvanceHostFrame(i % 2 == 0 ? -10f : 5f);
            Assert.AreEqual(5f, timeSync.HostLead, "with half of the samples held up");
            timeSync.ResetAdvantageSamples();
            for (int i = 0; i < Window; i++)
                timeSync.AdvanceHostFrame(i < Window / 2 + 1 ? -10f : 5f);
            Assert.Less(timeSync.HostLead, 0f, "with more than half held up");
            timeSync.ResetAdvantageSamples();
            for (int i = 0; i < Window; i++)
                timeSync.AdvanceHostFrame(i < Window - 8 ? 0f : 20f);
            Assert.AreEqual(4f, timeSync.HostLead, 1e-4f, "8 samples after a jump");
            for (int i = 0; i < Window; i++)
                timeSync.AdvanceHostFrame(1f);
            Assert.AreEqual(1f, timeSync.HostLead, "a window of samples later");
        }

        // T9 — a guest that hears the host only in bursts, held up for 14, 18 or 24 frames of every 40 as by lost packets,
        // while its pings get through, makes up a stall of its loop.
        [Test]
        public void AGuestWhoseHostIsHeardInBursts_IsNotLeftBehind([Values(2, 3)] int peers, [Values(2, 4)] int link,
            [Values(14, 18, 24)] int held, [Values(6, 10)] int stall, [Values("alt", "none")] string inputs)
        {
            Start(peers, link, 1, inputs);
            int from = _frame, every = 40;
            Hold(G1, Host, f => (f - from) % every < held ? f - (f - from) % every + held : f, pings: false);
            Frames(120);
            Frames(stall, G1);
            Assert.GreaterOrEqual(-Lead(G1), 3, "precondition: g1's ticks behind the host");
            Frames(400);
            Assert.LessOrEqual(-Lead(G1), MostOff, "g1's ticks behind the host");
            Assert.LessOrEqual(Lead(G1), MostOff, "g1's ticks ahead of the host");
        }

        // T9 — the host's newest tick is sampled in the frames that start up to 4 ticks after it came, and in all the ticks of
        // such a frame.
        [Test]
        public void ASampleOfTheHost_IsTakenOnlyWhileItsTickIsNew()
        {
            Start(2, 2, 1, "alt");
            var timeSync = (TimeSyncService)G1.Engine.TimeSyncService;
            var ticks = (Dictionary<int, (int remoteTick, int remoteAdvantage, int receivedAtTick)>)RemoteTicksField.GetValue(G1.Engine);
            Assert.IsNotNull(FrameStartTickField, "_frameStartTick is missing");
            int before = G1.CurrentTick;
            Frames(1);
            Assert.Greater(G1.CurrentTick, before, "precondition: the frame ran a tick");
            Assert.AreEqual(before, FrameStartTickField.GetValue(G1.Engine), "the tick the frame started at");
            foreach (int run in new[] { 0, 10 })
            {
                var taken = new List<int>();
                for (int old = 0; old <= 8; old++)
                {
                    timeSync.ResetAdvantageSamples();
                    int start = G1.CurrentTick - run;
                    FrameStartTickField.SetValue(G1.Engine, start);
                    ticks[0] = (start, 0, start - old);
                    SampleMethod.Invoke(G1.Engine, null);
                    if (timeSync.HostSampleCount == 1)
                        taken.Add(old);
                    Assert.AreEqual(1, timeSync.SampleCount, "the samples of the exchanged advantage");
                }
                Assert.AreEqual("0 1 2 3 4", string.Join(" ", taken),
                    $"how many ticks before the frame the ticks sampled came, {run} ticks into it");
            }
        }

        // T10 — a guest whose link gets faster, a frame each frame down to 1, runs at most 2 ticks ahead of the host.
        [Test]
        public void AGuestWhoseLinkGetsFaster_DoesNotRunThreeTicksAhead(
            [Values(2, 4)] int peers, [Values(5, 8, 12, 20)] int slower, [Values(0, 8, 16, 24, 32)] int when)
        {
            Start(peers, slower, 1, "alt");
            Frames(when);
            int most = 0;
            for (int i = 0; i < 400; i++)
            {
                if (G1.Transport.LinkLatencyFrames > 1)
                    G1.Transport.LinkLatencyFrames--;
                Frame();
                most = Math.Max(most, Lead(G1));
            }
            Assert.LessOrEqual(most, MostOff, "the most ticks g1 was ahead of the host");
        }

        // T11 — reading the host's lead and slowing the guest allocate nothing.
        [Test]
        public void ReadingTheHostsLeadAndSlowing_AllocateNothing()
        {
            Assert.IsNotNull(ScaleMethod, "ScaleForLeadOverHost is missing");
            Start(4, 2, 1, "alt");
            var timeSync = (TimeSyncService)G1.Engine.TimeSyncService;
            var scale = (Func<float, float>)Delegate.CreateDelegate(typeof(Func<float, float>), G1.Engine, ScaleMethod);
            var throttle = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), G1.Engine, MayThrottleMethod);
            float last = 0f;
            bool may = false;
            long bytes = AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    timeSync.AdvanceHostFrame(-20f - i % 7);
                    last = scale(25f);
                    may = throttle();
                }
            });
            Assert.AreEqual(23.75f, last, 1e-4f, "precondition: what a frame of 25 ms counts for");
            Assert.IsTrue(may, "precondition: the throttle may slow g1");
            Assert.AreEqual(0, bytes, "bytes allocated");
        }

        // T12 — a guest whose inputs are idle follows a host that comes back from up to 80 ticks of standing still, without a
        // full state, whether the host gets that time back or not and wherever the guest's pings were.
        [Test]
        public void AGuestWithIdleInputs_FollowsAHostThatStoodStill_WithoutAFullState(
            [Values(2, 4)] int peers, [Values(1, 8)] int link, [Values(65, 80)] int stall, [Values(false, true)] bool givenBack,
            [Values(0, 16, 32)] int when)
        {
            StandStill(peers, link, stall, givenBack, when, 50);
        }

        // T12 — nor with another rollback window, when the host stands still a little longer than that.
        [Test]
        public void AGuestWithIdleInputs_FollowsAHostThatStoodStill_InAnyRollbackWindow(
            [Values(30, 100)] int window, [Values(1, 4)] int link, [Values(false, true)] bool givenBack, [Values(0, 16, 32)] int when)
        {
            StandStill(2, link, window == 30 ? 42 : 120, givenBack, when, window);
        }

        void StandStill(int peers, int link, int stall, bool givenBack, int when, int window)
        {
            Start(peers, link, 1, "alt/none", window: window);
            int fullStates = 0;
            G1.Engine.OnResyncCompleted += tick => fullStates++;
            Frames(when);
            Frames(stall, Host);
            if (givenBack)
                Host.Engine.Update(stall * TickSeconds);
            Frames(800);
            Assert.AreEqual(0, fullStates, "the full states g1 took");
            Assert.LessOrEqual(-Lead(G1), MostOff, "g1's ticks behind the host at the end");
        }

        // T13 — one whose host stood still for no more than half the rollback window, and got the time back, was not held
        // back meanwhile.
        [Test]
        public void AGuestWithIdleInputs_IsNotHeldBack_ByAHostThatStoodStillAMoment(
            [Values(2, 4)] int peers, [Values(1, 8)] int link, [Values(10, 24)] int stall, [Values(0, 8, 16, 24, 32)] int when)
        {
            Start(peers, link, 1, "alt/none");
            Frames(when);
            Frames(stall, Host);
            Host.Engine.Update(stall * TickSeconds);
            int most = 0;
            for (int i = 0; i < 100; i++)
            {
                Frame();
                most = Math.Max(most, -Lead(G1));
            }
            Assert.LessOrEqual(most, MostOff, "the most ticks g1 was behind the host");
        }

        // T14 — a guest that presses inputs runs a tick every frame while the host stands still.
        [Test]
        public void AGuestThatPresses_IsNotHeldBack_WhileTheHostStandsStill([Values(2, 4)] int peers, [Values(1, 8)] int link)
        {
            Start(peers, link, 1, "alt");
            int tick = G1.CurrentTick;
            Frames(48, Host);
            Assert.AreEqual(48, G1.CurrentTick - tick, "the ticks g1 ran in 48 frames");
        }

        // T15 — on a link that loses messages, each of them and all behind it handed over 18 frames later, a guest whose
        // inputs are idle stays near the host: the host's ticks that come at once then do not hold it back, nor do the frames
        // it hears nothing in.
        [Test]
        public void AGuestWithIdleInputs_OnALinkThatLosesMessages_StaysNearTheHost(
            [Values(2, 3)] int peers, [Values(1, 2, 3, 4, 5, 6)] int seed)
        {
            Start(peers, 4, 1, "alt/none");
            Hold(G1, Host, Lossy(3, 18, seed), pings: false);
            Hold(Host, G1, Lossy(3, 18, seed + 1000), pings: false);
            Frames(400);
            int behind = 0;
            for (int i = 0; i < 2000; i++)
            {
                Frame();
                if (-Lead(G1) >= 3)
                    behind++;
            }
            Assert.LessOrEqual(behind, 300, "the frames of 2,000 g1 was 3 ticks or more behind the host in");
        }

        // Loses a message in `percent` of 100, and again with every try, `again` frames apart.
        static Func<int, int> Lossy(int percent, int again, int seed)
        {
            var random = new Random(seed);
            return f =>
            {
                while (random.Next(100) < percent)
                    f += again;
                return f;
            };
        }

        // T16 — a guest ahead of a host that lost time comes back while its inputs are idle too, sooner than while it presses.
        [Test]
        public void AGuestWithIdleInputs_AheadOfAHostThatLostTime_ComesBack(
            [Values(2, 3)] int peers, [Values(1, 8)] int link, [Values(20, 40)] int stall)
        {
            Start(peers, link, 1, "alt/none");
            Frames(stall, Host);
            Assert.GreaterOrEqual(Lead(G1), 3, "precondition: g1's ticks ahead of the host");
            Frames(2 * Window + 10 * stall + 20);
            Assert.LessOrEqual(Math.Abs(Lead(G1)), MostOff, "g1's ticks off the host");
        }

        // T17 — the throttle may slow a guest when each of its newest 40 samples of the host reads it 3 ticks ahead or more,
        // with the link read from the longer round trip.
        [Test]
        public void TheThrottle_MaySlowAGuest_ThatReadsItsLeadInEverySampleOfAWindow()
        {
            Start(3, 2, 1, "alt");
            var timeSync = (TimeSyncService)G1.Engine.TimeSyncService;
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < PlayerRttSmoother.BUFFER_SIZE; i++)
                smoother.OnSample(100);
            smoother.OnSample(400);
            HostRttSmootherField.SetValue(G1.NetworkService, smoother);
            int link = 400 / 50 + 1;
            timeSync.ResetAdvantageSamples();
            Read(G1, -20f, Window - 1);
            Assert.IsFalse(MayThrottle(G1), "one sample short");
            Read(G1, -3f - link, 1);
            Assert.IsTrue(MayThrottle(G1), "with 40 samples, one of them 3 ahead");
            Read(G1, -2f - link, 1);
            Assert.IsFalse(MayThrottle(G1), "with one 2 ahead");
            Read(G1, -20f, Window - 1);
            Assert.IsFalse(MayThrottle(G1), "with that one the oldest of the newest 40");
            Read(G1, -20f, 1);
            Assert.IsTrue(MayThrottle(G1), "with 40 newer ones");
            Read(G1, 0f);
            Read(G1, -20f, Window);
            Assert.IsTrue(MayThrottle(G1), "with 40 ahead and 40 level before them");
        }

        // T18 — the throttle may slow a guest that has run more than half the rollback window since the host's newest tick
        // reached it, while its oldest ping without an answer is older than the longer round trip. Either alone is not enough.
        [Test]
        public void TheThrottle_MaySlowAGuest_WhoseHostStandsStill()
        {
            Start(3, 2, 1, "alt");
            var timeSync = (TimeSyncService)G1.Engine.TimeSyncService;
            var ticks = (Dictionary<int, (int remoteTick, int remoteAdvantage, int receivedAtTick)>)RemoteTicksField.GetValue(G1.Engine);
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < PlayerRttSmoother.BUFFER_SIZE; i++)
                smoother.OnSample(100_000);
            smoother.OnSample(300_000);
            HostRttSmootherField.SetValue(G1.NetworkService, smoother);
            timeSync.ResetAdvantageSamples();
            var sequences = (int[])SentPingSequencesField.GetValue(G1.NetworkService);
            var times = (long[])SentPingTimesField.GetValue(G1.NetworkService);
            int answered = (int)PingSequenceField.GetValue(G1.NetworkService);
            ((Dictionary<int, int>)AnsweredPingsField.GetValue(G1.NetworkService))[0] = answered;
            void Sent(int after, long agoMs)
            {
                int sequence = answered + after;
                PingSequenceField.SetValue(G1.NetworkService, sequence);
                sequences[sequence % sequences.Length] = sequence;
                times[sequence % times.Length] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - agoMs;
            }
            bool Heard(int before)
            {
                ticks[0] = (G1.CurrentTick, 0, G1.CurrentTick - before);
                return MayThrottle(G1);
            }
            Assert.IsFalse(Heard(26), "with every ping answered");
            Sent(1, 200_000);
            Assert.IsFalse(Heard(26), "with a ping younger than the longer round trip");
            Sent(1, 400_000);
            Assert.IsTrue(Heard(26), "with an older one");
            Assert.IsFalse(Heard(25), "with the host's tick 25 ticks old");
            Sent(2, 0);
            Assert.IsTrue(Heard(26), "with a new ping after the old one");
            Sent(1 + sequences.Length, 0);
            Assert.IsTrue(Heard(26), "with the old one out of the pings kept");
        }

        // T19 — a guest whose inputs are idle follows a host that stands still again and again and loses that time, without a
        // full state: the samples of the host taken before a wait count after it, so the next wait does not start over.
        [Test]
        public void AGuestWithIdleInputs_FollowsAHostThatKeepsStandingStill_WithoutAFullState(
            [Values(2, 3)] int peers, [Values(1, 4)] int link, [Values("12/40", "20/40", "40/160")] string still)
        {
            int stands = int.Parse(still.Split('/')[0]), of = int.Parse(still.Split('/')[1]);
            Start(peers, link, 1, "alt/none");
            int fullStates = 0;
            G1.Engine.OnResyncCompleted += tick => fullStates++;
            for (int i = 0; i < 2000; i++)
                Frame(i % of < stands ? Host : null);
            Assert.AreEqual(0, fullStates, "the full states g1 took");
        }

        static bool MayThrottle(TestPeer peer) => (bool)MayThrottleMethod.Invoke(peer.Engine, null);
    }
}
