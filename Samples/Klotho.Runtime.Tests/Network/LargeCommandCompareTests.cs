using System;
using System.Linq;
using System.Reflection;
using System.Threading;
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
    /// <summary>A continuous command whose serialized size is its blob's: the sender picks it.</summary>
    [KlothoSerializable(9420)]
    public partial class LargeCompareBlobCommand : CommandBase
    {
        [KlothoOrder] public byte[] Blob = Array.Empty<byte>();
        public override bool IsContinuousInput => true;
    }

    /// <summary>
    /// A command's serialized size is its sender's choice, and the engine compares two commands by their serialized bytes —
    /// on the stack up to 1,024 bytes, in pooled buffers above. A large command neither overflows a small stack when it
    /// is compared nor when a prediction of it is logged as wrong, and a compare allocates nothing up to the pool's
    /// largest buffer.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class LargeCommandCompareTests
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
        static readonly MethodInfo CommandDataEqualsMethod = typeof(KlothoEngine).GetMethod("CommandDataEquals", Priv);

        sealed class WarningCount : IKLogger
        {
            public int PredictionMismatches;
            public bool IsEnabled(KLogLevel level) => level >= KLogLevel.Warning;
            public void Log(KLogLevel level, string message, Exception exception)
            {
                if (message != null && message.Contains("PredictionMismatch"))
                    PredictionMismatches++;
            }
        }

        KlothoTestHarness _h;

        [SetUp]
        public void RequireReflectedMembers()
        {
            Assert.IsNotNull(CommandDataEqualsMethod, "KlothoEngine.CommandDataEquals is missing");
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Reset();
            _h = null;
            TestTransport.Reset();
            CommandPool.ClearAll();
        }

        static Func<ICommand, ICommand, bool> CommandDataEquals()
        {
            var engine = new KlothoEngine(new SimulationConfig { Mode = NetworkMode.P2P, TickIntervalMs = 50, MaxRollbackTicks = 50 }, new SessionConfig());
            return (Func<ICommand, ICommand, bool>)Delegate.CreateDelegate(typeof(Func<ICommand, ICommand, bool>), engine, CommandDataEqualsMethod);
        }

        static LargeCompareBlobCommand Blob(int length, byte last)
        {
            var c = new LargeCompareBlobCommand { Blob = new byte[length] };
            for (int i = 0; i < length; i++)
                c.Blob[i] = (byte)(i * 31);
            if (length > 0)
                c.Blob[length - 1] = last;
            return c;
        }

        // The longest blob whose command serializes to at most `serialized` bytes.
        static int BlobLengthFor(int serialized)
        {
            int length = serialized;
            while (length > 0 && new LargeCompareBlobCommand { Blob = new byte[length] }.GetSerializedSize() > serialized)
                length--;
            return length;
        }

        // T7 — a compare of two commands of `length` blob bytes on a thread of `stackKB` KB (0: the default size) answers
        // right for the same bytes and for other bytes, and does not overflow the stack.
        [TestCase(300_000, 256)]
        [TestCase(6_000_000, 256)]
        [TestCase(300_000, 0)]
        public void ComparingALargeCommandOnASmallStack_AnswersWithoutOverflowing(int length, int stackKB)
        {
            var equals = CommandDataEquals();
            var a = Blob(length, 7);
            var same = Blob(length, 7);
            var other = Blob(length, 9);
            bool sameAnswer = false, otherAnswer = true;
            Exception error = null;
            void Body()
            {
                try { sameAnswer = equals(a, same); otherAnswer = equals(a, other); }
                catch (Exception e) { error = e; }
            }
            var thread = stackKB > 0 ? new Thread(Body, stackKB * 1024) : new Thread(Body);
            thread.Start();
            thread.Join();

            Assert.IsNull(error, $"the compare threw: {error}");
            Assert.IsTrue(sameAnswer, "two commands of the same bytes compared unequal");
            Assert.IsFalse(otherAnswer, "two commands of other bytes compared equal");
        }

        // T8 — a compare allocates nothing, on the stack (up to 1,024 bytes) and in the pool's buffers above, for the same
        // bytes and for other bytes.
        [TestCase(64)]
        [TestCase(1024)]
        [TestCase(1025)]
        [TestCase(4096)]
        [TestCase(60000)]
        public void ACompare_AllocatesNothing(int serialized)
        {
            var equals = CommandDataEquals();
            int length = BlobLengthFor(serialized);
            var a = Blob(length, 7);
            var same = Blob(length, 7);
            var other = Blob(length, 9);
            if (serialized == 1024 || serialized == 1025)
                Assume.That(a.GetSerializedSize(), Is.EqualTo(serialized), "precondition: the command serializes to the size on either side of the threshold");
            bool sameAnswer = true, otherAnswer = false;
            for (int i = 0; i < 10; i++)
            {
                sameAnswer &= equals(a, same);
                otherAnswer |= equals(a, other);
            }

            long bytes = AllocProbe.SmallestWindow(() =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    sameAnswer &= equals(a, same);
                    otherAnswer |= equals(a, other);
                }
            });

            Assert.IsTrue(sameAnswer, "two commands of the same bytes compared unequal");
            Assert.IsFalse(otherAnswer, "two commands of other bytes compared equal");
            Assert.AreEqual(0, bytes, $"bytes allocated by 2,000 compares of {a.GetSerializedSize()}-byte commands");
        }

        // T9 — on a thread of 512 KB with warnings on, a guest on an 8-frame link sends a continuous command of 300 KB
        // whose bytes change every 8 ticks, so the host's predictions of it are wrong and logged; then a second command of
        // that size for a tick the host holds one of its at. The host neither overflows nor desyncs, and keeps verifying.
        [Test]
        public void AGuestsLargeCommands_LeaveTheHostVerifying_OnASmallStackWithWarningsOn()
        {
            const int Length = 300_000;
            var log = new WarningCount();
            int desyncs = 0, verifiedAtTheSecond = -1, verifiedAtTheEnd = -1;
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    TestTransport.Reset();
                    StreamPool.Clear();
                    _h = new KlothoTestHarness(log);
                    _h.CreateHost(4);
                    _h.AddGuest();
                    foreach (var p in _h.AllPeers)
                        ((KlothoNetworkService)p.NetworkService).MaxPeerMessageBytes = 0;
                    _h.StartPlaying();
                    for (int i = 0; i < 20; i++)
                        _h.Tick();
                    var guest = _h.Guests[0];
                    foreach (var peer in _h.AllPeers)
                        peer.Engine.OnDesyncDetected += (local, remote) => desyncs++;
                    guest.Engine.OnPreTick += tick =>
                    {
                        var c = CommandPool.Get<LargeCompareBlobCommand>();
                        c.Blob = Blob(Length, (byte)(tick / 8)).Blob;
                        guest.Engine.InputCommand(c);
                    };
                    guest.Transport.LinkLatencyFrames = 8;
                    for (int i = 0; i < 120; i++)
                        _h.Tick();

                    verifiedAtTheSecond = _h.Host.Engine.LastVerifiedTick;
                    var second = Blob(Length, 2);
                    second.PlayerId = guest.LocalPlayerId;
                    second.Tick = verifiedAtTheSecond - 2;
                    guest.NetworkService.SendCommand(second);
                    for (int i = 0; i < 20; i++)
                        _h.Tick();
                    verifiedAtTheEnd = _h.Host.Engine.LastVerifiedTick;
                }
                catch (Exception e) { error = e; }
            }, 512 * 1024);
            thread.Start();
            thread.Join();

            Assert.IsNull(error, $"the match threw: {error}");
            Assume.That(log.PredictionMismatches, Is.GreaterThan(0), "precondition: the host logged a wrong prediction of the guest's command");
            Assert.AreEqual(0, desyncs, "desyncs");
            Assert.Greater(verifiedAtTheEnd, verifiedAtTheSecond, "the host stopped verifying after the second command");
        }
    }
}
