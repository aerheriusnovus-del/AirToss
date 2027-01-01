using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AirToss.Core;

public sealed class CommandDispatcher : IAsyncDisposable
{
    private sealed class IdempotencyEntry
    {
        public required string Key;
        public required string DeviceId;
        public required string RequestId;
        public required string Fingerprint;
        public required DateTimeOffset CreatedAt;
        public string? JobId;
        public HubCommandResponse? Response;
        public readonly TaskCompletionSource<HubCommandResponse> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class JobEntry
    {
        public required JobView View;
        public required string OwnerDeviceId;
        public required CancellationTokenSource Cts;
    }

    private readonly object _stateSync = new();
    private readonly object _jobSync = new();
    private readonly object _enqueueSync = new();
    private readonly object _subscriptionSync = new();
    private readonly ConcurrentDictionary<string, ISenderAdapter> _adapters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _senderLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _enqueueLocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SenderAdapterSnapshot> _adapterSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SenderView> _senders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReceiverView> _receivers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _receiverGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MixerView> _mixers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IdempotencyEntry> _idempotency = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JobEntry> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _lastObservedError = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, WebHubSubscription> _subscriptions = new();
    private readonly SemaphoreSlim _refreshSerial = new(1, 1);
    private readonly SemaphoreSlim _parallelJobs = new(4, 4);
    private readonly SemaphoreSlim _parallelRefresh = new(4, 4);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _commandTimeout;
    private readonly TimeSpan _adapterSnapshotTimeout;
    private readonly int _idempotencyCapacity;
    private readonly TimeSpan _idempotencyTtl;
    private readonly int _jobCapacity;
    private readonly WebHubRateLimiter _commandLimiter;
    private readonly Func<DateTimeOffset> _clock;
    private int _disposed;

    public string ServerEpoch => Events.Epoch;
    public WebHubEventLog Events { get; }
    public WebHubOwnershipManager Ownership { get; }
    public WebHubAuthManager Auth { get; }

    public CommandDispatcher(
        IEnumerable<ISenderAdapter>? adapters = null,
        WebHubAuthManager? auth = null,
        WebHubEventLog? events = null,
        WebHubOwnershipManager? ownership = null,
        TimeSpan? pollInterval = null,
        TimeSpan? commandTimeout = null,
        TimeSpan? adapterSnapshotTimeout = null,
        int idempotencyCapacity = 512,
        TimeSpan? idempotencyTtl = null,
        int jobCapacity = 256,
        Func<DateTimeOffset>? clock = null)
    {
        Events = events ?? new WebHubEventLog(1024);
        Ownership = ownership ?? new WebHubOwnershipManager(clock: clock);
        Auth = auth ?? new WebHubAuthManager(clock: clock);
        _pollInterval = pollInterval is { } p && p > TimeSpan.Zero ? p : TimeSpan.FromMilliseconds(350);
        _commandTimeout = commandTimeout is { } c && c > TimeSpan.FromSeconds(1) ? c : TimeSpan.FromSeconds(40);
        _adapterSnapshotTimeout = adapterSnapshotTimeout is { } a && a > TimeSpan.Zero ? a : TimeSpan.FromSeconds(8);
        _idempotencyCapacity = Math.Max(16, idempotencyCapacity);
        _idempotencyTtl = idempotencyTtl is { } t && t > TimeSpan.FromSeconds(1) ? t : TimeSpan.FromMinutes(10);
        _jobCapacity = Math.Max(16, jobCapacity);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _commandLimiter = new WebHubRateLimiter(600, TimeSpan.FromMinutes(1), _clock);
        if (adapters is not null)
            foreach (var adapter in adapters) RegisterAdapter(adapter);
    }

    public void RegisterAdapter(ISenderAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _adapters[adapter.SenderId] = adapter;
        _senderLocks.GetOrAdd(adapter.SenderId, _ => new SemaphoreSlim(1, 1));
        _enqueueLocks.GetOrAdd(adapter.SenderId, _ => new object());
    }

