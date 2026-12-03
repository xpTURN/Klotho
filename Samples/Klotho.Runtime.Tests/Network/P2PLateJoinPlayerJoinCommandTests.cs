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
    /// <summary>
    /// Peer-to-peer late join — the host sends the late joiner's PlayerJoinCommand to every peer, the late joiner
    /// included, and again in the catch-up of any peer whose catch-up reaches the join tick. Each peer holds the
    /// command once on the join tick and runs that tick with the host's command list, whichever of the two it took
    /// first and whether the late joiner was built inside the connection's completion callback or after it.
    /// </summary>
    [TestFixture]
    public class P2PLateJoinPlayerJoinCommandTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        static readonly FieldInfo InputBufferField = typeof(KlothoEngine).GetField("_inputBuffer", Priv);
        static readonly FieldInfo SystemCommandsField = typeof(InputBuffer).GetField("_systemCommands", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);
        static readonly int JoinTypeId = new PlayerJoinCommand().CommandTypeId;

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];

        static InputBuffer Buffer(KlothoEngine engine) => (InputBuffer)InputBufferField.GetValue(engine);

        static int JoinsAt(KlothoEngine engine, int tick)
            => Buffer(engine).GetCommandList(tick).Count(c => c is PlayerJoinCommand);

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

        static string Describe(ICommand c)
            => c is IReliableCommand r ? $"{c.CommandTypeId}:{c.PlayerId}:{r.SequenceNumber}" : $"{c.CommandTypeId}:{c.PlayerId}";

        // The commands a peer runs on the tick, in the order it runs them.
        static string CommandList(KlothoEngine engine, int tick)
            => string.Join(" ", Buffer(engine).GetCommandList(tick).Select(Describe));

        void Start(bool commandHash, int lateJoinDelayTicks = -1)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            if (lateJoinDelayTicks >= 0)
                _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = lateJoinDelayTicks });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            Host.Simulation.UseDeterministicHash = commandHash;
            foreach (var g in _h.Guests)
                g.Simulation.UseDeterministicHash = commandHash;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            TestTransport.Reset();
        }

        void AssertNoErrors()
        {
            var errors = _log.Entries.Where(e => e.Level == KLogLevel.Error).Select(e => e.Message).Take(3);
            Assert.AreEqual(0, _log.CountAt(KLogLevel.Error), "errors: " + string.Join(" | ", errors));
        }

        // What a peer's transport receives about the join: the host's broadcast of the command, and the ranges of
        // the catch-up batches.
        sealed class Received
        {
            readonly MessageSerializer _serializer = new MessageSerializer();
            readonly List<(int Start, int Count)> _batches = new List<(int, int)>();
            int _joinBroadcasts;

            public Received(TestTransport transport)
            {
                transport.OnDataReceived += (peerId, data, length) =>
                {
                    var message = _serializer.Deserialize(data, length);
                    if (message is CommandMessage command && command.CommandDataSpan.Length >= 4
                        && BitConverter.ToInt32(command.CommandDataSpan) == JoinTypeId)
                        _joinBroadcasts++;
                    else if (message is SpectatorInputMessage batch)
                        _batches.Add((batch.StartTick, batch.TickCount));
                };
            }

            public void AssertBothCarried(int joinTick, string receiver)
            {
                Assert.AreEqual(1, _joinBroadcasts, $"precondition: the {receiver} received the host's broadcast of the join");
                Assert.IsTrue(_batches.Any(b => b.Start <= joinTick && joinTick < b.Start + b.Count),
                    $"precondition: a catch-up batch carried the join tick {joinTick} to the {receiver}");
            }
        }

        // Watches the join tick on a receiver and on the host, frame by frame: how many PlayerJoinCommands each
        // holds there, and both command lists at the first frame the receiver has verified past the tick — before
        // either buffer drops it.
        sealed class JoinTickWatch
        {
            readonly KlothoEngine _receiver;
            readonly KlothoEngine _host;
            int _receiverHolds;
            int _hostHolds;
            string _receiverList;
            string _hostList;

            public int JoinTick { get; private set; } = -1;

            public JoinTickWatch(KlothoEngine receiver, KlothoEngine host)
            {
                _receiver = receiver;
                _host = host;
            }

            public void Sample()
            {
                if (JoinTick < 0)
                    JoinTick = FindJoinTick(_host);
                if (JoinTick < 0)
                    return;
                _receiverHolds = Math.Max(_receiverHolds, JoinsAt(_receiver, JoinTick));
                _hostHolds = Math.Max(_hostHolds, JoinsAt(_host, JoinTick));
                if (_receiverList == null && _receiver.LastVerifiedTick > JoinTick)
                {
                    _receiverList = CommandList(_receiver, JoinTick);
                    _hostList = CommandList(_host, JoinTick);
                }
            }

            public void AssertHoldsOnce(string receiver)
            {
                Assert.GreaterOrEqual(JoinTick, 0, "precondition: the host placed the join");
                Assert.AreEqual(1, _hostHolds, "precondition: the host holds the join once");
                Assert.AreEqual(1, _receiverHolds, $"the {receiver} does not hold the join exactly once on the join tick");
                Assert.IsNotNull(_receiverList, $"the {receiver} did not verify past the join tick while it was watched");
                Assert.AreEqual(_hostList, _receiverList, $"the {receiver} runs the join tick with a command list other than the host's");
            }
        }

        void RunUntilActive(TestPeer late, JoinTickWatch watch, int framesAfter)
        {
            for (int i = 0; i < 200 && (late.Phase != SessionPhase.Playing || _h.IsCatchingUp(late)); i++)
            {
                _h.Tick();
                watch.Sample();
            }
            Assert.IsTrue(late.Phase == SessionPhase.Playing && !_h.IsCatchingUp(late), "precondition: late joiner active");
            for (int i = 0; i < framesAfter; i++)
            {
                _h.Tick();
                watch.Sample();
            }
        }

        [Test]
        public void ALateJoiner_HoldsItsPlayerJoinCommandOnce_AndRunsTheJoinTickWithTheHostsCommandList()
        {
            Start(commandHash: false);
            var late = _h.AddLateJoinGuest();
            var received = new Received(late.Transport);
            var watch = new JoinTickWatch(late.Engine, Host.Engine);
            _h.PumpMessages(20);
            watch.Sample();
            RunUntilActive(late, watch, framesAfter: 40);

            received.AssertBothCarried(watch.JoinTick, "late joiner");
            watch.AssertHoldsOnce("late joiner");
        }

        // The guest's full state is served before the other player joins, and a short join delay puts the join tick
        // inside the guest's catch-up.
        [Test]
        public void AResyncedGuest_WhoseCatchupCarriesAnotherPlayersJoinTick_HoldsThatPlayerJoinCommandOnce()
        {
            Start(commandHash: false, lateJoinDelayTicks: 2);
            var received = new Received(G1.Transport);
            int resyncTick = -1;
            G1.Engine.OnResyncCompleted += t =>
            {
                if (resyncTick < 0)
                    resyncTick = t;
            };
            RequestResyncMethod.Invoke(G1.Engine, null);
            _h.PumpMessages(6);
            Assert.GreaterOrEqual(resyncTick, 0, "precondition: the resync completed before the late join");

            _h.AddLateJoinGuest();
            var watch = new JoinTickWatch(G1.Engine, Host.Engine);
            _h.PumpMessages(20);
            watch.Sample();
            for (int i = 0; i < 80; i++)
            {
                _h.Tick();
                watch.Sample();
            }

            received.AssertBothCarried(watch.JoinTick, "resynced guest");
            watch.AssertHoldsOnce("resynced guest");
        }

        // Built inside the callback, the late joiner subscribes while the poll that brought the full state still
        // delivers the host's later messages, the broadcast of its join among them.
        [Test]
        public void ALateJoinerBuiltInsideTheConnectionCallback_HoldsItsPlayerJoinCommandOnce_AndDoesNotDesync()
        {
            Start(commandHash: true);
            var transport = new TestTransport();
            var received = new Received(transport);
            var late = _h.ConnectLateJoinGuest(transport, insideConnectionCallback: true, deterministicHash: true);
            var watch = new JoinTickWatch(late.Engine, Host.Engine);
            watch.Sample();
            RunUntilActive(late, watch, framesAfter: 60);

            received.AssertBothCarried(watch.JoinTick, "late joiner");
            watch.AssertHoldsOnce("late joiner");
            AssertNoErrors();
            Assert.GreaterOrEqual(late.Engine.LastVerifiedTick, watch.JoinTick + 30, "the late joiner stopped verifying");
        }

        // Built after the poll, the late joiner was not yet subscribed when the broadcast arrived, and takes its join
        // from the catch-up alone.
        [Test]
        public void ALateJoinerBuiltAfterTheConnectionsPoll_HoldsItsPlayerJoinCommandOnce_AndDoesNotDesync()
        {
            Start(commandHash: true);
            var transport = new TestTransport();
            var received = new Received(transport);
            var late = _h.ConnectLateJoinGuest(transport, insideConnectionCallback: false, deterministicHash: true);
            var watch = new JoinTickWatch(late.Engine, Host.Engine);
            watch.Sample();
            RunUntilActive(late, watch, framesAfter: 60);

            received.AssertBothCarried(watch.JoinTick, "late joiner");
            watch.AssertHoldsOnce("late joiner");
            AssertNoErrors();
            Assert.GreaterOrEqual(late.Engine.LastVerifiedTick, watch.JoinTick + 30, "the late joiner stopped verifying");
        }
    }
}
