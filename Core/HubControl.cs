using System.Collections.Concurrent;
using System.Text.Json;

namespace AirToss.Core;

public sealed class HubRevisionConflictException(long expected, long actual) : InvalidOperationException(L.Z("状态版本冲突（期望 {0}，当前 {1}），请刷新后重试。", expected, actual))
{
    public long Expected { get; } = expected;
    public long Actual { get; } = actual;
}

public sealed record CommandEnvelope(
    int ProtocolVersion,
    string RequestId,
    string ClientId,
    string DeviceId,
    long? ExpectedRevision,
    string Action,
    JsonElement Payload,
    DateTimeOffset? Deadline = null,
    string? SenderId = null,
    string? ReceiverKey = null,
    long? FencingToken = null);

public sealed record CommandReply(
    string RequestId,
    long StateRevision,
    string? JobId = null,
    JsonElement? Result = null,
    string? Error = null,
    bool Conflict = false,
    string? State = null);

public sealed record EventEnvelope(
    long EventId,
    long StateRevision,
    string? SessionId,
    string Type,
    string PayloadJson,
    DateTime OccurredAt,
    bool IsTelemetry = false);

public sealed record HubEventBatch(long LastEventId, bool ResyncRequired, EventEnvelope[] Events);

public static class HubProtocol
{
    public const int MinProtocolVersion = 1;
    public const int MaxProtocolVersion = 2;

    public static readonly string[] Capabilities =
        ["liveLatency", "transitionEvents", "takeover", "idempotentJobs", "expectedRevision", "eventResume"];

    public static (bool Ok, int Version, string[] NegotiatedCapabilities, string? Error) Negotiate(
        int clientMinVersion, int clientMaxVersion, IEnumerable<string>? requiredCapabilities = null)
    {
        int negotiated = Math.Min(MaxProtocolVersion, clientMaxVersion);
        if (clientMinVersion > clientMaxVersion || negotiated < MinProtocolVersion || clientMinVersion > MaxProtocolVersion)
            return (false, 0, [], $"unsupported_protocol_version: client {clientMinVersion}..{clientMaxVersion}, server {MinProtocolVersion}..{MaxProtocolVersion}");
        string[] requested = requiredCapabilities?.ToArray() ?? [];
        string[] missing = requested.Where(c => !Capabilities.Contains(c, StringComparer.Ordinal)).ToArray();
        if (missing.Length > 0)
            return (false, 0, [], $"missing_capability: {string.Join(",", missing)}");
        return (true, negotiated, requested, null);
    }
}

public sealed class HubEventRing(int capacity = 256)
{
    private readonly int _capacity = Math.Max(16, capacity);
    private readonly object _sync = new();
    private readonly LinkedList<EventEnvelope> _items = new();
    private long _nextEventId;
    private long _brokenBeforeEventId;

    public long LastEventId { get { lock (_sync) return _nextEventId; } }

    public EventEnvelope Publish(string type, string payloadJson, long stateRevision, string? sessionId = null, bool isTelemetry = false, DateTime? atUtc = null)
    {
        lock (_sync)
        {
            if (isTelemetry && _items.Last?.Value is { } tail && tail.IsTelemetry && tail.Type == type)
            {
                var merged = tail with { StateRevision = stateRevision, PayloadJson = payloadJson, OccurredAt = atUtc ?? DateTime.UtcNow, SessionId = sessionId };
                _items.Last!.Value = merged;
                return merged;
            }
            var item = new EventEnvelope(++_nextEventId, stateRevision, sessionId, type, payloadJson, atUtc ?? DateTime.UtcNow, isTelemetry);
            _items.AddLast(item);
            while (_items.Count > _capacity)
            {
                LinkedListNode<EventEnvelope>? telemetryNode = null;
                for (var n = _items.First; n != null; n = n.Next)
                {
                    if (n.Value.IsTelemetry) { telemetryNode = n; break; }
                }
                if (telemetryNode is not null) _items.Remove(telemetryNode);
                else
                {
                    _brokenBeforeEventId = Math.Max(_brokenBeforeEventId, _items.First!.Value.EventId);
                    _items.RemoveFirst();
                }
            }
            return item;
        }
    }

    public HubEventBatch ReadAfter(long lastEventId, int maxItems = 100)
    {
        lock (_sync)
        {
            bool resync = lastEventId < _brokenBeforeEventId;
            var list = new List<EventEnvelope>();
            foreach (var item in _items)
            {
                if (item.EventId <= lastEventId) continue;
                list.Add(item);
                if (list.Count >= Math.Clamp(maxItems, 1, 500)) break;
            }
            return new HubEventBatch(_nextEventId, resync, list.ToArray());
        }
    }
}

public enum GameLatencyAutoAction { None, Enter, Exit }

public sealed class GameLatencyHysteresis(
    long enterDwellMs = 5000,
    long exitDwellMs = 5000,
    long cooldownMs = 15000)
{
    public bool InGame { get; private set; }
    public bool ManualOverride { get; private set; }
    public bool IsPausedByManual => ManualOverride;
    private long? _candidateSince;
    private long? _lastSwitchAt;

    public GameLatencyAutoAction Observe(long nowMs, bool fullscreenGameNow)
    {
        if (ManualOverride)
        {
            _candidateSince = null;
            if (!fullscreenGameNow && InGame)
            {
                InGame = false;
                ManualOverride = false;
                _lastSwitchAt = nowMs;
                return GameLatencyAutoAction.Exit;
            }
            return GameLatencyAutoAction.None;
        }

        if (fullscreenGameNow == InGame)
        {
            _candidateSince = null;
            return GameLatencyAutoAction.None;
        }
        _candidateSince ??= nowMs;
        long dwell = fullscreenGameNow ? enterDwellMs : exitDwellMs;
        if (nowMs - _candidateSince.Value < dwell) return GameLatencyAutoAction.None;
        if (_lastSwitchAt is { } last && nowMs - last < cooldownMs) return GameLatencyAutoAction.None;

        _candidateSince = null;
        _lastSwitchAt = nowMs;
        InGame = fullscreenGameNow;
        return InGame ? GameLatencyAutoAction.Enter : GameLatencyAutoAction.Exit;
    }

    public void NoteManualLatencyOverride()
    {
        if (InGame) ManualOverride = true;
    }

    public void ResumeAuto() => ManualOverride = false;

    public void Reset()
    {
        InGame = false;
        ManualOverride = false;
        _candidateSince = null;
        _lastSwitchAt = null;
    }
}

public sealed class SlidingRateLimiter(int maxPermits, TimeSpan window)
{
    private readonly ConcurrentQueue<long> _stamps = new();

    public bool TryAcquire()
    {
        long now = Environment.TickCount64;
        while (_stamps.TryPeek(out long oldest) && now - oldest >= window.TotalMilliseconds)
            _stamps.TryDequeue(out _);
        if (_stamps.Count >= maxPermits) return false;
        _stamps.Enqueue(now);
        return true;
    }
}
