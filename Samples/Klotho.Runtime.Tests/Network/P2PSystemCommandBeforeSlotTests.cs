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
    /// Peer-to-peer play verifies a tick once every player's slot for it is there, and a system command has no slot. So a
    /// system command reaches every peer before the slots that complete its tick: a peer places its own past every slot
    /// it has sent, the host places a join past its own, and a peer that takes a full state gets, ahead of any slot, those
    /// the host holds from its own last slot on; the ones before it come with the tick's slots in a catch-up batch. Each
    /// peer's Synced events and match end are then those of the commands the host ran.
    /// </summary>
    [TestFixture]
    public class P2PSystemCommandBeforeSlotTests
    {
        public enum Issue { HostReliable, GuestReliable, HostGame }

        public enum Watched { Guest, ResyncedGuest, Host, LateJoiner, ColdReconnected, Reconnected }

        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int Link = 8;
        const int LateJoinDelayTicks = 10;
        const int Frames = 200;
        const int EndTickOffset = 40;

        static readonly FieldInfo LastTransportReconnectField = typeof(KlothoNetworkService).GetField("_lastTransportReconnectTime", Priv);
        static readonly FieldInfo EventCollectorField = typeof(KlothoEngine).GetField("_eventCollector", Priv);
        static readonly FieldInfo CatchupsField = typeof(KlothoNetworkService).GetField("_lateJoinCatchups", Priv);
        static readonly MethodInfo RequestResyncMethod = typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv);

        // Raised by every tick, with the number of system commands the tick ran.
        sealed class CountEvent : SimulationEvent
        {
            public override int EventTypeId => 9_990_133;
            public override EventMode Mode => EventMode.Synced;
            public int Count;
            public override long GetContentHash() => Count;
        }

        sealed class EndEvent : SimulationEvent, IMatchEndEvent
        {
            public override int EventTypeId => 9_990_134;
            public override EventMode Mode => EventMode.Synced;
            public int WinnerPlayerId => 0;
            public ECS.FixedString32 Reason => default;
        }

        KlothoTestHarness _h;
        TestPeer _watched;
        Action<TestTransport> _onNewTransport;
        int _stateTick;
        bool _endsWithoutACommand;
        int _desyncs;
        int _divergences;
        int _matchEnds;
        readonly Dictionary<int, int> _hostRan = new Dictionary<int, int>();
        readonly List<(int tick, int count)> _synced = new List<(int, int)>();
        readonly List<string> _afterTheirSlot = new List<string>();

        TestPeer Host => _h.Host;
        TestPeer Leaving => _h.Guests[0];
        TestPeer Other => _h.Guests[1];

        [SetUp]
        public void SetUp()
        {
            Assert.IsNotNull(LastTransportReconnectField, "a reflected field is missing");
            Assert.IsNotNull(EventCollectorField, "a reflected field is missing");
            Assert.IsNotNull(CatchupsField, "a reflected field is missing");
            Assert.IsNotNull(RequestResyncMethod, "a reflected method is missing");
            TestTransport.Reset();
            StreamPool.Clear();
            _watched = null;
            _onNewTransport = null;
            _stateTick = -1;
            _endsWithoutACommand = false;
            _desyncs = _divergences = _matchEnds = 0;
            _hostRan.Clear();
            _synced.Clear();
            _afterTheirSlot.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static int SystemCommands(IReadOnlyList<ICommand> commands) => commands.Count(c => c is ISystemCommand);

        // The value is the same every tick, so a prediction that repeats it is right.
        static void HoldAnInput(TestPeer peer) => peer.Engine.OnPreTick += tick => Input(peer);

        static ColdReconnectContinuousCommand Input(TestPeer peer)
        {
            var command = CommandPool.Get<ColdReconnectContinuousCommand>();
            command.Seq = 7;
            peer.Engine.InputCommand(command);
            return command;
        }

        static int IssueReliable(TestPeer peer)
        {
            InboundProbeReliableCommand issued = null;
            peer.Engine.IssueOnce(() => issued = CommandPool.Get<InboundProbeReliableCommand>()).Confirm();
            return issued.Tick;
        }

        int IssueOne(Issue issue)
        {
            if (issue != Issue.HostGame)
                return IssueReliable(issue == Issue.HostReliable ? Host : Other);
            var command = CommandPool.Get<CatchupGameSystemCommand>();
            command.Value = 7;
            Host.Engine.InputCommand(command);
            return command.Tick;
        }

        void IssueEveryTick(Issue issue, int copies)
            => (issue == Issue.GuestReliable ? Other : Host).Engine.OnPreTick += tick =>
            {
                for (int i = 0; i < copies; i++)
                    IssueOne(issue);
            };

        void Watch(TestPeer peer)
        {
            peer.Engine.OnDesyncDetected += (local, remote) => _desyncs++;
            peer.Engine.OnResyncCompleted += tick => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
        }

        // Notes every system command that comes to a peer after a slot command of the same sender for its tick or a later one.
        void WatchOrder(TestTransport transport)
        {
            var serializer = new MessageSerializer();
            var factory = new CommandFactory();
            var newestSlot = new Dictionary<int, int>();
            transport.OnDataReceived += (peerId, data, length) =>
            {
                if (!(serializer.Deserialize(data, length) is CommandMessage message))
                    return;
                var reader = new SpanReader(message.CommandDataSpan);
                var command = factory.DeserializeCommandRaw(ref reader);
                bool seen = newestSlot.TryGetValue(command.PlayerId, out int newest);
                if (command is ISystemCommand)
                {
                    if (seen && command.Tick <= newest)
                        _afterTheirSlot.Add($"{command.GetType().Name} of player {command.PlayerId} for tick {command.Tick} after its slot for {newest}");
                }
                else if (!seen || command.Tick > newest)
                    newestSlot[command.PlayerId] = command.Tick;
                CommandPool.Return(command);
            };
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

        void Run(int frames)
        {
            for (int i = 0; i < frames; i++)
                Frame();
        }

        void Start(SimulationConfig config = null)
        {
            _h = new KlothoTestHarness(new LogCapture());
            _h.WithSimulationConfig(config ?? new SimulationConfig());
            _h.WithSessionConfig(() => new SessionConfig { LateJoinDelayTicks = LateJoinDelayTicks });
            _h.WithParticipantTracking();
            _h.CreateHost(6);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            foreach (var peer in _h.AllPeers)
                Watch(peer);
            Host.Simulation.OnTickCommands = (tick, commands) => _hostRan[tick] = SystemCommands(commands);
            Run(20);
        }

        void WatchEvents(TestPeer peer)
        {
            _watched = peer;
            int running = -1;
            int ran = 0;
            peer.Simulation.OnTickCommands = (tick, commands) =>
            {
                running = tick;
                ran = SystemCommands(commands);
                if (peer == Host)
                    _hostRan[tick] = ran;
            };
            peer.Simulation.EventRaiser = (ISimulationEventRaiser)EventCollectorField.GetValue(peer.Engine);
            peer.Simulation.OnAfterTickRaise = (tick, raiser) =>
            {
                if (!_endsWithoutACommand)
                    raiser.RaiseEvent(new CountEvent { Count = ran });
                else if (_stateTick >= 0 && running == _stateTick + EndTickOffset && ran == 0)
                    raiser.RaiseEvent(new EndEvent());
            };
            peer.Engine.OnSyncedEvent += (tick, evt) =>
            {
                if (_stateTick >= 0 && tick >= _stateTick && evt is CountEvent count)
                    _synced.Add((tick, count.Count));
            };
            peer.Engine.OnSyncedEventDivergence += (tick, evt, kind) =>
            {
                if (_stateTick >= 0 && tick >= _stateTick)
                    _divergences++;
            };
            peer.Engine.OnMatchEnded += (tick, evt) => _matchEnds++;
        }

        // Starts watching: a peer that goes on as it is, or one that takes a full state now.
        void TakeWatched(Watched watched, int joinsBefore = 0, Action beforeItComes = null)
        {
            if (watched == Watched.ColdReconnected)
            {
                LastTransportReconnectField.SetValue(Leaving.NetworkService, long.MaxValue / 4);
                _h.DisconnectPeer(Leaving);
                Run(20);
            }
            for (int i = 0; i < joinsBefore; i++)
            {
                var joiner = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
                HoldAnInput(joiner);
                Watch(joiner);
                Run(4);
            }
            beforeItComes?.Invoke();
            switch (watched)
            {
                case Watched.Guest:
                case Watched.Host:
                    WatchEvents(watched == Watched.Host ? Host : Leaving);
                    _stateTick = _watched.Engine.CurrentTick;
                    break;
                case Watched.ResyncedGuest:
                case Watched.Reconnected:
                    WatchEvents(Leaving);
                    Leaving.Engine.OnResyncCompleted += tick => _stateTick = _stateTick < 0 ? Leaving.Engine.CurrentTick : _stateTick;
                    if (watched == Watched.ResyncedGuest)
                    {
                        RequestResyncMethod.Invoke(Leaving.Engine, null);
                        break;
                    }
                    LastTransportReconnectField.SetValue(Leaving.NetworkService, long.MaxValue / 4);
                    Leaving.Transport.Disconnect();
                    Run(2);
                    LastTransportReconnectField.SetValue(Leaving.NetworkService, 0L);
                    break;
                default:
                    var transport = new TestTransport();
                    _onNewTransport?.Invoke(transport);
                    var guest = watched == Watched.LateJoiner
                        ? _h.ConnectLateJoinGuest(transport, insideConnectionCallback: true, deterministicHash: true)
                        : _h.ColdReconnectGuest(Leaving, transport, insideConnectionCallback: true, deterministicHash: true);
                    guest.Transport.LinkLatencyFrames = Link;
                    HoldAnInput(guest);
                    Watch(guest);
                    WatchEvents(guest);
                    _stateTick = guest.Engine.CurrentTick;
                    break;
            }
        }

        void AssertTheEventsAreThoseOfTheHostsCommands()
        {
            Assert.GreaterOrEqual(_stateTick, 0, "precondition: the peer is watched from a tick on");
            int last = Math.Min(_watched.Engine.LastVerifiedTick, Host.Engine.LastVerifiedTick);
            Assert.Greater(last, _stateTick + Frames - 60, "the verified ticks follow");
            var expected = Enumerable.Range(_stateTick, last - _stateTick + 1).Select(tick => (tick, _hostRan[tick])).ToList();
            Assert.IsTrue(expected.Any(tick => tick.Item2 > 0), "precondition: the host ran system commands");
            CollectionAssert.AreEqual(expected, _synced.Where(evt => evt.tick <= last));
            Assert.AreEqual((0, 0), (_divergences, _desyncs), "OnSyncedEventDivergence and desyncs");
        }

        // ── Where a peer places its own ──

        [Test]
        public void ASystemCommandIssuedAfterTheInput_GoesToTheTickAfterItsSlot_AndTheSlotStays([Values] Issue issue)
        {
            Start();
            var issuer = issue == Issue.GuestReliable ? Other : Host;
            var inputs = new List<int>();
            int commandTick = -1;
            issuer.Engine.OnPreTick += tick =>
            {
                inputs.Add(Input(issuer).Tick);
                if (inputs.Count == 3)
                    commandTick = IssueOne(issue);
            };
            Run(60);

            Assert.AreEqual(inputs[2] + 1, commandTick);
            CollectionAssert.AreEqual(Enumerable.Range(inputs[0], inputs.Count), inputs, "a slot for every tick");
            Assert.AreEqual(1, _hostRan[commandTick], "the host ran it there");
        }

        [Test]
        public void ASystemCommandIssuedBeforeTheInput_SharesTheInputsTick([Values] Issue issue)
        {
            Start();
            var issuer = issue == Issue.GuestReliable ? Other : Host;
            var ticks = new List<(int command, int input)>();
            issuer.Engine.OnPreTick += tick => ticks.Add((IssueOne(issue), Input(issuer).Tick));
            Run(20);

            Assert.IsTrue(ticks.Count > 10 && ticks.All(t => t.command == t.input), string.Join(" ", ticks));
        }

        // A late joiner's first ticks are filled with empty commands before its first input.
        [Test]
        public void ALateJoinersReliableCommand_BeforeItsFirstInput_GoesPastTheTicksItFilled([Values(0, 3, 8)] int link, [Values(0, 1, 4)] int framesOn)
        {
            Start();
            WatchOrder(Host.Transport);
            WatchOrder(Leaving.Transport);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
            Watch(late);
            late.Transport.LinkLatencyFrames = link;
            bool caughtUp = false;
            late.Engine.OnCatchupComplete += () => caughtUp = true;
            for (int i = 0; i < 80 && !caughtUp; i++)
                Frame();
            Assert.IsTrue(caughtUp, "precondition: the late joiner's catch-up ended");
            Run(framesOn);
            for (int i = 0; i < 12; i++)
            {
                IssueReliable(late);
                Frame();
            }
            Run(60);

            Assert.AreEqual(12, _hostRan.Where(ran => ran.Key > Host.Engine.LastVerifiedTick - 100).Sum(ran => ran.Value) - 1, "the host ran them and the join");
            CollectionAssert.IsEmpty(_afterTheirSlot);
            Assert.AreEqual(0, _desyncs, "desyncs");
        }

        // An extra delay that falls leaves the issuer's next target behind the slots it has sent.
        [Test]
        public void WhenTheExtraDelayFalls_ASystemCommandStillComesBeforeItsSlot([Values] Issue issue, [Values] bool beforeTheInput)
        {
            Start();
            var issuer = issue == Issue.GuestReliable ? Other : Host;
            WatchOrder(Leaving.Transport);
            WatchOrder(Host.Transport);
            if (beforeTheInput)
                IssueEveryTick(issue, 1);
            int lead = 0;
            issuer.Engine.OnPreTick += tick => lead = Input(issuer).Tick - tick;
            if (!beforeTheInput)
                IssueEveryTick(issue, 1);
            var leads = new List<int>();
            for (int i = 0; i < 6; i++)
            {
                issuer.Engine.ApplyExtraDelay(i % 2 == 0 ? 10 : 0, ExtraDelaySource.DynamicPush);
                Run(25);
                leads.Add(lead);
            }

            CollectionAssert.IsEmpty(_afterTheirSlot);
            CollectionAssert.AreEqual(new[] { leads[1] + 10, leads[1], leads[1] + 10, leads[1], leads[1] + 10, leads[1] }, leads, "the inputs' lead follows the delay");
            Assert.AreEqual(0, _desyncs, "desyncs");
        }

        // ── What each peer's Synced events and match end come from ──

        void PlayWithCommands(Watched watched, Issue issue, int copies = 1, int joinsBefore = 0, int phase = 0)
        {
            Start();
            Leaving.Transport.LinkLatencyFrames = watched == Watched.LateJoiner || watched == Watched.ColdReconnected ? 0 : Link;
            Other.Transport.LinkLatencyFrames = Link;
            foreach (var peer in _h.AllPeers)
                HoldAnInput(peer);
            if (copies > 0)
                IssueEveryTick(issue, copies);
            Run(60 + phase);
            TakeWatched(watched, joinsBefore);
            Run(Frames);
        }

        [Test]
        public void SyncedEvents_AreThoseOfTheCommandsTheHostRan([Values] Watched watched, [Values] Issue issue, [Values(1, 2)] int copies, [Values(0, 1)] int phase)
        {
            PlayWithCommands(watched, issue, copies, phase: phase);

            AssertTheEventsAreThoseOfTheHostsCommands();
        }

        [Test]
        public void SyncedEvents_OfAPeerThatTakesAStateWhileAJoinIsPending_AreThoseOfTheCommandsTheHostRan(
            [Values(Watched.LateJoiner, Watched.ColdReconnected)] Watched watched, [Values(1, 2)] int joinsBefore)
        {
            PlayWithCommands(watched, Issue.HostReliable, copies: 0, joinsBefore);

            AssertTheEventsAreThoseOfTheHostsCommands();
        }

        [Test]
        public void AMatchThatACommandKeepsGoing_DoesNotEnd([Values] Watched watched, [Values] Issue issue)
        {
            _endsWithoutACommand = true;
            PlayWithCommands(watched, issue);

            Assert.IsTrue(_hostRan[_stateTick + EndTickOffset] > 0, "precondition: the host ran a command at that tick");
            Assert.AreEqual((0, false), (_matchEnds, _watched.Engine.IsMatchEnded));
        }

        // A copy of another player's command carries the host's tick, which says nothing of that player's.
        [Test]
        public void TheCommandsTheHostSendsAfterAState_AreThoseItHoldsFromItsLastOwnSlotOn_WithoutTheirPlayersTiming(
            [Values(Watched.LateJoiner, Watched.ColdReconnected)] Watched watched)
        {
            Start();
            foreach (var peer in _h.AllPeers)
                HoldAnInput(peer);
            IssueEveryTick(Issue.GuestReliable, 1);
            Run(60);
            int hostsSlots = -1;
            bool afterTheState = false;
            var copies = new List<(int tick, byte flags)>();
            var serializer = new MessageSerializer();
            _onNewTransport = transport => transport.OnDataReceived += (peerId, data, length) =>
            {
                var message = serializer.Deserialize(data, length);
                if (message is FullStateResponseMessage && !afterTheState)
                {
                    afterTheState = true;
                    hostsSlots = Host.Engine.LastOwnSlotTick;
                }
                else if (afterTheState && _watched == null && message is CommandMessage command && command.PlayerId == Other.LocalPlayerId)
                    copies.Add((command.Tick, command.TimingFlags));
            };
            TakeWatched(watched);

            Assert.IsTrue(afterTheState, "precondition: the state came");
            CollectionAssert.AreEqual(new[] { (hostsSlots, (byte)1), (hostsSlots + 1, (byte)1) }, copies);
        }

        // The host's messages to a peer behind a full state: its commands one by one, and its catch-up batches.
        static void WatchBehindTheState(TestTransport transport, Action onState, Action<CommandMessage, ICommand> onCommand, Action<SpectatorInputMessage> onBatch = null)
        {
            var serializer = new MessageSerializer();
            var factory = new CommandFactory();
            bool behindTheState = false;
            transport.OnDataReceived += (peerId, data, length) =>
            {
                var message = serializer.Deserialize(data, length);
                if (message is FullStateResponseMessage)
                {
                    behindTheState = true;
                    onState?.Invoke();
                }
                else if (behindTheState && message is SpectatorInputMessage batch)
                    onBatch?.Invoke(batch);
                else if (behindTheState && message is CommandMessage command)
                {
                    var reader = new SpanReader(command.CommandDataSpan);
                    onCommand(command, factory.DeserializeCommandRaw(ref reader));
                }
            };
        }

        // The state of a resync clears what the peer holds, with what the host sent behind the state before it.
        [Test]
        public void SyncedEvents_OfAPeerThatResyncsWhileItCatchesUp_AreThoseOfTheCommandsTheHostRan(
            [Values(Watched.LateJoiner, Watched.ColdReconnected, Watched.Reconnected)] Watched watched,
            [Values(Issue.HostReliable, Issue.HostGame)] Issue issue, [Values(1, 2)] int framesOn)
        {
            Start();
            Leaving.Transport.LinkLatencyFrames = watched == Watched.Reconnected ? Link : 0;
            Other.Transport.LinkLatencyFrames = Link;
            foreach (var peer in _h.AllPeers)
                HoldAnInput(peer);
            IssueEveryTick(issue, 1);
            Run(62 - framesOn);
            TakeWatched(watched);
            if (watched == Watched.Reconnected)
                Run(2 * Link + 6);
            Run(framesOn);
            bool catchingUp = false;
            Host.NetworkService.OnFullStateRequested += (peerId, tick) =>
                catchingUp = ((System.Collections.IDictionary)CatchupsField.GetValue(Host.NetworkService)).Contains(peerId);
            bool resynced = false;
            _watched.Engine.OnResyncCompleted += tick =>
            {
                resynced = true;
                _stateTick = _watched.Engine.CurrentTick;
                _synced.Clear();
                _divergences = 0;
            };
            RequestResyncMethod.Invoke(_watched.Engine, null);
            Run(Frames);

            Assert.IsTrue(resynced, "precondition: the peer took the state of its resync");
            Assert.IsTrue(catchingUp, "precondition: the host was still catching the peer up as it asked");
            AssertTheEventsAreThoseOfTheHostsCommands();
        }

        // The host's first input after its extra delay fell goes to a tick it has filled, and it sends that slot again.
        [Test]
        public void SyncedEvents_OfAPeerThatComesAsTheHostsDelayFalls_AreThoseOfTheCommandsTheHostRan(
            [Values(Watched.LateJoiner, Watched.ColdReconnected)] Watched watched,
            [Values(Issue.HostReliable, Issue.HostGame)] Issue issue, [Values(6, 12)] int extraDelay)
        {
            Start();
            Leaving.Transport.LinkLatencyFrames = watched == Watched.ColdReconnected ? 0 : Link;
            Other.Transport.LinkLatencyFrames = Link;
            IssueEveryTick(issue, 1);
            foreach (var peer in _h.AllPeers)
                HoldAnInput(peer);
            Host.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
            Run(60);
            int hostsSlots = -1;
            bool sentAgain = false;
            _onNewTransport = transport => WatchBehindTheState(transport,
                () => hostsSlots = hostsSlots < 0 ? Host.Engine.LastOwnSlotTick : hostsSlots,
                (message, command) => sentAgain |= message.PlayerId == Host.LocalPlayerId && !(command is ISystemCommand) && message.Tick == hostsSlots);
            TakeWatched(watched, beforeItComes: () =>
            {
                Host.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
                Run(2);
            });
            Run(Frames);

            Assert.IsTrue(sentAgain, "precondition: the host sent its last slot again");
            Assert.Greater(_hostRan[hostsSlots], 0, "precondition: the host ran a command at that tick");
            AssertTheEventsAreThoseOfTheHostsCommands();
        }

        // The link is lost while the state of a resync is on its way, and that state still comes. The guest waits for the
        // state it reconnects with: run on from the late one, it is past that state when it comes, and skips it.
        [Test]
        public void AStateOfALinkThatWasLost_IsNotTaken([Values(2, 4)] int link, [Values(0, 6)] int guestDelay, [Values(1, 5)] int framesAway)
        {
            Start();
            Leaving.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
            {
                HoldAnInput(peer);
                if (peer != Host)
                    peer.Engine.ApplyExtraDelay(guestDelay, ExtraDelaySource.DynamicPush);
            }
            IssueEveryTick(Issue.HostGame, 1);
            Run(60);
            var ran = new Dictionary<int, int>();
            Leaving.Simulation.OnTickCommands = (tick, commands) => ran[tick] = SystemCommands(commands);
            var serializer = new MessageSerializer();
            int states = 0;
            Leaving.Transport.OnDataReceived += (peerId, data, length) => states += serializer.Deserialize(data, length) is FullStateResponseMessage ? 1 : 0;
            var taken = new List<bool>();
            int from = -1;
            Leaving.NetworkService.OnFullStateReceived += (tick, data, hash, kind) =>
            {
                taken.Add(Leaving.Engine.LastFullStateApplied);
                from = Leaving.Engine.CurrentTick;
            };
            RequestResyncMethod.Invoke(Leaving.Engine, null);
            Run(link);
            LastTransportReconnectField.SetValue(Leaving.NetworkService, long.MaxValue / 4);
            Leaving.Transport.Disconnect();
            Run(framesAway);
            LastTransportReconnectField.SetValue(Leaving.NetworkService, 0L);
            Run(Frames);

            Assert.GreaterOrEqual(states, 2, "precondition: the state of the lost link came too");
            CollectionAssert.AreEqual(new[] { true }, taken, "the guest took the state it reconnected with, and no other");
            int last = Math.Min(Leaving.Engine.LastVerifiedTick, Host.Engine.LastVerifiedTick);
            Assert.Greater(last, from + Frames - 60, "the verified ticks follow");
            var ticks = ran.Keys.Where(tick => tick >= from && tick <= last).OrderBy(tick => tick).ToList();
            CollectionAssert.AreEqual(ticks.Select(tick => (tick, _hostRan[tick])), ticks.Select(tick => (tick, ran[tick])));
            Assert.AreEqual(0, _desyncs, "desyncs");
        }

        // The host sorts a tick's commands by their order key as it serves a resync, here against their sequence numbers.
        [Test]
        public void ReliableCommandsBehindAState_ComeInTheirSequence_WhateverTheirOrderKey([Values(1, 3)] int phase)
        {
            Start();
            Other.Transport.LinkLatencyFrames = Link;
            foreach (var peer in _h.AllPeers)
                HoldAnInput(peer);
            Host.Engine.OnPreTick += tick =>
            {
                Host.Engine.IssueOnce(() => CommandPool.Get<HigherKeyReliableCommand>()).Confirm();
                Host.Engine.IssueOnce(() => CommandPool.Get<InboundProbeReliableCommand>()).Confirm();
            };
            Run(60 + phase);
            var sequences = new List<int>();
            _onNewTransport = transport => WatchBehindTheState(transport, null, (message, command) =>
            {
                if (message.TimingFlags != 0 && command is IReliableCommand reliable)
                    sequences.Add(reliable.SequenceNumber);
            });
            RequestResyncMethod.Invoke(Leaving.Engine, null);
            TakeWatched(Watched.LateJoiner);
            Run(Frames);

            Assert.Greater(sequences.Count, 1, "precondition: the host sent copies behind the state");
            CollectionAssert.IsOrdered(sequences);
            AssertTheEventsAreThoseOfTheHostsCommands();
        }

        // With so short an input delay the first copy and the first catch-up batch are for the same tick.
        [Test]
        public void AGameCommandTheFirstBatchBringsAgain_RunsAsOftenAsTheHostIssuedIt(
            [Values(Watched.LateJoiner, Watched.ColdReconnected, Watched.Reconnected)] Watched watched, [Values(1, 2)] int copies, [Values(0, 1)] int inputDelayTicks)
        {
            Start(new SimulationConfig { InputDelayTicks = inputDelayTicks });
            Leaving.Transport.LinkLatencyFrames = watched == Watched.Reconnected ? 3 : 0;
            Other.Transport.LinkLatencyFrames = 3;
            if (inputDelayTicks > 0)
                IssueEveryTick(Issue.HostGame, copies);
            foreach (var peer in _h.AllPeers)
                HoldAnInput(peer);
            if (inputDelayTicks == 0)
                IssueEveryTick(Issue.HostGame, copies);
            Run(60);
            int firstCopy = -1;
            int firstBatch = -1;
            void Note(TestTransport transport) => WatchBehindTheState(transport, null, (message, command) =>
            {
                if (firstCopy < 0 && command is ISystemCommand && message.TimingFlags != 0)
                    firstCopy = message.Tick;
            }, batch => firstBatch = firstBatch < 0 ? batch.StartTick : firstBatch);
            if (watched == Watched.Reconnected)
                Note(Leaving.Transport);
            _onNewTransport = Note;
            TakeWatched(watched);
            Run(Frames);

            Assert.GreaterOrEqual(firstCopy, 0, "precondition: the host sent copies behind the state");
            Assert.AreEqual(firstBatch, firstCopy, "precondition: the first copy and the first batch are for the same tick");
            AssertTheEventsAreThoseOfTheHostsCommands();
        }

        // ── A join ──

        // With an extra delay of 6 the host's last slot is the tick before the join's; with 7 it is the join's own.
        [Test]
        public void AJoin_IsPlacedPastTheHostsSlots([Values(0, 6, 7, 12, 25)] int extraDelay)
        {
            Start();
            Leaving.Transport.LinkLatencyFrames = 18;
            foreach (var peer in _h.AllPeers)
            {
                peer.Engine.ApplyExtraDelay(extraDelay, ExtraDelaySource.DynamicPush);
                HoldAnInput(peer);
            }
            WatchOrder(Leaving.Transport);
            Run(60);
            int earliest = Host.Engine.CurrentTick + LateJoinDelayTicks;
            TakeWatched(Watched.Guest);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
            HoldAnInput(late);
            Watch(late);
            Run(Frames);

            int joinTick = _hostRan.Single(ran => ran.Value > 0).Key;
            Assert.AreEqual(earliest + Math.Max(0, extraDelay - 6), joinTick);
            CollectionAssert.IsEmpty(_afterTheirSlot);
            AssertTheEventsAreThoseOfTheHostsCommands();
        }

        // A tick verified short of a command would go to the joiner in the host's state, with nothing to correct it.
        [Test]
        public void TheStateAJoinerTakes_HoldsEveryCommandTheHostRan_AfterTheDelayFell([Values(7, 12)] int before, [Values(8, 15)] int frames)
        {
            Start();
            Other.Transport.LinkLatencyFrames = 12;
            foreach (var peer in _h.AllPeers)
            {
                peer.Engine.ApplyExtraDelay(before, ExtraDelaySource.DynamicPush);
                HoldAnInput(peer);
            }
            IssueEveryTick(Issue.GuestReliable, 1);
            Run(60);
            foreach (var peer in _h.AllPeers)
                peer.Engine.ApplyExtraDelay(0, ExtraDelaySource.DynamicPush);
            Run(frames);
            var late = _h.ConnectLateJoinGuest(new TestTransport(), insideConnectionCallback: true, deterministicHash: true);
            HoldAnInput(late);
            Watch(late);
            Run(Frames);

            Assert.AreEqual(0, _desyncs, "desyncs");
        }
    }
}
