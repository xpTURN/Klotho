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
    /// A peer-to-peer peer whose next command lands on a tick it already holds a command for — piled there when its
    /// extra delay drops, by the late-join floor, or by a second call for the same tick — sends the command it holds
    /// instead, so a peer that missed the held one, away while it went out, takes what every other peer runs. A real
    /// command over its own unsealed empty one replaces it and goes out as it is. The host does not relay a guest's
    /// command for a slot where it holds another command of that guest, so a peer that sends past its engine cannot
    /// split the peers either. Every peer runs the same command at every tick, and none reports a desync.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class P2PHeldSlotCommandTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // A reconnect, a cold reconnect or a late join: its frame, the frames after it, and the ticks compared at the end.
        const int EventFrame = 120;
        const int FramesAfter = 700;
        const int EndTicksCompared = 10;
        // A command sent past the engine: how far ahead of its engine's tick, its sequence number, and the frames after the
        // host registers the catch-up that the second one goes out.
        const int DirectLead = 30;
        const int DirectSeq = 777777;
        const int SecondAfterRegistration = 2;
        // The drop of the recommended extra delay that piles the next commands on one tick.
        const int PileDrop = 6;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);
        static readonly FieldInfo LateJoinCatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo LastResyncResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo LastCorrectiveResetMsField = typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv);
        static readonly FieldInfo LastResyncFailureReportMsField = typeof(KlothoEngine).GetField("_lastResyncFailureReportMs", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo TransportField = typeof(KlothoNetworkService).GetField("_transport", Priv);
        static readonly FieldInfo ServiceLoggerField = typeof(KlothoNetworkService).GetField("_logger", Priv);
        static readonly MethodInfo HandleCommandMessageMethod = typeof(KlothoNetworkService).GetMethod("HandleCommandMessage", Priv);

        sealed class InfoLog : IKLogger
        {
            public readonly List<string> Messages = new List<string>();
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Information;
            public void Log(KLogLevel level, string message, Exception exception) => Messages.Add(message ?? string.Empty);
        }

        InfoLog _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];
        TestPeer G2 => _h.Guests[1];
        int _seqBase;

        [SetUp]
        public void RequireReflectedMembers()
        {
            foreach (var field in new[] { SnapshotsField, LateJoinCatchupsField, LastTransportReconnectField, LastResyncResponseTimeField,
                         LastCorrectiveResetMsField, LastResyncFailureReportMsField, LastSentCmdTickField, InputBufferField, TransportField,
                         ServiceLoggerField })
                Assert.IsNotNull(field, "a reflected field is missing");
            Assert.IsNotNull(HandleCommandMessageMethod, "a reflected method is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void Start(int joinDelayTicks)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new InfoLog();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = joinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _seqBase = 0;
            _log.Messages.Clear();
        }

        static ColdReconnectACommand RealCommand(int seq)
        {
            var command = CommandPool.Get<ColdReconnectACommand>();
            command.Seq = seq;
            return command;
        }

        static byte[] Bytes(ICommand command)
        {
            var data = new byte[command.GetSerializedSize()];
            var writer = new SpanWriter(data);
            command.Serialize(ref writer);
            return data;
        }

        static ICommand HeldCommand(TestPeer peer, int tick) => ((InputBuffer)InputBufferField.GetValue(peer.Engine)).GetCommand(tick, peer.LocalPlayerId);

        // The payloads of `sender`'s own commands as they reach `receiver`'s transport, by tick.
        sealed class Sent
        {
            public readonly Dictionary<int, List<byte[]>> ByTick = new Dictionary<int, List<byte[]>>();

            public Sent(TestPeer sender, TestPeer receiver)
            {
                var serializer = new MessageSerializer();
                int playerId = sender.LocalPlayerId;
                receiver.Transport.DropIncoming = (from, data) =>
                {
                    if (serializer.Deserialize(data) is CommandMessage message && message.PlayerId == playerId)
                    {
                        if (!ByTick.TryGetValue(message.Tick, out var list))
                            ByTick[message.Tick] = list = new List<byte[]>();
                        list.Add(message.CommandDataSpan.ToArray());
                    }
                    return false;
                };
            }
        }

        // ── T1′: what a peer sends for a slot it holds ──

        // The host or a guest calls InputCommand twice for one tick; the second command differs from the first.
        TestPeer TwoCommandsForOneTick(bool fromHost, out int tick, out Sent sent)
        {
            Start(120);
            var sender = fromHost ? Host : G1;
            sent = new Sent(sender, fromHost ? G2 : Host);
            sender.Engine.InputCommand(RealCommand(1));
            tick = (int)LastSentCmdTickField.GetValue(sender.Engine);
            sender.Engine.InputCommand(RealCommand(2));
            Assert.AreEqual(tick, (int)LastSentCmdTickField.GetValue(sender.Engine), "precondition: both commands are for one tick");
            return sender;
        }

        [Test]
        public void AGuestsSecondCommandForAHeldSlot_SendsTheCommandItHolds()
        {
            var guest = TwoCommandsForOneTick(fromHost: false, out int tick, out var sent);
            var held = HeldCommand(guest, tick) as ColdReconnectACommand;
            Assert.IsNotNull(held, "precondition: the guest holds a real command at the tick");
            Assert.AreEqual(1, held.Seq, "the guest keeps the first command (keep-first)");
            Assert.AreEqual(2, sent.ByTick[tick].Count, "both calls send");
            foreach (var payload in sent.ByTick[tick])
                CollectionAssert.AreEqual(Bytes(held), payload, "a peer that takes either send runs what the guest runs");
        }

        [Test]
        public void AHostsSecondCommandForAHeldSlot_SendsTheCommandItHolds()
        {
            var host = TwoCommandsForOneTick(fromHost: true, out int tick, out var sent);
            var held = HeldCommand(host, tick) as ColdReconnectACommand;
            Assert.IsNotNull(held, "precondition: the host holds a real command at the tick");
            Assert.AreEqual(1, held.Seq, "the host keeps the first command (keep-first)");
            Assert.AreEqual(2, sent.ByTick[tick].Count, "both calls send");
            foreach (var payload in sent.ByTick[tick])
                CollectionAssert.AreEqual(Bytes(held), payload, "a peer that takes either send runs what the host runs");
        }

        [Test]
        public void AGuestsRealCommandOverItsUnsealedEmpty_GoesOutAsItIs()
        {
            Start(120);
            var sent = new Sent(G1, Host);
            G1.Engine.InputCommand(CommandPool.Get<EmptyCommand>());
            int tick = (int)LastSentCmdTickField.GetValue(G1.Engine);
            Assert.IsInstanceOf<EmptyCommand>(HeldCommand(G1, tick), "precondition: the guest holds its empty command");
            G1.Engine.InputCommand(RealCommand(1));
            Assert.AreEqual(tick, (int)LastSentCmdTickField.GetValue(G1.Engine), "precondition: both commands are for one tick");

            var held = HeldCommand(G1, tick) as ColdReconnectACommand;
            Assert.IsNotNull(held, "the real command replaces the unsealed empty one");
            Assert.AreEqual(2, sent.ByTick[tick].Count, "both calls send");
            CollectionAssert.AreEqual(Bytes(held), sent.ByTick[tick][1], "the real command goes out as it is");
            for (int i = 0; i < 10; i++)
                _h.Tick();
            Assert.IsInstanceOf<ColdReconnectACommand>(((InputBuffer)InputBufferField.GetValue(Host.Engine)).GetCommand(tick, G1.LocalPlayerId),
                "the host takes the real command too");
        }

        // A reliable command goes to the tick after the guest's last own slot; a sealed fill of the host's may hold it.
        [Test]
        public void AGuestsReliableCommandForAHeldSlot_GoesOutAsItIs()
        {
            Start(120);
            var sent = new Sent(G1, Host);
            G1.Engine.InputCommand(RealCommand(1));
            int tick = (int)LastSentCmdTickField.GetValue(G1.Engine) + 1;
            var fill = CommandPool.Get<EmptyCommand>();
            fill.PlayerId = G1.LocalPlayerId;
            fill.Tick = tick;
            var buffer = (InputBuffer)InputBufferField.GetValue(G1.Engine);
            buffer.AddCommand(fill);
            buffer.SealEmpty(tick, G1.LocalPlayerId);
            var reliable = CommandPool.Get<InboundProbeReliableCommand>();
            reliable.SequenceNumber = 1;
            byte[] reliableBytes;
            {
                reliable.PlayerId = G1.LocalPlayerId;
                reliable.Tick = tick;
                reliableBytes = Bytes(reliable);
            }
            G1.Engine.InputCommand(reliable);

            CollectionAssert.AreEqual(reliableBytes, sent.ByTick[tick].Single(), "a reliable command is kept by sequence number and goes out as it is");
        }

        // ── T2: every peer runs the same command ──

        static IEnumerable<TestCaseData> SecondCommands()
        {
            foreach (string ev in new[] { "reconnect", "cold", "late" })
                foreach (int link in new[] { 4, 8 })
                {
                    yield return new TestCaseData(ev, link, "direct", 0);
                    foreach (string src in new[] { "pileGuest", "pileHost" })
                        foreach (int off in PileOffsets(ev, link, src))
                            yield return new TestCaseData(ev, link, src, off);
                }
        }

        // Frames after the event at which the pile straddles the host's registration of the catch-up.
        static int[] PileOffsets(string ev, int link, string src)
        {
            if (ev != "reconnect")
                return new[] { -3, 0 };
            if (link == 4)
                return src == "pileGuest" ? new[] { 0, 3 } : new[] { 3, 6 };
            return new[] { 6, 9 };
        }

        // ev: g1 reconnects within the session, g1's app restarts to reconnect (cold), or a third guest joins late, at
        // EventFrame; the guest that comes back or joins has a link of `link` frames. path: g2 sends a command DirectLead ticks
        // past its engine, through its network service, at the event, and another command for that tick SecondAfterRegistration
        // frames after the host registers the catch-up (direct); or the extra delay of g2 (pileGuest) or of the host (pileHost)
        // drops by PileDrop `off` frames after the event, so its next commands pile on one tick.
        [TestCaseSource(nameof(SecondCommands))]
        public void ASecondCommandForAHeldSlot_EveryPeerRunsTheSameCommand(string ev, int link, string path, int off)
        {
            bool late = ev == "late", cold = ev == "cold", inSession = !late && !cold;
            Start(late ? 10 : 120);
            foreach (var p in _h.AllPeers)
                SendInputs(p);
            int desyncs = 0;
            var source = path == "pileHost" ? Host : G2;
            var ran = new Ran(source.LocalPlayerId);
            void Watch(TestPeer peer)
            {
                var p = peer;
                p.Engine.OnDesyncDetected += (l, r) => desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
                ran.Watch(p);
            }
            foreach (var peer in _h.AllPeers)
                Watch(peer);
            int baseDelay = Math.Min(2 * link + 2, 25);
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(baseDelay, ExtraDelaySource.DynamicPush);
            int common = baseDelay;
            if (inSession)
            {
                G1.Transport.LinkLatencyFrames = link;
                G1.NetworkService.OnReconnected += () => G1.Engine.ApplyExtraDelay(common, ExtraDelaySource.DynamicPush);
            }
            var receiver = path == "pileHost" ? G2 : Host;
            var sent = new Sent(source, receiver);
            var old = G1;
            TestPeer target = late ? null : G1;
            int targetPlayer = late ? int.MinValue : G1.LocalPlayerId;
            int pileFrame = EventFrame + off, regFrame = -1, directTick = int.MinValue, pileTick = int.MinValue;
            bool secondSent = false;
            for (int frame = 1; frame <= EventFrame + FramesAfter; frame++)
            {
                if (path == "direct" && frame == EventFrame + (inSession ? 1 : -5))
                    directTick = SendPastTheEngine(G2, G2.Engine.CurrentTick + G2.Engine.InputDelay + G2.Engine.RecommendedExtraDelay + DirectLead, DirectSeq);
                if (path == "direct" && !secondSent && regFrame >= 0 && frame == regFrame + SecondAfterRegistration)
                {
                    Assert.Less((int)LastSentCmdTickField.GetValue(G2.Engine), directTick, "precondition: g2's engine has not reached the tick");
                    SendPastTheEngine(G2, directTick, DirectSeq + 1);
                    secondSent = true;
                }
                if (path != "direct" && frame == pileFrame)
                {
                    pileTick = (int)LastSentCmdTickField.GetValue(source.Engine);
                    common = Math.Max(0, baseDelay - PileDrop);
                    source.Engine.ApplyExtraDelay(common, ExtraDelaySource.DynamicPush);
                }
                if (cold)
                {
                    if (frame == EventFrame - 10)
                        old.Transport.Disconnect();
                    if (frame == EventFrame)
                    {
                        target = _h.ColdReconnectGuest(old, new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                        targetPlayer = target.LocalPlayerId;
                        target.Transport.LinkLatencyFrames = link;
                        Watch(target);
                        SendInputs(target);
                    }
                }
                else if (late)
                {
                    if (frame == EventFrame)
                    {
                        target = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: false, deterministicHash: true);
                        targetPlayer = target.LocalPlayerId;
                        target.Transport.LinkLatencyFrames = link;
                        Watch(target);
                        SendInputs(target);
                    }
                }
                else if (frame == EventFrame)
                {
                    G1.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(G1.NetworkService, long.MaxValue / 4);
                }
                if (inSession && frame == EventFrame + 2)
                    LastTransportReconnectField.SetValue(G1.NetworkService, 0L);
                _h.Tick();
                if (inSession)
                    RunWhileDisconnected(G1);
                AgeTheHostsWallClockCooldowns();
                if (regFrame < 0 && frame >= EventFrame && target != null && CatchupOf(Host, targetPlayer) != null)
                    regFrame = frame;
            }

            var all = _h.AllPeers.ToList();
            int upTo = all.Min(p => p.Engine.LastVerifiedTick);
            string form = $"[{ev} link {link} {path} off {off}] registered at frame {regFrame}";
            Assert.GreaterOrEqual(regFrame, 0, $"precondition: the host registered the catch-up {form}");
            if (path == "direct")
            {
                Assert.IsTrue(secondSent, $"precondition: g2 sent the second command {form}");
                Assert.IsTrue(sent.ByTick.TryGetValue(directTick, out var payloads) && payloads.Count >= 2
                              && !payloads[0].SequenceEqual(payloads[1]), $"precondition: the host got two different commands for the tick {form}");
            }
            else
                Assert.IsTrue(sent.ByTick.Any(kv => kv.Key >= pileTick && kv.Key <= pileTick + PileDrop && kv.Value.Count >= 2),
                    $"precondition: the {path} source sent more than one command for a tick it piled on {form}");
            Assert.AreEqual(0, ran.Differing(upTo, all, out string sample), $"ticks the peers ran different commands of player {source.LocalPlayerId} at {form}: {sample}");
            Assert.AreEqual(0, desyncs, $"desyncs {form}");
            Assert.AreEqual(0, EndTicksDiffering(all, EndTicksCompared), $"ticks the peers hold different states for at the end {form}");
        }

        void SendInputs(TestPeer peer)
        {
            int n = 0;
            int baseSeq = ++_seqBase * 100000;
            peer.Engine.OnPreTick += tick =>
            {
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

        static int SendPastTheEngine(TestPeer from, int tick, int seq)
        {
            var command = CommandPool.Get<ColdReconnectACommand>();
            command.Seq = seq;
            command.PlayerId = from.LocalPlayerId;
            command.Tick = tick;
            from.NetworkService.SendCommand(command);
            return tick;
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

        static LateJoinCatchupInfo CatchupOf(TestPeer host, int playerId)
        {
            foreach (var e in ((Dictionary<int, LateJoinCatchupInfo>)LateJoinCatchupsField.GetValue(host.NetworkService)).Values)
                if (e.PlayerId == playerId)
                    return e;
            return null;
        }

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

        // Per peer, the command of one player each tick ran with last. The harness folds the commands' types only, so a
        // command that differs in content alone shows here and not in the state.
        sealed class Ran
        {
            readonly Dictionary<TestPeer, Dictionary<int, string>> _byPeer = new Dictionary<TestPeer, Dictionary<int, string>>();
            readonly int _playerId;

            public Ran(int playerId) { _playerId = playerId; }

            public void Watch(TestPeer peer)
            {
                var map = new Dictionary<int, string>();
                _byPeer[peer] = map;
                var previous = peer.Simulation.OnTickCommands;
                peer.Simulation.OnTickCommands = (tick, commands) =>
                {
                    previous?.Invoke(tick, commands);
                    string sig = "none";
                    foreach (var c in commands)
                    {
                        if (c.PlayerId != _playerId) continue;
                        sig = c is ColdReconnectACommand a ? "A" + a.Seq : c is ColdReconnectBCommand b ? "B" + b.Seq : c.GetType().Name;
                        break;
                    }
                    map[tick] = sig;
                };
            }

            // Ticks up to `upTo` that every peer ran, at which the peers ran different commands.
            public int Differing(int upTo, List<TestPeer> peers, out string sample)
            {
                int differ = 0;
                var samples = new List<string>();
                var maps = peers.Where(p => _byPeer.ContainsKey(p)).Select(p => _byPeer[p]).ToList();
                int from = maps.Where(m => m.Count > 0).Select(m => m.Keys.Min()).DefaultIfEmpty(0).Max();
                for (int t = from; t <= upTo; t++)
                {
                    var sigs = maps.Select(m => m.TryGetValue(t, out var s) ? s : "?").ToList();
                    if (sigs.Contains("?") || sigs.Distinct().Count() == 1)
                        continue;
                    differ++;
                    if (samples.Count < 3)
                        samples.Add($"{t}:{string.Join("/", sigs)}");
                }
                sample = string.Join("; ", samples);
                return differ;
            }
        }

        // ── T6: allocation ──

        // Sending the held command for a held slot, and the host's check of a guest's command for a held slot, allocate
        // nothing.
        [Test]
        public void TheHeldSlotSend_AndTheRelayCheck_AllocateNothing()
        {
            Start(120);
            G1.Engine.InputCommand(RealCommand(1));
            int tick = (int)LastSentCmdTickField.GetValue(G1.Engine);
            for (int i = 0; i < 10; i++)
                _h.Tick();
            var hostHeld = ((InputBuffer)InputBufferField.GetValue(Host.Engine)).GetCommand(tick, G1.LocalPlayerId);
            Assert.IsInstanceOf<ColdReconnectACommand>(hostHeld, "precondition: the host holds the guest's command at the tick");
            G1.Engine.InputCommand(RealCommand(1));
            int heldTick = (int)LastSentCmdTickField.GetValue(G1.Engine);
            Assert.IsInstanceOf<ColdReconnectACommand>(HeldCommand(G1, heldTick), "precondition: the guest holds a real command at its last sent tick");

            var arrival = new ColdReconnectACommand { PlayerId = G1.LocalPlayerId, Tick = tick, Seq = 2 };
            var same = new ColdReconnectACommand { PlayerId = G1.LocalPlayerId, Tick = tick, Seq = 1 };
            var message = new CommandMessage { Tick = tick, PlayerId = G1.LocalPlayerId, SenderTick = tick, CommandData = Bytes(arrival) };
            message.CommandDataLength = message.CommandData.Length;
            var take = (Action<CommandMessage, int>)HandleCommandMessageMethod.CreateDelegate(typeof(Action<CommandMessage, int>), Host.NetworkService);
            int guestPeerId = G1.Transport.LocalPeerId;

            var guestTransport = TransportField.GetValue(G1.NetworkService);
            var hostTransport = TransportField.GetValue(Host.NetworkService);
            var guestLogger = ServiceLoggerField.GetValue(G1.NetworkService);
            var hostLogger = ServiceLoggerField.GetValue(Host.NetworkService);
            TransportField.SetValue(G1.NetworkService, new FakeTransport());
            TransportField.SetValue(Host.NetworkService, new FakeTransport());
            ServiceLoggerField.SetValue(G1.NetworkService, null);
            ServiceLoggerField.SetValue(Host.NetworkService, null);
            try
            {
                bool other = false, sameOther = false;
                void Round()
                {
                    for (int i = 0; i < 200; i++)
                    {
                        var command = CommandPool.Get<ColdReconnectACommand>();
                        command.Seq = 3;
                        G1.Engine.InputCommand(command);
                        other |= Host.Engine.HoldsOtherCommandThan(arrival);
                        sameOther |= Host.Engine.HoldsOtherCommandThan(same);
                        take(message, guestPeerId);
                    }
                }

                Round();
                Assert.AreEqual(heldTick, (int)LastSentCmdTickField.GetValue(G1.Engine), "precondition: every call lands on the held tick");
                Assert.IsTrue(other, "precondition: the host holds another command than the arrival");
                Assert.IsFalse(sameOther, "precondition: the host holds the same command as the copy");
                long bytes = AllocProbe.SmallestWindow(() =>
                {
                    for (int i = 0; i < 5; i++)
                        Round();
                });
                Assert.AreEqual(0, bytes, "bytes allocated sending the held command and checking a guest's command for a held slot");
            }
            finally
            {
                TransportField.SetValue(G1.NetworkService, guestTransport);
                TransportField.SetValue(Host.NetworkService, hostTransport);
                ServiceLoggerField.SetValue(G1.NetworkService, guestLogger);
                ServiceLoggerField.SetValue(Host.NetworkService, hostLogger);
            }
        }
    }
}
