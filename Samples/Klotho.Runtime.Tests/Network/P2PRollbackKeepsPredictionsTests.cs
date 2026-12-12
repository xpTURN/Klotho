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
    /// A peer-to-peer rollback keeps the predictions between the verified tick and the rollback tick: the state below the
    /// rollback tick stays, so a real command that arrives late for one of those ticks is still compared with the
    /// prediction that ran there, and rolls the peer back when they differ. When two remote players' commands reach a peer
    /// late by different amounts, the shallower rollback no longer drops the deeper player's predictions, and no peer
    /// verifies a tick it ran on a mispredicted command. The re-simulation predicts its own ticks again, and the
    /// predictions at or below the verified tick go.
    /// </summary>
    [TestFixture]
    public class P2PRollbackKeepsPredictionsTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo PendingField = typeof(KlothoEngine).GetField("_pendingCommands", Priv);
        static readonly MethodInfo FlushMethod = typeof(KlothoEngine).GetMethod("FlushPendingRollback", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);

        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
        }

        KlothoTestHarness _h;
        InfoLog _log;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static List<ICommand> Pending(TestPeer p) => (List<ICommand>)PendingField.GetValue(p.Engine);
        static Dictionary<int, long> States(TestPeer peer) => (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);

        static int EndTicksDiffering(List<TestPeer> peers, int count)
        {
            int differing = 0;
            int upTo = peers.Min(p => p.Engine.LastVerifiedTick);
            for (int t = upTo - count; t <= upTo; t++)
            {
                long? first = null;
                bool differ = false;
                foreach (var p in peers)
                {
                    if (!States(p).TryGetValue(t, out long state)) { differ = true; break; }
                    if (first == null) first = state;
                    else if (first.Value != state) differ = true;
                }
                if (differ) differing++;
            }
            return differing;
        }

        void Age()
        {
            const long frameMs = 25;
            var responses = (Dictionary<int, long>)LastResyncResponseTimeField.GetValue(_h.Host.NetworkService);
            foreach (var peerId in responses.Keys.ToList())
                responses[peerId] -= frameMs;
            foreach (var field in new[] { LastCorrectiveResetMsField, LastResyncFailureReportMsField })
            {
                long stamp = (long)field.GetValue(_h.Host.Engine);
                if (stamp > 0)
                    field.SetValue(_h.Host.Engine, stamp - frameMs);
            }
        }

        void SendEveryTick(TestPeer peer, int baseSeq, int every)
        {
            int n = 0;
            peer.Engine.OnPreTick += tick =>
            {
                if (every == 0)
                {
                    var a = CommandPool.Get<ColdReconnectACommand>();
                    a.Seq = baseSeq + n++;
                    peer.Engine.InputCommand(a);
                }
                else
                {
                    var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                    c.Seq = baseSeq + n++ / every;
                    peer.Engine.InputCommand(c);
                }
            };
        }

        sealed class Tally
        {
            public readonly Dictionary<TestPeer, int> Desyncs = new Dictionary<TestPeer, int>();
            public readonly Dictionary<TestPeer, int> Verified = new Dictionary<TestPeer, int>();
            public int Below, Rollbacks;
        }

        Tally Watch(List<TestPeer> peers, TestPeer excludeFromBelow)
        {
            var tally = new Tally();
            foreach (var peer in peers)
            {
                var p = peer;
                tally.Desyncs[p] = 0;
                p.Engine.OnDesyncDetected += (l, r) => tally.Desyncs[p]++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnRollbackExecuted += (from, to) =>
                {
                    tally.Rollbacks++;
                    if (p != excludeFromBelow && tally.Verified.TryGetValue(p, out int v) && to <= v) tally.Below++;
                };
            }
            return tally;
        }

        static IEnumerable<TestCaseData> LateJoinForms()
        {
            foreach (int hold in new[] { 9, 20, 40, 60 })
                foreach (int s in new[] { 0, 5, 10, 15, 20, 30, 40 })
                    yield return new TestCaseData(true, s, hold);
        }

        static IEnumerable<TestCaseData> NoLateJoinForms()
        {
            foreach (int hold in new[] { 9, 20, 40, 60 })
                foreach (int s in new[] { 0, 5, 10, 15, 20, 30, 40 })
                    yield return new TestCaseData(false, s, hold);
        }

        // A late joiner connects while the host stalls; the same stalls with no late join are the control.
        [TestCaseSource(nameof(LateJoinForms))]
        [TestCaseSource(nameof(NoLateJoinForms))]
        public void AHostThatStallsWhileALateJoinerConnects_LeavesNoPeerOnAPrediction(bool join, int stall, int hold)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = 20 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 10 });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            int seq = 0;
            foreach (var peer in _h.AllPeers)
                SendEveryTick(peer, ++seq * 100000, 0);
            TestPeer late = null;
            var peers = _h.AllPeers.ToList();
            if (join)
            {
                late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                SendEveryTick(late, 900000, 0);
                late.Transport.LinkLatencyFrames = 3;
                peers.Add(late);
            }
            var resyncsBefore = peers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            var tally = Watch(peers, late);
            int stallLeft = stall;
            for (int frame = 1; frame <= 600; frame++)
            {
                TestTransport.AdvanceFrame();
                bool hostRuns = stallLeft <= 0;
                bool lateRuns = frame > hold;
                foreach (var p in _h.AllPeers)
                    if ((p != late || lateRuns) && (p != _h.Host || hostRuns) && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                        p.NetworkService.Update();
                foreach (var p in _h.AllPeers)
                    if ((p != late || lateRuns) && (p != _h.Host || hostRuns) && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                        p.Engine.Update(0.025f);
                if (stallLeft > 0) stallLeft--;
                Age();
                foreach (var p in peers)
                    tally.Verified[p] = p.Engine.LastVerifiedTick;
            }
            if (join)
                Assume.That(!_h.IsCatchingUp(late) && late.Phase == SessionPhase.Playing, "precondition: the late joiner caught up");
            string form = $"[join {join} stall {stall} hold {hold}]";
            Assert.That(peers.Sum(p => tally.Desyncs[p]), Is.EqualTo(0), $"desyncs {form}");
            Assert.That(tally.Below, Is.EqualTo(0), $"rollbacks below verified {form}");
            Assert.That(peers.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]), Is.EqualTo(0), $"resyncs {form}");
            Assert.That(EndTicksDiffering(peers, 10), Is.EqualTo(0), $"end ticks differing {form}");
        }

        static IEnumerable<TestCaseData> TwoLateForms(string[] delays)
        {
            var links = new[] { "2-8", "4-12", "8-15", "2-15", "2-8-15", "4-8-12", "6-10-15" };
            foreach (var l in links)
                foreach (string delay in delays)
                    foreach (int every in new[] { 0, 8, 40 })
                        if (!(l == "2-8" && delay == "short"))
                            yield return new TestCaseData(l, delay, every);
        }
        static IEnumerable<TestCaseData> LateRemoteForms() => TwoLateForms(new[] { "floor", "short" });
        static IEnumerable<TestCaseData> CoveredRemoteForms() => TwoLateForms(new[] { "full" });

        // Guests on links of different lengths. With no extra delay (floor) or one that covers only the shortest link
        // (short), commands reach peers in the past by different amounts; one that covers the longest (full) is the control.
        [TestCaseSource(nameof(LateRemoteForms))]
        [TestCaseSource(nameof(CoveredRemoteForms))]
        public void RemotePlayersWhoseCommandsArriveLateByDifferentAmounts_LeaveNoPeerOnAPrediction(string linkSpec, string delay, int every)
        {
            var links = linkSpec.Split('-').Select(int.Parse).ToArray();
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.CreateHost(4);
            for (int i = 0; i < links.Length; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            var peers = _h.AllPeers.ToList();
            int seq = 0;
            foreach (var peer in peers)
                SendEveryTick(peer, ++seq * 100000, every);
            for (int i = 0; i < links.Length; i++)
                _h.Guests[i].Transport.LinkLatencyFrames = links[i];
            if (delay != "floor")
                foreach (var peer in peers)
                    peer.Engine.ApplyExtraDelay(Math.Min(2 * (delay == "full" ? links.Max() : links.Min()) + 2, 25), ExtraDelaySource.DynamicPush);
            var resyncsBefore = peers.ToDictionary(p => p, p => p.Engine.ResyncRequestTotalCount);
            var tally = Watch(peers, null);
            for (int frame = 1; frame <= 400; frame++)
            {
                _h.Tick();
                Age();
                foreach (var p in peers)
                    tally.Verified[p] = p.Engine.LastVerifiedTick;
            }
            string form = $"[links {linkSpec} delay {delay} every {every}]";
            if (delay != "full")
                Assume.That(tally.Rollbacks, Is.GreaterThan(0), $"precondition: the links make a peer roll back {form}");
            Assert.That(peers.Sum(p => tally.Desyncs[p]), Is.EqualTo(0), $"desyncs {form}");
            Assert.That(tally.Below, Is.EqualTo(0), $"rollbacks below verified {form}");
            Assert.That(peers.Sum(p => p.Engine.ResyncRequestTotalCount - resyncsBefore[p]), Is.EqualTo(0), $"resyncs {form}");
            Assert.That(EndTicksDiffering(peers, 10), Is.EqualTo(0), $"end ticks differing {form}");
        }

        [TestCase("steady", 0)]
        [TestCase("drop", 0)]
        [TestCase("freeze", 0)]
        [TestCase("steady", 8)]
        [TestCase("drop", 8)]
        [TestCase("freeze", 8)]
        public void ALongMatch_KeepsTheListToUnverifiedTicksOnceEach(string form, int every)
        {
            const int frames = 3000;
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5, QuorumMissDropTicks = 20 });
            _h.CreateHost(4);
            var links = new[] { 2, 8, 15 };
            for (int i = 0; i < links.Length; i++)
                _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            var peers = _h.AllPeers.ToList();
            int seq = 0;
            foreach (var peer in peers)
                SendEveryTick(peer, ++seq * 100000, every);
            for (int i = 0; i < links.Length; i++)
                _h.Guests[i].Transport.LinkLatencyFrames = links[i];
            var odd = _h.Guests[1];
            var live = peers.Where(p => !(form != "steady" && p == odd)).ToList();
            var tally = Watch(live, null);
            int duplicates = 0, stale = 0, staleFrames = 0, maxStale = 0, maxSize = 0;
            var seen = new HashSet<long>();
            for (int frame = 1; frame <= frames; frame++)
            {
                if (form == "drop" && frame == 60)
                    _h.DisconnectPeer(odd);
                if (form == "freeze" && frame >= 60)
                    _h.TickExcept(odd);
                else
                    _h.Tick();
                Age();
                foreach (var p in live)
                {
                    tally.Verified[p] = p.Engine.LastVerifiedTick;
                    seen.Clear();
                    int s = 0;
                    var list = Pending(p);
                    if (list.Count > maxSize) maxSize = list.Count;
                    foreach (var c in list)
                    {
                        if (!seen.Add(((long)c.Tick << 16) | (uint)c.PlayerId)) duplicates++;
                        if (c.Tick <= p.Engine.LastVerifiedTick) s++;
                    }
                    stale += s;
                    if (s > 0) staleFrames++;
                    if (s > maxStale) maxStale = s;
                }
            }
            string tag = $"[{form} every {every}]";
            if (form == "drop")
                Assume.That(!odd.Transport.IsConnected, $"precondition: the guest left {tag}");
            if (form == "freeze")
                Assume.That(_log.Messages.Count(m => m.Contains("[PresumedDrop] Activated")), Is.GreaterThan(0), $"precondition: presumed drop {tag}");
            Assert.That(live.Sum(p => tally.Desyncs[p]), Is.EqualTo(0), $"desyncs {tag}");
            Assert.That(duplicates, Is.EqualTo(0), $"a tick and player predicted twice (list at most {maxSize}) {tag}");
            Assert.That(stale, Is.EqualTo(0), $"predictions at or below the verified tick (frames {staleFrames}, at most {maxStale}) {tag}");
        }

        [TestCase(3)]
        [TestCase(8)]
        public void ARollback_KeepsThePredictionsBetweenTheVerifiedTickAndItsOwn(int depth)
        {
            const int unlisted = 99;
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(new InfoLog());
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            int seq = 0;
            foreach (var peer in _h.AllPeers)
                SendEveryTick(peer, ++seq * 100000, 0);
            for (int i = 0; i < 60; i++)
                _h.Tick();
            for (int i = 0; i < 20; i++)
                _h.TickExcept(_h.Guests[1]);
            var engine = _h.Guests[0].Engine;
            int stalled = _h.Guests[1].LocalPlayerId;
            var list = Pending(_h.Guests[0]);
            int v = engine.LastVerifiedTick, r = engine.CurrentTick - depth;
            Assume.That(r - v, Is.GreaterThanOrEqualTo(3), "precondition: a band between the verified tick and the rollback tick");
            ICommand Seed(int tick)
            {
                var e = CommandPool.Get<EmptyCommand>();
                e.PlayerId = unlisted;
                e.Tick = tick;
                list.Add(e);
                return e;
            }
            var atVerified = Seed(v);
            var bandLow = Seed(v + 1);
            var bandHigh = Seed(r - 1);
            var atRollback = Seed(r);
            var naturalBand = list.Where(c => c.PlayerId == stalled && c.Tick > v && c.Tick < r).ToList();
            var naturalRedone = list.Where(c => c.PlayerId == stalled && c.Tick >= r).ToList();
            Assume.That(naturalBand.Count, Is.EqualTo(r - v - 1), "precondition: the stalled player is predicted at every tick of the band");
            Assume.That(naturalRedone.Count, Is.EqualTo(engine.CurrentTick - r), "precondition: and at every tick the rollback runs again");

            engine.RequestRollback(r);
            ((Action)Delegate.CreateDelegate(typeof(Action), engine, FlushMethod))();

            Assert.That(engine.LastVerifiedTick, Is.EqualTo(v), "the rollback stays above the verified tick");
            Assert.That(list.Contains(bandLow) && list.Contains(bandHigh), Is.True, "the band's edges stay");
            Assert.That(naturalBand.All(list.Contains), Is.True, "the stalled player's predictions in the band stay, the same commands");
            Assert.That(list.Any(c => c.PlayerId == unlisted && c.Tick == v), Is.False, "a prediction at the verified tick goes");
            Assert.That(list.Any(c => c.PlayerId == unlisted && c.Tick == r), Is.False, "a prediction at the rollback tick goes");
            var redone = list.Where(c => c.PlayerId == stalled && c.Tick >= r).ToList();
            Assert.That(redone.Select(c => c.Tick).OrderBy(t => t), Is.EqualTo(Enumerable.Range(r, engine.CurrentTick - r)),
                "the ticks the rollback ran again hold one prediction each");
            Assert.That(list.GroupBy(c => ((long)c.Tick << 16) | (uint)c.PlayerId).Any(g => g.Count() > 1), Is.False, "no tick and player twice");
        }

        [TestCase(3)]
        [TestCase(8)]
        public void ARollback_AllocatesTheSame_WithMorePredictionsKept(int depth)
        {
            long Window(int seeded)
            {
                TestTransport.Reset();
                StreamPool.Clear();
                _h?.Reset();
                _h = new KlothoTestHarness(new InfoLog());
                _h.CreateHost(4);
                _h.AddGuest();
                _h.AddGuest();
                _h.StartPlaying();
                for (int i = 0; i < 20; i++)
                    _h.Tick();
                int seq = 0;
                foreach (var peer in _h.AllPeers)
                    SendEveryTick(peer, ++seq * 100000, 0);
                for (int i = 0; i < 60; i++)
                    _h.Tick();
                for (int i = 0; i < 20; i++)
                    _h.TickExcept(_h.Guests[1]);
                var engine = _h.Guests[0].Engine;
                var flush = (Action)Delegate.CreateDelegate(typeof(Action), engine, FlushMethod);
                var list = Pending(_h.Guests[0]);
                int target = engine.CurrentTick - depth;
                for (int i = 0; i < seeded; i++)
                {
                    var e = CommandPool.Get<EmptyCommand>();
                    e.PlayerId = 99;
                    e.Tick = engine.LastVerifiedTick + 1 + i % (target - engine.LastVerifiedTick - 1);
                    list.Add(e);
                }
                var warm = new List<EmptyCommand>();
                for (int i = 0; i < 20000; i++)
                    warm.Add(CommandPool.Get<EmptyCommand>());
                foreach (var c in warm)
                    CommandPool.Return(c);
                for (int i = 0; i < 5; i++)
                {
                    engine.RequestRollback(target);
                    flush();
                }
                return AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 200; i++)
                    {
                        engine.RequestRollback(target);
                        flush();
                    }
                });
            }
            long without = Window(0);
            long with = Window(64);
            Assert.That(with, Is.EqualTo(without), $"kept predictions add nothing to a rollback's allocation (depth {depth})");
        }
    }
}
