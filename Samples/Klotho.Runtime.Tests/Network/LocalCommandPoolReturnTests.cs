using System;
using System.Collections;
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
    /// A peer-to-peer peer hands the commands it sends back to <see cref="CommandPool"/>: the network service serializes
    /// the command, processes its own copy and returns the instance it was given. The empty command the service reuses
    /// for its own fills never goes to the pool. A confirmed command the input buffer drops as a duplicate goes back too.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class LocalCommandPoolReturnTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo LastSentCmdTickField = typeof(KlothoEngine).GetField("_lastSentCmdTick", Priv);
        static readonly MethodInfo HandleCommandReceivedMethod = typeof(KlothoEngine).GetMethod("HandleCommandReceived", Priv);
        static readonly FieldInfo EmptyCommandCacheField = typeof(KlothoNetworkService).GetField("_emptyCommandCache", Priv);
        static readonly FieldInfo PoolsField = typeof(CommandPool).GetField("_pools", BindingFlags.NonPublic | BindingFlags.Static);
        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);

        const int Warmup = 400;
        const int Frames = 4000;

        sealed class NullLog : IKLogger
        {
            public bool IsEnabled(KLogLevel level) => false;
            public void Log(KLogLevel level, string message, Exception exception) { }
        }

        KlothoTestHarness _h;

        [TearDown]
        public void TearDown()
        {
#if DEBUG
            CommandPool.SetDiagnosticLogger(null);
#endif
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        // The instances the pool holds for one command type, read without renting any.
        static List<ICommand> Pooled(int commandTypeId)
        {
            var pools = (IDictionary)PoolsField.GetValue(null);
            return pools.Contains(commandTypeId) ? ((Stack<ICommand>)pools[commandTypeId]).ToList() : new List<ICommand>();
        }

        static void Drain(int commandTypeId)
        {
            var pools = (IDictionary)PoolsField.GetValue(null);
            if (pools.Contains(commandTypeId))
                ((Stack<ICommand>)pools[commandTypeId]).Clear();
        }

        static bool InAnyBuffer(KlothoTestHarness h, ICommand command)
        {
            foreach (var peer in h.AllPeers)
                if (Buffer(peer.Engine).GetCommandList(command.Tick).Any(c => ReferenceEquals(c, command)))
                    return true;
            return false;
        }

        void Start(int guests)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _h = new KlothoTestHarness(new NullLog());
            _h.CreateHost(4);
            for (int i = 0; i < guests; i++)
                _h.AddGuest();
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
        }

        // ── Sent commands ────────────────────────────────────────────────────

        // Every peer sends one command a tick, rented from the pool as a game does. The pool hands the sent
        // commands out again, so the game sees a few instances, not one a send; nothing goes back twice.
        [TestCase("const")]
        [TestCase("oneshot")]
        public void P2P_SentCommandsGoBackToThePool(string form)
        {
            Start(2);
            var rented = new HashSet<ICommand>(ReferenceEqualityComparer.Instance);
            bool window = false;
            int sent = 0, seq = 0;
            foreach (var peer in _h.AllPeers)
            {
                var engine = peer.Engine;
                int b = ++seq * 100000, n = 0;
                engine.OnPreTick += tick =>
                {
                    ICommand c;
                    if (form == "oneshot") { var a = CommandPool.Get<ColdReconnectACommand>(); a.Seq = b + n++; c = a; }
                    else { var k = CommandPool.Get<ColdReconnectContinuousCommand>(); k.Seq = b; c = k; }
                    if (window) { rented.Add(c); sent++; }
                    engine.InputCommand(c);
                };
            }
            for (int i = 0; i < Warmup; i++)
                _h.Tick();
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            window = true;
            for (int f = 0; f < Frames; f++)
                _h.Tick();
            window = false;

            Assume.That(sent, Is.GreaterThanOrEqualTo(Frames), "precondition: the peers send");
            Assert.That(rented.Count, Is.LessThanOrEqualTo(sent / 10),
                $"the pool hands the sent commands out again ({rented.Count} instances for {sent} sends)");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "no sent command goes back twice or from outside the pool");
        }

        // The network service hands back the command it was given once its own copy is in the input buffer.
        [Test]
        public void TheService_HandsTheSentCommandBack()
        {
            Start(1);
            var guest = _h.Guests[0];
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            var command = CommandPool.Get<ColdReconnectACommand>();
            command.PlayerId = guest.LocalPlayerId;
            command.Tick = guest.CurrentTick + 10;
            command.Seq = 7;
            int tick = command.Tick, typeId = command.CommandTypeId;
            guest.NetworkService.SendCommand(command);

            var held = Buffer(guest.Engine).GetCommand(tick, guest.LocalPlayerId);
            Assume.That(held, Is.InstanceOf<ColdReconnectACommand>(), "precondition: the sender processed its own command");
            Assert.That(Pooled(typeId).Contains(command) || ReferenceEquals(held, command), Is.True,
                "the sent command is in the pool or is the one the input buffer holds");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "the sent command goes back once");
        }

        // A rise of the extra delay moves the next command ahead; the empty commands that fill the skipped ticks
        // go back to the pool too.
        [Test]
        public void TheForwardGapFill_HandsItsEmptyCommandsBack()
        {
            Start(1);
            var guest = _h.Guests[0];
            int emptyTypeId = new EmptyCommand().CommandTypeId;
            int before = (int)LastSentCmdTickField.GetValue(guest.Engine);
            guest.Engine.ApplyExtraDelay(6, ExtraDelaySource.DynamicPush);
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            // The pool holds one empty command, so the fill's first empty command is that one.
            Drain(emptyTypeId);
            var first = CommandPool.Get<EmptyCommand>();
            CommandPool.Return(first);
            var command = CommandPool.Get<ColdReconnectACommand>();
            command.Seq = 1;
            guest.Engine.InputCommand(command);
            int after = (int)LastSentCmdTickField.GetValue(guest.Engine);

            Assume.That(after - before, Is.GreaterThanOrEqualTo(3), "precondition: the command moved ahead over two ticks or more");
            Assume.That(first.PlayerId, Is.EqualTo(guest.LocalPlayerId), "precondition: the fill sent the pooled empty command");
            Assert.That(Pooled(emptyTypeId).Contains(first) || InAnyBuffer(_h, first), Is.True,
                "the fill's empty command is in the pool or is one an input buffer holds");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "the fill's empty commands go back once");
        }

        // The host hands back the PlayerJoinCommand it sends for a late joiner.
        [Test]
        public void TheHost_HandsThePlayerJoinCommandBack()
        {
            Start(1);
            int joinTypeId = new PlayerJoinCommand().CommandTypeId;
            // The pool holds one join command, so the one the host sends is that one.
            Drain(joinTypeId);
            var first = CommandPool.Get<PlayerJoinCommand>();
            CommandPool.Return(first);
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            bool added = false, back = false;
            int joined = -1;
            _h.Host.NetworkService.OnLateJoinPlayerAdded += (playerId, joinTick) =>
            {
                added = true;
                joined = playerId;
                back = Pooled(joinTypeId).Contains(first) || InAnyBuffer(_h, first);
            };
            _h.AddLateJoinGuest();
            for (int i = 0; i < 200 && !added; i++)
                _h.Tick();

            Assume.That(added, Is.True, "precondition: the host added the late joiner");
            Assume.That(first.JoinedPlayerId, Is.EqualTo(joined), "precondition: the host sent the pooled join command");
            Assert.That(back, Is.True, "the join command is in the pool or is one an input buffer holds");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "the join command goes back once");
        }

        // ── Duplicate arrivals ───────────────────────────────────────────────

        // A confirmed command for a slot the input buffer already holds is dropped and goes back to the pool, on
        // a network arrival and on a catchup alike.
        [TestCase("arrival")]
        [TestCase("catchup")]
        public void ADroppedDuplicate_GoesBackToThePool(string path)
        {
            Start(1);
            var host = _h.Host;
            int guestId = _h.Guests[0].LocalPlayerId;
            int tick = host.CurrentTick + 30;
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            var kept = CommandPool.Get<ColdReconnectACommand>();
            var dropped = CommandPool.Get<ColdReconnectACommand>();
            foreach (var c in new[] { kept, dropped })
            {
                c.PlayerId = guestId;
                c.Tick = tick;
                c.Seq = 5;
            }
            void Deliver(ICommand c)
            {
                if (path == "arrival")
                    HandleCommandReceivedMethod.Invoke(host.Engine, new object[] { c });
                else
                    host.Engine.ReceiveConfirmedCommand(c);
            }
            Deliver(kept);
            Assume.That(Buffer(host.Engine).GetCommand(tick, guestId), Is.SameAs(kept), "precondition: the first command is held");
            Deliver(dropped);

            Assert.That(Buffer(host.Engine).GetCommand(tick, guestId), Is.SameAs(kept), "the first command stays");
            Assert.That(CommandPool.Get<ColdReconnectACommand>(), Is.SameAs(dropped), "the pool hands the dropped duplicate out again");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "the dropped duplicate goes back once");
        }

        // ── The service's own fills ──────────────────────────────────────────

        static ICommand Cache(TestPeer peer) => (ICommand)EmptyCommandCacheField.GetValue(peer.NetworkService);

        // A peer whose link failed keeps running while it waits to reconnect.
        void Run(int frames, TestPeer offline = null)
        {
            for (int f = 0; f < frames; f++)
            {
                _h.Tick();
                if (offline != null && !offline.Transport.IsConnected && offline.Phase == SessionPhase.Playing)
                {
                    if (!_h.IsCatchingUp(offline))
                        offline.NetworkService.Update();
                    offline.Engine.Update(0.025f);
                }
                foreach (var peer in _h.AllPeers)
                {
                    var cache = Cache(peer);
                    if (Pooled(cache.CommandTypeId).Contains(cache) || InAnyBuffer(_h, cache))
                        _cacheEscapes++;
                    _cacheTicks.Add((peer, cache.PlayerId, cache.Tick));
                }
            }
        }

        // A link latency of two frames makes the reconnected guest fill its own slots (none at zero).
        const int InSessionLatency = 2;
        int _cacheEscapes;
        readonly HashSet<(TestPeer, int, int)> _cacheTicks = new HashSet<(TestPeer, int, int)>();

        int CacheSends(TestPeer peer) => _cacheTicks.Count(e => e.Item1 == peer && e.Item3 > 0);

        // The empty command a network service reuses for its own fills (a disconnected player's slots on the host,
        // a late joiner's or a reconnected guest's own slots before its first command) never reaches the pool or
        // an input buffer.
        [TestCase("proxy")]
        [TestCase("latejoin")]
        [TestCase("insession")]
        public void TheServicesReusedEmptyCommand_NeverGoesToThePool(string path)
        {
            Start(2);
            _cacheEscapes = 0;
            _cacheTicks.Clear();
            var ownership = new LogCapture();
#if DEBUG
            CommandPool.SetDiagnosticLogger(ownership);
#endif
            TestPeer filler;
            switch (path)
            {
                case "proxy":
                    filler = _h.Host;
                    var failed = _h.Guests[1];
                    failed.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(failed.NetworkService, long.MaxValue / 4);
                    Run(120, failed);
                    break;
                case "latejoin":
                    filler = _h.AddLateJoinGuest();
                    Run(400);
                    break;
                default:
                    filler = _h.Guests[0];
                    filler.Transport.LinkLatencyFrames = InSessionLatency;
                    Run(20);
                    filler.Transport.Disconnect();
                    LastTransportReconnectField.SetValue(filler.NetworkService, long.MaxValue / 4);
                    Run(40, filler);
                    LastTransportReconnectField.SetValue(filler.NetworkService, 0L);
                    Run(400, filler);
                    break;
            }

            Assume.That(CacheSends(filler), Is.GreaterThan(0), "precondition: the service filled with its reused empty command");
            Assert.That(_cacheEscapes, Is.EqualTo(0), "frames the reused empty command was in the pool or an input buffer");
            Assert.That(ownership.Entries.Count, Is.EqualTo(0), "the reused empty command is never handed to the pool");
        }
    }
}
