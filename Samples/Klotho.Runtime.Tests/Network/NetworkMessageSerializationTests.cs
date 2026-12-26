using System;
using System.Collections.Generic;
using NUnit.Framework;
using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Network.Tests
{
    [TestFixture]
    public class NetworkMessageSerializationTests
    {
        #region PingMessage

        [Test]
        public void PingMessage_RoundTrip_PreservesData()
        {
            var original = new PingMessage { Timestamp = 1234567890L, Sequence = 42 };
            var restored = RoundTrip<PingMessage>(original);

            Assert.AreEqual(original.Timestamp, restored.Timestamp);
            Assert.AreEqual(original.Sequence, restored.Sequence);
        }

        #endregion

        #region PongMessage

        [Test]
        public void PongMessage_RoundTrip_PreservesData()
        {
            var original = new PongMessage { Timestamp = 9876543210L, Sequence = 99 };
            var restored = RoundTrip<PongMessage>(original);

            Assert.AreEqual(original.Timestamp, restored.Timestamp);
            Assert.AreEqual(original.Sequence, restored.Sequence);
        }

        #endregion

        #region PlayerReadyMessage

        [Test]
        public void PlayerReadyMessage_RoundTrip_PreservesData()
        {
            var original = new PlayerReadyMessage
            {
                PlayerId = 3,
                IsReady = true,
                LayoutFingerprint = 0x0102030405060708,
                EnvironmentFingerprint = -1,   // full-width negative: catches a truncating write
            };
            var restored = RoundTrip<PlayerReadyMessage>(original);

            Assert.AreEqual(original.PlayerId, restored.PlayerId);
            Assert.AreEqual(original.IsReady, restored.IsReady);
            Assert.AreEqual(original.LayoutFingerprint, restored.LayoutFingerprint);
            Assert.AreEqual(original.EnvironmentFingerprint, restored.EnvironmentFingerprint);
        }

        #endregion

        #region CommandMessage

        [Test]
        public void CommandMessage_RoundTrip_PreservesData()
        {
            var original = new CommandMessage
            {
                Tick = 100,
                PlayerId = 2,
                SenderTick = 98,
                SenderAdvantage = -7,   // wire field (signed)
                TimingFlags = 1,        // IsProxyTiming bit
                CommandData = new byte[] { 1, 2, 3, 4, 5 }
            };
            var restored = RoundTrip<CommandMessage>(original);

            Assert.AreEqual(original.Tick, restored.Tick);
            Assert.AreEqual(original.PlayerId, restored.PlayerId);
            Assert.AreEqual(original.SenderTick, restored.SenderTick);
            Assert.AreEqual(original.SenderAdvantage, restored.SenderAdvantage);
            Assert.AreEqual(original.TimingFlags, restored.TimingFlags);
            Assert.AreEqual(original.CommandData.Length, restored.CommandData.Length);
            for (int i = 0; i < original.CommandData.Length; i++)
                Assert.AreEqual(original.CommandData[i], restored.CommandData[i]);
        }

        [Test]
        public void CommandMessage_NullCommandData_RoundTrip()
        {
            var original = new CommandMessage
            {
                Tick = 50,
                PlayerId = 1,
                SenderTick = 49,
                CommandData = null
            };
            var restored = RoundTrip<CommandMessage>(original);

            Assert.AreEqual(original.Tick, restored.Tick);
            Assert.IsTrue(restored.CommandData == null || restored.CommandData.Length == 0);
        }

        #endregion

        #region CommandAckMessage

        [Test]
        public void CommandAckMessage_RoundTrip_PreservesData()
        {
            var original = new CommandAckMessage { Tick = 200, PlayerId = 5 };
            var restored = RoundTrip<CommandAckMessage>(original);

            Assert.AreEqual(original.Tick, restored.Tick);
            Assert.AreEqual(original.PlayerId, restored.PlayerId);
        }

        #endregion

        #region GameStartMessage

        [Test]
        public void GameStartMessage_RoundTrip_PreservesData()
        {
            var original = new GameStartMessage
            {
                RandomSeed = 12345,
                StartTime = 9999999L,
                PlayerIds = new List<int> { 1, 2, 3, 4 }
            };
            var restored = RoundTrip<GameStartMessage>(original);

            Assert.AreEqual(original.RandomSeed, restored.RandomSeed);
            Assert.AreEqual(original.StartTime, restored.StartTime);
            Assert.AreEqual(original.PlayerIds.Count, restored.PlayerIds.Count);
            for (int i = 0; i < original.PlayerIds.Count; i++)
                Assert.AreEqual(original.PlayerIds[i], restored.PlayerIds[i]);
        }

        #endregion

        #region SyncRequestMessage

        [Test]
        public void SyncRequestMessage_RoundTrip_PreservesData()
        {
            var original = new SyncRequestMessage
            {
                Magic = 0x4C4B5354,
                Sequence = 7,
                Attempt = 3,
                HostTime = 5555555L
            };
            var restored = RoundTrip<SyncRequestMessage>(original);

            Assert.AreEqual(original.Magic, restored.Magic);
            Assert.AreEqual(original.Sequence, restored.Sequence);
            Assert.AreEqual(original.Attempt, restored.Attempt);
            Assert.AreEqual(original.HostTime, restored.HostTime);
        }

        #endregion

        #region SyncReplyMessage

        [Test]
        public void SyncReplyMessage_RoundTrip_PreservesData()
        {
            var original = new SyncReplyMessage
            {
                Magic = 0x4C4B5354,
                Sequence = 7,
                Attempt = 3,
                ClientTime = 6666666L
            };
            var restored = RoundTrip<SyncReplyMessage>(original);

            Assert.AreEqual(original.Magic, restored.Magic);
            Assert.AreEqual(original.Sequence, restored.Sequence);
            Assert.AreEqual(original.Attempt, restored.Attempt);
            Assert.AreEqual(original.ClientTime, restored.ClientTime);
        }

        #endregion

        #region SyncCompleteMessage

        [Test]
        public void SyncCompleteMessage_RoundTrip_PreservesData()
        {
            var original = new SyncCompleteMessage
            {
                Magic = 0x4C4B5354,
                PlayerId = 2,
                SharedEpoch = 7777777L,
                ClockOffset = -12345L
            };
            var restored = RoundTrip<SyncCompleteMessage>(original);

            Assert.AreEqual(original.Magic, restored.Magic);
            Assert.AreEqual(original.PlayerId, restored.PlayerId);
            Assert.AreEqual(original.SharedEpoch, restored.SharedEpoch);
            Assert.AreEqual(original.ClockOffset, restored.ClockOffset);
        }

        #endregion

        #region SyncHashMessage

        [Test]
        public void SyncHashMessage_RoundTrip_PreservesData()
        {
            var original = new SyncHashMessage { Tick = 300, Hash = -987654321L, PlayerId = 1 };
            var restored = RoundTrip<SyncHashMessage>(original);

            Assert.AreEqual(original.Tick, restored.Tick);
            Assert.AreEqual(original.Hash, restored.Hash);
            Assert.AreEqual(original.PlayerId, restored.PlayerId);
        }

        #endregion

        #region FullStateRequestMessage

        [Test]
        public void FullStateRequestMessage_RoundTrip_PreservesData()
        {
            var original = new FullStateRequestMessage { RequestTick = 12345 };
            var restored = RoundTrip<FullStateRequestMessage>(original);

            Assert.AreEqual(original.RequestTick, restored.RequestTick);
        }

        #endregion

        #region FullStateResponseMessage

        [Test]
        public void FullStateResponseMessage_RoundTrip_PreservesData()
        {
            var stateData = new byte[1024];
            for (int i = 0; i < stateData.Length; i++)
                stateData[i] = (byte)(i % 256);

            var original = new FullStateResponseMessage
            {
                Tick = 500,
                StateHash = -123456789012345L,
                StateData = stateData
            };
            var restored = RoundTrip<FullStateResponseMessage>(original);

            Assert.AreEqual(original.Tick, restored.Tick);
            Assert.AreEqual(original.StateHash, restored.StateHash);
            Assert.AreEqual(original.StateData.Length, restored.StateData.Length);
            for (int i = 0; i < original.StateData.Length; i++)
                Assert.AreEqual(original.StateData[i], restored.StateData[i], $"Byte mismatch at {i}");
        }

        [Test]
        public void FullStateResponseMessage_HashIntegrity()
        {
            long expectedHash = 0x7FFFFFFFFFFFFFFFL;
            var original = new FullStateResponseMessage
            {
                Tick = 999,
                StateHash = expectedHash,
                StateData = new byte[] { 0xFF, 0x00, 0xAB }
            };
            var restored = RoundTrip<FullStateResponseMessage>(original);

            Assert.AreEqual(expectedHash, restored.StateHash);
        }

        [Test]
        public void FullStateResponseMessage_RoundTrip_PreservesTheNewestHeldTick()
        {
            var original = new FullStateResponseMessage
            {
                Tick = 500,
                StateHash = 7,
                StateData = new byte[] { 1, 2, 3 },
                StaticFingerprint = 9,
                NewestHeldTick = 523,
            };
            var restored = RoundTrip<FullStateResponseMessage>(original);

            Assert.AreEqual(523, restored.NewestHeldTick);
            Assert.AreEqual(500, restored.Tick);
            Assert.AreEqual(9, restored.StaticFingerprint);
        }

        [Test]
        public void AFullStateResponseWithoutTheNewestHeldTick_IsNotRead()
        {
            var current = new MessageSerializer().Serialize(new FullStateResponseMessage
            {
                Tick = 500,
                StateHash = 7,
                StateData = new byte[] { 1, 2, 3 },
                StaticFingerprint = 9,
                NewestHeldTick = 523,
            });

            Assert.IsNotNull(new MessageSerializer().Deserialize(current, current.Length), "precondition: the current layout is read");
            Assert.IsNull(new MessageSerializer().Deserialize(current, current.Length - 8));
        }

        [Test]
        public void FullStateResponseMessage_RoundTrip_PreservesTheNewestReliableSequence()
        {
            var original = new FullStateResponseMessage
            {
                Tick = 500,
                StateHash = 7,
                StateData = new byte[] { 1, 2, 3 },
                NewestHeldTick = 523,
                NewestReliableSequence = 12,
            };
            var restored = RoundTrip<FullStateResponseMessage>(original);

            Assert.AreEqual(12, restored.NewestReliableSequence);
            Assert.AreEqual(523, restored.NewestHeldTick);
            Assert.AreEqual(-1, RoundTrip<FullStateResponseMessage>(new FullStateResponseMessage { StateData = new byte[] { 1 } }).NewestReliableSequence,
                "a response that sets none");
        }

        // An earlier build's message, which ends with the newest held tick.
        [Test]
        public void AFullStateResponseWithoutTheNewestReliableSequence_IsNotRead()
        {
            var current = new MessageSerializer().Serialize(new FullStateResponseMessage
            {
                Tick = 500,
                StateHash = 7,
                StateData = new byte[] { 1, 2, 3 },
                NewestReliableSequence = 12,
            });

            Assert.IsNotNull(new MessageSerializer().Deserialize(current, current.Length), "precondition: the current layout is read");
            Assert.IsNull(new MessageSerializer().Deserialize(current, current.Length - 4));
        }

        // A later build's message with a field past the newest reliable sequence.
        [Test]
        public void AFullStateResponseWithBytesAfterTheNewestReliableSequence_KeepsItsFields()
        {
            var current = new MessageSerializer().Serialize(new FullStateResponseMessage
            {
                Tick = 500,
                StateHash = 7,
                StateData = new byte[] { 1, 2, 3 },
                StaticFingerprint = 9,
                NewestHeldTick = 523,
                NewestReliableSequence = 12,
            });
            var longer = new byte[current.Length + 4];
            Array.Copy(current, longer, current.Length);
            longer[current.Length] = 0x2A;

            var restored = new MessageSerializer().Deserialize(longer, longer.Length) as FullStateResponseMessage;

            Assert.IsNotNull(restored);
            Assert.AreEqual(500, restored.Tick);
            Assert.AreEqual(7, restored.StateHash);
            Assert.AreEqual(3, restored.StateData.Length);
            Assert.AreEqual(9, restored.StaticFingerprint);
            Assert.AreEqual(523, restored.NewestHeldTick);
            Assert.AreEqual(12, restored.NewestReliableSequence);
        }

        #endregion

        #region ReconnectAcceptMessage

        [Test]
        public void ReconnectAcceptMessage_RoundTrip_PreservesTheJoinTick()
        {
            var original = new ReconnectAcceptMessage { PlayerId = 3, CurrentTick = 80, RecommendedExtraDelay = 2, JoinTick = 141 };
            var restored = RoundTrip<ReconnectAcceptMessage>(original);

            Assert.AreEqual(141, restored.JoinTick);
            Assert.AreEqual(3, restored.PlayerId);
            Assert.AreEqual(80, restored.CurrentTick);
            Assert.AreEqual(2, restored.RecommendedExtraDelay);
        }

        // A player that joined at the start, and the server-driven server's accept, carry no join tick.
        [Test]
        public void AReconnectAcceptWithNoJoinTickSet_CarriesNone()
        {
            Assert.AreEqual(int.MinValue, new ReconnectAcceptMessage().JoinTick);
            Assert.AreEqual(int.MinValue, RoundTrip<ReconnectAcceptMessage>(new ReconnectAcceptMessage { PlayerId = 1 }).JoinTick);
        }

        [Test]
        public void AReconnectAcceptWithoutTheJoinTick_IsNotRead()
        {
            var current = new MessageSerializer().Serialize(new ReconnectAcceptMessage { PlayerId = 3, CurrentTick = 80, JoinTick = 141 });

            Assert.IsNotNull(new MessageSerializer().Deserialize(current, current.Length), "precondition: the current layout is read");
            Assert.IsNull(new MessageSerializer().Deserialize(current, current.Length - 4));
        }

        // A later build's message with a field past the join tick.
        [Test]
        public void AReconnectAcceptWithBytesAfterTheJoinTick_KeepsItsFields()
        {
            var current = new MessageSerializer().Serialize(new ReconnectAcceptMessage { PlayerId = 3, CurrentTick = 80, JoinTick = 141 });
            var longer = new byte[current.Length + 4];
            Array.Copy(current, longer, current.Length);
            longer[current.Length] = 0x2A;

            var restored = new MessageSerializer().Deserialize(longer, longer.Length) as ReconnectAcceptMessage;

            Assert.IsNotNull(restored);
            Assert.AreEqual(3, restored.PlayerId);
            Assert.AreEqual(80, restored.CurrentTick);
            Assert.AreEqual(141, restored.JoinTick);
        }

        #endregion

        #region PlayerStateNotificationMessage

        [Test]
        public void PlayerStateNotificationMessage_RoundTrip_PreservesData()
        {
            var original = new PlayerStateNotificationMessage
            {
                PlayerId = 3,
                State = (byte)PlayerStateChange.Left,
            };
            var restored = RoundTrip<PlayerStateNotificationMessage>(original);

            Assert.AreEqual(original.PlayerId, restored.PlayerId);
            Assert.AreEqual(original.State, restored.State);
            Assert.AreEqual(PlayerStateChange.Left, (PlayerStateChange)restored.State);
        }

        [Test]
        public void PlayerStateNotificationMessage_RegisteredWithSerializer()
        {
            // Confirms the [KlothoSerializable] source-gen ModuleInitializer registered type 78,
            // so the registry-driven MessageSerializer round-trips it to the right concrete type.
            var serializer = new MessageSerializer();
            var msg = new PlayerStateNotificationMessage { PlayerId = 2, State = (byte)PlayerStateChange.Disconnected };
            var bytes = serializer.Serialize(msg);
            var restored = serializer.Deserialize(bytes);

            Assert.IsInstanceOf<PlayerStateNotificationMessage>(restored);
            var typed = (PlayerStateNotificationMessage)restored;
            Assert.AreEqual(2, typed.PlayerId);
            Assert.AreEqual((byte)PlayerStateChange.Disconnected, typed.State);
        }

        #endregion

        #region MessageSerializer

        [Test]
        public void MessageSerializer_RoundTrip_AllMessageTypes()
        {
            var serializer = new MessageSerializer();

            var ping = new PingMessage { Timestamp = 111L, Sequence = 1 };
            var bytes = serializer.Serialize(ping);
            var restored = serializer.Deserialize(bytes);

            Assert.IsNotNull(restored);
            Assert.IsInstanceOf<PingMessage>(restored);
            Assert.AreEqual(ping.Timestamp, ((PingMessage)restored).Timestamp);
        }

        #endregion

        #region Helpers

        private static T RoundTrip<T>(T message) where T : NetworkMessageBase, new()
        {
            int size = message.GetSerializedSize();
            var buf = new byte[size];
            var writer = new SpanWriter(buf);
            message.Serialize(ref writer);

            var restored = new T();
            var reader = new SpanReader(new ReadOnlySpan<byte>(buf, 0, writer.Position));
            restored.Deserialize(ref reader);
            return restored;
        }

        #endregion
    }
}
