using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirToss.Core;

public static class WebHubJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, Options).Clone();
}

public sealed record WebHubEvent(
    long EventId,
    long Revision,
    string Type,
    JsonElement Data,
    DateTimeOffset OccurredAt,
    bool IsTelemetry,
    string Epoch,
    string? SessionId = null);

public sealed record WebHubEventBatch(
    long LastEventId,
    string Epoch,
    bool ResyncRequired,
    string? Reason,
    WebHubEvent[] Events);

public sealed class WebHubEventLog
{
    private readonly object _sync = new();
    private readonly int _capacity;
    private readonly LinkedList<WebHubEvent> _items = new();
    private long _nextEventId;
    private long _maxEvictedEventId;

    public string Epoch { get; } = Guid.NewGuid().ToString("N");

    public long LastEventId { get { lock (_sync) return _nextEventId; } }

    public event Action? Published;

    public WebHubEventLog(int capacity = 1024)
    {
        _capacity = Math.Max(16, capacity);
    }

    public WebHubEvent Publish<T>(string type, T data, long stateRevision, string? sessionId = null, bool isTelemetry = false, DateTimeOffset? at = null)
    {
        JsonElement element = data is JsonElement je ? je.Clone() : JsonSerializer.SerializeToElement(data, WebHubJson.Options);
        WebHubEvent item;
        lock (_sync)
        {
            item = new WebHubEvent(++_nextEventId, stateRevision, type, element, at ?? DateTimeOffset.UtcNow, isTelemetry, Epoch, sessionId);
            _items.AddLast(item);
            while (_items.Count > _capacity)
            {
                LinkedListNode<WebHubEvent>? node = _items.First;
                for (var cur = _items.First; cur != null; cur = cur.Next)
                {
                    if (cur.Value.IsTelemetry) { node = cur; break; }
                }
                if (node is null) break;
                _maxEvictedEventId = Math.Max(_maxEvictedEventId, node.Value.EventId);
                _items.Remove(node);
            }
        }
        Published?.Invoke();
        return item;
    }

    public WebHubEventBatch ReadAfter(long lastEventId, string? epoch = null)
    {
        lock (_sync)
        {
            bool epochMismatch = epoch is not null && !string.Equals(epoch, Epoch, StringComparison.Ordinal);
            bool ahead = lastEventId > _nextEventId;
            bool gap = lastEventId < _maxEvictedEventId;
            bool resync = epochMismatch || ahead || gap;
            var events = _items.Where(e => e.EventId > lastEventId).ToArray();
            string? reason = epochMismatch ? "epoch_changed" : ahead ? "cursor_ahead" : gap ? "event_gap" : null;
            return new WebHubEventBatch(_nextEventId, Epoch, resync, reason, resync ? [] : events);
        }
    }
}

public sealed record WebHubSubscriptionItem(bool ResyncRequired, WebHubEvent? Event, string? Reason = null);

public sealed class WebHubSubscription : IDisposable
{
    private readonly object _sync = new();
    private readonly int _capacity;
    private readonly LinkedList<WebHubSubscriptionItem> _items = new();
    private readonly SemaphoreSlim _signal = new(0);
    private bool _resyncPending;
    private bool _closed;

    public int Count { get { lock (_sync) return _items.Count; } }
    public bool ResyncPending { get { lock (_sync) return _resyncPending; } }

    public WebHubSubscription(int capacity = 64)
    {
        _capacity = Math.Max(4, capacity);
    }

    public void Enqueue(WebHubEvent item)
    {
        bool signal = false;
        lock (_sync)
        {
            if (_closed || _resyncPending) return;
            if (item.IsTelemetry)
            {
                for (var node = _items.First; node != null;)
                {
                    var next = node.Next;
                    if (node.Value.Event is { IsTelemetry: true } old && old.Type == item.Type)
                        _items.Remove(node);
                    node = next;
                }
                if (_items.Count >= _capacity)
                {
                    TriggerResyncLocked("subscriber_overflow");
                    signal = true;
                }
                else
                {
                    _items.AddLast(new WebHubSubscriptionItem(false, item));
                    signal = true;
                }
            }
            else if (_items.Count >= _capacity)
            {
                TriggerResyncLocked("subscriber_overflow");
                signal = true;
            }
            else
            {
                _items.AddLast(new WebHubSubscriptionItem(false, item));
                signal = true;
            }
        }
        if (signal) ReleaseSignal();
    }

    public void EnqueueResync(string reason = "resync_required")
    {
        lock (_sync)
        {
            if (_closed || _resyncPending) return;
            TriggerResyncLocked(reason);
        }
        ReleaseSignal();
    }

    public async Task<WebHubSubscriptionItem?> ReadAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            if (!await _signal.WaitAsync(timeout, ct).ConfigureAwait(false)) return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }

        lock (_sync)
        {
            if (_items.First is null) return null;
            var item = _items.First.Value;
            _items.RemoveFirst();
            if (item.ResyncRequired) _resyncPending = false;
            // 信号量只表示“队列非空”；取走一项后若仍有积压，需要重新唤醒下一个等待者。
            if (_items.Count > 0) ReleaseSignal();
            return item;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            _items.Clear();
        }
        ReleaseSignal();
    }

    private void TriggerResyncLocked(string reason)
    {
        _items.Clear();
        _resyncPending = true;
        _items.AddLast(new WebHubSubscriptionItem(true, null, reason));
    }

    private void ReleaseSignal()
    {
        try { if (_signal.CurrentCount < 1) _signal.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }
}
