using System.Collections.Concurrent;

namespace MyIsland.Modules.Remote.Core;

public sealed record SequencedRemoteEvent(long Seq, string Type, string Json, string? SessionId = null);

/// <summary>
/// Sequenced ring buffer (200 events) + WebSocket fanout with bounded backpressure,
/// topic subscriptions, and per-session chat filtering. Zero WPF dependency.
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

    internal sealed class WsClientHandle(
        string connectionId,
        string deviceId,
        IReadOnlySet<string> scopes,
        IReadOnlySet<string> subscriptions,
        Func<string, bool> tryEnqueue,
        Action<string> close)
    {
        readonly object _subGate = new();
        readonly HashSet<string> _chatSessions = new(StringComparer.Ordinal);
        bool _hasExplicitChatSessions;

        public string ConnectionId { get; } = connectionId;
        public string DeviceId { get; } = deviceId;
        public IReadOnlySet<string> Scopes { get; } = scopes;
        public IReadOnlySet<string> Subscriptions { get; } = subscriptions;
        public Func<string, bool> TryEnqueue { get; } = tryEnqueue;
        public Action<string> Close { get; } = close;

        public void SubscribeChat(string sessionId)
        {
            lock (_subGate)
            {
                _hasExplicitChatSessions = true;
                _chatSessions.Add(sessionId);
            }
        }

        public void UnsubscribeChat(string sessionId)
        {
            lock (_subGate)
            {
                _chatSessions.Remove(sessionId);
            }
        }

        public bool Accepts(SequencedRemoteEvent ev)
        {
            if (ev.Type.StartsWith("file.", StringComparison.Ordinal))
                return Subscriptions.Contains("files") && (Scopes.Contains(RemoteScopes.FilesRead) || Scopes.Contains(RemoteScopes.FilesWrite));

            if (ev.Type.StartsWith("approval.", StringComparison.Ordinal))
                return Subscriptions.Contains("approvals") && Scopes.Contains(RemoteScopes.AgentsApprove);

            if (ev.Type.StartsWith("session.", StringComparison.Ordinal))
                return Subscriptions.Contains("sessions") && HasSessionAccess();

            if (ev.Type.StartsWith("chat.", StringComparison.Ordinal))
            {
                if (!HasSessionAccess()) return false;
                lock (_subGate)
                {
                    if (_hasExplicitChatSessions)
                        return ev.SessionId is not null && _chatSessions.Contains(ev.SessionId);
                }
                return Subscriptions.Contains("chat");
            }

            return true;
        }

        bool HasSessionAccess() =>
            Scopes.Contains(RemoteScopes.SessionsRead)
            || Scopes.Contains(RemoteScopes.SessionsStart)
            || Scopes.Contains(RemoteScopes.ChatWrite);
    }

    public long CurrentSeq { get { lock (_ringGate) return _seq; } }

    internal void Register(WsClientHandle client) => _clients[client.ConnectionId] = client;
    internal void Unregister(string connectionId) => _clients.TryRemove(connectionId, out _);

    public long Publish(string type, object payload, string? targetDeviceId = null) =>
        PublishInternal(type, payload, targetDeviceId, sessionId: null);

    public long PublishSessionEvent(string type, object payload, string sessionId, string? targetDeviceId = null) =>
        PublishInternal(type, payload, targetDeviceId, sessionId);

    long PublishInternal(string type, object payload, string? targetDeviceId, string? sessionId)
    {
        SequencedRemoteEvent ev;
        lock (_ringGate)
        {
            var seq = ++_seq;
            var envelope = new
            {
                v = RemoteJson.SchemaVersion,
                type,
                seq,
                ts = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                payload,
            };
            var json = RemoteJson.Serialize(envelope);
            ev = new SequencedRemoteEvent(seq, type, json, sessionId);
            _ring[_head] = ev;
            _head = (_head + 1) % RingCapacity;
            if (_count < RingCapacity) _count++;
        }

        foreach (var client in _clients.Values)
        {
            if (targetDeviceId is not null && !string.Equals(client.DeviceId, targetDeviceId, StringComparison.Ordinal))
                continue;
            if (!client.Accepts(ev))
                continue;
            if (!client.TryEnqueue(ev.Json))
                client.Close("buffer_overflow");
        }
        return ev.Seq;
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
