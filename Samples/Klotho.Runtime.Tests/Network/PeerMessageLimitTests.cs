using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.Input;
using xpTURN.Klotho.Logging;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>A reliable command whose serialized size is its blob's.</summary>
    [KlothoSerializable(9421)]
    public partial class LimitBlobReliableCommand : CommandBase, IReliableCommand
    {
        [KlothoOrder(0)] public int SequenceNumber { get; set; }
        [KlothoOrder(1)] public byte[] Blob = Array.Empty<byte>();
        public int OrderKey => 0;
    }

    /// <summary>A player config whose serialized size is its blob's.</summary>
    [KlothoSerializable(MessageTypeId = (NetworkMessageType)231)]
    public partial class LimitBlobPlayerConfig : PlayerConfigBase
    {
        [KlothoOrder(0)] public byte[] Blob = Array.Empty<byte>();
    }

    /// <summary>
    /// An authority — a peer-to-peer host or a server — takes a peer's message up to MaxPeerMessageBytes, and
    /// disconnects a peer that sends a larger one without decoding or relaying it. A peer does not send a command or
    /// a player config past its own value: it logs an error, and the match goes on without it.
    /// </summary>
    [TestFixture]
    public class PeerMessageLimitTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        // The limit from the documentation, not from the code under test.
        const int Limit = 16384;

        LogCapture _log;
        KlothoTestHarness _h;
        readonly List<Peer> _sd = new List<Peer>();

        [SetUp]
        public void SetUp()
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _sd.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        // ── peer-to-peer ──

        void StartP2P(int guests = 2)
        {
            _h = new KlothoTestHarness(_log).WithParticipantTracking(hashParticipants: true, trackReliableCommands: true);
            _h.CreateHost(4);
            for (int i = 0; i < guests; i++)
                _h.AddGuest();
            _h.Host.Transport.DeferPeerDisconnected = true;
            foreach (var g in _h.Guests)
                g.Transport.ForwardGuestBroadcasts = false;
            _h.StartPlaying();
            _h.Host.Transport.ForwardGuestBroadcasts = false;
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
        }

        static KlothoNetworkService P2P(TestPeer p) => (KlothoNetworkService)p.NetworkService;

        static byte[] Wire(INetworkMessage m) => new MessageSerializer().Serialize(m);

        static CommandMessage CommandOf(ICommand c)
        {
            var data = new byte[c.GetSerializedSize()];
            var w = new SpanWriter(data);
            c.Serialize(ref w);
            return new CommandMessage { Tick = c.Tick, PlayerId = c.PlayerId, SenderTick = c.Tick, CommandData = data, CommandDataLength = w.Position };
        }

        static byte[] ReliableSubmitOf(ICommand c, int playerId)
        {
            var data = new byte[c.GetSerializedSize()];
            var w = new SpanWriter(data);
            c.Serialize(ref w);
            return Wire(new ReliableCommandSubmitMessage { PlayerId = playerId, CommandData = data, CommandDataLength = w.Position });
        }

        // The message a slot command of the given blob makes, sized to the wire length asked for.
        static byte[] CommandWireOf(int wireLength, int playerId, int tick)
        {
            int around = Wire(CommandOf(new LargeCompareBlobCommand())).Length;
            var c = new LargeCompareBlobCommand { Blob = new byte[wireLength - around], PlayerId = playerId, Tick = tick };
            var wire = Wire(CommandOf(c));
            Assert.AreEqual(wireLength, wire.Length, "precondition: the message has the length asked for");
            return wire;
        }

        void Hand(TestTransport authority, int peerId, byte[] wire)
        {
            var raise = (Action<int, byte[], int>)typeof(TestTransport).GetField("OnDataReceived", Priv).GetValue(authority);
            raise(peerId, wire, wire.Length);
        }

        int Oversized(KLogLevel level = KLogLevel.Warning) => _log.Entries.Count(e => e.Level == level && e.Message.Contains("versized"));
        int NotSent() => _log.Entries.Count(e => e.Level == KLogLevel.Error && e.Message.Contains("not sent"));

        // T1 — a host takes a guest's message of exactly the limit and relays it; one byte more, and it neither decodes nor
        // relays it and disconnects the guest.
        [TestCase(0)]
        [TestCase(1)]
        public void AHost_TakesAMessageUpToTheLimit_AndDisconnectsTheSenderOfALargerOne(int over)
        {
            StartP2P();
            var sender = _h.Guests[0];
            int tick = _h.Host.CurrentTick + 5;
            int relayed = 0;
            _h.Guests[1].Transport.DropIncoming = (from, data) => { if (data.Length >= Limit) relayed++; return false; };

            Hand(_h.Host.Transport, sender.Transport.LocalPeerId, CommandWireOf(Limit + over, sender.LocalPlayerId, tick));

            Assert.AreEqual(over, _h.Host.Transport.DisconnectPeerCallCount, "disconnects");
            Assert.AreEqual(over, Oversized(), "warnings");
            Assert.AreEqual(1 - over, relayed, "relayed to the other guest");
        }

        // T3 — the limit is the message's, whatever it carries; a game's own message types are under it too.
        [TestCase(NetworkMessageType.PlayerConfig)]
        [TestCase((NetworkMessageType)240)]
        public void AHost_LimitsEveryKindOfMessage(NetworkMessageType type)
        {
            StartP2P();
            byte[] wire = type == NetworkMessageType.PlayerConfig
                ? Wire(new PlayerConfigMessage { PlayerId = _h.Guests[0].LocalPlayerId, ConfigData = new byte[Limit] })
                : new byte[Limit + 1];
            wire[0] = (byte)type;

            Hand(_h.Host.Transport, _h.Guests[0].Transport.LocalPeerId, wire);

            Assert.AreEqual(1, _h.Host.Transport.DisconnectPeerCallCount);
            Assert.AreEqual(1, Oversized());
        }

        // T4 — a guest cut for its size: what it sent before the disconnect arrives is ignored, the cause is logged once,
        // and the others go on verifying without a desync.
        [Test]
        public void AfterTheCut_TheSenderIsIgnored_AndTheOthersGoOn()
        {
            StartP2P();
            var sender = _h.Guests[0];
            var other = _h.Guests[1];
            int desyncs = 0;
            _h.Host.Engine.OnDesyncDetected += (a, b) => desyncs++;
            other.Engine.OnDesyncDetected += (a, b) => desyncs++;
            int peer = sender.Transport.LocalPeerId, tick = _h.Host.CurrentTick + 5;
            int relayed = 0;
            other.Transport.DropIncoming = (from, data) => { if (data.Length > 4096) relayed++; return false; };

            for (int i = 0; i < 3; i++)
                Hand(_h.Host.Transport, peer, CommandWireOf(Limit + 1, sender.LocalPlayerId, tick + i));
            Hand(_h.Host.Transport, peer, CommandWireOf(5000, sender.LocalPlayerId, tick));

            Assert.AreEqual(1, Oversized(), "the cause is logged once");
            Assert.AreEqual(1, _h.Host.Transport.DisconnectPeerCallCount, "one disconnect");
            Assert.AreEqual(0, relayed, "nothing of the sender's is relayed after the cut");
            int before = other.Engine.LastVerifiedTick;
            for (int i = 0; i < 80; i++)
                _h.Tick();
            Assert.Greater(other.Engine.LastVerifiedTick, before + 60, "the other guest keeps verifying");
            Assert.AreEqual(0, desyncs, "desyncs");
        }

        // T5 — the host's own messages are not limited: a guest takes one past the limit.
        [Test]
        public void AGuest_TakesALargerMessageOfTheHost()
        {
            StartP2P();
            var guest = _h.Guests[0];
            int host = _h.Host.LocalPlayerId;
            int calls = 0;
            guest.Transport.DropIncoming = (from, data) => { if (data.Length > Limit) calls++; return false; };

            var c = CommandPool.Get<LargeCompareBlobCommand>();
            c.Blob = new byte[Limit * 2];
            _h.Host.Engine.InputCommand(c);
            for (int i = 0; i < 40; i++)
                _h.Tick();

            Assert.AreEqual(1, calls, "the host sent its command past the limit");
            Assert.IsTrue(guest.Transport.IsConnected);
            Assert.AreEqual(0, Oversized());
            Assert.AreEqual(0, NotSent(), "the host does not refuse its own command");
            Assert.AreEqual(0, _h.Host.Transport.DisconnectPeerCallCount);
        }

        // T6 — 0 and below is no limit, a value below the most a first message may take counts as that, and a new value
        // holds from the next message on.
        [TestCase(0, 0)]
        [TestCase(-5, 0)]
        [TestCase(1, 4096)]
        [TestCase(4095, 4096)]
        [TestCase(4097, 4097)]
        public void TheLimit_IsReadAsDocumented_OnEveryService(int set, int read)
        {
            Assert.AreEqual(Limit, new KlothoNetworkService().MaxPeerMessageBytes);
            Assert.AreEqual(Limit, new ServerNetworkService().MaxPeerMessageBytes);
            Assert.AreEqual(Limit, new ServerDrivenClientService().MaxPeerMessageBytes);
            Assert.AreEqual(Limit, new RoomManagerConfig().MaxPeerMessageBytes);
            Assert.AreEqual(read, new KlothoNetworkService { MaxPeerMessageBytes = set }.MaxPeerMessageBytes);
            Assert.AreEqual(read, new ServerNetworkService { MaxPeerMessageBytes = set }.MaxPeerMessageBytes);
            Assert.AreEqual(read, new ServerDrivenClientService { MaxPeerMessageBytes = set }.MaxPeerMessageBytes);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void WithoutALimit_APeerSendsAndTheAuthorityTakesAnyMessage(bool serverDriven)
        {
            KlothoEngine sender;
            IKlothoNetworkService service;
            TestTransport authority;
            if (serverDriven)
            {
                StartSd();
                ((ServerNetworkService)_sd[0].Service).MaxPeerMessageBytes = 0;
                ((ServerDrivenClientService)_sd[1].Service).MaxPeerMessageBytes = 0;
                (sender, service, authority) = (_sd[1].Engine, _sd[1].Service, _sd[0].Transport);
            }
            else
            {
                StartP2P();
                P2P(_h.Host).MaxPeerMessageBytes = 0;
                P2P(_h.Guests[0]).MaxPeerMessageBytes = 0;
                (sender, service, authority) = (_h.Guests[0].Engine, _h.Guests[0].NetworkService, _h.Host.Transport);
            }
            int configs = 0, large = 0;
            authority.DropIncoming = (from, data) =>
            {
                if (data.Length > 200_000 && data[0] == (byte)NetworkMessageType.PlayerConfig) configs++;
                else if (data.Length > 200_000) large++;
                return false;
            };
            service.SendPlayerConfig(service.LocalPlayerId, ConfigOf(200_001));
            sender.InputCommand(new LargeCompareBlobCommand { Blob = new byte[200_000] });
            if (serverDriven) TickSd(5);
            else _h.Tick();
            Assert.AreEqual(1, configs, "the player config reaches the authority");
            Assert.Greater(large, 0, "the command reaches the authority");
            Assert.AreEqual(0, NotSent());
            Assert.AreEqual(0, Oversized());
            Assert.AreEqual(0, authority.DisconnectPeerCallCount);
        }

        // T7 — a guest's command whose message would be one byte past the limit is not sent and an error is logged once for
        // its type; the guest stays connected, every peer verifies on and none desyncs. At the limit it is sent.
        [TestCase(0)]
        [TestCase(1)]
        public void AGuestsInputPastTheLimit_IsNotSent_AndTheMatchGoesOn(int over)
        {
            StartP2P();
            var guest = _h.Guests[0];
            int desyncs = 0, large = 0;
            foreach (var p in _h.AllPeers)
                p.Engine.OnDesyncDetected += (a, b) => desyncs++;
            _h.Host.Transport.DropIncoming = (from, data) => { if (data.Length >= Limit) large++; return false; };
            int blob = Limit + over - Wire(CommandOf(new LargeCompareBlobCommand())).Length;
            int ticks = 0;
            guest.Engine.OnPreTick += tick =>
            {
                ticks++;
                var c = CommandPool.Get<LargeCompareBlobCommand>();
                c.Blob = new byte[blob];
                guest.Engine.InputCommand(c);
            };
            int before = _h.AllPeers.Min(p => p.Engine.LastVerifiedTick);
            for (int i = 0; i < 80; i++)
                _h.Tick();

            Assert.Greater(ticks, 60, "precondition: the guest issued its command on every tick");
            Assert.AreEqual(over == 0 ? ticks : 0, large, "messages of the limit's size at the host");
            Assert.AreEqual(over, NotSent(), "one error for the type");
            Assert.AreEqual(0, _h.Host.Transport.DisconnectPeerCallCount);
            Assert.Greater(_h.AllPeers.Min(p => p.Engine.LastVerifiedTick), before + 60, "every peer keeps verifying");
            Assert.AreEqual(0, desyncs, "desyncs");
        }

        // T7 — the refused instance goes back to the pool, and another type is logged for itself.
        [Test]
        public void ARefusedCommand_GoesBackToThePool_AndEachTypeIsLogged()
        {
            StartP2P();
            var engine = _h.Guests[0].Engine;
            CommandPool.ClearAll();
            for (int i = 0; i < 3; i++)
            {
                var c = CommandPool.Get<LargeCompareBlobCommand>();
                c.Blob = new byte[Limit];
                engine.InputCommand(c);
                Assert.AreSame(c, CommandPool.Get<LargeCompareBlobCommand>(), "the refused command is back in the pool");
            }
            Assert.AreEqual(1, NotSent());
            engine.InputCommand(new LimitBlobReliableCommand { Blob = new byte[Limit] });
            Assert.AreEqual(2, NotSent());
        }

        // T8 — a reliable command past the limit: the handle comes back resolved, is not retried and takes no sequence number.
        [TestCase(false)]
        [TestCase(true)]
        public void AReliableCommandPastTheLimit_ComesBackResolved_AndIsNotRetried(bool serverDriven)
        {
            KlothoEngine engine;
            Action tick;
            if (serverDriven)
            {
                StartSd();
                engine = _sd[1].Engine;
                tick = () => TickSd();
            }
            else
            {
                StartP2P();
                engine = _h.Guests[0].Engine;
                tick = () => _h.Tick();
            }
            int made = 0;
            var handle = engine.IssueOnce(() => { made++; return new LimitBlobReliableCommand { Blob = new byte[Limit] }; });
            Assert.IsTrue(handle.IsResolved);
            Assert.AreEqual(0, handle.IssueCount);
            for (int i = 0; i < 120; i++)
                tick();
            Assert.AreEqual(1, made, "the command was made once");
            Assert.AreEqual(1, NotSent());

            LimitBlobReliableCommand sent = null;
            var next = engine.IssueOnce(() => sent = new LimitBlobReliableCommand { Blob = new byte[8] });
            Assert.IsFalse(next.IsResolved);
            Assert.AreEqual(0, sent.SequenceNumber, "the refused command took no sequence number");
        }

        // T8 — a retry that has grown past the limit is not sent either: neither the peer-to-peer retry nor the one a
        // server-driven client sends after a full state.
        [TestCase(false)]
        [TestCase(true)]
        public void ARetryPastTheLimit_IsNotSent(bool serverDriven)
        {
            int blob = 8, large = 0;
            Func<ICommand> make = () => new LimitBlobReliableCommand { Blob = new byte[blob] };
            Func<int, byte[], bool> watch = (from, data) => { if (data.Length > Limit) large++; return false; };
            if (serverDriven)
            {
                StartSd();
                _sd[0].Transport.DropIncoming = watch;
                _sd[1].Engine.IssueOnce(make);
                blob = Limit;
                var tracker = typeof(KlothoEngine).GetField("_reliableTracker", Priv).GetValue(_sd[1].Engine);
                tracker.GetType().GetMethod("HandleResyncCompleted", Priv).Invoke(tracker, new object[] { 0 });
                TickSd(5);
                Assert.AreEqual(0, _sd[0].Transport.DisconnectPeerCallCount);
            }
            else
            {
                StartP2P();
                _h.Host.Transport.DropIncoming = watch;
                _h.Guests[0].Engine.IssueOnce(make);
                blob = Limit;
                for (int i = 0; i < 120; i++)
                    _h.Tick();
                Assert.AreEqual(0, _h.Host.Transport.DisconnectPeerCallCount);
            }
            Assert.AreEqual(1, NotSent(), "the retry was refused");
            Assert.AreEqual(0, large, "messages past the limit at the authority");
        }

        // A command of 0xA7 bytes, told apart from the match's own by them.
        static byte[] MarkedBlob(int length)
        {
            var b = new byte[length];
            Array.Fill(b, (byte)0xA7);
            return b;
        }

        static bool IsMarked(byte[] data)
        {
            for (int i = 0, run = 0; i < data.Length; i++)
            {
                run = data[i] == 0xA7 ? run + 1 : 0;
                if (run == 8) return true;
            }
            return false;
        }

        // T18 — peer-to-peer, a retry refused for its size is not counted, logged or shown as outstanding: nothing was sent. It is
        // made again on the retry interval, and once it fits it goes out as a retry.
        [TestCase(false)]
        [TestCase(true)]
        public void ARefusedRetry_IsNotCounted_AndTheCommandGoesOutOnceItFits(bool reliable)
        {
            StartP2P();
            CommandPool.ClearAll();
            var engine = _h.Guests[0].Engine;
            int blob = 8, made = 0, arrived = 0;
            bool lose = true;
            ICommand last = null;
            _h.Host.Transport.DropIncoming = (from, data) =>
            {
                if (data[0] != (byte)NetworkMessageType.Command || !IsMarked(data)) return false;
                arrived++;
                return lose;
            };
            var handle = engine.IssueOnce(() =>
            {
                made++;
                if (reliable)
                {
                    var r = CommandPool.Get<LimitBlobReliableCommand>();
                    r.Blob = MarkedBlob(blob);
                    return last = r;
                }
                var c = CommandPool.Get<LargeCompareBlobCommand>();
                c.Blob = MarkedBlob(blob);
                return last = c;
            });
            for (int i = 0; i < 5; i++)
                _h.Tick();
            Assert.AreEqual(1, arrived, "precondition: the first send was lost");
            int target = handle.OutstandingTargetTick;

            blob = Limit;
            lose = false;
            for (int refused = 1; refused <= 3; refused++)
            {
                int at = engine.CurrentTick, before = made;
                while (made == before)
                {
                    Assert.Less(engine.CurrentTick, at + 30, "it is made again on the retry interval");
                    _h.Tick();
                }
                if (refused > 1) Assert.GreaterOrEqual(engine.CurrentTick, at + 19, "not sooner than the retry interval");
                Assert.AreSame(last, reliable ? CommandPool.Get<LimitBlobReliableCommand>() : (ICommand)CommandPool.Get<LargeCompareBlobCommand>(), "the refused command is back in the pool");
            }
            Assert.AreEqual(1, handle.IssueCount);
            Assert.AreEqual(target, handle.OutstandingTargetTick);
            Assert.IsFalse(_log.Contains(KLogLevel.Warning, "Retry:"));
            Assert.AreEqual(1, NotSent());
            Assert.AreEqual(1, arrived);

            blob = 8;
            for (int i = 0; i < 25; i++)
                _h.Tick();
            Assert.AreEqual(2, arrived, "it goes out once it fits");
            Assert.AreEqual(2, handle.IssueCount);
            Assert.AreEqual(!reliable, handle.OutstandingTargetTick > target, "the target tick of a command that holds an input slot is the retry's");
            Assert.IsFalse(handle.IsResolved);
        }

        public enum NotOut { AHostsRetry, ASecondCommandOfATick, ASecondCommandOfATickServerDriven }

        // IssueOnce counts, logs and shows as outstanding what goes out: not a retry of a reliable command the host has given
        // every peer already, nor a command for a tick that has one, which is made again on the retry interval.
        [Test]
        public void ACommandThatDoesNotGoOut_IsNotCounted([Values] NotOut what)
        {
            KlothoEngine engine;
            TestTransport to;
            Action tick = () => _h.Tick();
            if (what == NotOut.ASecondCommandOfATickServerDriven)
            {
                StartSd();
                (engine, to, tick) = (_sd[1].Engine, _sd[0].Transport, () => TickSd());
            }
            else
            {
                StartP2P();
                (engine, to) = what == NotOut.AHostsRetry ? (_h.Host.Engine, _h.Guests[0].Transport) : (_h.Guests[0].Engine, _h.Host.Transport);
            }
            // A server's client also sends what the server has not answered again, on the wall clock (ClientInputBundle).
            int arrived = 0;
            to.DropIncoming = (from, data) => { if (data[0] != (byte)NetworkMessageType.ClientInputBundle && IsMarked(data)) arrived++; return false; };
            int sent = 1;
            if (what != NotOut.AHostsRetry)
            {
                engine.InputCommand(new LargeCompareBlobCommand { Blob = new byte[8] });
                sent = 0;
            }
            var handle = engine.IssueOnce(() => what == NotOut.AHostsRetry ? new LimitBlobReliableCommand { Blob = MarkedBlob(8) } : (ICommand)new LargeCompareBlobCommand { Blob = MarkedBlob(8) });
            Assert.AreEqual(-1, handle.OutstandingTargetTick, "its target tick, as nothing is out or it holds no input slot");
            for (int i = 0; i < 10; i++) tick();
            Assert.AreEqual((sent, sent), (arrived, handle.IssueCount), "commands that arrived, and the count");

            for (int i = 0; i < 20; i++) tick();
            Assert.AreEqual((1, 1), (arrived, handle.IssueCount), "commands that arrived, and the count, past the first retry");
            Assert.AreEqual(what != NotOut.AHostsRetry, handle.OutstandingTargetTick >= 0, "it has a target tick");
            Assert.AreEqual(what == NotOut.AHostsRetry ? 0 : 1, _log.Entries.Count(e => e.Message.Contains("[Reliable] Retry:")), "retries logged");
        }

        // The handle's target tick is the one its command goes out for, less the lead every command of the client has: of the
        // first one, and of the retry that follows a PastTick reject.
        [Test]
        public void TheTargetTickOfAHandle_IsTheOneItsCommandGoesOutFor()
        {
            StartSd();
            var engine = _sd[1].Engine;
            var ticks = new List<int>();
            _sd[0].Transport.DropIncoming = (from, data) =>
            {
                if (data[0] == (byte)NetworkMessageType.ClientInput && IsMarked(data))
                    ticks.Add(((ClientInputMessage)new MessageSerializer().Deserialize(data, data.Length)).Tick - engine.RecommendedExtraDelay);
                return false;
            };
            var handle = engine.IssueOnce(() => new LargeCompareBlobCommand { Blob = MarkedBlob(8) });
            int first = handle.OutstandingTargetTick;
            TickSd(3);
            _sd[0].Transport.Send(_sd[1].Transport.LocalPeerId, Wire(new CommandRejectedMessage { Tick = first, CommandTypeId = handle.CommandTypeId, Reason = (byte)RejectionReason.PastTick }), DeliveryMethod.Reliable);
            TickSd(3);

            Assert.AreEqual((2, ReliabilityPolicy.Default.ExtraDelayStep), (handle.IssueCount, handle.CurrentExtraDelay), "precondition: it went out again, with a lead");
            CollectionAssert.AreEqual(new[] { first, handle.OutstandingTargetTick }, ticks);
        }

        // Peer-to-peer a reliable command holds no input slot: a game that asks its handle sends the input of that tick too,
        // and both arrive.
        [Test]
        public void AReliableCommand_CollidesWithNoInput([Values] bool ofTheHost)
        {
            StartP2P();
            var (engine, to) = ofTheHost ? (_h.Host.Engine, _h.Guests[0].Transport) : (_h.Guests[0].Engine, _h.Host.Transport);
            int arrived = 0;
            to.DropIncoming = (from, data) => { if (IsMarked(data)) arrived++; return false; };
            var handle = engine.IssueOnce(() => new LimitBlobReliableCommand { Blob = MarkedBlob(8) });
            bool collides = false;
            for (int i = 0; i < 25; i++)
            {
                collides |= handle.WouldCollideAt(engine.CurrentTick);
                if (i == 0) engine.InputCommand(new LargeCompareBlobCommand { Blob = MarkedBlob(8) });
                _h.Tick();
            }

            Assert.IsFalse(collides);
            Assert.AreEqual(ofTheHost ? (2, 1) : (3, 2), (arrived, handle.IssueCount), "commands that arrived, the input among them, and the count past the first retry");
        }

        // Server-driven: the client issues two commands and confirms the first, neither arrives, and a full state is applied.
        // Returns the sequence number of every reliable command that reaches the server.
        List<int> LoseTwoCommands_ThenApplyAState(Func<ICommand> make, Action beforeTheState, out IReliableCommandHandle second)
        {
            StartSd();
            var client = _sd[1];
            var sequences = new List<int>();
            var serializer = new MessageSerializer();
            var factory = new CommandFactory();
            int states = 0;
            bool lose = true;
            _sd[0].Transport.DropIncoming = (from, data) =>
            {
                if (data[0] != (byte)NetworkMessageType.ReliableCommandSubmit) return false;
                var reader = new SpanReader(((ReliableCommandSubmitMessage)serializer.Deserialize(data)).CommandDataSpan);
                Assert.IsTrue(factory.TryDeserializeCommandRaw(ref reader, out var c, out _));
                sequences.Add(((IReliableCommand)c).SequenceNumber);
                return lose;
            };
            client.Engine.OnResyncCompleted += t => states++;
            client.Engine.IssueOnce(make).Confirm();
            second = client.Engine.IssueOnce(make);
            TickSd(5);
            CollectionAssert.AreEqual(new[] { 0, 1 }, sequences, "precondition: both were sent and lost");
            lose = false;

            // The client misses a few verified ticks, so that the state it asks for is ahead of it.
            client.Transport.DropIncoming = (from, data) => data[0] == (byte)NetworkMessageType.VerifiedState;
            TickSd(5);
            beforeTheState?.Invoke();
            ((ServerDrivenClientService)client.Service).SendFullStateRequest(client.Engine.CurrentTick);
            for (int i = 0; i < 20 && states == 0; i++)
                TickSd();
            client.Transport.DropIncoming = null;
            Assert.AreEqual(1, states, "precondition: a full state was applied");
            return sequences;
        }

        // T19 — server-driven, a reliable command that no longer fits when it is sent again after a full state goes out once it
        // fits: on the retry interval, with its first sequence number, once. One resolved meanwhile does not.
        [TestCase(false)]
        [TestCase(true)]
        public void ACommandRefusedAfterAFullState_GoesOutOnceItFits(bool resolvedMeanwhile)
        {
            CommandPool.ClearAll();
            int blob = 8, made = 0;
            ICommand last = null;
            var sequences = LoseTwoCommands_ThenApplyAState(() =>
            {
                made++;
                var c = CommandPool.Get<LimitBlobReliableCommand>();
                c.Blob = new byte[blob];
                return last = c;
            }, () => blob = Limit, out var handle);
            int before = made;
            Assert.AreSame(last, CommandPool.Get<LimitBlobReliableCommand>(), "the refused command is back in the pool");
            TickSd(10);
            Assert.AreEqual(before, made, "not sooner than the retry interval");
            TickSd(40);
            Assert.AreEqual(before + 2, made, "it is made again on the retry interval");
            Assert.AreEqual(2, sequences.Count);
            Assert.AreEqual(1, NotSent());

            blob = 8;
            if (resolvedMeanwhile) handle.Confirm();
            TickSd(25);
            CollectionAssert.AreEqual(resolvedMeanwhile ? new[] { 0, 1 } : new[] { 0, 1, 1 }, sequences);
            TickSd(60);
            Assert.AreEqual(resolvedMeanwhile ? 2 : 3, sequences.Count, "it goes out once");
            Assert.AreEqual(1, handle.IssueCount);
        }

        // T21 — server-driven, a reliable command that fits is sent again at the full state: once, with its first sequence
        // number whatever number the factory leaves on it.
        [Test]
        public void ACommandLostBeforeAFullState_GoesOutAgainAtTheState_Once()
        {
            int made = 0;
            var sequences = LoseTwoCommands_ThenApplyAState(
                () => { made++; return new LimitBlobReliableCommand { Blob = new byte[8], SequenceNumber = 9 }; }, null, out var handle);
            Assert.AreEqual(3, made);
            TickSd(60);
            CollectionAssert.AreEqual(new[] { 0, 1, 1 }, sequences);
            Assert.AreEqual(3, made);
            Assert.AreEqual(1, handle.IssueCount);
        }

        // T20 — an issue ends the one before it, whether the new command goes out or is refused for its size.
        [Test]
        public void AnIssue_EndsTheOneBeforeIt([Values(false, true)] bool serverDriven, [Values(false, true)] bool refused)
        {
            if (serverDriven) StartSd();
            else StartP2P();
            var engine = serverDriven ? _sd[1].Engine : _h.Guests[0].Engine;
            int made = 0, ended = 0;
            var first = engine.IssueOnce(() => { made++; return new LimitBlobReliableCommand { Blob = new byte[8] }; });
            first.OnResolved += () => ended++;
            var second = engine.IssueOnce(() => new LimitBlobReliableCommand { Blob = new byte[refused ? Limit : 8] });
            Assert.IsTrue(first.IsResolved);
            Assert.AreEqual(1, ended);
            Assert.AreEqual(refused, second.IsResolved);
            Assert.AreEqual(refused ? 0 : 1, second.IssueCount);
            if (serverDriven) TickSd(60);
            else for (int i = 0; i < 60; i++) _h.Tick();
            Assert.AreEqual(1, made, "the first is not made again");
        }

        // A player config whose message has the given length.
        static LimitBlobPlayerConfig ConfigOf(int wireLength)
        {
            byte[] Message(LimitBlobPlayerConfig c)
            {
                var data = new byte[c.GetSerializedSize()];
                var w = new SpanWriter(data);
                c.Serialize(ref w);
                return Wire(new PlayerConfigMessage { ConfigData = data });
            }
            var config = new LimitBlobPlayerConfig { Blob = new byte[wireLength - Message(new LimitBlobPlayerConfig()).Length] };
            Assert.AreEqual(wireLength, Message(config).Length, "precondition: the message has the length asked for");
            return config;
        }

        // T9 — a guest's player config of exactly the limit is applied on every peer; one byte more, and it is not sent and
        // applied nowhere. The host's is not limited.
        [TestCase(0)]
        [TestCase(1)]
        public void AGuestsPlayerConfigPastTheLimit_IsNotSent(int over)
        {
            StartP2P();
            int applied = 0;
            foreach (var p in _h.AllPeers)
                p.Engine.OnPlayerConfigReceived += (id, first) => applied++;
            _h.Guests[0].NetworkService.SendPlayerConfig(_h.Guests[0].LocalPlayerId, ConfigOf(Limit + over));
            _h.PumpMessages();
            Assert.AreEqual(over, NotSent());
            Assert.AreEqual(over == 0 ? 3 : 0, applied);
            Assert.AreEqual(0, _h.Host.Transport.DisconnectPeerCallCount);

            applied = 0;
            _h.Host.NetworkService.SendPlayerConfig(_h.Host.LocalPlayerId, ConfigOf(Limit + 1));
            _h.PumpMessages();
            Assert.AreEqual(3, applied, "the host's is applied on every peer");
        }

        [TestCase(0)]
        [TestCase(1)]
        public void AClientsPlayerConfigPastTheLimit_IsNotSent(int over)
        {
            StartSd();
            int large = 0;
            _sd[0].Transport.DropIncoming = (from, data) => { if (data.Length >= Limit) large++; return false; };
            _sd[1].Service.SendPlayerConfig(_sd[1].Service.LocalPlayerId, ConfigOf(Limit + over));
            TickSd(5);
            Assert.AreEqual(over, NotSent());
            Assert.AreEqual(1 - over, large);
            Assert.AreEqual(0, _sd[0].Transport.DisconnectPeerCallCount);
        }

        // ── server-driven ──

        sealed class Peer
        {
            public TestTransport Transport = new TestTransport();
            public IKlothoNetworkService Service;
            public KlothoEngine Engine;
        }

        Peer MakeSd(bool server)
        {
            var factory = new CommandFactory();
            var peer = new Peer();
            peer.Engine = new KlothoEngine(new SimulationConfig { Mode = NetworkMode.ServerDriven, TickIntervalMs = 50, MaxRollbackTicks = 50, UsePrediction = !server, InputDelayTicks = 1 },
                new SessionConfig { CountdownDurationMs = 0, MinPlayers = 2 });
            if (server)
            {
                var s = new ServerNetworkService();
                s.Initialize(peer.Transport, factory, _log);
                peer.Service = s;
                peer.Engine.Initialize(new TestSimulation(), s, _log);
                peer.Engine.SetCommandFactory(factory);
                s.SubscribeEngine(peer.Engine);
                s.CreateRoom("test", 4);
                s.Listen("localhost", 7777, 4);
            }
            else
            {
                var s = new ServerDrivenClientService();
                s.Initialize(peer.Transport, factory, _log);
                peer.Service = s;
                peer.Engine.Initialize(new TestSimulation(), s, _log);
                peer.Engine.SetCommandFactory(factory);
                s.SubscribeEngine(peer.Engine);
                s.JoinRoom("test");
                s.Connect("localhost", 7777);
            }
            _sd.Add(peer);
            return peer;
        }

        void TickSd(int count = 1, float deltaTime = 0.05f)
        {
            for (int n = 0; n < count; n++)
            {
                _sd[0].Transport.PollEvents();
                foreach (var p in _sd)
                {
                    if (!p.Transport.IsConnected) continue;
                    p.Service.Update();
                    if (p.Service.Phase == SessionPhase.Playing)
                        p.Engine.Update(deltaTime);
                }
            }
        }

        // _sd[0] is the server, _sd[1] and _sd[2] its clients.
        void StartSd()
        {
            MakeSd(true);
            for (int i = 0; i < 2; i++)
            {
                MakeSd(false);
                TickSd(12, 0f);
            }
            _sd[1].Service.SetReady(true);
            _sd[2].Service.SetReady(true);
            TickSd(24, 0f);
            foreach (var p in _sd)
                Assert.AreEqual(SessionPhase.Playing, p.Service.Phase, "precondition: Playing");
            TickSd(10);
            _log.Clear();
        }

        static byte[] InputOf(int blob, int playerId, int tick)
        {
            var c = CommandOf(new LargeCompareBlobCommand { Blob = new byte[blob], PlayerId = playerId, Tick = tick });
            return Wire(new ClientInputMessage { PlayerId = playerId, Tick = tick, CommandData = c.CommandData, CommandDataLength = c.CommandDataLength });
        }

        static byte[] BundleOf(int blob, int playerId, int tick)
        {
            var c = CommandOf(new LargeCompareBlobCommand { Blob = new byte[blob], PlayerId = playerId, Tick = tick });
            var bundle = new ClientInputBundleMessage { PlayerId = playerId, Count = 1 };
            bundle.EnsureCapacity(1);
            bundle.Entries[0].Tick = tick;
            bundle.Entries[0].CommandData = c.CommandData;
            bundle.Entries[0].CommandDataLength = c.CommandDataLength;
            return Wire(bundle);
        }

        // T2 — a server takes a client's message of exactly the limit and disconnects the sender of a larger one, on each of
        // the three paths a command comes in by; the other client goes on.
        [Test]
        public void AServer_LimitsEveryPathACommandComesInBy([Values("input", "bundle", "reliable")] string path, [Values(0, 1)] int over)
        {
            StartSd();
            int player = _sd[1].Service.LocalPlayerId, tick = _sd[0].Engine.CurrentTick + 5;
            Func<int, byte[]> make = path == "input" ? b => InputOf(b, player, tick)
                : path == "bundle" ? b => BundleOf(b, player, tick)
                : b => ReliableSubmitOf(new LimitBlobReliableCommand { Blob = new byte[b], PlayerId = player }, player);
            byte[] wire = make(Limit + over - make(0).Length);
            Assert.AreEqual(Limit + over, wire.Length, "precondition: the message has the length asked for");

            Hand(_sd[0].Transport, _sd[1].Transport.LocalPeerId, wire);

            Assert.AreEqual(over, _sd[0].Transport.DisconnectPeerCallCount, "disconnects");
            Assert.AreEqual(over, Oversized(), "warnings");
            Assert.IsFalse(_log.Contains(KLogLevel.Warning, "alformed"), "the message is a well-formed one");
            int before = _sd[2].Engine.LastVerifiedTick;
            TickSd(40);
            Assert.Greater(_sd[2].Engine.LastVerifiedTick, before + 30, "the other client keeps verifying");
        }

        // T7 — a client's input past the limit is not sent.
        [TestCase(0)]
        [TestCase(1)]
        public void AClientsInputPastTheLimit_IsNotSent(int over)
        {
            StartSd();
            int large = 0;
            _sd[0].Transport.DropIncoming = (from, data) => { if (data.Length >= Limit) large++; return data.Length > 100; };
            var c = CommandPool.Get<LargeCompareBlobCommand>();
            c.Blob = new byte[Limit + over - InputOf(0, 1, 1).Length];
            _sd[1].Engine.InputCommand(c);
            Assert.AreEqual(1 - over, large);
            Assert.AreEqual(over, NotSent());
        }

        // ── a server of several rooms ──

        sealed class LimitedTransport : TestTransport, IInboundSizeLimitedTransport { public int MaxInboundMessageBytes { get; set; } = -1; }

        sealed class NoCallbacks : ISimulationCallbacks
        {
            public void RegisterSystems(EcsSimulation simulation) { }
            public void OnInitializeWorld(IKlothoEngine engine) { }
            public void OnPollInput(int playerId, int tick, ICommandSender sender) { }
            public void OnPlayerJoinedWorld(IKlothoEngine engine, Frame frame, int playerId) { }
        }

        sealed class OneLogFactory : IKLoggerFactory
        {
            public IKLogger Log;
            public IKLogger CreateLogger(string category) => Log;
            public void Dispose() { }
        }

        (RoomManager manager, LimitedTransport transport) MakeRooms(int limit)
        {
            var transport = new LimitedTransport();
            transport.Listen("localhost", 7777, 8);
            var router = new RoomRouter(transport, _log);
            var config = new RoomManagerConfig
            {
                MaxRooms = 2,
                MaxPeerMessageBytes = limit,
                AssetRegistry = new DataAssetRegistry(),
                SimulationConfigFactory = () => new SimulationConfig { Mode = NetworkMode.ServerDriven, MaxEntities = 16, MaxRollbackTicks = 1, SyncCheckInterval = 1, UsePrediction = false, InputDelayTicks = 1 },
                SessionConfigFactory = () => new SessionConfig(),
                CallbacksFactory = log => new NoCallbacks(),
            };
            return (new RoomManager(transport, router, new OneLogFactory { Log = _log }, config), transport);
        }

        // T10 — the shared transport, the router and every room follow the config's value.
        [TestCase(0, 0)]
        [TestCase(100, 4096)]
        [TestCase(Limit, Limit)]
        [TestCase(50_000, 50_000)]
        public void EveryRoom_FollowsTheConfiguredLimit(int configured, int read)
        {
            var (manager, transport) = MakeRooms(configured);
            Assert.AreEqual(read, transport.MaxInboundMessageBytes, "the shared transport");
            for (int i = 0; i < 2; i++)
                Assert.AreEqual(read, manager.CreateRoom(i).NetworkService.MaxPeerMessageBytes, "room " + i);
            Assert.AreEqual(read, transport.MaxInboundMessageBytes, "a room does not change the shared transport's");
        }

        // T10 — a message past the limit is not queued for a room, whether its sender has one or not, and the sender is
        // disconnected; one at the limit is queued.
        [TestCase(true, Limit, Limit, true)]
        [TestCase(true, Limit + 1, Limit, false)]
        [TestCase(true, Limit + 1, 0, true)]
        [TestCase(false, Limit, Limit, true)]
        [TestCase(false, Limit + 1, Limit, false)]
        public void TheRouter_QueuesAMessageUpToTheLimit(bool routed, int length, int limit, bool taken)
        {
            var (manager, transport) = MakeRooms(limit);
            var room = manager.CreateRoom(0);
            var peer = new TestTransport();
            peer.Connect("localhost", 7777);
            if (routed)
                Hand(transport, peer.LocalPeerId, Wire(new RoomHandshakeMessage { RoomId = 0 }));
            while (room.InboundQueue.TryDequeue(out _)) { }
            _log.Clear();

            Hand(transport, peer.LocalPeerId, new byte[length]);

            int queued = 0;
            while (room.InboundQueue.TryDequeue(out var e))
                if (e.Type == InboundEventType.Data)
                    queued++;
            Assert.AreEqual(routed && taken ? 1 : 0, queued, "messages queued for the room");
            Assert.AreEqual(taken ? 0 : 1, Oversized(), "warnings");
            Assert.AreEqual(routed && taken ? 0 : 1, transport.DisconnectPeerCallCount, "disconnects");
        }

        // T10 — a host and a server hand their limit to a transport that takes one, before and after the room is made; a
        // guest and a client do not.
        [Test]
        public void TheAuthority_HandsItsLimitToItsTransport()
        {
            var factory = new CommandFactory();
            var hostTransport = new LimitedTransport();
            var host = new KlothoNetworkService();
            host.Initialize(hostTransport, factory, _log);
            host.CreateRoom("t", 4);
            Assert.AreEqual(Limit, hostTransport.MaxInboundMessageBytes);
            host.MaxPeerMessageBytes = 30_000;
            Assert.AreEqual(30_000, hostTransport.MaxInboundMessageBytes);

            var serverTransport = new LimitedTransport();
            var server = new ServerNetworkService { MaxPeerMessageBytes = 20_000 };
            server.Initialize(serverTransport, factory, _log);
            server.CreateRoom("t", 4);
            Assert.AreEqual(20_000, serverTransport.MaxInboundMessageBytes);
            server.MaxPeerMessageBytes = 0;
            Assert.AreEqual(0, serverTransport.MaxInboundMessageBytes);

            var guestTransport = new LimitedTransport();
            var guest = new KlothoNetworkService();
            guest.Initialize(guestTransport, factory, _log);
            guest.JoinRoom("t");
            guest.MaxPeerMessageBytes = 30_000;
            Assert.AreEqual(-1, guestTransport.MaxInboundMessageBytes);
        }

        // T15 — reading the size of a command that is sent allocates nothing.
        [Test]
        public void ReadingACommandsSize_AllocatesNothing()
        {
            StartP2P();
            var refuses = (Func<ICommand, bool>)Delegate.CreateDelegate(typeof(Func<ICommand, bool>), _h.Guests[0].Engine,
                typeof(KlothoEngine).GetMethod("RefusesOwnCommand", Priv));
            var c = new LargeCompareBlobCommand { Blob = new byte[200] };
            bool refused = refuses(c);
            long bytes = AllocProbe.SmallestWindow(() => { for (int i = 0; i < 2000; i++) refused |= refuses(c); });
            Assert.IsFalse(refused);
            Assert.AreEqual(0, bytes);
        }
    }
}
