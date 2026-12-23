using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Core.Tests;
using xpTURN.Klotho.Helper.Tests;

namespace xpTURN.Klotho.Network.Tests
{
    /// <summary>
    /// A peer-to-peer host takes no reactive extra delay of its own: a guest on a slow link bursts the host's rollbacks
    /// and raises the guests' own delays, and the host's extra delay moves only with the host's pushes, to the value of each. The
    /// harness ages the ping and push clocks, which wait on the wall clock, by a frame's 25 ms when the push runs.
    /// </summary>
    [TestFixture]
    public class P2PHostReactivePolicyTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const int Frames = 400;
        static readonly FieldInfo LastPingTimeField = typeof(KlothoNetworkService).GetField("_lastPingTime", Priv);
        static readonly FieldInfo LastBroadcastTimeField = typeof(KlothoNetworkService).GetField("_lastBroadcastTimeMs", Priv);
        static readonly Regex PushedDelay = new Regex("\"tag\":\"DynamicDelayPush\".*\"newDelay\":(\\d+)");

        KlothoTestHarness _h;
        LogCapture _log;

        [Test]
        public void RequireReflectedMembers()
        {
            Assert.IsNotNull(LastPingTimeField, "_lastPingTime is missing");
            Assert.IsNotNull(LastBroadcastTimeField, "_lastBroadcastTimeMs is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        void AgeThePingAndPushClocks()
        {
            foreach (var p in _h.AllPeers)
            {
                long ping = (long)LastPingTimeField.GetValue(p.NetworkService);
                if (ping > 0)
                    LastPingTimeField.SetValue(p.NetworkService, ping - 25);
            }
            long push = (long)LastBroadcastTimeField.GetValue(_h.Host.NetworkService);
            if (push > 0)
                LastBroadcastTimeField.SetValue(_h.Host.NetworkService, push - 25);
        }

        [Test]
        public void TheHostsExtraDelay_MovesOnlyWithItsOwnPushes([Values(8, 12)] int link, [Values(false, true)] bool pushRuns)
        {
            TestTransport.Reset();
            StreamPool.Clear();
            _log = new LogCapture();
            _h = new KlothoTestHarness(_log);
            _h.CreateHost(4);
            _h.AddGuest();
            _h.AddGuest();
            foreach (var peer in _h.AllPeers)
                peer.Simulation.UseDeterministicHash = true;
            _h.StartPlaying();
            for (int i = 0; i < 20; i++)
                _h.Tick();
            _log.Clear();
            var host = _h.Host;
            var g1 = _h.Guests[0];
            foreach (var peer in _h.AllPeers)
            {
                int n = 0, first = (peer.LocalPlayerId + 1) * 100000;
                var p = peer;
                p.Engine.OnPreTick += tick =>
                {
                    CommandBase command;
                    if (n % 2 == 0) { var a = CommandPool.Get<ColdReconnectACommand>(); a.Seq = first + n; command = a; }
                    else { var b = CommandPool.Get<ColdReconnectBCommand>(); b.Seq = first + n; command = b; }
                    n++;
                    p.Engine.InputCommand(command);
                };
            }
            var hostDelays = new List<int>();
            host.Engine.OnExtraDelayChanged += d => hostDelays.Add(d);
            int hostRollbacks = 0, g1MostDelay = 0;
            host.Engine.OnRollbackExecuted += (from, to) => hostRollbacks++;
            g1.Engine.OnExtraDelayChanged += d => g1MostDelay = Math.Max(g1MostDelay, d);
            g1.Transport.LinkLatencyFrames = link;

            for (int frame = 1; frame <= Frames; frame++)
            {
                if (pushRuns)
                    AgeThePingAndPushClocks();
                _h.Tick();
            }

            var pushed = _log.Entries.Select(e => PushedDelay.Match(e.Message)).Where(m => m.Success)
                .Select(m => int.Parse(m.Groups[1].Value)).ToList();
            string summary = $"host rollbacks {hostRollbacks}, g1's most delay {g1MostDelay}, pushed [{string.Join(",", pushed)}], the host's delays [{string.Join(",", hostDelays)}]";
            Assert.GreaterOrEqual(hostRollbacks, new SimulationConfig().RollbackBurstCount, $"precondition: the host's rollbacks burst; {summary}");
            Assert.Greater(g1MostDelay, 0, $"precondition: the slow guest raised its extra delay; {summary}");
            if (pushRuns)
                Assert.IsNotEmpty(pushed, $"precondition: the host pushed; {summary}");
            CollectionAssert.AreEqual(pushed, hostDelays, $"the host's extra delays, one for each push; {summary}");
        }
    }
}
