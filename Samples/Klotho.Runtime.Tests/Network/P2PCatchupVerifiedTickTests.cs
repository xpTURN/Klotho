using System;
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
    /// A peer-to-peer guest that is caught up by the host's confirmed inputs: a late joiner, an app restarted to
    /// reconnect and a guest that reconnects within its session. A batch writes a tick's slots before its system
    /// commands, and the guest verifies the tick once the whole of it is seated: the tick's Synced events, its match
    /// end, its OnFrameVerified and its sync hash are those of a tick run with every command the host ran it with.
    /// </summary>
    [TestFixture]
    public class P2PCatchupVerifiedTickTests
    {
        public enum Start { LateJoin, ColdReconnect, Reconnect }

        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int LateJoinDelayTicks = 10;
        const int OtherGuestsLink = 3;
        const int Frames = 200;

        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo EventCollectorField = typeof(KlothoEngine).GetField("_eventCollector", Priv);
        static readonly FieldInfo HasPendingRollbackField = typeof(KlothoEngine).GetField("_hasPendingRollback", Priv);

        // Raised by a tick that ran with a reliable command, or by one that ran without.
        sealed class CommandEvent : SimulationEvent
        {
            public override int EventTypeId => 9_990_130;
            public override EventMode Mode => EventMode.Synced;
            public bool With;
            public override long GetContentHash() => With ? 1 : 0;
        }

        sealed class EndEvent : SimulationEvent, IMatchEndEvent
        {
            public override int EventTypeId => 9_990_131;
            public override EventMode Mode => EventMode.Synced;
            public int WinnerPlayerId => 0;
            public ECS.FixedString32 Reason => default;
        }

        KlothoTestHarness _h;
        TestPeer _guest;
        int _stateTick;
        bool? _endsWith;
        readonly HashSet<int> _hostRanWith = new HashSet<int>();
        readonly Dictionary<int, bool> _guestFirstRanWith = new Dictionary<int, bool>();
        readonly List<(int tick, bool with)> _synced = new List<(int, bool)>();
        readonly List<int> _verifiedTicks = new List<int>();
        readonly List<int> _hashTicks = new List<int>();
        int _divergences;
        int _matchEnds;
        int _desyncs;

        TestPeer Host => _h.Host;

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _guest = null;
            _stateTick = -1;
            _endsWith = null;
            _divergences = _matchEnds = _desyncs = 0;
            _hostRanWith.Clear();
            _guestFirstRanWith.Clear();
            _synced.Clear();
            _verifiedTicks.Clear();
            _hashTicks.Clear();
        }

        [TearDown]
        public void TearDown() => _h?.Reset();

        static bool HasReliable(IReadOnlyList<ICommand> commands) => commands.Any(c => c is IReliableCommand);

        // The value is the same every tick, so a prediction that repeats it is right.
        static void HoldAnInput(TestPeer peer)
        {
            peer.Engine.OnPreTick += tick =>
            {
                var command = CommandPool.Get<ColdReconnectContinuousCommand>();
                command.Seq = 7;
                peer.Engine.InputCommand(command);
            };
        }

        void IssueEveryTick(TestPeer peer)
        {
            var open = new Queue<(int tick, IReliableCommandHandle handle)>();
            peer.Engine.OnPreTick += tick =>
            {
                open.Enqueue((tick, peer.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>())));
                while (open.Peek().tick < tick - 30)
                    open.Dequeue().handle.Confirm();
            };
        }

        void Watch(TestPeer peer)
        {
            peer.Engine.OnDesyncDetected += (local, remote) => _desyncs++;
            peer.Engine.OnResyncCompleted += tick => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
        }

        void Frame()
        {
            _h.Tick();
            foreach (var guest in _h.Guests)
            {
                if (guest.Transport.IsConnected || guest.Phase != SessionPhase.Playing)
                    continue;
                guest.NetworkService.Update();
                guest.Engine.Update(0.025f);
            }
        }

        void Run(Start start, int link, bool holdAnInput, int syncCheckInterval = 0)
        {
            var config = new SimulationConfig();
            if (syncCheckInterval > 0)
                config.SyncCheckInterval = syncCheckInterval;
            _h = new KlothoTestHarness(new LogCapture());
            _h.WithSimulationConfig(config);
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = LateJoinDelayTicks });
            _h.WithParticipantTracking();
            _h.CreateHost(4);
            var leaving = _h.AddGuest();
            var other = _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                Frame();

            // The extra delay covers the links, so a direct relay reaches every peer before its tick runs.
            other.Transport.LinkLatencyFrames = OtherGuestsLink;
            if (start == Start.Reconnect)
                leaving.Transport.LinkLatencyFrames = link;
            int extraDelay = 2 * Math.Max(OtherGuestsLink, start == Start.Reconnect ? link : 0) + 2;
            leaving.NetworkService.OnReconnected += () => leaving.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            foreach (var peer in _h.AllPeers)
            {
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
                if (holdAnInput)
                    HoldAnInput(peer);
                Watch(peer);
            }
            Host.Simulation.OnTickCommands = (tick, commands) =>
            {
                if (HasReliable(commands))
                    _hostRanWith.Add(tick);
                else
                    _hostRanWith.Remove(tick);
            };
            IssueEveryTick(Host);
            for (int i = 0; i < 60; i++)
                Frame();

            if (start == Start.ColdReconnect)
            {
                LastTransportReconnectField.SetValue(leaving.NetworkService, long.MaxValue / 4);
                _h.DisconnectPeer(leaving);
                for (int i = 0; i < 20; i++)
                    Frame();
            }
            if (start == Start.Reconnect)
            {
                _guest = leaving;
                WatchGuest();
                _guest.Engine.OnResyncCompleted += tick => _stateTick = _guest.Engine.CurrentTick;
                LastTransportReconnectField.SetValue(_guest.NetworkService, long.MaxValue / 4);
                _guest.Transport.Disconnect();
                Frame();
                Frame();
                LastTransportReconnectField.SetValue(_guest.NetworkService, 0L);
            }
            else
            {
                _guest = start == Start.ColdReconnect
                    ? _h.ColdReconnectGuest(leaving, new TestTransport(), insideConnectionCallback: true, deterministicHash: true)
                    : _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
                _stateTick = _guest.Engine.CurrentTick;
                _guest.Transport.LinkLatencyFrames = link;
                if (holdAnInput)
                    HoldAnInput(_guest);
                Watch(_guest);
                WatchGuest();
            }
            var serializer = new MessageSerializer();
            Host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (serializer.Deserialize(data, length) is SyncHashMessage hash && hash.PlayerId == _guest.LocalPlayerId)
                    _hashTicks.Add(hash.Tick);
            };
            for (int i = 0; i < Frames; i++)
                Frame();

            Assert.GreaterOrEqual(_stateTick, 0, "precondition: the guest took a full state");
            Assert.IsTrue(_guestFirstRanWith.Any(ran => !ran.Value && _hostRanWith.Contains(ran.Key)), "precondition: the guest ran a tick before the batch with its reliable command came");
            Assert.Greater(_guest.Engine.LastVerifiedTick, _stateTick + Frames - 60, "the verified ticks follow the host's");
            Assert.AreEqual(0, _desyncs, "desyncs");
        }

        void AssertTheStateTickRanBeforeItsBatch()
        {
            Assert.IsTrue(_hostRanWith.Contains(_stateTick), "precondition: the host ran a reliable command at the state's tick");
            Assert.IsFalse(_guestFirstRanWith[_stateTick], "precondition: the guest ran the state's tick before the batch came");
        }

        void WatchGuest()
        {
            var guest = _guest;
            int running = -1;
            bool with = false;
            guest.Simulation.OnTickCommands = (tick, commands) =>
            {
                running = tick;
                with = HasReliable(commands);
                if (_stateTick >= 0 && !_guestFirstRanWith.ContainsKey(tick))
                    _guestFirstRanWith[tick] = with;
            };
            guest.Simulation.EventRaiser = (ISimulationEventRaiser)EventCollectorField.GetValue(guest.Engine);
            guest.Simulation.OnAfterTickRaise = (tick, raiser) =>
            {
                if (_endsWith == null)
                    raiser.RaiseEvent(new CommandEvent { With = with });
                else if (running == _stateTick && with == _endsWith)
                    raiser.RaiseEvent(new EndEvent());
            };
            guest.Engine.OnSyncedEvent += (tick, evt) =>
            {
                if (_stateTick >= 0 && evt is CommandEvent command)
                    _synced.Add((tick, command.With));
            };
            guest.Engine.OnSyncedEventDivergence += (tick, evt, kind) =>
            {
                if (_stateTick >= 0 && tick >= _stateTick)
                    _divergences++;
            };
            guest.Engine.OnFrameVerified += tick =>
            {
                if (_stateTick >= 0)
                    _verifiedTicks.Add(tick);
            };
            guest.Engine.OnMatchEnded += (tick, evt) => _matchEnds++;
        }

        IEnumerable<int> TicksFromTheStates() => Enumerable.Range(_stateTick, _guest.Engine.LastVerifiedTick - _stateTick + 1);

        [Test]
        public void SyncedEvents_AreThoseOfTheCommandsTheHostRan([Values] Start start, [Values(1, 3, 8)] int link, [Values] bool holdAnInput)
        {
            Run(start, link, holdAnInput);

            CollectionAssert.AreEqual(TicksFromTheStates().Select(tick => (tick, _hostRanWith.Contains(tick))), _synced);
            Assert.AreEqual(0, _divergences, "OnSyncedEventDivergence");
        }

        [Test]
        public void AMatchThatACommandAtTheStateTickKeepsGoing_DoesNotEnd([Values] Start start, [Values(3, 5)] int link)
        {
            _endsWith = false;
            Run(start, link, holdAnInput: false);
            AssertTheStateTickRanBeforeItsBatch();

            Assert.AreEqual((0, false), (_matchEnds, _guest.Engine.IsMatchEnded));
        }

        [Test]
        public void AMatchThatACommandAtTheStateTickEnds_EndsOnce([Values] Start start, [Values(3, 5)] int link)
        {
            _endsWith = true;
            Run(start, link, holdAnInput: false);
            AssertTheStateTickRanBeforeItsBatch();

            Assert.AreEqual((1, true), (_matchEnds, _guest.Engine.IsMatchEnded));
        }

        [Test]
        public void EachTick_IsVerifiedOnce_AndSendsItsHashOnce([Values] Start start, [Values(3, 5)] int link)
        {
            Run(start, link, holdAnInput: false, syncCheckInterval: 1);
            AssertTheStateTickRanBeforeItsBatch();

            CollectionAssert.AreEqual(TicksFromTheStates(), _verifiedTicks);
            CollectionAssert.Contains(_hashTicks, _stateTick);
            CollectionAssert.AllItemsAreUnique(_hashTicks.Where(tick => tick >= _stateTick));
        }

        // A guest that has run ticks its link holds the host's commands for.
        TestPeer GuestAheadOfItsVerifiedTicks()
        {
            _h = new KlothoTestHarness(new LogCapture());
            _h.CreateHost(4);
            var guest = _h.AddGuest();
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            guest.Transport.LinkLatencyFrames = 50;
            for (int i = 0; i < 10; i++)
                _h.Tick();
            Assert.Less(guest.Engine.LastVerifiedTick + 2, guest.Engine.CurrentTick, "precondition: the guest ran ticks it has not verified");
            return guest;
        }

        static void SeatSlots(TestPeer guest, int tick, int hostsSeq = 0)
        {
            foreach (int playerId in new[] { 0, guest.LocalPlayerId })
            {
                ICommand command = hostsSeq > 0 && playerId == 0
                    ? new ColdReconnectContinuousCommand { PlayerId = playerId, Tick = tick, Seq = hostsSeq }
                    : new EmptyCommand(playerId, tick);
                guest.Engine.ReceiveConfirmedCommand(command);
            }
        }

        [Test]
        public void ConfirmCatchupTick_VerifiesTheTick_WithNothingAfterIt()
        {
            var guest = GuestAheadOfItsVerifiedTicks();
            int tick = guest.Engine.LastVerifiedTick + 1;

            SeatSlots(guest, tick);
            Assert.IsFalse((bool)HasPendingRollbackField.GetValue(guest.Engine), "precondition: the predictions were right");
            Assert.AreEqual(tick - 1, guest.Engine.LastVerifiedTick, "the tick's system commands may still follow");
            guest.Engine.ConfirmCatchupTick(tick);

            Assert.AreEqual(tick, guest.Engine.LastVerifiedTick);
        }

        [Test]
        public void ConfirmCatchupTick_LeavesATickToRunAgainUnverified()
        {
            var guest = GuestAheadOfItsVerifiedTicks();
            int tick = guest.Engine.LastVerifiedTick + 1;

            SeatSlots(guest, tick, hostsSeq: 7);
            guest.Engine.ConfirmCatchupTick(tick);

            Assert.IsTrue((bool)HasPendingRollbackField.GetValue(guest.Engine), "precondition: a prediction was wrong");
            Assert.AreEqual(tick - 1, guest.Engine.LastVerifiedTick);
            _h.Tick();
            Assert.AreEqual(tick, guest.Engine.LastVerifiedTick, "verified once it ran again");
        }
    }
}
