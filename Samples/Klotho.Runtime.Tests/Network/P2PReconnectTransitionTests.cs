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
    /// How a peer-to-peer guest's reconnect goes from one state to the next. Once the host has accepted it, the guest waits
    /// for the state until the state arrives, the link is lost or the reconnect's time limit passes, and a state that takes
    /// long to arrive ends the reconnect all the same. A failure is reported once, for one reason. A guest that leaves the
    /// room stops reconnecting to it, and a link that comes up after the failure adds no player to the room.
    /// </summary>
    [TestFixture]
    public class P2PReconnectTransitionTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const long FrameMs = 25;

        static FieldInfo ServiceField(string name) => typeof(KlothoNetworkService).GetField(name, Priv);
        static readonly FieldInfo ReconnectStateField = ServiceField("_reconnectState");
        static readonly FieldInfo StartTimeField = ServiceField("_reconnectStartTimeMs");
        static readonly FieldInfo TransportTryField = ServiceField("_lastTransportReconnectTime");
        // Every wall-clock time the reconnect's waits count from.
        static readonly FieldInfo[] ReconnectClockFields = typeof(KlothoNetworkService).GetFields(Priv)
            .Where(f => f.FieldType == typeof(long) && f.Name.Contains("Time") && (f.Name.Contains("econnect") || f.Name.Contains("ullState"))).ToArray();
        static readonly MethodInfo HandleRejectMethod = typeof(KlothoNetworkService).GetMethod("HandleReconnectReject", Priv);
        static readonly MethodInfo CorrectiveResetMethod = typeof(KlothoEngine).GetMethod("TryCorrectiveReset", Priv);
        static readonly MethodInfo HandleDataReceivedMethod = typeof(KlothoNetworkService).GetMethod("HandleDataReceived", Priv);

        LogCapture _log;
        KlothoTestHarness _h;
        TestPeer Host => _h.Host;
        TestPeer G1 => _h.Guests[0];

        // What reached the guest from the first full state on, kept from it until Release.
        readonly List<(int PeerId, byte[] Data)> _kept = new List<(int, byte[])>();
        bool _keepFromState, _keeping;
        readonly List<ReconnectRejectReason> _failures = new List<ReconnectRejectReason>();
        int _returns, _desyncs, _requests;

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void Start(int link = 1)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig { CatchupMaxTicksPerFrame = 5 });
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            G1.Transport.LinkLatencyFrames = link;
            foreach (var peer in _h.AllPeers)
            {
                var p = peer;
                p.Engine.ApplyExtraDelay(2 * link + 2, ExtraDelaySource.DynamicPush);
                int seq = p.LocalPlayerId * 100000;
                p.Engine.OnPreTick += tick =>
                {
                    var c = CommandPool.Get<ColdReconnectContinuousCommand>();
                    c.Seq = seq++;
                    p.Engine.InputCommand(c);
                };
                p.Engine.OnDesyncDetected += (l, r) => _desyncs++;
                p.Engine.OnMatchReset += r => p.Simulation.AlignTick(p.Engine.CurrentTick);
                p.Engine.OnResyncCompleted += t => p.Simulation.AlignTick(p.Engine.CurrentTick);
            }
            _kept.Clear();
            _failures.Clear();
            _keepFromState = _keeping = false;
            _returns = _desyncs = _requests = 0;
            G1.NetworkService.OnReconnected += () =>
            {
                _returns++;
                G1.Engine.ApplyExtraDelay(2 * link + 2, ExtraDelaySource.DynamicPush);
            };
            G1.NetworkService.OnReconnectFailed += r => _failures.Add(r);
            G1.Transport.DropIncoming = (peerId, data) =>
            {
                if (!_keeping && !(_keepFromState && Message(data) is FullStateResponseMessage))
                    return false;
                _keeping = true;
                _kept.Add((peerId, (byte[])data.Clone()));
                return true;
            };
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                if (Message(data) is ReconnectRequestMessage)
                    _requests++;
                return false;
            };
            Frames(60);
        }

        static object Message(byte[] data) => new MessageSerializer().Deserialize(data, data.Length);
        static string State(TestPeer p) => ReconnectStateField.GetValue(p.NetworkService).ToString();
        static void Back(FieldInfo field, TestPeer p, long ms)
        {
            long at = (long)field.GetValue(p.NetworkService);
            if (at > 0)
                field.SetValue(p.NetworkService, at - ms);
        }

        // One frame of 25 ms; the guest's reconnect clocks move with the frames, and it runs while its link is down too.
        void Frame()
        {
            foreach (var field in ReconnectClockFields)
                Back(field, G1, FrameMs);
            _h.Tick();
            if (!G1.Transport.IsConnected || G1.Phase != SessionPhase.Playing)
                G1.Engine.Update(FrameMs / 1000f);
        }

        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
                Frame();
        }

        void FramesUntil(Func<bool> done, int atMost, string what)
        {
            for (int i = 0; i < atMost && !done(); i++)
                Frame();
            Assert.IsTrue(done(), $"{what} — {Outcome()}");
        }

        void Release()
        {
            _keepFromState = _keeping = false;
            foreach (var (peerId, data) in _kept)
                HandleDataReceivedMethod.Invoke(G1.NetworkService, new object[] { peerId, data, data.Length });
            _kept.Clear();
        }

        // The link is lost for `reason`, on both sides.
        void Cut(DisconnectReason reason) => G1.Transport.LoseLink(reason);

        void ReconnectUpTo(string state)
        {
            _keepFromState = state == "WaitingForFullState";
            Cut(DisconnectReason.NetworkFailure);
            TransportTryField.SetValue(G1.NetworkService, state == "WaitingForTransport" ? long.MaxValue / 4 : 0L);
            FramesUntil(() => State(G1) == state, 60, $"precondition: the guest reaches {state}");
        }

        string Outcome() => $"state {State(G1)}, phase {G1.Phase}, returns {_returns}, failures [{string.Join(",", _failures)}], " +
            $"requests {_requests}, desyncs {_desyncs}, host at {Host.CurrentTick}/{Host.Engine.LastVerifiedTick}, guest at {G1.CurrentTick}/{G1.Engine.LastVerifiedTick}";

        void AssertTheGuestIsBack()
        {
            Assert.AreEqual(1, _returns, $"the reconnect ends once — {Outcome()}");
            Assert.IsEmpty(_failures, Outcome());
            Assert.AreEqual(SessionPhase.Playing, G1.Phase, Outcome());
            Assert.Less(Host.CurrentTick - G1.Engine.LastVerifiedTick, 40, $"the guest verifies with the host — {Outcome()}");
        }

        // The host resets the match just before the link comes back, or while the guest awaits the answer.
        [Test]
        public void AResetBeforeTheAnswer_DoesNotStopTheGuest([Values(1, 4, 8, 12)] int link, [Values(-2, -1, 0, 1, 2)] int at)
        {
            Start(link);
            Cut(DisconnectReason.NetworkFailure);
            for (int i = 0; i < 60; i++)
            {
                if (i == 20)
                    TransportTryField.SetValue(G1.NetworkService, 0L);
                if (i == 20 + at)
                {
                    typeof(KlothoEngine).GetField("_lastCorrectiveResetMs", Priv).SetValue(Host.Engine, 0L);
                    CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.CurrentTick });
                }
                if (i < 20)
                    TransportTryField.SetValue(G1.NetworkService, long.MaxValue / 4);
                Frame();
            }
            Frames(200);

            AssertTheGuestIsBack();
            Assert.AreEqual(0, _desyncs, Outcome());
        }

        // The state of a reconnect the host accepted takes 5.75 or 25 seconds to arrive.
        [Test]
        public void AStateLongInComing_EndsTheReconnect([Values(1, 8)] int link, [Values(230, 1000)] int late)
        {
            Start(link);
            ReconnectUpTo("WaitingForFullState");
            FramesUntil(() => _kept.Count > 0, 40, "precondition: the state is on its way");
            Frames(late);
            Assert.AreEqual("WaitingForFullState", State(G1), $"the guest still waits — {Outcome()}");
            Assert.AreEqual(1, _requests, $"it asked once — {Outcome()}");
            Release();
            Frames(400);

            AssertTheGuestIsBack();
        }

        [Test]
        public void ALinkLostBeforeTheState_IsConnectedAgain(
            [Values(DisconnectReason.NetworkFailure, DisconnectReason.RemoteDisconnect, DisconnectReason.LocalDisconnect, DisconnectReason.Unknown)] DisconnectReason reason,
            [Values(1, 8)] int link, [Values(0, 60)] int after)
        {
            Start(link);
            ReconnectUpTo("WaitingForFullState");
            FramesUntil(() => _kept.Count > 0, 40, "precondition: the state is on its way");
            Frames(after);
            _keepFromState = _keeping = false;
            _kept.Clear();
            Cut(reason);
            FramesUntil(() => _returns > 0, 160, "the guest is back within four seconds");
            Frames(200);

            AssertTheGuestIsBack();
            Assert.AreEqual(3, Host.NetworkService.PlayerCount, Outcome());
        }

        // The transport refuses the connection, as a host that still counts the lost link does.
        [Test]
        public void AConnectionThatIsRefused_IsTriedAgain([Values(1, 2, 5)] int times, [Values(1, 8)] int link)
        {
            Start(link);
            int reconnecting = 0;
            G1.NetworkService.OnReconnecting += () => reconnecting++;
            Cut(DisconnectReason.NetworkFailure);
            for (int i = 0; i < times; i++)
            {
                TransportTryField.SetValue(G1.NetworkService, long.MaxValue / 4);
                Frames(40);
                Assert.AreEqual("WaitingForTransport", State(G1), $"precondition: the guest waits for the connection — {Outcome()}");
                G1.Transport.SimulateDisconnect(DisconnectReason.ConnectionRejected);
                Assert.AreEqual(SessionPhase.Playing, G1.Phase, $"refused {i + 1} times — {Outcome()}");
            }
            TransportTryField.SetValue(G1.NetworkService, 0L);
            FramesUntil(() => _returns > 0, 160, "the guest is back within four seconds");
            Frames(200);

            AssertTheGuestIsBack();
            Assert.AreEqual(1, reconnecting, Outcome());
        }

        // The link that came up is closed while the guest waits for the answer or for the state.
        [Test]
        public void ALinkClosedDuringTheReconnect_LeavesTheMatchPlaying([Values("SendingRequest", "WaitingForFullState")] string at,
            [Values(DisconnectReason.RemoteDisconnect, DisconnectReason.LocalDisconnect, DisconnectReason.Unknown)] DisconnectReason reason,
            [Values(1, 5)] int times, [Values(1, 8)] int link)
        {
            Start(link);
            int reconnecting = 0;
            G1.NetworkService.OnReconnecting += () => reconnecting++;
            Host.Transport.DropIncoming = (peerId, data) => at == "SendingRequest" && Message(data) is ReconnectRequestMessage;
            _keepFromState = at == "WaitingForFullState";
            Cut(DisconnectReason.NetworkFailure);
            for (int i = 0; i < times; i++)
            {
                FramesUntil(() => State(G1) == at && G1.Transport.IsConnected, 80, $"precondition: the guest reaches {at}");
                Frames(link + 1);
                Cut(reason);
                Assert.AreEqual(SessionPhase.Playing, G1.Phase, $"closed {i + 1} times — {Outcome()}");
                _keeping = false;
                _kept.Clear();
            }
            Host.Transport.DropIncoming = null;
            _keepFromState = false;
            FramesUntil(() => _returns > 0, 160, "the guest is back within four seconds");
            Frames(200);

            AssertTheGuestIsBack();
            Assert.AreEqual(1, reconnecting, Outcome());
        }

        [Test]
        public void APeerThatClosesEveryLink_FailsTheReconnectAtTheTimeLimit()
        {
            Start();
            int reconnecting = 0, closed = 0;
            bool asked = false;
            G1.NetworkService.OnReconnecting += () => reconnecting++;
            Host.Transport.DropIncoming = (peerId, data) => Message(data) is ReconnectRequestMessage && (asked = true);
            Cut(DisconnectReason.NetworkFailure);
            for (int i = 0; i < 2600; i++)
            {
                Frame();
                if (!asked)
                    continue;
                asked = false;
                closed++;
                Cut(DisconnectReason.RemoteDisconnect);
            }

            Assert.Greater(closed, 5, $"precondition: the peer closed the links — {Outcome()}");
            Assert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, _failures, Outcome());
            Assert.AreEqual(1, reconnecting, Outcome());
            Assert.AreEqual(SessionPhase.Disconnected, G1.Phase, Outcome());
        }

        [Test]
        public void AStateThatNeverComes_FailsAtTheTimeLimit()
        {
            Start();
            ReconnectUpTo("WaitingForFullState");
            Frames(2600);

            Assert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, _failures, Outcome());
            Assert.AreEqual(1, _requests, Outcome());
            Assert.AreEqual(SessionPhase.Disconnected, G1.Phase, Outcome());
        }

        void Fail(ReconnectRejectReason reason)
        {
            Cut(DisconnectReason.NetworkFailure);
            TransportTryField.SetValue(G1.NetworkService, long.MaxValue / 4);
            Frame();
            switch (reason)
            {
                case ReconnectRejectReason.TimedOut:
                    StartTimeField.SetValue(G1.NetworkService, 0L);
                    break;
                case ReconnectRejectReason.MaxRetries:
                    Host.Transport.DropIncoming = (peerId, data) => Message(data) is ReconnectRequestMessage;
                    TransportTryField.SetValue(G1.NetworkService, 0L);
                    break;
                case ReconnectRejectReason.TransportStartFailed:
                    G1.Transport.RefuseConnect = true;
                    TransportTryField.SetValue(G1.NetworkService, 0L);
                    break;
                default:
                    HandleRejectMethod.Invoke(G1.NetworkService, new object[] { new ReconnectRejectMessage { Reason = (byte)reason } });
                    break;
            }
            FramesUntil(() => _failures.Count > 0, 1200, "precondition: the reconnect fails");
            G1.Transport.RefuseConnect = false;
            Host.Transport.DropIncoming = null;
        }

        [Test]
        public void AFailure_IsReportedOnce([Values(ReconnectRejectReason.TimedOut, ReconnectRejectReason.InvalidPlayer, ReconnectRejectReason.MaxRetries)] ReconnectRejectReason reason)
        {
            Start();
            Fail(reason);
            StartTimeField.SetValue(G1.NetworkService, 0L);
            Frames(100);

            Assert.AreEqual(new[] { reason }, _failures, Outcome());
        }

        // The host's rejection is on its way as the guest's own time limit passes.
        [Test]
        public void ARejectionThatComesAfterTheFailure_IsNotReported()
        {
            Start(link: 8);
            ServiceField("_reconnectToken").SetValue(G1.NetworkService, -1L);
            int rejected = 0;
            G1.Transport.DropIncoming = (peerId, data) =>
            {
                if (Message(data) is ReconnectRejectMessage)
                    rejected++;
                return false;
            };
            ReconnectUpTo("SendingRequest");
            StartTimeField.SetValue(G1.NetworkService, 0L);
            Frames(100);

            Assert.AreEqual(1, rejected, $"precondition: the host rejects the request — {Outcome()}");
            Assert.AreEqual(new[] { ReconnectRejectReason.TimedOut }, _failures, Outcome());
        }

        [Test]
        public void ATransportThatDoesNotStart_FailsTheReconnect()
        {
            Start();
            G1.Transport.RefuseConnect = true;
            Cut(DisconnectReason.NetworkFailure);
            TransportTryField.SetValue(G1.NetworkService, 0L);
            Frames(100);

            Assert.AreEqual(new[] { ReconnectRejectReason.TransportStartFailed }, _failures, Outcome());
            Assert.AreEqual(SessionPhase.Disconnected, G1.Phase, Outcome());
        }

        [Test]
        public void AGuestThatLeaves_StopsReconnecting([Values("WaitingForTransport", "SendingRequest", "WaitingForFullState")] string state)
        {
            Start(link: 4);
            ReconnectUpTo(state);
            G1.NetworkService.LeaveRoom();
            G1.Transport.Disconnect();
            int requests = _requests;
            TransportTryField.SetValue(G1.NetworkService, 0L);
            Frames(300);

            Assert.IsFalse(G1.Transport.IsConnected, $"the guest does not connect to the room it left — {Outcome()}");
            Assert.AreEqual(requests, _requests, $"nor asks to reconnect to it — {Outcome()}");
            Assert.IsEmpty(_failures, Outcome());
        }

        // The game goes on updating a session that left while its engine waited for a state.
        [Test]
        public void AGuestThatLeaves_WaitsForNoState([Values("resync", "WaitingForTransport", "SendingRequest", "WaitingForFullState")] string at, [Values(false, true)] bool linkStaysUp)
        {
            Start(link: 4);
            int failed = 0, asked = 0;
            G1.Engine.OnResyncFailed += () => failed++;
            if (at == "resync")
            {
                Host.Transport.DropIncoming = (peerId, data) => Message(data) is FullStateRequestMessage;
                typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv).Invoke(G1.Engine, null);
                Frames(5);
            }
            else
                ReconnectUpTo(at);
            Assert.AreEqual("Requested", typeof(KlothoEngine).GetField("_resyncState", Priv).GetValue(G1.Engine).ToString(), "precondition: the engine waits for a state");
            G1.NetworkService.LeaveRoom();
            if (!linkStaysUp && G1.Transport.IsConnected)
                G1.Transport.Disconnect();
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                if (Message(data) is FullStateRequestMessage)
                    asked++;
                return false;
            };
            Frames(1000);

            Assert.AreEqual(0, failed, Outcome());
            Assert.AreEqual(0, asked, $"the guest asks for no state — {Outcome()}");
            Assert.Less(Host.CurrentTick - Host.Engine.LastVerifiedTick, 40, $"the match verifies on — {Outcome()}");
        }

        // A service that left while it waited for a resync's state plays its next match as a new one does.
        [Test]
        public void AServiceThatLeftDuringAResync_SendsNoCatchupMarkerInItsNextMatch([Values(false, true)] bool resyncing)
        {
            Start();
            var service = G1.NetworkService;
            Host.Transport.DropIncoming = (peerId, data) => Message(data) is FullStateRequestMessage;
            if (resyncing)
                typeof(KlothoEngine).GetMethod("RequestFullStateResync", Priv).Invoke(G1.Engine, null);
            Frames(5);
            service.LeaveRoom();
            _h.Reset();
            TestTransport.Reset();

            _h = new KlothoTestHarness(_log);
            _h.WithSimulationConfig(new SimulationConfig());
            _h.CreateHost(4);
            int markers = 0;
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                if (Message(data) is CatchupCompleteMessage)
                    markers++;
                return false;
            };
            var peer = new TestPeer { Transport = new TestTransport(), NetworkService = service, Engine = new KlothoEngine(new SimulationConfig(), new SessionConfig()), Simulation = new TestSimulation() };
            service.Initialize(peer.Transport, new CommandFactory(), _log);
            peer.Engine.Initialize(peer.Simulation, service, _log);
            peer.Engine.SetCommandFactory(new CommandFactory());
            service.SubscribeEngine(peer.Engine);
            service.JoinRoom("test");
            peer.Transport.Connect("localhost", 7777);
            ((List<TestPeer>)_h.Guests).Add(peer);
            _h.PumpMessages();
            _h.StartPlaying();
            for (int i = 0; i < 40; i++)
                _h.Tick();
            CorrectiveResetMethod.Invoke(Host.Engine, new object[] { Host.CurrentTick });
            peer.Engine.OnMatchReset += reset => peer.Simulation.AlignTick(peer.Engine.CurrentTick);
            for (int i = 0; i < 60; i++)
                _h.Tick();

            Assert.AreEqual(0, markers);
            Assert.Less(Host.CurrentTick - Host.Engine.LastVerifiedTick, 10, "the match verifies on");
        }

        [Test]
        public void AServiceUsedAgainAfterLeaving_Joins([Values("WaitingForTransport", "SendingRequest", "WaitingForFullState")] string state)
        {
            Start(link: 4);
            ReconnectUpTo(state);
            G1.NetworkService.LeaveRoom();
            if (G1.Transport.IsConnected)
                G1.Transport.Disconnect();
            _keepFromState = _keeping = false;
            _requests = 0;
            int joins = 0;
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                if (Message(data) is PlayerJoinMessage)
                    joins++;
                if (Message(data) is ReconnectRequestMessage)
                    _requests++;
                return false;
            };
            G1.NetworkService.Initialize(G1.Transport, new CommandFactory(), _log);
            G1.NetworkService.JoinRoom("test");
            G1.Transport.Connect("localhost", 7777);
            for (int i = 0; i < 20; i++)
                _h.Tick();

            Assert.AreEqual(1, joins, $"the guest asks to join — {Outcome()}");
            Assert.AreEqual(0, _requests, $"and not to reconnect — {Outcome()}");
        }

        [Test]
        public void ALinkThatComesUpAfterTheFailure_AddsNoPlayer(
            [Values(ReconnectRejectReason.TimedOut, ReconnectRejectReason.InvalidPlayer, ReconnectRejectReason.MaxRetries)] ReconnectRejectReason reason,
            [Values(false, true)] bool joinsAgain)
        {
            Start();
            Fail(reason);
            if (G1.Transport.IsConnected)
                G1.Transport.Disconnect();
            int players = Host.NetworkService.PlayerCount;
            if (joinsAgain)
                G1.NetworkService.JoinRoom("test");
            G1.Transport.Connect("localhost", 7777);
            Frames(200);

            Assert.AreEqual(players + (joinsAgain ? 1 : 0), Host.NetworkService.PlayerCount, Outcome());
        }

        // A guest that joins again after the failure is a joining guest: it pings, and joins once more over a new link.
        [Test]
        public void AGuestThatJoinsAgainAfterTheFailure_LeavesTheReconnectBehind(
            [Values(ReconnectRejectReason.TimedOut, ReconnectRejectReason.InvalidPlayer, ReconnectRejectReason.MaxRetries, ReconnectRejectReason.TransportStartFailed)] ReconnectRejectReason reason)
        {
            Start();
            Fail(reason);
            if (G1.Transport.IsConnected)
                G1.Transport.Disconnect();
            int joins = 0, pings = 0;
            Host.Transport.DropIncoming = (peerId, data) =>
            {
                var message = Message(data);
                if (message is PlayerJoinMessage)
                    joins++;
                if (message is PingMessage && peerId == G1.Transport.LocalPeerId)
                    pings++;
                return false;
            };
            G1.NetworkService.JoinRoom("test");
            G1.Transport.Connect("localhost", 7777);
            Frames(20);
            Assert.AreEqual(1, joins, $"precondition: the guest joins — {Outcome()}");
            Assert.AreEqual(SessionPhase.Playing, G1.Phase, $"precondition: the guest is in the match — {Outcome()}");
            ServiceField("_lastPingTime").SetValue(G1.NetworkService, 0L);
            Frames(5);
            Assert.Greater(pings, 0, $"the guest pings — {Outcome()}");

            Cut(DisconnectReason.RemoteDisconnect);
            G1.Transport.Connect("localhost", 7777);
            Frames(20);

            Assert.AreEqual(2, joins, $"the guest joins over the new link — {Outcome()}");
        }
    }
}
