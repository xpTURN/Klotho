using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Input;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Core.Tests
{
    /// <summary>
    /// <see cref="CommandSort"/> sorts a tick's command list into the order <c>List.Sort</c> gives it, without
    /// allocating.
    /// </summary>
    [TestFixture]
    public class CommandSortTests
    {
        private sealed class FakePlayer : ICommand
        {
            public int CommandTypeId { get; set; }
            public int PlayerId { get; set; }
            public int Tick { get; set; }
            public void Serialize(ref SpanWriter writer) { }
            public void Deserialize(ref SpanReader reader) { }
            public int GetSerializedSize() => 0;
        }

        private sealed class FakeSystem : ISystemCommand
        {
            public int CommandTypeId { get; set; }
            public int PlayerId { get; set; }
            public int Tick { get; set; }
            public int OrderKey { get; set; }
            public void Serialize(ref SpanWriter writer) { }
            public void Deserialize(ref SpanReader reader) { }
            public int GetSerializedSize() => 0;
        }

        private sealed class FakeReliable : IReliableCommand
        {
            public int CommandTypeId { get; set; }
            public int PlayerId { get; set; }
            public int Tick { get; set; }
            public int OrderKey { get; set; }
            public int SequenceNumber { get; set; }
            public void Serialize(ref SpanWriter writer) { }
            public void Deserialize(ref SpanReader reader) { }
            public int GetSerializedSize() => 0;
        }

        private static readonly IComparer<ICommand> EngineComparer = (IComparer<ICommand>)typeof(KlothoEngine)
            .GetField("s_commandComparer", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        private static readonly IComparer<ICommand> BufferPlayerComparer = (IComparer<ICommand>)typeof(InputBuffer)
            .GetField("s_playerCommandComparer", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        private static readonly IComparer<ICommand> BufferSystemComparer = (IComparer<ICommand>)typeof(InputBuffer)
            .GetField("s_systemCommandComparer", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

        // A tick's list as the engine sees it: one slot command per player, then system commands
        // whose key chain (OrderKey → type → player → sequence) does not repeat.
        private static List<ICommand> RandomTickList(Random rng, bool players, bool system)
        {
            var list = new List<ICommand>();
            if (players)
            {
                foreach (int p in Enumerable.Range(0, 16).OrderBy(_ => rng.Next()).Take(rng.Next(0, 17)))
                    list.Add(new FakePlayer { CommandTypeId = rng.Next(1, 4), PlayerId = p });
            }
            if (system)
            {
                var keys = new HashSet<(int, int, int, int)>();
                int n = rng.Next(0, 25);
                for (int i = 0; i < n; i++)
                {
                    int orderKey = rng.Next(0, 3) == 0 ? 1000 + rng.Next(0, 4) : 0;
                    int type = rng.Next(10, 13);
                    int player = rng.Next(0, 6);
                    bool reliable = rng.Next(0, 2) == 0;
                    int seq = reliable ? rng.Next(1, 50) : 0;
                    if (!keys.Add((orderKey, type, player, seq))) continue;
                    list.Add(reliable
                        ? new FakeReliable { OrderKey = orderKey, CommandTypeId = type, PlayerId = player, SequenceNumber = seq }
                        : (ICommand)new FakeSystem { OrderKey = orderKey, CommandTypeId = type, PlayerId = player });
                }
            }
            return list.OrderBy(_ => rng.Next()).ToList();
        }

        private static void AssertSameOrder(List<ICommand> input, IComparer<ICommand> comparer)
        {
            var expected = new List<ICommand>(input);
            expected.Sort(comparer);
            var actual = new List<ICommand>(input);
            CommandSort.Sort(actual, comparer);
            Assert.That(actual.Select((c, i) => ReferenceEquals(c, expected[i])).All(same => same), Is.True,
                $"n={input.Count}");
        }

        // The helper puts every list in the order List.Sort gives it, with each comparer the engine and the input
        // buffer sort by.
        [Test]
        public void Sort_GivesTheOrderOfListSort_ForEveryComparerTheEngineUses()
        {
            var rng = new Random(19);
            for (int iteration = 0; iteration < 2000; iteration++)
            {
                AssertSameOrder(RandomTickList(rng, players: true, system: true), EngineComparer);
                AssertSameOrder(RandomTickList(rng, players: true, system: false), BufferPlayerComparer);
                AssertSameOrder(RandomTickList(rng, players: false, system: true), BufferSystemComparer);
            }
        }

        // The helper allocates nothing.
        [TestCase(2)]
        [TestCase(8)]
        [TestCase(40)]
        public void Sort_AllocatesNothing(int count)
        {
            var rng = new Random(count);
            var source = RandomTickList(rng, players: true, system: true);
            while (source.Count < count)
                source.AddRange(RandomTickList(rng, players: true, system: true));
            source = source.Take(count).ToList();
            var list = new List<ICommand>(source);
            CommandSort.Sort(list, EngineComparer);

            long bytes = AllocProbe.SmallestWindow(() =>
            {
                for (int round = 0; round < 1000; round++)
                {
                    for (int i = 0; i < count; i++)
                        list[i] = source[(i * 7 + round) % count];
                    CommandSort.Sort(list, EngineComparer);
                }
            });
            Assert.That(bytes, Is.EqualTo(0));
        }
    }
}
