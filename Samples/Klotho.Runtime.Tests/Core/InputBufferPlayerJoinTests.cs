using NUnit.Framework;

using xpTURN.Klotho.Core;
using xpTURN.Klotho.Input;

namespace xpTURN.Klotho.Tests.Core
{
    /// <summary>
    /// InputBuffer keeps one PlayerJoinCommand per joining player on a tick: a second one for the same player on the
    /// same tick is dropped and still reported Stored, while joins of other players on the tick and joins on other
    /// ticks are all kept.
    /// </summary>
    [TestFixture]
    public class InputBufferPlayerJoinTests
    {
        private static PlayerJoinCommand Join(int tick, int joinedPlayerId)
        {
            var c = CommandPool.Get<PlayerJoinCommand>();
            c.Tick = tick;
            c.PlayerId = 0;
            c.JoinedPlayerId = joinedPlayerId;
            c.Entitlement = null;
            return c;
        }

        private static int JoinsAt(InputBuffer buf, int tick, int joinedPlayerId)
        {
            int n = 0;
            foreach (var c in buf.GetCommandList(tick))
                if (c is PlayerJoinCommand join && join.JoinedPlayerId == joinedPlayerId) n++;
            return n;
        }

        [TearDown]
        public void TearDown() => CommandPool.ClearAll();

        [Test]
        public void ASecondJoinOfThePlayerOnTheTick_IsDropped_AndReportedStored()
        {
            var buf = new InputBuffer();
            Assert.AreEqual(CommandStoreResult.Stored, buf.AddCommandChecked(Join(tick: 5, joinedPlayerId: 3)));
            Assert.AreEqual(CommandStoreResult.Stored, buf.AddCommandChecked(Join(tick: 5, joinedPlayerId: 3)));

            Assert.AreEqual(1, JoinsAt(buf, 5, 3), "the buffer holds the player's join twice on the tick");
            Assert.AreEqual(1, buf.GetCommandList(5).Count);
        }

        [Test]
        public void JoinsOfTwoPlayersOnTheTick_AreBothKept()
        {
            var buf = new InputBuffer();
            buf.AddCommand(Join(tick: 5, joinedPlayerId: 3));
            buf.AddCommand(Join(tick: 5, joinedPlayerId: 4));

            Assert.AreEqual(1, JoinsAt(buf, 5, 3));
            Assert.AreEqual(1, JoinsAt(buf, 5, 4));
        }

        [Test]
        public void JoinsOfThePlayerOnTwoTicks_AreBothKept()
        {
            var buf = new InputBuffer();
            buf.AddCommand(Join(tick: 5, joinedPlayerId: 3));
            buf.AddCommand(Join(tick: 6, joinedPlayerId: 3));

            Assert.AreEqual(1, JoinsAt(buf, 5, 3));
            Assert.AreEqual(1, JoinsAt(buf, 6, 3));
        }
    }
}
