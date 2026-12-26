using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Helper.Tests;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer late joiner and an app restarted to reconnect, both started from a KlothoConnection. The full
    /// state they apply is the state before its tick, so that tick has not run yet: their verified ticks end below it,
    /// and it verifies once the host's commands for it arrive, as every later tick does. Its prediction is reconciled
    /// against them, and its Synced events, its OnFrameVerified and its sync hash come as those of the ticks after it.
    /// </summary>
    [TestFixture]
    public class P2PStateTickVerifiedTests
    {
        public enum Start { LateJoin, ColdReconnect }

        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int LateJoinDelayTicks = 10;
        const int Frames = 200;

        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo EventCollectorField = typeof(KlothoEngine).GetField("_eventCollector", Priv);
        static readonly FieldInfo DeferredHashSendTicksField = typeof(KlothoEngine).GetField("_deferredHashSendTicks", Priv);

        sealed class TickEvent : SimulationEvent
        {
            public override int EventTypeId => 9_990_128;
            public override EventMode Mode => EventMode.Synced;
        }

        sealed class EndEvent : SimulationEvent, IMatchEndEvent
        {
            public override int EventTypeId => 9_990_129;
            public override EventMode Mode => EventMode.Synced;
            public int WinnerPlayerId => 0;
            public ECS.FixedString32 Reason => default;
        }

        KlothoTestHarness _h;
        TestPeer _late;
        int _stateTick;
        int _desyncs;
        int _resyncs;
        int _firstRollbackTick;
        bool _endAtStateTick;
        readonly Dictionary<int, string> _hostRan = new Dictionary<int, string>();
        readonly Dictionary<int, string> _lateRan = new Dictionary<int, string>();
        readonly List<int> _syncedTicks = new List<int>();
        readonly List<int> _verifiedTicks = new List<int>();
        readonly List<int> _hashTicks = new List<int>();
        int _matchEnds;

        TestPeer Host => _h.Host;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _late = null;
            _desyncs = _resyncs = _matchEnds = 0;
            _firstRollbackTick = -1;
            _endAtStateTick = false;
            _hostRan.Clear();
            _lateRan.Clear();
            _syncedTicks.Clear();
            _verifiedTicks.Clear();
            _hashTicks.Clear();
        }

        [TearDown]
        public void TearDown() => _h?.Reset();

        static string Commands(IReadOnlyList<ICommand> commands)
            => string.Join(",", commands
                .Select(c => $"{c.PlayerId}:{c.GetType().Name}:{(c as ColdReconnectContinuousCommand)?.Seq}")
                .OrderBy(s => s, StringComparer.Ordinal));

        static void PressEveryTick(TestPeer peer)
        {
            int seq = peer.LocalPlayerId * 100000;
            peer.Engine.OnPreTick += tick =>
            {
                var command = CommandPool.Get<ColdReconnectContinuousCommand>();
                command.Seq = seq++;
                peer.Engine.InputCommand(command);
            };
        }

        void Watch(TestPeer peer)
        {
            peer.Engine.OnDesyncDetected += (local, remote) => _desyncs++;
            peer.Engine.OnMatchReset += reason => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            peer.Engine.OnResyncCompleted += tick =>
            {
                _resyncs++;
                peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            };
        }

        // The host serves the state at the end of its verified ticks. The host sends the catch-up in batches of two
        // ticks that end on an odd one.
        void Run(Start start, int link, int othersLink, bool press, bool evenTick, int syncCheckInterval = 0, bool participants = true)
        {
            var config = new SimulationConfig();
            if (syncCheckInterval > 0)
                config.SyncCheckInterval = syncCheckInterval;
            _h = new KlothoTestHarness(new LogCapture());
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = LateJoinDelayTicks });
            if (participants)
                _h.WithParticipantTracking();
            _h.CreateHost(4);
            var leaving = _h.AddGuest();
            var other = _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();

            other.Transport.LinkLatencyFrames = othersLink;
            foreach (var peer in _h.AllPeers)
            {
                if (press)
                    PressEveryTick(peer);
                Watch(peer);
            }
            Host.Simulation.OnTickCommands = (tick, commands) => _hostRan[tick] = Commands(commands);
            for (int i = 0; i < 40; i++)
                _h.Tick();
            if (start == Start.ColdReconnect)
            {
                LastTransportReconnectField.SetValue(leaving.NetworkService, long.MaxValue / 4);
                _h.DisconnectPeer(leaving);
                for (int i = 0; i < 20; i++)
                    _h.Tick();
            }
            for (int i = 0; i < 4 && (Host.Engine.LastVerifiedTick + 1) % 2 != (evenTick ? 0 : 1); i++)
                _h.Tick();

            _late = start == Start.ColdReconnect
                ? _h.ColdReconnectGuest(leaving, new TestTransport(), insideConnectionCallback: true, deterministicHash: true)
                : _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
            _stateTick = _late.Engine.CurrentTick;
            Assert.AreEqual(evenTick ? 0 : 1, _stateTick % 2, "precondition: the state's tick");
            _late.Transport.LinkLatencyFrames = link;
            if (press)
                PressEveryTick(_late);
            Watch(_late);
            int running = -1;
            _late.Simulation.OnTickCommands = (tick, commands) =>
            {
                running = tick;
                _lateRan[tick] = Commands(commands);
            };
            _late.Simulation.EventRaiser = (ISimulationEventRaiser)EventCollectorField.GetValue(_late.Engine);
            _late.Simulation.OnAfterTickRaise = (tick, raiser) =>
            {
                if (!_endAtStateTick)
                    raiser.RaiseEvent(new TickEvent());
                else if (running == _stateTick)
                    raiser.RaiseEvent(new EndEvent());
            };
            _late.Engine.OnSyncedEvent += (tick, evt) => _syncedTicks.Add(tick);
            _late.Engine.OnFrameVerified += tick => _verifiedTicks.Add(tick);
            _late.Engine.OnMatchEnded += (tick, evt) => _matchEnds++;
            _late.Engine.OnRollbackExecuted += (from, to) =>
            {
                if (_firstRollbackTick < 0)
                    _firstRollbackTick = to;
            };
            var serializer = new MessageSerializer();
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (serializer.Deserialize(data, length) is SyncHashMessage hash && hash.PlayerId == _late.LocalPlayerId)
                    _hashTicks.Add(hash.Tick);
            };
            for (int i = 0; i < Frames; i++)
                _h.Tick();
        }

        void AssertFollows()
        {
            Assert.Greater(_late.Engine.LastVerifiedTick, _stateTick + Frames - 60, "the verified ticks follow the host's");
            Assert.AreEqual((0, 0), (_desyncs, _resyncs), "(desyncs, resyncs)");
        }

        [Test]
        public void TheStateTick_RunsTheHostsCommands_AfterARollbackAboveIt([Values] Start start, [Values(3, 6)] int othersLink)
        {
            Run(start, link: 8, othersLink, press: true, evenTick: true);

            Assert.Greater(_firstRollbackTick, _stateTick, "precondition: the first rollback goes to a tick above the state's");
            Assert.AreEqual(_hostRan[_stateTick], _lateRan[_stateTick], "the commands run at the state's tick");
            AssertFollows();
        }

        [Test]
        public void SyncedEvents_ComeOnceForEveryTickFromTheStates([Values] Start start, [Values] bool press, [Values(1, 8)] int link, [Values] bool evenTick)
        {
            Run(start, link, othersLink: 3, press, evenTick);

            CollectionAssert.AreEqual(Enumerable.Range(_stateTick, _late.Engine.LastVerifiedTick - _stateTick + 1), _syncedTicks);
            AssertFollows();
        }

        [Test]
        public void OnFrameVerified_ComesFromTheStateTickOn([Values] Start start, [Values(1, 8)] int link)
        {
            Run(start, link, othersLink: 3, press: false, evenTick: true);

            CollectionAssert.AreEqual(Enumerable.Range(_stateTick, _late.Engine.LastVerifiedTick - _stateTick + 1), _verifiedTicks);
        }

        [Test]
        public void AMatchThatEndsAtTheStateTick_Ends([Values] Start start, [Values(1, 8)] int link)
        {
            _endAtStateTick = true;
            Run(start, link, othersLink: 3, press: false, evenTick: true);

            Assert.AreEqual((1, true), (_matchEnds, _late.Engine.IsMatchEnded));
        }

        [Test]
        public void TheStateTicksHash_ReachesTheHost([Values] Start start, [Values(1, 8)] int link)
        {
            Run(start, link, othersLink: 3, press: false, evenTick: true, syncCheckInterval: 1);

            Assert.AreEqual(1, _hashTicks.Count(tick => tick == _stateTick), "the hashes the host received for the state's tick");
            Assert.IsFalse(((IEnumerable)DeferredHashSendTicksField.GetValue(_late.Engine)).Cast<int>().Contains(_stateTick), "a deferred hash is left");
        }

        [Test]
        public void WithoutALinkDelay_TheStateTickRunsVerifiedInTheCatchUp([Values] Start start, [Values] bool evenTick)
        {
            Run(start, link: 0, othersLink: 0, press: true, evenTick);

            Assert.AreEqual(1, _syncedTicks.Count(tick => tick == _stateTick));
            Assert.AreEqual(_hostRan[_stateTick], _lateRan[_stateTick], "the commands run at the state's tick");
            AssertFollows();
        }

        [Test]
        public void TheVerifiedTicks_PassTheStateTick([Values] Start start, [Values] bool participants, [Values] bool evenTick)
        {
            Run(start, link: 12, othersLink: 6, press: false, evenTick, participants: participants);

            AssertFollows();
        }
    }
}
