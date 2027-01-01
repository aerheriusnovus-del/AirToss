namespace AirToss.Core;

public enum LatencyBeginKind { Created, DuplicateExisting, Conflict }

public sealed record LatencyJob(
    string JobId,
    string TransitionId,
    string RequestId,
    string? SessionId,
    string State,
    string PayloadKey,
    string? SupersededBy = null,
    string? FailureReason = null,
    DateTime? CreatedAtUtc = null,
    DateTime? UpdatedAtUtc = null);

public readonly record struct LatencyBeginResult(LatencyBeginKind Kind, LatencyJob Job);

public sealed class LatencyJobTracker(int capacity = 128, TimeSpan? retention = null)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, LatencyJob> _byRequest = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly TimeSpan _retention = retention ?? TimeSpan.FromMinutes(10);
    private readonly int _capacity = Math.Max(8, capacity);

    public LatencyBeginResult TryBegin(string requestId, string payloadKey, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(requestId)) throw new ArgumentException("requestId required", nameof(requestId));
        lock (_sync)
        {
            PruneLocked(DateTime.UtcNow);
            if (_byRequest.TryGetValue(requestId, out var existing))
            {
                if (!string.Equals(existing.PayloadKey, payloadKey, StringComparison.Ordinal))
                    return new LatencyBeginResult(LatencyBeginKind.Conflict, existing);
                TouchOrderLocked(requestId);
                return new LatencyBeginResult(LatencyBeginKind.DuplicateExisting, existing);
            }
            var now = DateTime.UtcNow;
            string jobId = "job-" + Guid.NewGuid().ToString("N")[..12];
            var job = new LatencyJob(jobId, requestId, requestId, sessionId, "Queued", payloadKey, null, null, now, now);
            _byRequest[requestId] = job;
            _order.AddLast(requestId);
            while (_byRequest.Count > _capacity && _order.First is { } first)
            {
                _byRequest.Remove(first.Value);
                _order.RemoveFirst();
            }
            return new LatencyBeginResult(LatencyBeginKind.Created, job);
        }
    }

    public void UpdateState(string? requestId, string state, string? failureReason = null, string? supersededBy = null)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return;
        lock (_sync)
        {
            if (!_byRequest.TryGetValue(requestId, out var job)) return;
            if (job.State is "Superseded" or "Succeeded" or "Cancelled") return;
            if (job.State == "Failed" && state != "Failed") return;
            _byRequest[requestId] = job with
            {
                State = state,
                FailureReason = failureReason ?? job.FailureReason,
                SupersededBy = supersededBy ?? job.SupersededBy,
                UpdatedAtUtc = DateTime.UtcNow
            };
        }
    }

    public LatencyJob? Get(string idOrRequestId)
    {
        lock (_sync)
        {
            if (_byRequest.TryGetValue(idOrRequestId, out var job)) return job;
            return _byRequest.Values.FirstOrDefault(j => j.JobId == idOrRequestId || j.TransitionId == idOrRequestId);
        }
    }

    public LatencyJob[] ActiveJobs()
    {
        lock (_sync) return _byRequest.Values.Where(j => j.State is "Queued" or "Running").ToArray();
    }

    private void TouchOrderLocked(string requestId)
    {
        _order.Remove(requestId);
        _order.AddLast(requestId);
    }

    private void PruneLocked(DateTime now)
    {
        foreach (var kv in _byRequest.ToArray())
        {
            if (now - (kv.Value.UpdatedAtUtc ?? now) > _retention)
            {
                _byRequest.Remove(kv.Key);
                _order.Remove(kv.Key);
            }
        }
    }
}
