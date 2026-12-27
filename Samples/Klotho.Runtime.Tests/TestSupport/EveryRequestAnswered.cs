using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

using xpTURN.Klotho.Network;
using xpTURN.Klotho.Serialization;

namespace xpTURN.Klotho.Helper.Tests
{
    /// <summary>
    /// Has the host answer every full state request of its guests, each once the cooldown of the answer before it has
    /// ended, so that a guest that asked again takes a second answer. The host itself answers such a request only when the
    /// guest has the first one.
    /// </summary>
    internal sealed class EveryRequestAnswered
    {
        const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        static readonly FieldInfo LastResponseTimeField = typeof(KlothoNetworkService).GetField("_lastResyncResponseTime", Priv);
        static readonly FieldInfo DeferredField = typeof(KlothoNetworkService).GetField("_deferredFullStateRequests", Priv);
        static readonly MethodInfo AnswerMethod = typeof(KlothoNetworkService).GetMethod("AnswerFullStateRequest", Priv);

        readonly TestPeer _host;
        readonly Dictionary<int, int> _asked = new Dictionary<int, int>();
        readonly MessageSerializer _serializer = new MessageSerializer();
        int _resetTick;

        // Before the host hears a message that is to be answered so.
        public EveryRequestAnswered(TestPeer host)
        {
            Assert.IsNotNull(LastResponseTimeField, "a reflected member is missing");
            Assert.IsNotNull(DeferredField, "a reflected member is missing");
            Assert.IsNotNull(AnswerMethod, "a reflected member is missing");
            _host = host;
            _resetTick = host.Engine.LastCorrectiveResetTick;
            host.NetworkService.OnFullStateRequested += (peerId, tick) => _asked.Remove(peerId);
            host.Transport.OnDataReceived += (peerId, data, length) =>
            {
                if (!(_serializer.Deserialize(data, length) is FullStateRequestMessage))
                    return;
                DropAtAReset();
                // The host has handled the request by now, and holds it if it did not answer.
                if (Deferred.TryGetValue(peerId, out int tick))
                    _asked[peerId] = tick;
                Frame();
            };
        }

        Dictionary<int, int> Deferred => (Dictionary<int, int>)DeferredField.GetValue(_host.NetworkService);

        // The host drops the requests it holds when it resets the match.
        void DropAtAReset()
        {
            if (_host.Engine.LastCorrectiveResetTick == _resetTick)
                return;
            _resetTick = _host.Engine.LastCorrectiveResetTick;
            _asked.Clear();
        }

        // At the end of each frame, once the cooldowns are aged.
        public void Frame()
        {
            DropAtAReset();
            var times = (Dictionary<int, long>)LastResponseTimeField.GetValue(_host.NetworkService);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var asked in _asked.ToList())
            {
                if (times.TryGetValue(asked.Key, out long time) && now - time < ResyncPolicy.RESYNC_RESPONSE_COOLDOWN_MS)
                    continue;
                Deferred.Remove(asked.Key);
                AnswerMethod.Invoke(_host.NetworkService, new object[] { asked.Key, asked.Value });
            }
        }
    }
}
