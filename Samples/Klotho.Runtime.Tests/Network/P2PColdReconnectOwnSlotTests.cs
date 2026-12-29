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
    [KlothoSerializable(9414)]
    public partial class ColdReconnectACommand : CommandBase
    {
        [KlothoOrder] public int Seq;
    }

    [KlothoSerializable(9415)]
    public partial class ColdReconnectBCommand : CommandBase
    {
        [KlothoOrder] public int Seq;
    }

    [KlothoSerializable(9416)]
    public partial class ColdReconnectContinuousCommand : CommandBase
    {
        [KlothoOrder] public int Seq;
        public override bool IsContinuousInput => true;
    }

    /// <summary>
    /// Peer-to-peer guest whose app restarts to reconnect (KlothoConnection's cold-start path). The full state carries
    /// the newest tick at which the host holds the player's command, and the new app goes on after it, as a reconnect
    /// within the session does: nothing it sends lands at that tick or before, where the host keeps what the old app sent,
    /// so its own slots verify as the host's do. A request the host takes before it has run its disconnect fill for the
    /// player waits a frame, so the slots lost with the old link are filled, sealed, and the full state carries the state
    /// they give. The rollbacks a late joiner's reconnect sets off raise a peer's extra delay, and the host pushes the
    /// raise to every peer: the peers end on one delay and the rollbacks end.
    /// </summary>
    [TestFixture]
    public class P2PColdReconnectOwnSlotTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int FollowSlackTicks = 5;
        const int LateJoinDelayTicks = 120;
        const int CatchupMaxTicksPerFrame = 5;
        const int CatchupDistanceFrames = 60;
        const int GuestDropFrame = 40;
        const int ContinuousInputsPerSeq = 40;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo SentTickAtCorrectiveResetField = typeof(KlothoEngine).GetField("_sentTickAtCorrectiveReset", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo SessionMagicField = typeof(KlothoNetworkService).GetField("_sessionMagic", Priv);
        static readonly FieldInfo ReconnectTokenField = typeof(KlothoNetworkService).GetField("_reconnectToken", Priv);
        static readonly FieldInfo DisconnectedPoolField = typeof(KlothoNetworkService).GetField("_disconnectedPlayerInfoPool", Priv);

        // A sweep's outcomes, kept for the tests that read the same sweep.
        static readonly Dictionary<string, List<Outcome>> Sweeps = new Dictionary<string, List<Outcome>>();

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        Record _rec;
        int _seqBase;
        bool _pollsHostFirst;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { InputBufferField, SystemCommandsField, LastSentCmdTickField, SentTickAtCorrectiveResetField,
                         LastTransportReconnectField, LastResyncResponseTimeField, LastCorrectiveResetMsField, LastResyncFailureReportMsField,
                         SessionMagicField, ReconnectTokenField, DisconnectedPoolField })
                Assert.IsNotNull(field, "a reflected field is missing");
            _pollsHostFirst = false;
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static int LastSentCmdTick(TestPeer peer) => (int)LastSentCmdTickField.GetValue(peer.Engine);

        static int SentTickAtCorrectiveReset(TestPeer peer) => (int)SentTickAtCorrectiveResetField.GetValue(peer.Engine);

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

        // The newest tick past the holder's verified tick at which it holds the player's command, an unsealed empty one
        // aside, or the verified tick when it holds none.
        static int NewestHeldTick(TestPeer holder, int playerId)
        {
            var buffer = Buffer(holder.Engine);
            int verified = holder.Engine.LastVerifiedTick;
            int held = verified;
            for (int t = verified + 1; t <= verified + 400; t++)
            {
                foreach (var c in buffer.GetCommandList(t))
                {
                    if (c.PlayerId == playerId && (!(c is EmptyCommand) || buffer.IsSealed(t, playerId)))
                    {
                        held = t;
                        break;
                    }
                }
            }
            return held;
        }

        static string Name(ICommand c)
        {
            switch (c)
            {
                case ColdReconnectACommand a: return $"A{a.Seq}";
                case ColdReconnectBCommand b: return $"B{b.Seq}";
                case ColdReconnectContinuousCommand k: return $"C{k.Seq}";
                case EmptyCommand _: return "E";
                default: return c.GetType().Name;
            }
        }

        // The player's commands at `tick` in the peer's buffer.
        static string Slot(TestPeer peer, int tick, int playerId)
        {
            var parts = new List<string>();
            foreach (var c in Buffer(peer.Engine).GetCommandList(tick))
            {
                if (c.PlayerId == playerId)
                    parts.Add(Name(c));
            }
            parts.Sort(StringComparer.Ordinal);
            return string.Join(" ", parts);
        }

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

        // ── Run ──

        // What each peer verified the tracked player's slot as, at the first verification of a tick and the last.
        sealed class Record
        {
            public readonly Dictionary<TestPeer, int> Seen = new Dictionary<TestPeer, int>();
            public readonly Dictionary<TestPeer, Dictionary<int, string>> First = new Dictionary<TestPeer, Dictionary<int, string>>();
            public readonly Dictionary<TestPeer, Dictionary<int, string>> Last = new Dictionary<TestPeer, Dictionary<int, string>>();
            public readonly Dictionary<TestPeer, int> Desyncs = new Dictionary<TestPeer, int>();
            public readonly List<(int Target, int Tick)> NewInputs = new List<(int, int)>();
        }

        sealed class Outcome
        {
            public string Form;
            public int JoinTick = -1;
            public int FullStateTick = int.MinValue;
            public int CarriedHeldTick = int.MinValue;
            public int HeldAtTheServe = int.MinValue;
            public int SeededLastSent = int.MinValue;
            public int SeededMarker = int.MinValue;
            public int FirstTarget = int.MaxValue;
            public int FirstTick = int.MaxValue;
            public int LowestSentTick = int.MaxValue;
            public List<int> HolesBeforeTheRequest = new List<int>();
            public bool ContinuousBeforeTheHoles;
            public bool HolesSealedAtTheServe;
            public bool Served;
            public bool ServedWhenTheRequestWasHandled;
            public bool HostHeldARealAtTheJoinTick;
            public int MismatchFirst, MismatchLast, Desyncs, ResyncRequests;
            public string Example;
            public string Stopped = "";

            public bool Follows => Stopped.Length == 0;

            public override string ToString()
                => $"[{Form}] FS {FullStateTick} carried {CarriedHeldTick} held {HeldAtTheServe} firstTarget {FirstTarget} first {FirstTick} lowestSent {LowestSentTick} " +
                   $"mismatch {MismatchFirst}/{MismatchLast} desync {Desyncs} resync {ResyncRequests} stopped [{Stopped}]{(Example != null ? " " + Example : "")}";
        }

        // Host and two guests with the command hash on, 20 ticks in.
        void Start(int reactiveDeEscalateStableTicks = 0)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log) { PollsHostFirst = _pollsHostFirst };
            var config = new SimulationConfig();
            config.CatchupMaxTicksPerFrame = CatchupMaxTicksPerFrame;
            if (reactiveDeEscalateStableTicks > 0)
                config.ReactiveDeEscalateStableTicks = reactiveDeEscalateStableTicks;
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = LateJoinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
            _rec = new Record();
            _seqBase = 0;
        }

        void Watch(TestPeer peer)
        {
            var p = peer;
            _rec.Seen[p] = p.Engine.LastVerifiedTick;
            _rec.First[p] = new Dictionary<int, string>();
            _rec.Last[p] = new Dictionary<int, string>();
            _rec.Desyncs[p] = 0;
            p.Engine.OnDesyncDetected += (local, remote) => _rec.Desyncs[p]++;
            // A full state jumps the verified tick: the ticks it passes were not verified from commands.
            p.Engine.OnMatchReset += r =>
            {
                p.Simulation.AlignTick(p.Engine.CurrentTick);
                _rec.Seen[p] = p.Engine.LastVerifiedTick;
            };
            p.Engine.OnResyncCompleted += t =>
            {
                p.Simulation.AlignTick(p.Engine.CurrentTick);
                _rec.Seen[p] = p.Engine.LastVerifiedTick;
            };
        }

        void Track(int playerId)
        {
            foreach (var p in _h.AllPeers)
            {
                if (!_rec.Seen.ContainsKey(p) || !p.Transport.IsConnected)
                    continue;
                int verified = p.Engine.LastVerifiedTick;
                int seen = _rec.Seen[p];
                if (verified < seen)
                {
                    _rec.Seen[p] = verified;
                    continue;
                }
                for (int t = seen + 1; t <= verified; t++)
                {
                    string slot = Slot(p, t, playerId);
                    if (!_rec.First[p].ContainsKey(t))
                        _rec.First[p][t] = slot;
                    _rec.Last[p][t] = slot;
                }
                _rec.Seen[p] = verified;
            }
        }

        // Each pre-tick: A and B in turn ("alt"), a continuous input whose Seq moves every 40 inputs ("continuous"), or
        // nothing ("none"). `recordInputs` keeps each input's target tick and the tick it went to.
        void SendInputs(TestPeer peer, string mode, bool recordInputs)
        {
            if (mode == "none")
                return;
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                ICommand command;
                if (mode == "continuous")
                {
                    var k = CommandPool.Get<ColdReconnectContinuousCommand>();
                    k.Seq = baseSeq + n / ContinuousInputsPerSeq;
                    command = k;
                }
                else if (n % 2 == 0)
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
                int target = peer.Engine.CurrentTick + peer.Engine.InputDelay + peer.Engine.RecommendedExtraDelay;
                peer.Engine.InputCommand(command);
                // The engine takes no input while the guest awaits the end of the host's stand-ins.
                if (recordInputs && command.Tick != 0)
                    _rec.NewInputs.Add((target, command.Tick));
            };
        }

        void TickWithout(TestPeer held)
        {
            TestTransport.AdvanceFrame();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && !_h.IsCatchingUp(p))
                    p.NetworkService.Update();
            foreach (var p in _h.AllPeers)
                if (p != held && p.Transport.IsConnected && p.Phase == SessionPhase.Playing)
                    p.Engine.Update(0.025f);
        }

        void RunWhileDisconnected(TestPeer peer)
        {
            if (!peer.Transport.IsConnected && peer.Phase == SessionPhase.Playing)
            {
                if (!_h.IsCatchingUp(peer))
                    peer.NetworkService.Update();
                peer.Engine.Update(0.025f);
            }
        }

        // The old app's link fails. Within the session the service reconnects only once Reconnect lets it.
        static void FailTheLink(TestPeer peer, bool cold)
        {
            peer.Transport.Disconnect();
            if (!cold)
                LastTransportReconnectField.SetValue(peer.NetworkService, long.MaxValue / 4);
        }

        // When the host serves the player's full state: the newest tick at which it holds the player's command, measured in
        // its buffer, whether the slots it lacked before the request are filled and sealed by then, and whether it served
        // in the same handling as the request.
        void WatchTheServe(int playerId, Outcome o)
        {
            Host.NetworkService.OnFullStateRequested += (peerId, requestTick) =>
            {
                if (o.Served)
                    return;
                o.Served = true;
                o.HeldAtTheServe = NewestHeldTick(Host, playerId);
                o.HolesSealedAtTheServe = o.HolesBeforeTheRequest.All(t => Host.Engine.IsCommandSealed(t, playerId));
            };
            var known = new HashSet<int>(_h.AllPeers.Select(p => p.Transport.LocalPeerId));
            var serializer = new MessageSerializer();
            bool requestSeen = false;
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (known.Contains(peerId))
                    return;
                var message = serializer.Deserialize(data, length);
                if (!requestSeen && message is ReconnectRequestMessage)
                {
                    requestSeen = true;
                    o.ServedWhenTheRequestWasHandled = o.Served;
                }
                else if (message is CommandMessage command && command.PlayerId == playerId)
                    o.LowestSentTick = Math.Min(o.LowestSentTick, command.Tick);
            };
        }

        static void CatchTheFullState(TestTransport transport, Outcome o)
        {
            var serializer = new MessageSerializer();
            Action<int, byte[], int> handler = null;
            handler = (peerId, data, length) =>
            {
                if (serializer.Deserialize(data, length) is FullStateResponseMessage m)
                {
                    o.FullStateTick = m.Tick;
                    o.CarriedHeldTick = m.NewestHeldTick;
                    transport.OnDataReceived -= handler;
                }
            };
            transport.OnDataReceived += handler;
        }

        TestPeer Reconnect(TestPeer old, bool cold, int latency, string inputs, Outcome o)
        {
            int playerId = old.LocalPlayerId;
            WatchTheServe(playerId, o);
            if (!cold)
            {
                bool reconnected = false;
                old.NetworkService.OnReconnected += () =>
                {
                    if (reconnected)
                        return;
                    reconnected = true;
                    _rec.Seen[old] = old.Engine.LastVerifiedTick;
                };
                LastTransportReconnectField.SetValue(old.NetworkService, 0L);
                return old;
            }
            var transport = new TestTransport();
            CatchTheFullState(transport, o);
            var peer = _h.ColdReconnectGuest(old, transport, insideConnectionCallback: false, deterministicHash: true);
            o.SeededLastSent = LastSentCmdTick(peer);
            o.SeededMarker = SentTickAtCorrectiveReset(peer);
            Watch(peer);
            SendInputs(peer, inputs, recordInputs: true);
            transport.LinkLatencyFrames = latency;
            return peer;
        }

        bool Follows(TestPeer peer) => peer.Engine.LastVerifiedTick >= Host.Engine.CurrentTick - FollowSlackTicks && peer.Engine.State == KlothoState.Running;

        static string Describe(TestPeer peer) => $"p{peer.LocalPlayerId} verified {peer.Engine.LastVerifiedTick} {peer.Engine.State}";

        void Conclude(TestPeer reconnected, int playerId, Outcome o)
        {
            o.Stopped = string.Join(", ", _h.AllPeers.Where(p => !Follows(p)).Select(Describe));
            o.Desyncs = _rec.Desyncs.Values.Sum();
            o.ResyncRequests = _h.AllPeers.Sum(p => p.Engine.ResyncRequestTotalCount);
            foreach (var kv in _rec.First[reconnected])
            {
                if (_rec.First[Host].TryGetValue(kv.Key, out var host) && host != kv.Value)
                {
                    o.MismatchFirst++;
                    o.Example = o.Example ?? $"first t{kv.Key} host[{host}] p{playerId}[{kv.Value}]";
                }
            }
            foreach (var kv in _rec.Last[reconnected])
            {
                if (_rec.Last[Host].TryGetValue(kv.Key, out var host) && host != kv.Value)
                {
                    o.MismatchLast++;
                    o.Example = $"last t{kv.Key} host[{host}] p{playerId}[{kv.Value}]";
                }
            }
            if (_rec.NewInputs.Count > 0)
            {
                o.FirstTarget = _rec.NewInputs[0].Target;
                o.FirstTick = _rec.NewInputs[0].Tick;
            }
        }

        // g1 (link latency, extra delay) loses its link at frame 40 with nothing new after it, and comes back `hold` frames
        // later: a new app through a connection (cold), or the same app within the session.
        Outcome RunAGuest(int latency, int hold, int extraDelay, string inputs, bool cold, int frames)
        {
            Start();
            var old = G1;
            int playerId = old.LocalPlayerId;
            foreach (var peer in _h.AllPeers)
            {
                Watch(peer);
                SendInputs(peer, peer == old || inputs == "none" ? inputs : "alt", recordInputs: false);
            }
            if (extraDelay > 0)
                old.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            old.Transport.LinkLatencyFrames = latency;
            var o = new Outcome { Form = $"{(cold ? "cold" : "within the session")} {inputs} latency {latency} hold {hold} extra {extraDelay}" };
            var current = old;
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == GuestDropFrame)
                    FailTheLink(old, cold);
                if (frame == GuestDropFrame + hold)
                    current = Reconnect(old, cold, latency, inputs, o);
                _h.Tick();
                if (!cold)
                    RunWhileDisconnected(old);
                Track(playerId);
            }
            Conclude(current, playerId, o);
            return o;
        }

        // A late joiner (join delay 120) held back for 60 frames, so it has a catch-up ahead of it, loses its link at
        // `dropFrame` and comes back `hold` frames later. g2's and the late joiner's links carry their commands late.
        Outcome RunALateJoiner(int dropFrame, int hold, int g2Latency, int lateLatency, string lateInputs, bool cold, int frames)
        {
            Start();
            foreach (var peer in _h.AllPeers)
            {
                Watch(peer);
                SendInputs(peer, "alt", recordInputs: false);
            }
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            Watch(late);
            SendInputs(late, lateInputs, recordInputs: false);
            int playerId = late.LocalPlayerId;
            var o = new Outcome
            {
                JoinTick = FindJoinTick(Host.Engine),
                Form = $"{(cold ? "cold" : "within the session")} {lateInputs} drop {dropFrame} hold {hold} g2 latency {g2Latency} late latency {lateLatency}",
            };
            for (int i = 0; i < CatchupDistanceFrames; i++)
            {
                TickWithout(late);
                Track(playerId);
            }
            G2.Transport.LinkLatencyFrames = g2Latency;
            late.Transport.LinkLatencyFrames = lateLatency;
            var current = late;
            for (int frame = 1; frame <= frames; frame++)
            {
                if (frame == dropFrame)
                    FailTheLink(late, cold);
                if (frame == dropFrame + hold)
                {
                    o.HolesBeforeTheRequest = HolesBelowTheCurrentTick(Host, playerId);
                    if (o.HolesBeforeTheRequest.Count > 0)
                    {
                        int below = o.HolesBeforeTheRequest[0] - 1;
                        o.ContinuousBeforeTheHoles = Buffer(Host.Engine).GetCommandList(below).Any(c => c.PlayerId == playerId && c is ColdReconnectContinuousCommand);
                    }
                    if (o.JoinTick >= 0)
                        o.HostHeldARealAtTheJoinTick = Buffer(Host.Engine).GetCommandList(o.JoinTick).Any(c => c.PlayerId == playerId && !(c is EmptyCommand));
                    current = Reconnect(late, cold, lateLatency, lateInputs, o);
                }
                AgeTheHostsWallClockCooldowns();
                _h.Tick();
                if (!cold)
                    RunWhileDisconnected(late);
                Track(playerId);
            }
            Conclude(current, playerId, o);
            return o;
        }

        static readonly int[] GuestHolds = { 0, 1, 2, 5, 20 };
        static readonly int[] GuestExtraDelays = { 0, 1, 2, 3, 4, 5, 6, 8 };

        List<Outcome> GuestSweep(int latency, string inputs, bool cold)
        {
            string key = $"guest {latency} {inputs} {cold}";
            if (Sweeps.TryGetValue(key, out var cached))
                return cached;
            var outcomes = new List<Outcome>();
            foreach (int hold in GuestHolds)
            {
                foreach (int extra in GuestExtraDelays)
                {
                    outcomes.Add(RunAGuest(latency, hold, extra, inputs, cold, frames: 400));
                    _h.Reset();
                    TestTransport.Reset();
                }
            }
            Sweeps[key] = outcomes;
            return outcomes;
        }

        List<Outcome> LateJoinerSweep(int dropFrame, bool cold)
        {
            string key = $"late {dropFrame} {cold}";
            if (Sweeps.TryGetValue(key, out var cached))
                return cached;
            var outcomes = new List<Outcome>();
            foreach (int hold in new[] { 0, 2, 10 })
            {
                foreach (int g2Latency in new[] { 0, 3 })
                {
                    foreach (int lateLatency in new[] { 0, 3 })
                    {
                        outcomes.Add(RunALateJoiner(dropFrame, hold, g2Latency, lateLatency, "alt", cold, frames: 600));
                        _h.Reset();
                        TestTransport.Reset();
                    }
                }
            }
            Sweeps[key] = outcomes;
            return outcomes;
        }

        static void AssertNone(IEnumerable<Outcome> failing, string what)
        {
            var list = failing.ToList();
            Assert.IsEmpty(list, $"{what}: {list.Count} runs — {string.Join(" | ", list.Take(3))}");
        }

        static void AssertTheCarriedTickIsTheHeldTick(List<Outcome> outcomes)
        {
            AssertNone(outcomes.Where(o => o.CarriedHeldTick != o.HeldAtTheServe),
                "precondition: the full state carries the newest tick at which the host holds the player's command");
        }

        // ── A guest whose app restarts ──

        [TestCase(0)]
        [TestCase(2)]
        public void AGuestsNewApp_VerifiesItsOwnSlotsAsTheHostDoes(int latency)
        {
            var outcomes = GuestSweep(latency, "alt", cold: true);

            AssertTheCarriedTickIsTheHeldTick(outcomes);
            Assert.IsTrue(outcomes.Any(o => o.HeldAtTheServe >= o.FirstTarget),
                "precondition: in some run the host holds the old app's command at the new app's first target tick or later");
            AssertNone(outcomes.Where(o => o.MismatchLast > 0), "the guest's slots differ from the host's at the last verification");
            AssertNone(outcomes.Where(o => o.Desyncs > 0), "desyncs");
            AssertNone(outcomes.Where(o => !o.Follows), "a peer does not follow the host");
        }

        [TestCase(0)]
        [TestCase(2)]
        public void AGuestsNewApp_NeverVerifiesItsOwnSlotAsAnotherCommand(int latency)
        {
            var outcomes = GuestSweep(latency, "alt", cold: true);

            AssertTheCarriedTickIsTheHeldTick(outcomes);
            Assert.IsTrue(outcomes.Any(o => o.HeldAtTheServe >= o.FullStateTick && o.HeldAtTheServe < o.FirstTarget),
                "precondition: in some run the host holds the old app's command between the full state tick and the new app's first target tick");
            AssertNone(outcomes.Where(o => o.MismatchFirst > 0), "the guest's slots differ from the host's at the first verification");
        }

        [TestCase(0)]
        [TestCase(2)]
        public void AGuestsNewApp_SendsNothingAtOrBeforeTheHostsNewestHeldTick(int latency)
        {
            var outcomes = GuestSweep(latency, "alt", cold: true);

            AssertTheCarriedTickIsTheHeldTick(outcomes);
            Assert.IsTrue(outcomes.Any(o => o.FirstTarget <= o.HeldAtTheServe),
                "precondition: in some run the new app's first input aims at the host's newest held tick or before");
            AssertNone(outcomes.Where(o => o.LowestSentTick == int.MaxValue), "precondition: the new app sent nothing");
            AssertNone(outcomes.Where(o => o.LowestSentTick <= o.HeldAtTheServe), "the new app sent a command at or before the host's newest held tick");
            AssertNone(outcomes.Where(o => o.FirstTick <= o.HeldAtTheServe), "the new app's first input went to the host's newest held tick or before");
        }

        // The seed of the new app's engine follows the rule of a reconnect within the session. A run whose held tick is past
        // the full state tick (extra delay 4, back at once), and one whose held tick is before it (back after 20 frames).
        [TestCase(0, 4, true)]
        [TestCase(20, 0, false)]
        public void AGuestsNewApp_IsSeededWithTheHostsNewestHeldTick(int hold, int extraDelay, bool heldAtOrPastTheFullStateTick)
        {
            var o = RunAGuest(latency: 0, hold, extraDelay, "alt", cold: true, frames: GuestDropFrame + hold);

            Assert.AreEqual(o.HeldAtTheServe, o.CarriedHeldTick, "precondition: the full state carries the host's newest held tick");
            Assert.AreEqual(heldAtOrPastTheFullStateTick, o.CarriedHeldTick >= o.FullStateTick,
                $"precondition: held tick {o.CarriedHeldTick} against the full state tick {o.FullStateTick}");
            Assert.AreEqual(o.CarriedHeldTick, o.SeededLastSent, "the last sent tick");
            Assert.AreEqual(heldAtOrPastTheFullStateTick ? o.CarriedHeldTick : -1, o.SeededMarker, "the marker for the first input");
        }

        // With no commands at all, and a guest that reconnects within the session.
        [Test]
        public void AGuestsNewApp_WithoutCommands_KeepsFollowing()
        {
            var outcomes = GuestSweep(0, "none", cold: true).Concat(GuestSweep(2, "none", cold: true)).ToList();

            AssertNone(outcomes.Where(o => o.Desyncs > 0 || !o.Follows || o.MismatchFirst > 0 || o.MismatchLast > 0), "faults");
        }

        [TestCase(0)]
        [TestCase(2)]
        public void AGuestReconnectedWithinTheSession_VerifiesItsOwnSlotsAsTheHostDoes(int latency)
        {
            var outcomes = GuestSweep(latency, "alt", cold: false);

            AssertNone(outcomes.Where(o => o.Desyncs > 0 || !o.Follows || o.MismatchFirst > 0 || o.MismatchLast > 0), "faults");
        }

        // ── A late joiner whose app restarts ──

        // Before its join tick with nothing sent (frames 1 and 5), and after it sent at its join tick (30 and 50).
        [TestCase(1)]
        [TestCase(5)]
        [TestCase(30)]
        [TestCase(50)]
        public void ALateJoinersNewApp_VerifiesItsOwnSlotsAsTheHostDoes(int dropFrame)
        {
            var outcomes = LateJoinerSweep(dropFrame, cold: true);

            AssertTheCarriedTickIsTheHeldTick(outcomes);
            bool sentAtTheJoinTick = dropFrame >= 30;
            if (sentAtTheJoinTick)
            {
                AssertNone(outcomes.Where(o => !o.HostHeldARealAtTheJoinTick || o.HeldAtTheServe != o.JoinTick),
                    "precondition: the host holds the old app's command at the join tick, the newest it holds");
                AssertNone(outcomes.Where(o => o.MismatchFirst > 0), "the late joiner's slots differ from the host's at the first verification");
            }
            AssertNone(outcomes.Where(o => o.MismatchLast > 0), "the late joiner's slots differ from the host's at the last verification");
            AssertNone(outcomes.Where(o => o.ResyncRequests > 0), "resync requests");
            AssertNone(outcomes.Where(o => !o.Follows), "a peer does not follow the host");
        }

        [TestCase(30)]
        [TestCase(50)]
        public void ALateJoinersNewApp_SendsNothingAtOrBeforeTheHostsNewestHeldTick(int dropFrame)
        {
            var outcomes = LateJoinerSweep(dropFrame, cold: true);

            AssertTheCarriedTickIsTheHeldTick(outcomes);
            AssertNone(outcomes.Where(o => o.LowestSentTick == int.MaxValue), "precondition: the new app sent nothing");
            AssertNone(outcomes.Where(o => o.LowestSentTick <= o.HeldAtTheServe), "the new app sent a command at or before the host's newest held tick");
        }

        [Test]
        public void ALateJoinerReconnectedWithinTheSession_DoesNotResync()
        {
            var outcomes = new List<Outcome>();
            foreach (int dropFrame in new[] { 30, 50, 90 })
                outcomes.AddRange(LateJoinerSweep(dropFrame, cold: false));

            AssertNone(outcomes.Where(o => o.ResyncRequests > 0), "resync requests");
        }

        // ── The host's push of a raise on rollbacks ──

        static readonly FieldInfo LastPingTimeField = typeof(KlothoNetworkService).GetField("_lastPingTime", Priv);
        static readonly FieldInfo LastBroadcastTimeField = typeof(KlothoNetworkService).GetField("_lastBroadcastTimeMs", Priv);
        static readonly FieldInfo HostRttSmootherField = typeof(KlothoNetworkService).GetField("_hostRttSmoother", Priv);

        // The pings of every peer and the host's push wait on the wall clock (1000 and 500 ms) that a harness frame hardly
        // moves: each frame moves their stamps back by the frame's 25 ms, so they run as in a match.
        void AgeThePingAndPushClocks()
        {
            foreach (var p in _h.AllPeers)
            {
                long ping = (long)LastPingTimeField.GetValue(p.NetworkService);
                if (ping > 0)
                    LastPingTimeField.SetValue(p.NetworkService, ping - 25);
            }
            long push = (long)LastBroadcastTimeField.GetValue(Host.NetworkService);
            if (push > 0)
                LastBroadcastTimeField.SetValue(Host.NetworkService, push - 25);
        }

        // The harness's pings do not carry the link latency: a guest whose link is `latency` frames each way reads the round
        // trip of that link here.
        static void ReadTheRoundTripOfTheLink(TestPeer guest, int latency)
        {
            var smoother = new PlayerRttSmoother();
            for (int i = 0; i < PlayerRttSmoother.MIN_SAMPLES; i++)
                smoother.OnSample(2 * latency * 25);
            HostRttSmootherField.SetValue(guest.NetworkService, smoother);
        }

        // T5 — the late joiner of RunALateJoiner loses its link at frame 90 and comes back at once, a new app or within
        // the session, g2's and its own link carrying commands 3 frames late, with the ping and push clocks aged. The
        // rollbacks that follow raise the extra delay of a peer they reach; the host pushes the raise to every peer, and
        // the connected peers end on one delay of at most 8, with no rollback in the last 200 of 600 frames.
        [TestCase(true)]
        [TestCase(false)]
        public void ARaiseOnRollbacks_IsPushedToEveryPeer_AndTheRollbacksEnd(bool cold)
        {
            Assert.IsNotNull(LastPingTimeField, "_lastPingTime is missing");
            Assert.IsNotNull(LastBroadcastTimeField, "_lastBroadcastTimeMs is missing");
            Assert.IsNotNull(HostRttSmootherField, "_hostRttSmoother is missing");
            const int frames = 600, lastFrames = 200, dropFrame = 90, latency = 3;
            // The host's step down of a report waits out the match: the harness's round trip does not carry the link
            // latency, so a step down would run under what the links need.
            Start(reactiveDeEscalateStableTicks: 100000);
            foreach (var peer in _h.AllPeers)
            {
                Watch(peer);
                SendInputs(peer, "alt", recordInputs: false);
            }
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            Watch(late);
            SendInputs(late, "alt", recordInputs: false);
            int frame = 0;
            var lateRollbacks = new Dictionary<TestPeer, int>();
            void CountLateRollbacks(TestPeer p)
            {
                lateRollbacks[p] = 0;
                p.Engine.OnRollbackExecuted += (from, to) =>
                {
                    if (frame > frames - lastFrames)
                        lateRollbacks[p]++;
                };
            }
            foreach (var peer in _h.AllPeers)
                CountLateRollbacks(peer);
            for (int i = 0; i < CatchupDistanceFrames; i++)
                TickWithout(late);
            G2.Transport.LinkLatencyFrames = latency;
            late.Transport.LinkLatencyFrames = latency;
            for (frame = 1; frame <= frames; frame++)
            {
                if (frame == dropFrame)
                {
                    FailTheLink(late, cold);
                    var current = Reconnect(late, cold, latency, "alt", new Outcome());
                    if (current != late)
                        CountLateRollbacks(current);
                }
                AgeTheHostsWallClockCooldowns();
                AgeThePingAndPushClocks();
                foreach (var guest in _h.Guests)
                    if (guest.Transport.LinkLatencyFrames == latency)
                        ReadTheRoundTripOfTheLink(guest, latency);
                _h.Tick();
                if (!cold)
                    RunWhileDisconnected(late);
            }

            int raises = _log.Entries.Count(e => e.Message.Contains("Reactive escalate (rollback)"));
            int pushes = _log.Entries.Count(e => e.Message.Contains("\"tag\":\"DynamicDelayPush\""));
            var connected = _h.AllPeers.Where(p => p.Transport.IsConnected).ToList();
            string summary = $"raises {raises} pushes {pushes} " +
                             string.Join(" ", connected.Select(p => $"p{p.LocalPlayerId} delay {p.Engine.RecommendedExtraDelay} late rollbacks {lateRollbacks[p]}"));
            Assert.Greater(raises, 0, $"precondition: a peer raised its extra delay on rollbacks {summary}");
            Assert.Greater(pushes, 0, $"precondition: the host pushed an extra delay {summary}");
            Assert.AreEqual(1, connected.Select(p => p.Engine.RecommendedExtraDelay).Distinct().Count(), $"the peers' extra delays at the end {summary}");
            foreach (var p in connected)
            {
                Assert.LessOrEqual(p.Engine.RecommendedExtraDelay, 8, $"p{p.LocalPlayerId}'s extra delay at the end {summary}");
                Assert.AreEqual(0, lateRollbacks[p], $"p{p.LocalPlayerId}'s rollbacks in the last {lastFrames} frames {summary}");
            }
        }

        // ── A request the host takes before its disconnect fill has run ──

        // The late joiner, past its join tick, loses its link at frame 90 with commands in flight for ticks the host has
        // passed (link latency 3), and its new app asks in the same frame, before the host has run.
        Outcome RunTheRequestBeforeTheFill(int g2Latency, string lateInputs, int frames, bool pollsHostFirst)
        {
            _pollsHostFirst = pollsHostFirst;
            var o = RunALateJoiner(dropFrame: 90, hold: 0, g2Latency, lateLatency: 3, lateInputs, cold: true, frames);
            Assert.IsNotEmpty(o.HolesBeforeTheRequest, "precondition: the host lacks the late joiner's commands below its current tick when the new app asks");
            Assert.Less(o.JoinTick, o.HolesBeforeTheRequest[0], "precondition: the slots lost lie past the join tick");
            return o;
        }

        [Test]
        public void ARequestBeforeTheFill_LeavesNoHole([Values(0, 3)] int g2Latency, [Values] bool pollsHostFirst)
        {
            var o = RunTheRequestBeforeTheFill(g2Latency, "alt", frames: 600, pollsHostFirst);

            Assert.IsTrue(o.Follows, o.ToString());
            Assert.GreaterOrEqual(o.CarriedHeldTick, o.FullStateTick - 1, $"the full state's newest held tick: {o}");
        }

        [Test]
        public void ARequestBeforeTheFill_DoesNotEndTheMatch([Values(0, 3)] int g2Latency, [Values] bool pollsHostFirst)
        {
            RunTheRequestBeforeTheFill(g2Latency, "alt", frames: 2700, pollsHostFirst);

            foreach (var peer in _h.AllPeers)
                Assert.AreEqual(KlothoState.Running, peer.Engine.State, Describe(peer));
        }

        // The host ran the lost slots on a prediction of the late joiner's continuous input.
        [Test]
        public void ARequestBeforeTheFill_WithContinuousInput_DoesNotResync([Values(0, 3)] int g2Latency, [Values] bool pollsHostFirst)
        {
            var o = RunTheRequestBeforeTheFill(g2Latency, "continuous", frames: 600, pollsHostFirst);

            Assert.IsTrue(o.ContinuousBeforeTheHoles, "precondition: the host holds the late joiner's continuous input before the slots lost");
            Assert.AreEqual(0, o.ResyncRequests, o.ToString());
            Assert.AreEqual(0, o.MismatchLast, o.ToString());
            Assert.IsTrue(o.Follows, o.ToString());
        }

        [Test]
        public void ARequestBeforeTheFill_IsHeld_AndServedAfterTheFill([Values] bool pollsHostFirst)
        {
            var o = RunTheRequestBeforeTheFill(g2Latency: 0, "alt", frames: 130, pollsHostFirst);

            Assert.IsTrue(o.Served, "precondition: the host served the full state");
            Assert.IsFalse(o.ServedWhenTheRequestWasHandled, "the host served the full state as it took the request");
            Assert.IsTrue(o.HolesSealedAtTheServe, $"the slots lost [{string.Join(",", o.HolesBeforeTheRequest)}] are not all filled and sealed when the host serves");
        }

        // A request after the host has run its disconnect fill for the player is served as it is taken: a new app two
        // frames after the drop, and a guest reconnected within the session.
        [TestCase(true)]
        [TestCase(false)]
        public void ARequestAfterTheFill_IsServedAsItIsTaken(bool cold)
        {
            var o = RunAGuest(latency: 0, hold: 2, extraDelay: 0, "alt", cold, frames: GuestDropFrame + 40);

            Assert.IsTrue(o.Served, "precondition: the host served the full state");
            Assert.IsTrue(o.ServedWhenTheRequestWasHandled, "the host held the request");
        }

        // A request sent straight to the host, right after g1's link fails.
        static ReconnectRequestMessage RequestFor(TestPeer old) => new ReconnectRequestMessage
        {
            SessionMagic = (long)SessionMagicField.GetValue(old.NetworkService),
            PlayerId = old.LocalPlayerId,
            DeviceId = "",
            ReconnectToken = (long)ReconnectTokenField.GetValue(old.NetworkService),
        };

        static List<INetworkMessage> Drain(TestTransport transport)
        {
            var received = new List<INetworkMessage>();
            Action<int, byte[], int> handler = (peer, data, length) =>
            {
                var message = new MessageSerializer().Deserialize(data, length);
                if (message != null)
                    received.Add(message);
            };
            transport.OnDataReceived += handler;
            transport.PollEvents();
            transport.OnDataReceived -= handler;
            return received;
        }

        TestTransport SendTheRequestBeforeTheFill(TestPeer old)
        {
            old.Transport.Disconnect();
            Assert.AreEqual(1, _h.GetDisconnectedPlayerCount(), "precondition: the host holds g1's slot");
            var transport = new TestTransport();
            transport.Connect("localhost", 7777);
            transport.Send(0, new MessageSerializer().Serialize(RequestFor(old)), DeliveryMethod.ReliableOrdered);
            _h.UpdateHost();
            Assert.IsFalse(Drain(transport).Any(m => m is ReconnectAcceptMessage || m is ReconnectRejectMessage || m is FullStateResponseMessage),
                "precondition: the host held the request");
            return transport;
        }

        [Test]
        public void AHeldRequestWhosePeerDisconnects_IsNotAccepted([Values] bool pollsHostFirst)
        {
            _pollsHostFirst = pollsHostFirst;
            Start();
            var old = G1;
            var transport = SendTheRequestBeforeTheFill(old);

            transport.Disconnect();
            _h.UpdateHost();
            _h.UpdateHost();

            Assert.AreEqual(1, _h.GetDisconnectedPlayerCount(), "the host gave g1's slot to the request");
            var peer = _h.ColdReconnectGuest(old, new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
            Assert.IsTrue(peer.Transport.IsConnected, "a later request for the slot");
        }

        [Test]
        public void AHeldRequestPastTheReconnectWindow_IsRefused([Values] bool pollsHostFirst)
        {
            _pollsHostFirst = pollsHostFirst;
            Start();
            var old = G1;
            var transport = SendTheRequestBeforeTheFill(old);
            var pool = (DisconnectedPlayerInfo[])DisconnectedPoolField.GetValue(Host.NetworkService);
            var info = pool.Single(i => i.IsActive && i.PlayerId == old.LocalPlayerId);
            info.DisconnectTimeMs -= new SessionConfig().ReconnectTimeoutMs + 1000;

            _h.UpdateHost();

            var replies = Drain(transport);
            Assert.IsFalse(replies.Any(m => m is ReconnectAcceptMessage), "the held request was accepted");
            var reject = replies.OfType<ReconnectRejectMessage>().SingleOrDefault();
            Assert.IsNotNull(reject, "no refusal came back");
            Assert.AreEqual((byte)ReconnectRejectReason.TimedOut, reject.Reason);
        }
    }
}
