using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer session made some time after its connection completed, while the driver goes on polling the transport,
    /// as a game that loads a scene in between does. The session gets every message that came meanwhile, in order and before
    /// the ones that come after, so a late joiner, an app restarted to reconnect and a player who joins a room that has not
    /// started go on as if the session had been made at once.
    /// </summary>
    [TestFixture]
    public class P2PMessagesBeforeSessionTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int EndTicksCompared = 11;

        static readonly FieldInfo SnapshotsField = typeof(TestSimulation).GetField("_stateSnapshots", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestTransport _transport;
        int _desyncs, _resyncs, _early;
        TestPeer Host => _h.Host;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void Start(bool reliable = false)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = 10 });
            _h.WithParticipantTracking(trackReliableCommands: true);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            _desyncs = _resyncs = _early = 0;
            foreach (var peer in _h.AllPeers)
                Wire(peer);
            if (reliable)
            {
                Host.Engine.OnPreTick += tick =>
                {
                    Host.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>());
                };
            }
            for (int i = 0; i < 40; i++)
                _h.Tick();
        }

        void Wire(TestPeer p)
        {
            int seq = p.LocalPlayerId * 100000 + 50000;
            p.Engine.OnPreTick += tick =>
            {
                var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                c.Seq = seq++;
                p.Engine.InputCommand(c);
            };
            p.Engine.OnDesyncDetected += (l, r) => _desyncs++;
            p.Engine.OnResyncCompleted += t => { _resyncs++; p.Simulation.AlignTick(p.Engine.CurrentTick); };
        }

        static object Message(byte[] data) => new MessageSerializer().Deserialize(data, data.Length);

        // The peer comes in over a new link and its session is made `gap` frames after the connection completed.
        TestPeer ComeIn(bool cold, int gap, int link)
        {
            var guest = _h.Guests[0];
            if (cold)
            {
                typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv).SetValue(guest.NetworkService, long.MaxValue / 4);
                guest.Transport.Disconnect();
                for (int i = 0; i < 10; i++)
                    _h.Tick();
            }
            _transport = new TestTransport();
            _h.BeforeBuild = transport =>
            {
                transport.LinkLatencyFrames = link;
                void Count(int peerId, byte[] data, int length) => _early++;
                transport.OnDataReceived += Count;
                for (int i = 0; i < gap; i++)
                {
                    _h.Tick();
                    transport.PollEvents();
                }
                transport.OnDataReceived -= Count;
            };
            var peer = cold
                ? _h.ColdReconnectGuest(guest, _transport, insideConnectionCallback: false, deterministicHash: true)
                : _h.ConnectLateJoinGuest(_transport, insideConnectionCallback: false, deterministicHash: true);
            Assert.Greater(_early, 0, "precondition: messages came before the session was made");
            Wire(peer);
            return peer;
        }

        void AssertThePeersAgree(TestPeer peer)
        {
            string outcome = $"host at {Host.CurrentTick}/{Host.Engine.LastVerifiedTick}, the peer at {peer.CurrentTick}/{peer.Engine.LastVerifiedTick}, desyncs {_desyncs}, resyncs {_resyncs}, before the session {_early}";
            Assert.AreEqual(0, _desyncs, outcome);
            Assert.AreEqual(0, _resyncs, outcome);
            Assert.Less(Host.CurrentTick - Host.Engine.LastVerifiedTick, 30, $"the host verifies on — {outcome}");
            Assert.Less(Host.CurrentTick - peer.Engine.LastVerifiedTick, 40, $"the peer verifies on — {outcome}");
            var mine = (Dictionary<int, long>)SnapshotsField.GetValue(peer.Simulation);
            var hosts = (Dictionary<int, long>)SnapshotsField.GetValue(Host.Simulation);
            int upTo = Math.Min(peer.Engine.LastVerifiedTick, Host.Engine.LastVerifiedTick);
            for (int t = upTo - EndTicksCompared + 1; t <= upTo; t++)
                Assert.AreEqual(hosts[t], mine[t], $"the state at tick {t} — {outcome}");
        }

        [TestCase(false, 1, 0)]
        [TestCase(false, 20, 0)]
        [TestCase(false, 20, 4)]
        [TestCase(false, 200, 4)]
        [TestCase(true, 1, 0)]
        [TestCase(true, 20, 0)]
        [TestCase(true, 20, 4)]
        [TestCase(true, 200, 4)]
        public void ASessionMadeLater_GoesOnWithTheHost(bool cold, int gap, int link)
        {
            Start();
            var peer = ComeIn(cold, gap, link);
            for (int i = 0; i < 300; i++)
                _h.Tick();

            AssertThePeersAgree(peer);
        }

        // The driver polls the transport before the session's first update: a new message comes before the ones kept.
        [Test]
        public void AMessageThatComesBeforeTheFirstUpdate_RunsAfterTheKeptOnes([Values(false, true)] bool cold, [Values(5, 20)] int gap)
        {
            Start(reliable: true);
            var peer = ComeIn(cold, gap, link: 0);
            _h.TickExcept(peer);
            _transport.PollEvents();
            for (int i = 0; i < 300; i++)
                _h.Tick();

            AssertThePeersAgree(peer);
        }

        // An answer the session would send late reads as a round trip of that length on the host.
        [Test]
        public void APingThatCameBeforeTheSession_IsNotAnsweredLate()
        {
            Start();
            var pinged = new HashSet<int>();
            var answered = new List<int>();
            _transport = new TestTransport();
            _h.BeforeBuild = transport =>
            {
                transport.OnDataReceived += (peerId, data, length) =>
                {
                    if (Message(data) is PingMessage ping)
                        pinged.Add(ping.Sequence);
                };
                typeof(KlothoNetworkService).GetField("_lastPingTime", Priv).SetValue(Host.NetworkService, 0L);
                for (int i = 0; i < 20; i++)
                {
                    _h.Tick();
                    transport.PollEvents();
                }
            };
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                if (peerId == _transport.LocalPeerId && Message(data) is PongMessage pong)
                    answered.Add(pong.Sequence);
                return false;
            };
            _h.ConnectLateJoinGuest(_transport, insideConnectionCallback: false, deterministicHash: true);
            var before = pinged.ToList();
            Assert.IsNotEmpty(before, "precondition: the host pinged before the session was made");
            for (int i = 0; i < 20; i++)
                _h.Tick();

            CollectionAssert.IsEmpty(answered.Intersect(before), "pings answered late");
        }

        // The game leaves the room as it hears of the first of two players who joined before its session was made.
        [Test]
        public void ASessionThatLeavesOnAKeptMessage_GetsNoMore([Values(false, true)] bool aNewMessageComesFirst)
        {
            StartALobby();
            var completed = JoinTheLobby(out var transport);
            for (int i = 0; i < 2; i++)
                _h.AddGuest();
            transport.PollEvents();
            var service = new KlothoNetworkService();
            service.InitializeFromConnection(completed, new CommandFactory(), _log);
            int heard = 0;
            service.OnPlayerCountChanged += count =>
            {
                if (heard++ == 0)
                    service.LeaveRoom();
            };
            int newer = 0;
            transport.OnDataReceived += (peerId, data, length) => newer++;
            if (aNewMessageComesFirst)
            {
                _h.AddGuest();
                transport.PollEvents();
                Assert.Greater(newer, 0, "precondition: a new message came first");
            }
            service.Update();

            Assert.Greater(heard, 0, "precondition: the session heard of a player");
            Assert.AreEqual(0, service.Players.Count, "the players of a session that left");
        }

        void StartALobby()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig());
            _h.CreateHost(7);
            _h.AddGuest();
            _h.AddGuest();
        }

        ConnectionResult JoinTheLobby(out TestTransport transport)
        {
            transport = new TestTransport();
            ConnectionResult completed = null;
            var connection = KlothoConnection.Connect(transport, "localhost", 7777, r => completed = r, e => Assert.Fail(e.Message), _log);
            for (int i = 0; i < 60 && completed == null; i++)
            {
                _h.PumpMessages(1);
                connection.Update();
            }
            Assert.IsNotNull(completed, "precondition: the connection completed");
            Assert.AreEqual(JoinKind.Normal, completed.Kind, "precondition: the room has not started");
            return completed;
        }

        // A player joins a room that has not started; the room changes before the session is made.
        [Test]
        public void ARoomThatChangesBeforeTheSession_IsTheSameToTheNewPlayer([Values("join", "ready", "leave", "start")] string change, [Values(1, 20)] int gap)
        {
            StartALobby();
            var completed = JoinTheLobby(out var transport);
            var first = _h.Guests[0];
            var second = _h.Guests[1];
            switch (change)
            {
                case "join": _h.AddGuest(); break;
                case "leave": second.Transport.Disconnect(); break;
                default: first.NetworkService.SetReady(true); break;
            }
            for (int i = 0; i < gap; i++)
            {
                _h.PumpMessages(1);
                transport.PollEvents();
            }

            var factory = new CommandFactory();
            var service = new KlothoNetworkService();
            service.InitializeFromConnection(completed, factory, _log);
            for (int i = 0; i < 12; i++)
            {
                _h.PumpMessages(1);
                service.Update();
            }

            string Roster(IKlothoNetworkService s) => string.Join(" ", s.Players.OrderBy(p => p.PlayerId).Select(p => $"{p.PlayerId}{(p.IsReady ? "+" : "")}"));
            Assert.AreEqual(Roster(Host.NetworkService), Roster(service));
        }
    }
}
