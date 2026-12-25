using System.Collections.Concurrent;

namespace MyIsland.Modules.Remote.Core;

public sealed record SequencedRemoteEvent(long Seq, string Type, string Json);

/// <summary>
/// Sequenced ring buffer (200 events) + WebSocket fanout with bounded backpressure.
/// Zero WPF dependency.
/// </summary>
public sealed class RemoteEventHub : IRemoteEventSink
{
    public const int RingCapacity = 200;
    public const int MaxClientQueueFrames = 64;

    readonly object _ringGate = new();
    readonly SequencedRemoteEvent[] _ring = new SequencedRemoteEvent[RingCapacity];
    long _seq;
    int _head;
    int _count;

    readonly ConcurrentDictionary<string, WsClientHandle> _clients = new(StringComparer.Ordinal);

    internal sealed class WsClientHandle(string connectionId, string deviceId, Func<string, bool> tryEnqueue, Action<string> close)
    {
        public string ConnectionId { get; } = connectionId;
        public string DeviceId { get; } = deviceId;
        public Func<string, bool> TryEnqueue { get; } = tryEnqueue;
        public Action<string> Close { get; } = close;
    }

    public long CurrentSeq { get { lock (_ringGate) return _seq; } }

    internal void Register(WsClientHandle client) => _clients[client.ConnectionId] = client;
    internal void Unregister(string connectionId) => _clients.TryRemove(connectionId, out _);

    public long Publish(string type, object payload, string? targetDeviceId = null)
    {
        long seq;
        string json;
        lock (_ringGate)
        {
            seq = ++_seq;
            var envelope = new
            {
                v = RemoteJson.SchemaVersion,
                type,
                seq,
                ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                payload,
            };
            json = RemoteJson.Serialize(envelope);
            _ring[_head] = new SequencedRemoteEvent(seq, type, json);
            _head = (_head + 1) % RingCapacity;
            if (_count < RingCapacity) _count++;
        }

        foreach (var client in _clients.Values)
        {
            if (targetDeviceId is not null && !string.Equals(client.DeviceId, targetDeviceId, StringComparison.Ordinal))
                continue;
            if (!client.TryEnqueue(json))
                client.Close("buffer_overflow");
        }
        return seq;
    }

    /// <summary>Attempts to replay events strictly newer than <paramref name="lastSeq"/>. Returns false if buffer wrapped.</summary>
    public bool TryGetEventsSince(long lastSeq, out List<SequencedRemoteEvent> events)
    {
        events = [];
        lock (_ringGate)
        {
            if (lastSeq >= _seq) return true;
            if (_count == 0) return true;
            var startIdx = (_head - _count + RingCapacity) % RingCapacity;
            var oldestSeq = _ring[startIdx].Seq;
            if (lastSeq < oldestSeq - 1) return false;
            for (var i = 0; i < _count; i++)
            {
                var ev = _ring[(startIdx + i) % RingCapacity];
                if (ev.Seq > lastSeq) events.Add(ev);
            }
            return true;
        }
    }

    public void DisconnectDevice(string deviceId, string reason)
    {
        foreach (var client in _clients.Values)
        {
            if (string.Equals(client.DeviceId, deviceId, StringComparison.Ordinal))
                client.Close(reason);
        }
    }

    public void DisconnectAll(string reason)
    {
        foreach (var client in _clients.Values)
            client.Close(reason);
    }
}