    public async Task RemoveAdapterAsync(string senderId, string reason = "发送端已从中枢移除")
    {
        if (_adapters.TryRemove(senderId, out var adapter))
        {
            try { await adapter.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        lock (_stateSync)
        {
            if (_senders.TryGetValue(senderId, out var prev))
            {
                var offline = prev with
                {
                    Online = false,
                    ConnectionState = "Offline",
                    LastError = reason,
                    ReceiverKeys = [],
                    Revision = prev.Revision + 1
                };
                _senders[senderId] = offline;
            }
            _adapterSnapshots.Remove(senderId);
            _mixers.Remove(senderId);
        }
        ReleaseOwnedLeases(senderId);
        PublishEvent("sender.offline", new { senderId, reason }, CurrentGlobalRevision(), null);
        FailJobsForSender(senderId, "sender_offline", reason);
    }

    public async Task SyncAdaptersAsync(IEnumerable<ISenderAdapter> desired, CancellationToken ct = default)
    {
        var list = desired.ToList();
        var ids = list.Select(a => a.SenderId).ToHashSet(StringComparer.Ordinal);
        foreach (var existing in _adapters.Keys.ToArray())
        {
            if (!ids.Contains(existing) && existing.StartsWith("android:", StringComparison.Ordinal))
                await RemoveAdapterAsync(existing).ConfigureAwait(false);
        }
        foreach (var adapter in list)
        {
            if (_adapters.TryGetValue(adapter.SenderId, out var existing))
            {
                if (!ReferenceEquals(existing, adapter))
                {
                    try { await adapter.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
            else RegisterAdapter(adapter);
        }
        await RefreshAsync(ct).ConfigureAwait(false);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _refreshSerial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var adapters = _adapters.Values.ToArray();
            var tasks = adapters.Select(async adapter =>
            {
                await _parallelRefresh.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var snap = await CaptureAdapterSnapshotAsync(adapter, ct).ConfigureAwait(false);
                    ApplyAdapterSnapshot(adapter, snap);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    MarkAdapterOffline(adapter, SafeErrorMessage(ex));
                }
                finally { _parallelRefresh.Release(); }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally { _refreshSerial.Release(); }
    }

    public async Task<HubSnapshot> GetSnapshotAsync(HubCaller? caller = null, bool refresh = false, CancellationToken ct = default)
    {
        if (refresh) await RefreshAsync(ct).ConfigureAwait(false);
        return BuildSnapshot(caller);
    }

    public HubSnapshot BuildSnapshot(HubCaller? caller = null)
    {
        lock (_stateSync)
        {
            JobView[] jobs;
            lock (_jobSync)
            {
                jobs = _jobs.Values
                    .Where(e => caller is null || caller.IsAdmin || e.OwnerDeviceId == caller.DeviceId || !JobStates.IsTerminal(e.View.State))
                    .OrderByDescending(e => e.View.UpdatedAt)
                    .Take(80)
                    .Select(e => e.View)
                    .ToArray();
            }
            return new HubSnapshot(
                WebHubProtocol.ProtocolVersion,
                Events.Epoch,
                DateTimeOffset.UtcNow,
                _senders.Values.OrderBy(s => s.Platform, StringComparer.Ordinal).ThenBy(s => s.DisplayName).ToArray(),
                _receivers.Values.OrderBy(r => r.DisplayName, StringComparer.Ordinal).ToArray(),
                _mixers.Values.OrderBy(m => m.SenderId, StringComparer.Ordinal).ToArray(),
                jobs,
                Ownership.Snapshot(),
                caller is not null ? Auth.ListDevices(caller) : [],
                Events.LastEventId,
                null,
                caller is null ? null : new WebHubPrincipal(caller.DeviceId, caller.Name, caller.Role),
                WebHubProtocol.Actions);
        }
    }

    public WebHubSubscription Subscribe(long? afterEventId = null, string? epoch = null, int queueCapacity = 64)
    {
        var subscription = new WebHubSubscription(queueCapacity);
        lock (_subscriptionSync)
        {
            _subscriptions[Guid.NewGuid()] = subscription;
            if (afterEventId is { } after)
            {
                var batch = Events.ReadAfter(after, epoch);
                if (batch.ResyncRequired) subscription.EnqueueResync(batch.Reason ?? "resync_required");
                else
                {
                    foreach (var item in batch.Events) subscription.Enqueue(item);
                }
            }
        }
        return subscription;
    }

    public void Unsubscribe(WebHubSubscription subscription)
    {
        RemoveSubscriptionEntry(subscription);
    }

    private bool RemoveSubscriptionEntry(WebHubSubscription subscription)
    {
        foreach (var pair in _subscriptions)
        {
            if (ReferenceEquals(pair.Value, subscription) && _subscriptions.TryRemove(pair.Key, out _))
                return true;
        }
        return false;
    }

    public WebHubEventBatch ReadEvents(long lastEventId, string? epoch = null) => Events.ReadAfter(lastEventId, epoch);

    public void PublishDomainEvent<T>(string type, T data, long revision = 0) =>
        PublishEvent(type, data, revision == 0 ? CurrentGlobalRevision() : revision, null, false);

    public Task<HubCommandResponse> ExecuteAsync(CommandEnvelope envelope, CancellationToken ct = default) =>
        ExecuteAsync(envelope, new HubCaller(envelope.DeviceId, WebHubRoles.Admin, "local-test"), ct);

    public async Task<HubCommandResponse> ExecuteAsync(CommandEnvelope envelope, HubCaller caller, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(caller);
        ValidateEnvelope(envelope, caller);
        AuthorizeAction(caller, envelope.Action, envelope.RequestId, envelope.SenderId ?? envelope.ReceiverKey ?? "");
        if (!_commandLimiter.TryAcquire(caller.DeviceId))
            throw new WebHubException(429, "rate_limited", "命令请求过于频繁，请稍后再试。", true);

        string fingerprint = Fingerprint(envelope);
        string cacheKey = caller.DeviceId + "\n" + envelope.RequestId;
        IdempotencyEntry? existing = null;
        IdempotencyEntry? created = null;
        lock (_enqueueSync)
        {
            PruneIdempotencyLocked(_clock());
            if (_idempotency.TryGetValue(cacheKey, out var found)) existing = found;
            else
            {
                created = new IdempotencyEntry
                {
                    Key = cacheKey,
                    DeviceId = caller.DeviceId,
                    RequestId = envelope.RequestId,
                    Fingerprint = fingerprint,
                    CreatedAt = _clock()
                };
                _idempotency[cacheKey] = created;
            }
        }

        if (existing is not null)
        {
            if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                Auth.Audit.Write(caller.DeviceId, caller.Role, envelope.Action, envelope.SenderId ?? envelope.ReceiverKey ?? "", envelope.RequestId, "rejected", "request_id_payload_mismatch");
                throw new WebHubException(409, "request_id_payload_mismatch", "相同 requestId 已用于不同的命令负载，请更换 requestId。", false,
                    new { requestId = envelope.RequestId });
            }
            return await existing.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        IdempotencyEntry pendingEntry = created!;
        _ = Task.Run(() => ProcessCommandAsync(pendingEntry, envelope, caller), CancellationToken.None);
        return await pendingEntry.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public HubCommandResponse? GetRequestStatus(string requestId, HubCaller caller)
    {
        IdempotencyEntry? entry = null;
        lock (_enqueueSync)
        {
            PruneIdempotencyLocked(_clock());
            if (_idempotency.TryGetValue(caller.DeviceId + "\n" + requestId, out var own)) entry = own;
            else if (caller.IsAdmin)
                entry = _idempotency.Values.FirstOrDefault(e => e.RequestId == requestId);
        }
        if (entry is null) return null;
        if (entry.Response is { } done) return done;
        return new HubCommandResponse(202, WebHubJson.ToElement(new
        {
            requestId,
            status = "accepted_or_running",
            jobId = entry.JobId
        }));
    }

    public JobView? GetJob(string jobId, HubCaller? caller = null)
    {
        lock (_jobSync)
        {
            if (!_jobs.TryGetValue(jobId, out var entry)) return null;
            if (caller is not null && !caller.IsAdmin && entry.OwnerDeviceId != caller.DeviceId)
                throw new WebHubException(403, "forbidden", "无权查看其他设备创建的任务。");
            return entry.View;
        }
    }

    public JobView[] GetJobsSnapshot(HubCaller? caller = null) => BuildSnapshot(caller).Jobs;

    public HubCommandResponse CancelJob(string jobId, HubCaller caller, string? requestId = null)
    {
        JobEntry? entry;
        lock (_jobSync)
        {
            if (!_jobs.TryGetValue(jobId, out entry)) throw new WebHubException(404, "job_not_found", "任务不存在。");
            if (!caller.IsAdmin && entry.OwnerDeviceId != caller.DeviceId)
                throw new WebHubException(403, "forbidden", "无权取消其他设备创建的任务。");
        }
        if (JobStates.IsTerminal(entry.View.State))
            return new HubCommandResponse(200, WebHubJson.ToElement(new { job = entry.View, requestId }));
        TrySetJobState(jobId, JobStates.Cancelled, null, null, null);
        try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
        Auth.Audit.Write(caller.DeviceId, caller.Role, "job.cancel", jobId, requestId ?? "", "succeeded");
        return new HubCommandResponse(200, WebHubJson.ToElement(new { job = GetJob(jobId), requestId }));
    }

    public void NotifySenderDisconnected(string senderId, string code = "sender_offline")
    {
        lock (_stateSync)
        {
            if (_senders.TryGetValue(senderId, out var prev))
                _senders[senderId] = prev with { Online = false, ConnectionState = "Offline", Revision = prev.Revision + 1, LastError = "发送端连接已中断。" };
        }
        ReleaseOwnedLeases(senderId);
        PublishEvent("sender.offline", new { senderId }, CurrentGlobalRevision(), null);
        FailJobsForSender(senderId, code, "发送端连接中断或离线，任务已终止。请刷新状态后重试。");
    }

    private void ReleaseOwnedLeases(string senderId, string? keepGroup = null)
    {
        foreach (var lease in Ownership.Snapshot())
        {
            if (!string.Equals(lease.OwnerSenderId, senderId, StringComparison.Ordinal) ||
                string.Equals(lease.GroupKey, keepGroup, StringComparison.OrdinalIgnoreCase)) continue;
            var cleared = Ownership.ClearOwnerIfMatches(lease.GroupKey, senderId);
            if (cleared is not null) ApplyLeaseToGroup(cleared);
        }
    }

    public async Task<bool> TryAutoReconnectAsync(string senderId, string receiverKey, CancellationToken ct = default)
    {
        if (!_adapters.TryGetValue(senderId, out var adapter))
            throw new WebHubException(404, "sender_not_found", "未找到发送端。");
        var snapshot = await RefreshSenderAsync(senderId, ct).ConfigureAwait(false);
        var target = FindTargetReceiver(snapshot, receiverKey);
        string groupKey = WebHubOwnershipManager.GroupKeyOfKey(target.ReceiverKey, target.StereoGroupId);
        var lease = Ownership.GetCurrentLease(groupKey);
        if (target.Busy || (lease?.OwnerSenderId is { } owner && owner != senderId) || (target.OwnerSenderId is { } to && to != senderId))
        {
            PublishEvent("ownership.conflict", new { senderId, receiverKey = target.ReceiverKey, groupKey, autoReconnect = true, reason = "OccupiedConflict" }, CurrentGlobalRevision(), null);
            return false;
        }
        await adapter.InitiateConnectAsync(target.ReceiverKey, ct).ConfigureAwait(false);
        return true;
    }

    private async Task ProcessCommandAsync(IdempotencyEntry entry, CommandEnvelope env, HubCaller caller)
    {
        HubCommandResponse response;
        try
        {
            response = await ExecuteValidatedAsync(env, caller, entry).ConfigureAwait(false);
        }
        catch (WebHubException ex)
        {
            response = ErrorResponse(ex, caller);
        }
        catch (OperationCanceledException)
        {
            response = ErrorResponse(new WebHubException(504, "command_timeout", "命令执行超时，结果尚未确认，请查询任务或刷新状态。", true), caller);
        }
        catch (Exception ex)
        {
            response = ErrorResponse(new WebHubException(500, "internal_error", "命令处理失败：" + SafeErrorMessage(ex), true), caller);
        }
        entry.Response = response;
        if (response.JobId is { } jobId) entry.JobId = jobId;
        entry.Completion.TrySetResult(response);
    }

    private async Task<HubCommandResponse> ExecuteValidatedAsync(CommandEnvelope env, HubCaller caller, IdempotencyEntry entry)
    {
        JsonElement payload = env.Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? JsonDocument.Parse("{}").RootElement : env.Payload;
        string? senderId = env.SenderId ?? ReadString(payload, "senderId");
        string? receiverKey = ReadString(payload, "receiverKey") ?? env.ReceiverKey;

        if (string.IsNullOrWhiteSpace(senderId))
            throw new WebHubException(400, "invalid_payload", "缺少目标发送端 senderId。");
        if (!_adapters.TryGetValue(senderId, out var adapter))
            throw new WebHubException(404, "sender_not_found", "未找到指定的发送端。");

        var before = await RefreshSenderAsync(senderId).ConfigureAwait(false);
        if (!before.Sender.Online)
            throw new WebHubException(409, "sender_offline", "发送端当前离线，无法执行控制命令。", true);
        long? requestFencing = env.FencingToken ?? ReadLong(payload, "fencingToken");
        if (requestFencing is not null && env.Action is not ("sender.connect" or "receiver.takeover"))
        {
            string? anchor = receiverKey ?? before.Sender.CurrentReceiver;
            var anchorReceiver = before.Receivers.FirstOrDefault(r => r.ReceiverKey == anchor)
                ?? before.Receivers.FirstOrDefault(r => r.ReceiverKey == before.Sender.CurrentReceiver);
            if (anchorReceiver is not null)
                Ownership.ValidateFencing(WebHubOwnershipManager.GroupKeyOf(anchorReceiver), requestFencing);
        }

        string auditTarget = receiverKey ?? senderId;
        try
        {
            switch (env.Action)
            {
                case "sender.connect":
                {
                    RequireCapability(before.Sender.Capabilities.Connect, "连接");
                    if (string.IsNullOrWhiteSpace(receiverKey))
                        throw new WebHubException(400, "invalid_payload", "sender.connect 需要 receiverKey。");
                    var target = FindTargetReceiver(before, receiverKey);
                    string groupKey = WebHubOwnershipManager.GroupKeyOfKey(target.ReceiverKey, target.StereoGroupId);
                    long? fencing = env.FencingToken ?? ReadLong(payload, "fencingToken");
                    Ownership.ValidateFencing(groupKey, fencing);
                    CheckConnectNotOccupied(senderId, target, groupKey);
                    long currentRev = before.Sender.Revision;
                    if (env.ExpectedRevision is { } expectedRev && expectedRev != currentRev)
                        throw RevisionConflict(expectedRev, currentRev);

                    JobView job = CreateJobLocked(env, caller, senderId, target.ReceiverKey);
                    entry.JobId = job.JobId;
                    SupersedeQueuedConnectJobs(senderId, job.JobId);
                    Auth.Audit.Write(caller.DeviceId, caller.Role, env.Action, auditTarget, env.RequestId, "accepted");
                    PublishEvent("job.queued", new { job }, currentRev, before.Sender.CurrentSessionId);
                    var response = new HubCommandResponse(202, WebHubJson.ToElement(new
                    {
                        accepted = true,
                        requestId = env.RequestId,
                        jobId = job.JobId,
                        stateRevision = currentRev,
                        job
                    }));
                    entry.Response = response;
                    entry.JobId = job.JobId;
                    StartJobRunner(job.JobId, adapter, before, target, groupKey, false, env.Deadline);
                    return response;
                }

                case "receiver.takeover":
                {
                    if (!caller.IsAdmin)
                        throw new WebHubException(403, "forbidden", "当前设备角色没有强制接管权限，需要管理员权限。");
                    RequireCapability(before.Sender.Capabilities.Takeover, "强制接管");
                    if (string.IsNullOrWhiteSpace(receiverKey))
                        throw new WebHubException(400, "invalid_payload", "receiver.takeover 需要 receiverKey。");
                    var target = FindTargetReceiver(before, receiverKey);
                    string groupKey = WebHubOwnershipManager.GroupKeyOfKey(target.ReceiverKey, target.StereoGroupId);
                    long? fencing = env.FencingToken ?? ReadLong(payload, "fencingToken");
                    Ownership.ValidateFencing(groupKey, fencing);
                    if (env.ExpectedRevision is { } expectedRev && expectedRev != target.Revision)
                        throw RevisionConflict(expectedRev, target.Revision);

                    JobView job = CreateJobLocked(env, caller, senderId, target.ReceiverKey);
                    entry.JobId = job.JobId;
                    SupersedeQueuedConnectJobs(senderId, job.JobId);
                    Auth.Audit.Write(caller.DeviceId, caller.Role, env.Action, auditTarget, env.RequestId, "accepted");
                    PublishEvent("job.queued", new { job }, before.Sender.Revision, before.Sender.CurrentSessionId);
                    var response = new HubCommandResponse(202, WebHubJson.ToElement(new
                    {
                        accepted = true,
                        jobId = job.JobId,
                        requestId = env.RequestId,
                        stateRevision = before.Sender.Revision,
                        job
                    }));
                    entry.Response = response;
                    StartJobRunner(job.JobId, adapter, before, target, groupKey, true, env.Deadline);
                    return response;
                }

                case "sender.disconnect":
                {
                    RequireCapability(before.Sender.Capabilities.Disconnect, "断开连接");
                    if (env.ExpectedRevision is { } expectedRev && expectedRev != before.Sender.Revision)
                        throw RevisionConflict(expectedRev, before.Sender.Revision);
                    JobView job = CreateJobLocked(env, caller, senderId, null);
                    entry.JobId = job.JobId;
                    Auth.Audit.Write(caller.DeviceId, caller.Role, env.Action, auditTarget, env.RequestId, "accepted");
                    PublishEvent("job.queued", new { job }, before.Sender.Revision, before.Sender.CurrentSessionId);
                    var response = new HubCommandResponse(202, WebHubJson.ToElement(new
                    {
                        accepted = true,
                        jobId = job.JobId,
                        requestId = env.RequestId,
                        stateRevision = before.Sender.Revision,
                        job
                    }));
                    entry.Response = response;
                    StartJobRunner(job.JobId, adapter, before, null, null, false, env.Deadline, disconnect: true);
                    return response;
                }

                case "sender.set_volume":
                {
                    RequireCapability(before.Sender.Capabilities.Volume, "音量调节");
                    int volume = ReadInt(payload, "value") ?? ReadInt(payload, "volume")
                        ?? throw new WebHubException(400, "invalid_payload", "sender.set_volume 需要整数 value（0–100）。");
                    if (volume is < 0 or > 100)
                        throw new WebHubException(400, "invalid_payload", "音量 value 必须在 0–100 之间。");
                    using var timeout = CommandTimeoutToken(env.Deadline, TimeSpan.FromSeconds(15));
                    var confirmed = await RunSenderSerialAsync(senderId, async token =>
                    {
                        var fresh = await RefreshSenderAsync(senderId, token).ConfigureAwait(false);
                        CheckRevision(env.ExpectedRevision, fresh.Sender.Revision);
                        if (!fresh.Sender.Online) throw new WebHubException(409, "sender_offline", "发送端离线。", true);
                        await adapter.SetVolumeAsync(volume, token).ConfigureAwait(false);
                        return await RefreshSenderAsync(senderId, token).ConfigureAwait(false);
                    }, timeout.Token).ConfigureAwait(false);
                    Auth.Audit.Write(caller.DeviceId, caller.Role, env.Action, auditTarget, env.RequestId, "succeeded");
                    return new HubCommandResponse(200, WebHubJson.ToElement(new
                    {
                        requestId = env.RequestId,
                        stateRevision = confirmed.Sender.Revision,
                        confirmed = true,
                        sender = confirmed.Sender
                    }));
                }

                case "mixer.set_gain":
                case "mixer.set_muted":
                {
                    RequireCapability(before.Sender.Capabilities.Mixer, "混音器");
                    string channelId = ReadString(payload, "channelId") ?? ReadString(payload, "id")
                        ?? throw new WebHubException(400, "invalid_payload", "混音器命令需要 channelId。");
                    double? gain = env.Action == "mixer.set_gain" ? ReadDouble(payload, "gain") : null;
                    bool? muted = env.Action == "mixer.set_muted" ? ReadBool(payload, "muted") : null;
                    if (env.Action == "mixer.set_gain" && (gain is null or < 0 or > 100 || !double.IsFinite(gain.Value)))
                        throw new WebHubException(400, "invalid_payload", "混音器 gain 必须是 0–100 的有限数值。");
                    if (env.Action == "mixer.set_muted" && muted is null)
                        throw new WebHubException(400, "invalid_payload", "mixer.set_muted 需要布尔值 muted。");

                    using var timeout = CommandTimeoutToken(env.Deadline, TimeSpan.FromSeconds(15));
                    MixerView? confirmedMixer = await RunSenderSerialAsync(senderId, async token =>
                    {
                        var fresh = await RefreshSenderAsync(senderId, token).ConfigureAwait(false);
                        if (!fresh.Sender.Online) throw new WebHubException(409, "sender_offline", "发送端离线。", true);
                        if (fresh.Mixer is null) throw new WebHubException(400, "capability_unsupported", "该发送端未提供混音器状态。");
                        var channel = fresh.Mixer.Channels.FirstOrDefault(c => c.ChannelId == channelId)
                            ?? throw new WebHubException(404, "channel_not_found", "未找到指定的混音器通道。");
                        if (!channel.Available || !channel.SupportedOperations.Contains(env.Action == "mixer.set_gain" ? "gain" : "mute", StringComparer.Ordinal))
                            throw new WebHubException(409, "channel_unavailable", $"混音器通道「{channel.DisplayName}」当前不可用。", true);
                        CheckRevision(env.ExpectedRevision, fresh.Mixer.Revision);
                        if (env.Action == "mixer.set_gain") await adapter.SetMixerGainAsync(channelId, gain!.Value, token).ConfigureAwait(false);
                        else await adapter.SetMixerMutedAsync(channelId, muted!.Value, token).ConfigureAwait(false);
                        var after = await RefreshSenderAsync(senderId, token).ConfigureAwait(false);
                        return after.Mixer;
                    }, timeout.Token).ConfigureAwait(false);

                    Auth.Audit.Write(caller.DeviceId, caller.Role, env.Action, channelId, env.RequestId, "succeeded");
                    return new HubCommandResponse(200, WebHubJson.ToElement(new
                    {
                        requestId = env.RequestId,
                        stateRevision = confirmedMixer!.Revision,
                        confirmed = true,
                        mixer = confirmedMixer
                    }));
                }

                default:
                    throw new WebHubException(400, "unknown_action", $"不支持的命令 action：{env.Action}");
            }
        }
        catch (WebHubException ex)
        {
            Auth.Audit.Write(caller.DeviceId, caller.Role, env.Action, auditTarget, env.RequestId, "failed", ex.Code);
            throw;
        }
    }

    private void StartJobRunner(
        string jobId,
        ISenderAdapter adapter,
        SenderAdapterSnapshot initial,
        ReceiverView? target,
        string? groupKey,
        bool takeover,
        DateTimeOffset? deadline,
        bool disconnect = false) =>
        _ = Task.Run(() => RunJobAsync(jobId, adapter, initial, target, groupKey, takeover, deadline, disconnect), CancellationToken.None);

    private async Task RunJobAsync(
        string jobId,
        ISenderAdapter adapter,
        SenderAdapterSnapshot initial,
        ReceiverView? target,
        string? groupKey,
        bool takeover,
        DateTimeOffset? deadline,
        bool disconnect)
    {
        string senderId = adapter.SenderId;
        var semaphore = _senderLocks.GetOrAdd(senderId, _ => new SemaphoreSlim(1, 1));
        JobEntry? entry = GetJobEntry(jobId);
        if (entry is null) return;
        bool acquiredSender = false, acquiredParallel = false;
        OwnershipLease? activeLeaseChange = null;
        string? previousOwner = null;
        bool isTakeoverLease = false;
        try
        {
            await semaphore.WaitAsync(entry.Cts.Token).ConfigureAwait(false);
            acquiredSender = true;
            await _parallelJobs.WaitAsync(entry.Cts.Token).ConfigureAwait(false);
            acquiredParallel = true;
            if (JobStates.IsTerminal(GetJob(jobId)?.State ?? "")) return;

            using var timeout = CommandTimeoutToken(deadline, _commandTimeout, entry.Cts.Token);
            CancellationToken token = timeout.Token;
            TrySetJobState(jobId, JobStates.Running, null, 0.05, null);

            if (disconnect)
            {
                await adapter.InitiateDisconnectAsync(token).ConfigureAwait(false);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var snap = await CaptureAdapterSnapshotAsync(adapter, token).ConfigureAwait(false);
                    ApplyAdapterSnapshot(adapter, snap);
                    if (!snap.Sender.Online) throw new WebHubException(409, "sender_offline", "断开过程中发送端离线。", true);
                    if (snap.Sender.ConnectionState is "Idle" or "Disconnected")
                    {
                        ReleaseOwnedLeases(senderId);
                        TrySetJobState(jobId, JobStates.Succeeded, null, 1, null);
                        return;
                    }
                    if (snap.Sender.ConnectionState == "Error")
                        throw new WebHubException(502, "engine_failed", snap.Sender.LastError ?? "断开时引擎报告错误。");
                    await Task.Delay(_pollInterval, token).ConfigureAwait(false);
                }
            }

            if (target is null || groupKey is null) throw new WebHubException(500, "internal_error", "任务缺少目标接收端。");
            var targetGroup = GetGroupMembers(adapter.SenderId, target, groupKey);

            if (takeover)
            {
                previousOwner = Ownership.GetCurrentLease(groupKey)?.OwnerSenderId;
                isTakeoverLease = true;
                activeLeaseChange = Ownership.BeginTakeover(groupKey, targetGroup, senderId);
                ApplyLeaseToGroup(activeLeaseChange);
                PublishEvent("ownership.takeover", new { lease = activeLeaseChange, jobId }, CurrentGlobalRevision(), null);
                Auth.Audit.Write(entry.OwnerDeviceId, WebHubRoles.Admin, "ownership.takeover", groupKey, jobId, "started");
            }
            else
            {
                var freshBefore = await CaptureAdapterSnapshotAsync(adapter, token).ConfigureAwait(false);
                ApplyAdapterSnapshot(adapter, freshBefore);
                if (!freshBefore.Sender.Online) throw new WebHubException(409, "sender_offline", "发送端在执行连接前离线。", true);
                var freshTarget = FindTargetReceiver(freshBefore, target.ReceiverKey);
                CheckConnectNotOccupied(senderId, freshTarget, groupKey);
                previousOwner = Ownership.GetCurrentLease(groupKey)?.OwnerSenderId;
                isTakeoverLease = false;
                activeLeaseChange = Ownership.ClaimForConnect(groupKey, targetGroup, senderId);
                ApplyLeaseToGroup(activeLeaseChange);
            }

            await adapter.InitiateConnectAsync(target.ReceiverKey, token).ConfigureAwait(false);
            var startedAt = DateTimeOffset.UtcNow;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var snap = await CaptureAdapterSnapshotAsync(adapter, token).ConfigureAwait(false);
                ApplyAdapterSnapshot(adapter, snap);
                if (!snap.Sender.Online) throw new WebHubException(409, "sender_offline", "连接过程中发送端离线。", true);
                if (snap.Sender.ConnectionState == "Error" || !string.IsNullOrWhiteSpace(snap.Sender.LastError) && snap.Sender.ConnectionState != "Connecting")
                    throw new WebHubException(502, "engine_failed", string.IsNullOrWhiteSpace(snap.Sender.LastError) ? "音频引擎报告错误。" : snap.Sender.LastError);
                if (IsTargetStreaming(snap.Sender, target.ReceiverKey, targetGroup, groupKey))
                {
                    Ownership.RenewForSender(senderId, new[] { (groupKey, targetGroup) });
                    ReleaseOwnedLeases(senderId, keepGroup: groupKey);
                    activeLeaseChange = null;
                    TrySetJobState(jobId, JobStates.Succeeded, null, 1, null);
                    if (takeover)
                        Auth.Audit.Write(entry.OwnerDeviceId, WebHubRoles.Admin, "ownership.takeover", groupKey, jobId, "succeeded");
                    return;
                }
                double elapsedRatio = Math.Min(0.85, (DateTimeOffset.UtcNow - startedAt).TotalSeconds / Math.Max(5, _commandTimeout.TotalSeconds));
                UpdateJobProgress(jobId, Math.Max(0.1, elapsedRatio));
                await Task.Delay(_pollInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            var current = GetJob(jobId);
            if (current is not null && !JobStates.IsTerminal(current.State))
            {
                bool cancelledByCaller = entry.Cts.IsCancellationRequested && entry.Cts.Token.IsCancellationRequested;
                TrySetJobState(jobId, cancelledByCaller ? JobStates.Cancelled : JobStates.Failed, null,
                    null, cancelledByCaller ? null : new HubError("command_timeout", "操作超时未获发送端确认，任务已进入失败终态，请刷新确认实际状态。", true));
            }
            // 无论任务是被调用方取消、被取代还是因发送端离线被标记终态，只要连接尚未确认成功，
            // 都要回滚本任务写入的租约，避免离线发送端继续占住音箱直到租约自然过期。
            if (activeLeaseChange is not null)
                RollbackLeaseChange(groupKey!, activeLeaseChange, previousOwner, isTakeoverLease);
        }
        catch (WebHubException ex)
        {
            TrySetJobState(jobId, JobStates.Failed, null, null, ex.ToHubError());
            if (activeLeaseChange is not null)
                RollbackLeaseChange(groupKey!, activeLeaseChange, previousOwner, isTakeoverLease);
        }
        catch (Exception ex)
        {
            TrySetJobState(jobId, JobStates.Failed, null, null, new HubError("engine_failed", "发送端执行失败：" + SafeErrorMessage(ex), true));
            if (activeLeaseChange is not null)
                RollbackLeaseChange(groupKey!, activeLeaseChange, previousOwner, isTakeoverLease);
        }
        finally
        {
            if (acquiredParallel) _parallelJobs.Release();
            if (acquiredSender) semaphore.Release();
        }
    }

    private void RollbackLeaseChange(string groupKey, OwnershipLease lease, string? previousOwner, bool takeover)
    {
        if (takeover) Ownership.RollbackFailedTakeover(lease, previousOwner);
        else Ownership.ClearOwnerIfMatches(groupKey, lease.OwnerSenderId ?? "");
        var restored = Ownership.GetCurrentLease(groupKey);
        if (restored is not null) ApplyLeaseToGroup(restored);
    }

    private JobView CreateJobLocked(CommandEnvelope env, HubCaller caller, string? senderId, string? target)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_jobSync)
        {
            PruneJobsLocked();
            var view = new JobView("job-" + Guid.NewGuid().ToString("N")[..16], env.RequestId, env.Action, JobStates.Queued, null, null, now, now, senderId, target);
            _jobs[view.JobId] = new JobEntry
            {
                View = view,
                OwnerDeviceId = caller.DeviceId,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token)
            };
            return view;
        }
    }

    private void SupersedeQueuedConnectJobs(string senderId, string newJobId)
    {
        string[] oldIds;
        lock (_jobSync)
        {
            oldIds = _jobs.Values
                .Where(e => e.View.JobId != newJobId && e.View.SenderId == senderId && e.View.State == JobStates.Queued &&
                            e.View.Action is "sender.connect" or "receiver.takeover")
                .Select(e => e.View.JobId)
                .ToArray();
        }
        foreach (var id in oldIds)
        {
            if (TrySetJobState(id, JobStates.Superseded, null, null, null, newJobId))
            {
                var entry = GetJobEntry(id);
                try { entry?.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private bool TrySetJobState(string jobId, string state, string? supersededBy, double? progress, HubError? error, string? supersededByJob = null)
    {
        JobView updated;
        bool terminal;
        lock (_jobSync)
        {
            if (!_jobs.TryGetValue(jobId, out var entry) || JobStates.IsTerminal(entry.View.State)) return false;
            terminal = JobStates.IsTerminal(state);
            string? effectiveSupersededBy = supersededBy ?? supersededByJob ?? entry.View.SupersededBy;
            updated = entry.View with
            {
                State = state,
                Progress = state == JobStates.Succeeded ? 1 : progress ?? entry.View.Progress,
                Error = error ?? entry.View.Error,
                UpdatedAt = DateTimeOffset.UtcNow,
                SupersededBy = effectiveSupersededBy
            };
            entry.View = updated;
        }
        PublishEvent(terminal ? "job.terminal" : "job.state", new { job = updated }, CurrentGlobalRevision(), null, isTelemetry: false);
        if (terminal)
            Auth.Audit.Write("hub", "system", updated.Action, updated.Target ?? updated.SenderId ?? "", updated.RequestId, state.ToLowerInvariant(), updated.Error?.Code);
        return true;
    }

    private void UpdateJobProgress(string jobId, double progress)
    {
        JobView updated;
        lock (_jobSync)
        {
            if (!_jobs.TryGetValue(jobId, out var entry) || JobStates.IsTerminal(entry.View.State)) return;
            if (entry.View.Progress is { } old && Math.Abs(old - progress) < 0.03) return;
            updated = entry.View with { Progress = Math.Clamp(progress, 0, 0.99), UpdatedAt = DateTimeOffset.UtcNow };
            entry.View = updated;
        }
        PublishEvent("job.progress", new { jobId, progress = updated.Progress }, CurrentGlobalRevision(), null, isTelemetry: true);
    }

    private void FailJobsForSender(string senderId, string code, string message)
    {
        string[] active;
        lock (_jobSync)
        {
            active = _jobs.Values
                .Where(e => e.View.SenderId == senderId && !JobStates.IsTerminal(e.View.State))
                .Select(e => e.View.JobId)
                .ToArray();
        }
        foreach (var jobId in active)
        {
            if (TrySetJobState(jobId, JobStates.Failed, null, null, new HubError(code, message, true)))
            {
                var entry = GetJobEntry(jobId);
                try { entry?.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private JobEntry? GetJobEntry(string jobId)
    {
        lock (_jobSync) return _jobs.GetValueOrDefault(jobId);
    }

    private void PruneJobsLocked()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        foreach (var pair in _jobs.ToArray())
        {
            if (JobStates.IsTerminal(pair.Value.View.State) && pair.Value.View.UpdatedAt < cutoff)
            {
                pair.Value.Cts.Dispose();
                _jobs.Remove(pair.Key);
            }
        }
        while (_jobs.Count >= _jobCapacity)
        {
            var oldestTerminal = _jobs.Values.Where(e => JobStates.IsTerminal(e.View.State)).OrderBy(e => e.View.UpdatedAt).FirstOrDefault();
            if (oldestTerminal is null) break;
            oldestTerminal.Cts.Dispose();
            _jobs.Remove(oldestTerminal.View.JobId);
        }
    }

    private void PruneIdempotencyLocked(DateTimeOffset now)
    {
        foreach (var pair in _idempotency.ToArray())
        {
            if (now - pair.Value.CreatedAt > _idempotencyTtl && pair.Value.Response is not null)
                _idempotency.Remove(pair.Key);
        }
        while (_idempotency.Count >= _idempotencyCapacity)
        {
            var oldestDone = _idempotency.Values.Where(e => e.Response is not null).OrderBy(e => e.CreatedAt).FirstOrDefault();
            if (oldestDone is null) break;
            _idempotency.Remove(oldestDone.Key);
        }
    }

    private async Task<SenderAdapterSnapshot> CaptureAdapterSnapshotAsync(ISenderAdapter adapter, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        linked.CancelAfter(_adapterSnapshotTimeout);
        try
        {
            var snap = await adapter.SnapshotAsync(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
            return snap with { Sender = snap.Sender with { Revision = 0 } };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"发送端 {adapter.DisplayName} 状态读取超时。");
        }
    }

    private async Task<SenderAdapterSnapshot> RefreshSenderAsync(string senderId, CancellationToken ct = default)
    {
        if (!_adapters.TryGetValue(senderId, out var adapter))
            throw new WebHubException(404, "sender_not_found", "未找到发送端。");
        try
        {
            var snap = await CaptureAdapterSnapshotAsync(adapter, ct).ConfigureAwait(false);
            ApplyAdapterSnapshot(adapter, snap);
            if (!snap.Sender.Online)
            {
                FailJobsForSender(senderId, "sender_offline", "发送端离线，相关任务已终止。");
            }
            return GetAdapterSnapshot(senderId) ?? snap;
        }
        catch (WebHubException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            MarkAdapterOffline(adapter, SafeErrorMessage(ex));
            throw new WebHubException(409, "sender_offline", "无法读取发送端状态（可能已离线）：" + SafeErrorMessage(ex), true);
        }
    }

    private SenderAdapterSnapshot? GetAdapterSnapshot(string senderId)
    {
        lock (_stateSync) return _adapterSnapshots.GetValueOrDefault(senderId);
    }

    private void ApplyAdapterSnapshot(ISenderAdapter adapter, SenderAdapterSnapshot snap)
    {
        string senderId = adapter.SenderId;
        var changedSenders = new List<SenderView>();
        var changedReceivers = new List<ReceiverView>();
        var changedMixers = new List<MixerView>();
        long revision;

        lock (_stateSync)
        {
            _senders.TryGetValue(senderId, out var prevSender);
            if (!_adapters.TryGetValue(senderId, out var registered) || !ReferenceEquals(adapter, registered)) return;
            var receiverKeys = snap.Receivers.Select(r => r.ReceiverKey).Distinct(StringComparer.Ordinal)
                .OrderBy(key => key, StringComparer.Ordinal).ToArray();
            var sender = snap.Sender with
            {
                Platform = adapter.Platform,
                SenderId = senderId,
                DeviceId = adapter.DeviceId,
                ReceiverKeys = receiverKeys
            };
            long senderRev = prevSender is null ? 1 : SameSender(prevSender, sender) ? prevSender.Revision : prevSender.Revision + 1;
            sender = sender with { Revision = senderRev };
            _senders[senderId] = sender;

            string? groupOfCurrent = snap.Receivers.FirstOrDefault(r => r.ReceiverKey == sender.CurrentReceiver) is { } curR
                ? WebHubOwnershipManager.GroupKeyOf(curR) : null;

            var receiverGroupsToRenew = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 发送端已明确离线/空闲/断开/错误时，释放它仍持有的中枢租约，避免断开后依然显示占用。
            bool senderDisconnected = !sender.Online || sender.ConnectionState is "Idle" or "Disconnected" or "Error";
            var stampedReceivers = new List<ReceiverView>(snap.Receivers.Length);
            foreach (var raw in snap.Receivers)
            {
                string groupKey = WebHubOwnershipManager.GroupKeyOf(raw);
                var members = snap.Receivers.Where(r => WebHubOwnershipManager.GroupKeyOf(r).Equals(groupKey, StringComparison.OrdinalIgnoreCase)).Select(r => r.ReceiverKey).ToArray();
                OwnershipLease? lease;
                bool activeHere = sender.Online && sender.ConnectionState is "Streaming" or "Connected" &&
                    (sender.CurrentReceiver == raw.ReceiverKey || raw.ReceiverKey == groupOfCurrent || groupKey == groupOfCurrent);
                if (activeHere) lease = Ownership.ObserveConfirmed(groupKey, members, senderId);
                else if (senderDisconnected) lease = Ownership.ClearOwnerIfMatches(groupKey, senderId);
                else lease = Ownership.GetCurrentLease(groupKey);
                if (sender.Online && sender.ConnectionState is "Streaming" or "Connected" && lease?.OwnerSenderId == senderId)
                    receiverGroupsToRenew.Add(groupKey);

                string? owner = lease?.OwnerSenderId ?? (senderDisconnected ? null : raw.OwnerSenderId);
                var candidate = raw with
                {
                    Revision = 0,
                    Occupied = raw.Occupied || owner is not null,
                    OwnerSenderId = owner,
                    LeaseId = lease?.LeaseId ?? raw.LeaseId,
                    FencingToken = lease?.FencingToken ?? raw.FencingToken,
                    ExpiresAt = lease?.ExpiresAt ?? raw.ExpiresAt,
                    TakeoverPolicy = lease?.TakeoverPolicy ?? raw.TakeoverPolicy
                };
                _receivers.TryGetValue(raw.ReceiverKey, out var prevR);
                long rev = prevR is null ? 1 : SameReceiver(prevR, candidate) ? prevR.Revision : prevR.Revision + 1;
                var stamped = candidate with { Revision = rev };
                _receivers[raw.ReceiverKey] = stamped;
                _receiverGroups[raw.ReceiverKey] = groupKey;
                stampedReceivers.Add(stamped);
                if (prevR is null || rev != prevR.Revision) changedReceivers.Add(stamped);
            }

            if (receiverGroupsToRenew.Count > 0)
                Ownership.RenewForSender(senderId, receiverGroupsToRenew.Select(g => (g, GetGroupMemberKeysLocked(g))));

            MixerView? mixer = null;
            if (snap.Mixer is not null)
            {
                _mixers.TryGetValue(senderId, out var prevM);
                long mRev = prevM is null ? 1 : SameMixer(prevM, snap.Mixer) ? prevM.Revision : prevM.Revision + 1;
                mixer = snap.Mixer with { SenderId = senderId, Revision = mRev };
                _mixers[senderId] = mixer;
                if (prevM is null || mRev != prevM.Revision) changedMixers.Add(mixer);
            }
            else _mixers.Remove(senderId);

            var stored = new SenderAdapterSnapshot(sender, stampedReceivers.ToArray(), mixer);
            _adapterSnapshots[senderId] = stored;
            if (prevSender is null || senderRev != prevSender.Revision) changedSenders.Add(sender);
            revision = senderRev;
        }

        foreach (var s in changedSenders)
            PublishEvent("sender.updated", new { sender = s }, s.Revision, s.CurrentSessionId, isTelemetry: false);
        foreach (var r in changedReceivers)
            PublishEvent("receiver.updated", new { receiver = r }, r.Revision, null, isTelemetry: false);
        foreach (var m in changedMixers)
            PublishEvent("mixer.updated", new { mixer = m }, m.Revision, null, isTelemetry: false);
        _ = revision;
    }

    private void ApplyLeaseToGroup(OwnershipLease lease)
    {
        var changed = new List<ReceiverView>();
        lock (_stateSync)
        {
            foreach (var key in _receiverGroups.Where(p => p.Value.Equals(lease.GroupKey, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToArray())
            {
                if (!_receivers.TryGetValue(key, out var prev)) continue;
                var candidate = prev with
                {
                    Occupied = prev.Busy || lease.OwnerSenderId is not null,
                    OwnerSenderId = lease.OwnerSenderId,
                    LeaseId = lease.LeaseId,
                    FencingToken = lease.FencingToken,
                    ExpiresAt = lease.ExpiresAt,
                    TakeoverPolicy = lease.TakeoverPolicy
                };
                if (SameReceiver(candidate, prev)) continue;
                var next = candidate with { Revision = prev.Revision + 1 };
                _receivers[key] = next;
                changed.Add(next);
            }
        }
        foreach (var r in changed) PublishEvent("receiver.updated", new { receiver = r }, r.Revision, null);
    }

    private string[] GetGroupMemberKeysLocked(string groupKey) =>
        _receiverGroups.Where(p => p.Value.Equals(groupKey, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToArray();

    private void MarkAdapterOffline(ISenderAdapter adapter, string message)
    {
        long rev = 0;
        lock (_stateSync)
        {
            if (_senders.TryGetValue(adapter.SenderId, out var prev))
            {
                rev = prev.Revision + 1;
                var offline = prev with { Online = false, ConnectionState = "Offline", LastError = message, Revision = rev };
                _senders[adapter.SenderId] = offline;
            }
        }
        if (rev > 0)
            PublishEvent("sender.offline", new { senderId = adapter.SenderId, error = message }, rev, null);
        ReleaseOwnedLeases(adapter.SenderId);
        FailJobsForSender(adapter.SenderId, "sender_offline", "发送端离线或状态读取失败：" + message);
    }

    private static bool SameSender(SenderView a, SenderView b) =>
        (a with { Revision = 0, ReceiverKeys = null }) == (b with { Revision = 0, ReceiverKeys = null }) &&
        (a.ReceiverKeys ?? []).SequenceEqual(b.ReceiverKeys ?? [], StringComparer.Ordinal);

    private static bool SameReceiver(ReceiverView a, ReceiverView b) =>
        (a with { Revision = 0, ExpiresAt = null }) == (b with { Revision = 0, ExpiresAt = null });

    private static bool SameMixer(MixerView a, MixerView b)
    {
        if (a.SenderId != b.SenderId || a.Channels.Length != b.Channels.Length) return false;
        for (int i = 0; i < a.Channels.Length; i++)
        {
            MixerChannel x = a.Channels[i];
            MixerChannel y = b.Channels[i];
            if (!string.Equals(x.ChannelId, y.ChannelId, StringComparison.Ordinal) ||
                !string.Equals(x.DisplayName, y.DisplayName, StringComparison.Ordinal) ||
                x.Available != y.Available ||
                Math.Abs(x.Gain - y.Gain) > 1e-9 ||
                x.Muted != y.Muted ||
                !x.SupportedOperations.SequenceEqual(y.SupportedOperations, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    private static ReceiverView FindTargetReceiver(SenderAdapterSnapshot snap, string receiverKey)
    {
        var found = snap.Receivers.FirstOrDefault(r => r.ReceiverKey.Equals(receiverKey, StringComparison.OrdinalIgnoreCase));
        if (found is not null) return found;
        if (snap.Receivers.Length == 0)
            return new ReceiverView(receiverKey, receiverKey, false, null, null, 0);
        throw new WebHubException(404, "receiver_not_found", "发送端当前未发现目标音箱（可能离线、未发现或立体声成员不完整）。");
    }

    private string[] GetGroupMembers(string senderId, ReceiverView target, string groupKey)
    {
        if (GetAdapterSnapshot(senderId) is { } snap)
        {
            var keys = snap.Receivers.Where(r => WebHubOwnershipManager.GroupKeyOf(r).Equals(groupKey, StringComparison.OrdinalIgnoreCase)).Select(r => r.ReceiverKey).ToArray();
            if (keys.Length > 0) return keys.Append(target.ReceiverKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return new[] { target.ReceiverKey };
    }

    private static bool IsTargetStreaming(SenderView sender, string targetKey, string[] groupMembers, string groupKey)
    {
        if (sender.ConnectionState is not ("Streaming" or "Connected")) return false;
        if (sender.CurrentReceiver is null) return true;
        return sender.CurrentReceiver.Equals(targetKey, StringComparison.OrdinalIgnoreCase) ||
            groupMembers.Contains(sender.CurrentReceiver, StringComparer.OrdinalIgnoreCase) ||
            sender.CurrentReceiver.Equals(groupKey, StringComparison.OrdinalIgnoreCase);
    }

    private void CheckConnectNotOccupied(string senderId, ReceiverView target, string groupKey)
    {
        var lease = Ownership.GetCurrentLease(groupKey);
        string? leaseOwner = lease?.OwnerSenderId;
        string? effectiveOwner = target.OwnerSenderId ?? leaseOwner;
        if (target.Busy || effectiveOwner is { } owner && !string.Equals(owner, senderId, StringComparison.Ordinal) || target.Occupied && effectiveOwner is null)
        {
            string reason = target.Busy ? "speaker_busy" : effectiveOwner is not null ? "hub_owner" : "external_occupied";
            throw new WebHubException(409, "OccupiedConflict", $"音箱「{target.DisplayName}」当前被占用（占用者：{effectiveOwner ?? "未接入中枢的发送端或第三方"}），可刷新、重试或申请接管。", false,
                new { ownerSenderId = effectiveOwner, receiverKey = target.ReceiverKey, displayName = target.DisplayName, groupKey, fencingToken = lease?.FencingToken, reason });
        }
    }

    private void ValidateEnvelope(CommandEnvelope env, HubCaller caller)
    {
        if (env.ProtocolVersion != WebHubProtocol.ProtocolVersion)
            throw new WebHubException(400, "unsupported_protocol_version", $"不支持的网页中枢协议版本：{env.ProtocolVersion}（当前支持 {WebHubProtocol.ProtocolVersion}）。");
        if (string.IsNullOrWhiteSpace(env.RequestId) || env.RequestId.Length > 128)
            throw new WebHubException(400, "invalid_request_id", "requestId 必须为非空字符串且不超过 128 字符。");
        if (string.IsNullOrWhiteSpace(env.ClientId) || env.ClientId.Length > 128)
            throw new WebHubException(400, "invalid_payload", "clientId 必须为非空字符串且不超过 128 字符。");
        if (string.IsNullOrWhiteSpace(env.DeviceId) || env.DeviceId.Length > 128)
            throw new WebHubException(400, "invalid_payload", "deviceId 必须为非空字符串且不超过 128 字符。");
        if (!string.Equals(env.DeviceId, caller.DeviceId, StringComparison.Ordinal))
            throw new WebHubException(403, "forbidden", "命令中的 deviceId 与当前认证设备不一致。");
        if (env.Payload.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            throw new WebHubException(400, "invalid_payload", "payload 必须为 JSON 对象。");
        if (!WebHubProtocol.Actions.Contains(env.Action, StringComparer.Ordinal))
            throw new WebHubException(400, "unknown_action", $"未知或不支持的 action：{env.Action}");
        if (env.ExpectedRevision is < 0)
            throw new WebHubException(400, "invalid_payload", "expectedRevision 不能为负数。");
        if (env.Deadline is { } deadline && deadline <= DateTimeOffset.UtcNow)
            throw new WebHubException(400, "deadline_expired", "命令 deadline 已经过期，请重新发起。");
    }

    private void AuthorizeAction(HubCaller caller, string action, string requestId, string target)
    {
        // 权限划分已取消：所有已认证设备统一为管理员，可执行全部 action（含强制接管）。
    }

    private static void RequireCapability(bool supported, string label)
    {
        if (!supported) throw new WebHubException(400, "capability_unsupported", $"该发送端不支持{label}能力。");
    }

    private static void CheckRevision(long? expected, long actual)
    {
        if (expected is { } exp && exp != actual) throw RevisionConflict(exp, actual);
    }

    private static WebHubException RevisionConflict(long expected, long actual) =>
        new(409, "revision_conflict", $"状态版本冲突（期望 {expected}，当前 {actual}），请刷新后重试。", false,
            new { expectedRevision = expected, currentRevision = actual });

    private HubCommandResponse ErrorResponse(WebHubException ex, HubCaller caller)
    {
        long currentRev = CurrentGlobalRevision();
        return new HubCommandResponse(ex.StatusCode, WebHubJson.ToElement(new
        {
            error = new { code = ex.Code, message = ex.Message, retryable = ex.Retryable, details = ex.Details },
            code = ex.Code,
            message = ex.Message,
            currentRevision = currentRev,
            snapshot = ex.StatusCode == 409 ? BuildSnapshot(caller) : null
        }));
    }

    public object BuildHttpErrorBody(WebHubException ex, HubCaller? caller) => new
    {
        error = new { code = ex.Code, message = ex.Message, retryable = ex.Retryable, details = ex.Details },
        code = ex.Code,
        message = ex.Message,
        currentRevision = CurrentGlobalRevision(),
        snapshot = ex.StatusCode == 409 && caller is not null ? BuildSnapshot(caller) : null
    };

    private long CurrentGlobalRevision()
    {
        lock (_stateSync) return _senders.Values.Sum(s => s.Revision);
    }

    private CancellationTokenSource CommandTimeoutToken(DateTimeOffset? deadline, TimeSpan defaultTimeout, CancellationToken extra = default)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, extra);
        TimeSpan remaining = deadline is { } d ? d - DateTimeOffset.UtcNow : defaultTimeout;
        if (remaining > defaultTimeout) remaining = defaultTimeout;
        if (remaining <= TimeSpan.Zero) remaining = TimeSpan.FromMilliseconds(50);
        cts.CancelAfter(remaining);
        return cts;
    }

    private async Task<T> RunSenderSerialAsync<T>(string senderId, Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        var semaphore = _senderLocks.GetOrAdd(senderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(ct).ConfigureAwait(false);
        try { return await operation(ct).ConfigureAwait(false); }
        finally { semaphore.Release(); }
    }

    private void PublishEvent<T>(string type, T data, long revision, string? sessionId, bool isTelemetry = false)
    {
        JsonElement payload = WebHubJson.ToElement(data);
        WebHubEvent item;
        lock (_subscriptionSync)
        {
            item = Events.Publish(type, payload, revision, sessionId, isTelemetry);
            foreach (var sub in _subscriptions.Values) sub.Enqueue(item);
        }
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? string.IsNullOrWhiteSpace(el.GetString()) ? null : el.GetString() : null;

    private static int? ReadInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v : null;

    private static double? ReadDouble(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)
            ? v : null;

    private static bool? ReadBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean() : null;

    private static long? ReadLong(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)
            ? v : null;

    private static string Fingerprint(CommandEnvelope env)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("action", env.Action);
            writer.WriteString("senderId", env.SenderId);
            writer.WriteString("receiverKey", env.ReceiverKey);
            if (env.ExpectedRevision is { } rev) writer.WriteNumber("expectedRevision", rev); else writer.WriteNull("expectedRevision");
            if (env.FencingToken is { } token) writer.WriteNumber("fencingToken", token); else writer.WriteNull("fencingToken");
            writer.WritePropertyName("payload");
            WriteCanonical(writer, env.Payload);
            writer.WriteEndObject();
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                // 无负载命令（如 sender.disconnect）统一按空对象参与指纹计算。
                writer.WriteStartObject();
                writer.WriteEndObject();
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in el.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonical(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in el.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number when el.TryGetInt64(out long l):
                writer.WriteNumberValue(l);
                break;
            case JsonValueKind.Number when el.TryGetDouble(out double d) && double.IsFinite(d):
                writer.WriteNumberValue(d);
                break;
            default:
                el.WriteTo(writer);
                break;
        }
    }

    private static string SafeErrorMessage(Exception ex)
    {
        string text = ex.Message;
        if (text.Length > 200) text = text[..200];
        return new string(text.Where(c => !char.IsControl(c)).ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        string[] activeJobs;
        lock (_jobSync)
            activeJobs = _jobs.Values.Where(e => !JobStates.IsTerminal(e.View.State)).Select(e => e.View.JobId).ToArray();
        foreach (var id in activeJobs) TrySetJobState(id, JobStates.Cancelled, null, null, null);
        foreach (var sub in _subscriptions.Values) sub.Dispose();
        _subscriptions.Clear();
        foreach (var adapter in _adapters.Values)
        {
            try { await adapter.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
