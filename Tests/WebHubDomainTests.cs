using System.Diagnostics;
using System.Text.Json;
using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

internal sealed class FakeSenderAdapter : ISenderAdapter
{
    private readonly object _sync = new();

    public FakeSenderAdapter(string senderId = "windows-local", string platform = "windows", string deviceId = "win-device", string displayName = "Windows 测试发送端")
    {
        SenderId = senderId;
        Platform = platform;
        DeviceId = deviceId;
        DisplayName = displayName;
    }

    public string SenderId { get; }
    public string Platform { get; }
    public string DeviceId { get; }
    public string DisplayName { get; }

    public bool Online = true;
    public string ConnectionState = "Idle";
    public string? CurrentReceiver;
    public string? LastError;
    public int? Volume = 50;
    public bool MixerEnabled = false;
    public MixerChannel[] Channels = [];
    public ReceiverView[] Receivers = [new ReceiverView("r1", "客厅", false, null, null, 0)];
    public bool CapabilityMixer = true;
    public bool CapabilityTakeover = true;

    public int ConnectCalls;
    public int DisconnectCalls;
    public int VolumeCalls;
    public int MixerGainCalls;
    public int MixerMutedCalls;
    public int VolumeDelayMs;
    public string? EngineErrorOnConnect;
    public Func<string, CancellationToken, Task>? ConnectHook;

    public async Task<SenderAdapterSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        SenderView sender;
        ReceiverView[] receivers;
        MixerView? mixer;
        lock (_sync)
        {
            sender = new SenderView(
                SenderId, DeviceId, Platform, DisplayName, Online,
                Online ? ConnectionState : "Offline",
                CurrentReceiver,
                CurrentReceiver is null ? null : "session-" + CurrentReceiver,
                new HubCapabilities(Online, Online, Online, Online && MixerEnabled, Online && CapabilityTakeover, Online),
                0,
                LastError,
                Volume,
                CurrentReceiver,
                null);
            receivers = Receivers.Select(r =>
            {
                bool active = Online && CurrentReceiver == r.ReceiverKey && ConnectionState is "Streaming" or "Connected";
                return r with { Revision = 0, Occupied = r.Occupied || r.Busy, OwnerSenderId = active ? SenderId : r.OwnerSenderId };
            }).ToArray();
            mixer = MixerEnabled ? new MixerView(SenderId, Channels.Select(c => c with { }).ToArray(), 0) : null;
        }
        await Task.Yield();
        return new SenderAdapterSnapshot(sender, receivers, mixer);
    }

    public async Task InitiateConnectAsync(string receiverKey, CancellationToken ct = default)
    {
        Func<string, CancellationToken, Task>? hook;
        lock (_sync)
        {
            ConnectCalls++;
            CurrentReceiver = receiverKey;
            ConnectionState = "Connecting";
            LastError = null;
            if (EngineErrorOnConnect is { Length: > 0 } err)
            {
                ConnectionState = "Error";
                LastError = err;
            }
            hook = ConnectHook;
        }
        if (hook is not null) await hook(receiverKey, ct).ConfigureAwait(false);
        lock (_sync)
        {
            if (ConnectionState == "Connecting") ConnectionState = "Streaming";
        }
    }

    public Task InitiateDisconnectAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            DisconnectCalls++;
            ConnectionState = "Idle";
            CurrentReceiver = null;
        }
        return Task.CompletedTask;
    }

    public async Task SetVolumeAsync(int volume, CancellationToken ct = default)
    {
        lock (_sync) VolumeCalls++;
        if (VolumeDelayMs > 0) await Task.Delay(VolumeDelayMs, ct).ConfigureAwait(false);
        lock (_sync) Volume = volume;
    }

    public Task SetMixerGainAsync(string channelId, double gain, CancellationToken ct = default)
    {
        lock (_sync)
        {
            MixerGainCalls++;
            Channels = Channels.Select(c => c.ChannelId == channelId ? c with { Gain = Math.Round(gain) } : c).ToArray();
        }
        return Task.CompletedTask;
    }

    public Task SetMixerMutedAsync(string channelId, bool muted, CancellationToken ct = default)
    {
        lock (_sync)
        {
            MixerMutedCalls++;
            Channels = Channels.Select(c => c.ChannelId == channelId ? c with { Muted = muted } : c).ToArray();
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeAndroidTransport : IAndroidLanTransport
{
    public LanRemoteState? State;
    public Func<string, LanRemoteState?>? PostResult;
    public readonly List<(string Path, JsonElement Body)> Posts = new();

    public Task<LanRemoteState?> RefreshAsync(CancellationToken ct = default) => Task.FromResult(State);

    public Task<LanRemoteState?> PostAsync(string path, object? body, CancellationToken ct = default)
    {
        lock (Posts)
            Posts.Add((path, body is null ? default : WebHubJson.ToElement(body)));
        if (PostResult is not null)
        {
            var next = PostResult(path);
            if (next is not null) State = next;
        }
        return Task.FromResult(State);
    }
}

internal sealed class FakeWindowsBridge : IWindowsSenderBridge
{
    public bool Online = true;
    public string ConnectionState = "Streaming";
    public string? CurrentReceiverId = "r1";
    public string? CurrentReceiverName = "客厅";
    public string? SessionId = "session-r1";
    public int? Volume = 50;
    public string? LastError = null;
    public bool LiveLatencySupported = true;
    public bool MixerAvailable = true;
    public List<WindowsBridgeReceiver> Receivers = [new WindowsBridgeReceiver("r1", "客厅", false, true, false, null)];
    public List<WindowsBridgeAppChannel> Channels =
    [
        new WindowsBridgeAppChannel("ch1", "音乐", true, 40, false),
        new WindowsBridgeAppChannel("ch2", "浏览器", false, 30, false)
    ];

    public int ApplyDelayReads;
    public bool NeverConfirm;
    public int ConnectCalls;
    public bool? LastForce;
    public string? LastConnectReceiver;
    public int DisconnectCalls;
    public int SetVolumeCalls;
    public int ChannelVolumeCalls;

    private (string ChannelId, int Volume)? _pending;
    private int _readsUntilApply;

    public Task<WindowsBridgeState> ReadAsync(CancellationToken ct = default)
    {
        if (_pending is { } pending)
        {
            if (NeverConfirm) return Task.FromResult(BuildState());
            if (_readsUntilApply <= 0)
            {
                Channels = Channels.Select(c => c.ChannelId == pending.ChannelId ? c with { Volume = pending.Volume } : c).ToList();
                _pending = null;
            }
            else _readsUntilApply--;
        }
        return Task.FromResult(BuildState());
    }

    public WindowsBridgeState BuildState() => new(
        "win-device", "Windows 测试发送端", Online,
        Online ? ConnectionState : "Offline",
        CurrentReceiverId, CurrentReceiverName, SessionId, Volume, LastError,
        LiveLatencySupported, MixerAvailable, Receivers.ToArray(), Channels.Select(c => c with { }).ToArray());

    public Task<WindowsBridgeActionResult> ConnectAsync(string receiverId, bool forceTakeover, CancellationToken ct = default)
    {
        ConnectCalls++;
        LastForce = forceTakeover;
        LastConnectReceiver = receiverId;
        CurrentReceiverId = receiverId;
        ConnectionState = "Streaming";
        return Task.FromResult(WindowsBridgeActionResult.Success());
    }

    public Task<WindowsBridgeActionResult> DisconnectAsync(CancellationToken ct = default)
    {
        DisconnectCalls++;
        ConnectionState = "Idle";
        CurrentReceiverId = null;
        return Task.FromResult(WindowsBridgeActionResult.Success());
    }

    public Task<WindowsBridgeActionResult> SetVolumeAsync(int volume, CancellationToken ct = default)
    {
        SetVolumeCalls++;
        Volume = volume;
        return Task.FromResult(WindowsBridgeActionResult.Success());
    }

    public Task<WindowsBridgeActionResult> SetChannelVolumeAsync(string channelId, int volume, CancellationToken ct = default)
    {
        ChannelVolumeCalls++;
        if (ApplyDelayReads <= 0 && !NeverConfirm)
        {
            Channels = Channels.Select(c => c.ChannelId == channelId ? c with { Volume = volume } : c).ToList();
        }
        else
        {
            _pending = (channelId, volume);
            _readsUntilApply = ApplyDelayReads;
        }
        return Task.FromResult(WindowsBridgeActionResult.Success());
    }
}

public sealed class WebHubDomainTests
{
    private static HubCaller Admin(string id = "dev-admin") => new(id, WebHubRoles.Admin, "管理员");

    private static CommandEnvelope Env(
        string action,
        string requestId,
        object? payload = null,
        long? expectedRevision = null,
        string? senderId = null,
        string? receiverKey = null,
        long? fencingToken = null,
        string deviceId = "dev-admin",
        int protocolVersion = 1)
    {
        JsonElement element = payload is null ? default : WebHubJson.ToElement(payload);
        return new CommandEnvelope(protocolVersion, requestId, "client-test", deviceId, expectedRevision, action, element,
            null, senderId, receiverKey, fencingToken);
    }

    private static async Task<JobView> WaitJobAsync(CommandDispatcher dispatcher, string jobId, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(6));
        while (DateTime.UtcNow < deadline)
        {
            var job = dispatcher.GetJob(jobId);
            if (job is not null && JobStates.IsTerminal(job.State)) return job;
            await Task.Delay(10);
        }
        throw new TimeoutException($"任务 {jobId} 未在期限内进入终态（当前：{dispatcher.GetJob(jobId)?.State}）。");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(4));
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.True(condition(), "等待条件超时。");
    }

    private static string ErrorCode(HubCommandResponse response) =>
        response.Body.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
            ? code.GetString() ?? ""
            : "";

    private static LanSavedPeer AndroidPeer() => new("phone-1", "Pixel 测试机", "android", "192.168.1.20", 47892, "peer-token");

    private static LanRemoteState AndroidState(bool canConnect = true, bool streaming = false, bool liveLatency = true) => new(
        "phone-1", "Pixel 测试机", "android", streaming, streaming ? "streaming" : "idle",
        streaming ? "spk1" : null, streaming ? "客厅" : null, 42, 180,
        [new LanRemoteDevice("spk1", "客厅"), new LanRemoteDevice("spk2", "卧室", IsStereo: true)],
        CanConnect: canConnect, LiveLatency: liveLatency, Streaming: streaming, SessionActive: streaming);

    // ---------- 幂等 ----------

    [Fact]
    public async Task IdempotentRetriesExecuteOnceAndRejectDifferentPayload()
    {
        var adapter = new FakeSenderAdapter();
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();
        var env = Env("sender.set_volume", "req-1", new { value = 60 }, senderId: adapter.SenderId);

        var first = await dispatcher.ExecuteAsync(env, caller);
        Assert.Equal(200, first.StatusCode);
        var retry = await dispatcher.ExecuteAsync(env, caller);
        Assert.Equal(200, retry.StatusCode);
        Assert.Equal(first.Body.GetRawText(), retry.Body.GetRawText());
        Assert.Equal(1, adapter.VolumeCalls);
        Assert.Equal(60, adapter.Volume);

        var conflict = await Assert.ThrowsAsync<WebHubException>(() =>
            dispatcher.ExecuteAsync(Env("sender.set_volume", "req-1", new { value = 70 }, senderId: adapter.SenderId), caller));
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal("request_id_payload_mismatch", conflict.Code);
        Assert.Equal(1, adapter.VolumeCalls);
        Assert.Equal(60, adapter.Volume);
    }

    [Fact]
    public async Task ConcurrentRetriesWithSameRequestIdProduceSingleSideEffect()
    {
        var adapter = new FakeSenderAdapter { VolumeDelayMs = 80 };
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();
        var env = Env("sender.set_volume", "req-concurrent", new { value = 33 }, senderId: adapter.SenderId);

        var responses = await Task.WhenAll(dispatcher.ExecuteAsync(env, caller), dispatcher.ExecuteAsync(env, caller), dispatcher.ExecuteAsync(env, caller));
        Assert.All(responses, r => Assert.Equal(200, r.StatusCode));
        Assert.Equal(responses[0].Body.GetRawText(), responses[1].Body.GetRawText());
        Assert.Equal(responses[0].Body.GetRawText(), responses[2].Body.GetRawText());
        Assert.Equal(1, adapter.VolumeCalls);
        Assert.Equal(33, adapter.Volume);
    }

    [Fact]
    public async Task IdempotencyCacheHonoursTtlAndCapacity()
    {
        var now = DateTimeOffset.UtcNow;
        var adapter = new FakeSenderAdapter();
        await using (var ttlDispatcher = new CommandDispatcher([adapter], idempotencyTtl: TimeSpan.FromSeconds(2), clock: () => now))
        {
            var caller = Admin();
            var first = await ttlDispatcher.ExecuteAsync(Env("sender.set_volume", "req-ttl", new { value = 10 }, senderId: adapter.SenderId), caller);
            Assert.Equal(200, first.StatusCode);
            now = now.AddSeconds(5);
            var afterExpiry = await ttlDispatcher.ExecuteAsync(Env("sender.set_volume", "req-ttl", new { value = 20 }, senderId: adapter.SenderId), caller);
            Assert.Equal(200, afterExpiry.StatusCode);
            Assert.Equal(2, adapter.VolumeCalls);
            Assert.Equal(20, adapter.Volume);
        }

        var capacityAdapter = new FakeSenderAdapter();
        await using var capacityDispatcher = new CommandDispatcher([capacityAdapter], idempotencyCapacity: 16);
        var admin = Admin();
        for (int i = 0; i < 17; i++)
        {
            var response = await capacityDispatcher.ExecuteAsync(
                Env("sender.set_volume", "cap-" + i, new { value = i }, senderId: capacityAdapter.SenderId), admin);
            Assert.Equal(200, response.StatusCode);
        }
        Assert.Equal(17, capacityAdapter.VolumeCalls);
        // 最早的条目已被容量淘汰：同一个 requestId 配不同 payload 应当作为新命令执行，而不是报 payload mismatch。
        var reused = await capacityDispatcher.ExecuteAsync(
            Env("sender.set_volume", "cap-0", new { value = 99 }, senderId: capacityAdapter.SenderId), admin);
        Assert.Equal(200, reused.StatusCode);
        Assert.Equal(18, capacityAdapter.VolumeCalls);
        Assert.Equal(99, capacityAdapter.Volume);
    }

    // ---------- expectedRevision ----------

    [Fact]
    public async Task ExpectedRevisionConflictReturns409WithSnapshotAndNoSideEffect()
    {
        var adapter = new FakeSenderAdapter();
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();

        var volumeConflict = await dispatcher.ExecuteAsync(
            Env("sender.set_volume", "rev-1", new { value = 70 }, expectedRevision: 999, senderId: adapter.SenderId), caller);
        Assert.Equal(409, volumeConflict.StatusCode);
        Assert.Equal("revision_conflict", ErrorCode(volumeConflict));
        Assert.Equal(JsonValueKind.Object, volumeConflict.Body.GetProperty("snapshot").ValueKind);
        Assert.Equal(0, adapter.VolumeCalls);

        var connectConflict = await dispatcher.ExecuteAsync(
            Env("sender.connect", "rev-2", new { receiverKey = "r1" }, expectedRevision: 999, senderId: adapter.SenderId), caller);
        Assert.Equal(409, connectConflict.StatusCode);
        Assert.Equal("revision_conflict", ErrorCode(connectConflict));
        Assert.Equal(JsonValueKind.Object, connectConflict.Body.GetProperty("snapshot").ValueKind);
        Assert.Equal(0, adapter.ConnectCalls);
    }

    // ---------- 长任务状态机 ----------

    [Fact]
    public async Task ConnectJobSucceedsAndIsQueryableByJobAndRequestId()
    {
        var adapter = new FakeSenderAdapter();
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();

        var response = await dispatcher.ExecuteAsync(Env("sender.connect", "c-ok", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(202, response.StatusCode);
        Assert.NotNull(response.JobId);
        var job = await WaitJobAsync(dispatcher, response.JobId!);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Equal(1, job.Progress);
        Assert.Null(job.Error);
        Assert.Equal(1, adapter.ConnectCalls);

        var status = dispatcher.GetRequestStatus("c-ok", caller);
        Assert.NotNull(status);
        Assert.Equal(202, status!.StatusCode);
        Assert.Equal(response.JobId, status.JobId);

        var snapshot = dispatcher.BuildSnapshot(caller);
        var receiver = Assert.Single(snapshot.Receivers, r => r.ReceiverKey == "r1");
        Assert.Equal(adapter.SenderId, receiver.OwnerSenderId);
        Assert.Equal(1, receiver.FencingToken);
    }

    [Fact]
    public async Task ConnectJobWithMissingReceiverIsRejected()
    {
        var adapter = new FakeSenderAdapter();
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();
        var response = await dispatcher.ExecuteAsync(Env("sender.connect", "c-missing", new { receiverKey = "r-unknown" }, senderId: adapter.SenderId), caller);
        Assert.Equal(404, response.StatusCode);
        Assert.Equal("receiver_not_found", ErrorCode(response));
        Assert.Equal(0, adapter.ConnectCalls);
    }

    [Fact]
    public async Task ConnectJobFailsWithEngineErrorAndRollsBackLease()
    {
        var adapter = new FakeSenderAdapter { EngineErrorOnConnect = "ALAC 编码失败" };
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();

        var response = await dispatcher.ExecuteAsync(Env("sender.connect", "c-fail", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(202, response.StatusCode);
        var job = await WaitJobAsync(dispatcher, response.JobId!);
        Assert.Equal(JobStates.Failed, job.State);
        Assert.NotNull(job.Error);
        Assert.Equal("engine_failed", job.Error!.Code);
        Assert.Contains("ALAC", job.Error.Message);

        var lease = dispatcher.Ownership.GetCurrentLease("r1");
        Assert.NotNull(lease);
        Assert.Null(lease!.OwnerSenderId);
        Assert.Equal(1, lease.FencingToken);
        Assert.Null(dispatcher.GetJob(response.JobId!)!.SupersededBy);
        // 终态不可被晚到回调覆盖
        await Task.Delay(120);
        Assert.Equal(JobStates.Failed, dispatcher.GetJob(response.JobId!)!.State);
    }

    [Fact]
    public async Task ConnectJobTimesOutIntoFailedTerminalState()
    {
        var adapter = new FakeSenderAdapter
        {
            ConnectHook = async (_, ct) => await Task.Delay(Timeout.InfiniteTimeSpan, ct)
        };
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15), commandTimeout: TimeSpan.FromMilliseconds(1100));
        var caller = Admin();
        var sw = Stopwatch.StartNew();

        var response = await dispatcher.ExecuteAsync(Env("sender.connect", "c-timeout", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(202, response.StatusCode);
        var job = await WaitJobAsync(dispatcher, response.JobId!, TimeSpan.FromSeconds(8));
        sw.Stop();
        Assert.Equal(JobStates.Failed, job.State);
        Assert.NotNull(job.Error);
        Assert.Equal("command_timeout", job.Error!.Code);
        Assert.True(job.Error.Retryable);
        Assert.True(sw.ElapsedMilliseconds >= 900, $"超时任务过早结束：{sw.ElapsedMilliseconds}ms");

        var lease = dispatcher.Ownership.GetCurrentLease("r1");
        Assert.Null(lease?.OwnerSenderId);
    }

    [Fact]
    public async Task CancelJobMovesToCancelledAndCannotBeOverwritten()
    {
        var adapter = new FakeSenderAdapter
        {
            ConnectHook = async (_, ct) => await Task.Delay(Timeout.InfiniteTimeSpan, ct)
        };
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();

        var response = await dispatcher.ExecuteAsync(Env("sender.connect", "c-cancel", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(202, response.StatusCode);
        await WaitUntilAsync(() => dispatcher.GetJob(response.JobId!)?.State == JobStates.Running);

        var cancelled = dispatcher.CancelJob(response.JobId!, caller, "cancel-req");
        Assert.Equal(200, cancelled.StatusCode);
        Assert.Equal(JobStates.Cancelled, dispatcher.GetJob(response.JobId!)!.State);
        await WaitUntilAsync(() => dispatcher.Ownership.GetCurrentLease("r1")?.OwnerSenderId is null);

        await Task.Delay(150);
        var final = dispatcher.GetJob(response.JobId!)!;
        Assert.Equal(JobStates.Cancelled, final.State);
        Assert.Null(final.Error);
    }

    [Fact]
    public async Task NewerConnectSupersedesOnlyQueuedConnectJobs()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new FakeSenderAdapter
        {
            ConnectHook = async (_, ct) => await gate.Task.WaitAsync(ct)
        };
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();

        var first = await dispatcher.ExecuteAsync(Env("sender.connect", "q-1", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        await WaitUntilAsync(() => dispatcher.GetJob(first.JobId!)?.State == JobStates.Running);

        var second = await dispatcher.ExecuteAsync(Env("sender.connect", "q-2", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(202, second.StatusCode);
        Assert.Equal(JobStates.Queued, dispatcher.GetJob(second.JobId!)!.State);

        var third = await dispatcher.ExecuteAsync(Env("sender.connect", "q-3", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(202, third.StatusCode);

        var superseded = dispatcher.GetJob(second.JobId!)!;
        Assert.Equal(JobStates.Superseded, superseded.State);
        Assert.Equal(third.JobId, superseded.SupersededBy);
        Assert.Equal(JobStates.Running, dispatcher.GetJob(first.JobId!)!.State);

        gate.TrySetResult();
        var firstFinal = await WaitJobAsync(dispatcher, first.JobId!);
        var thirdFinal = await WaitJobAsync(dispatcher, third.JobId!);
        Assert.Equal(JobStates.Succeeded, firstFinal.State);
        Assert.Equal(JobStates.Succeeded, thirdFinal.State);
        Assert.Equal(JobStates.Superseded, dispatcher.GetJob(second.JobId!)!.State);
    }

    [Fact]
    public async Task NotifySenderDisconnectedFailsActiveJobImmediatelyAndReleasesLease()
    {
        var adapter = new FakeSenderAdapter
        {
            ConnectHook = async (_, ct) => await Task.Delay(Timeout.InfiniteTimeSpan, ct)
        };
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();

        var response = await dispatcher.ExecuteAsync(Env("sender.connect", "d-1", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        await WaitUntilAsync(() => dispatcher.GetJob(response.JobId!)?.State == JobStates.Running);

        dispatcher.NotifySenderDisconnected(adapter.SenderId);
        var job = dispatcher.GetJob(response.JobId!)!;
        Assert.Equal(JobStates.Failed, job.State);
        Assert.NotNull(job.Error);
        Assert.Equal("sender_offline", job.Error!.Code);
        await WaitUntilAsync(() => dispatcher.Ownership.GetCurrentLease("r1")?.OwnerSenderId is null);
        Assert.Null(dispatcher.Ownership.GetCurrentLease("r1")?.OwnerSenderId);

        await Task.Delay(150);
        Assert.Equal(JobStates.Failed, dispatcher.GetJob(response.JobId!)!.State);
        Assert.Equal("sender_offline", dispatcher.GetJob(response.JobId!)!.Error!.Code);
    }

    [Fact]
    public async Task DisconnectJobSucceedsWhenSenderReachesIdle()
    {
        var adapter = new FakeSenderAdapter();
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();
        var connect = await dispatcher.ExecuteAsync(Env("sender.connect", "dc-1", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, connect.JobId!)).State);

        var disconnect = await dispatcher.ExecuteAsync(Env("sender.disconnect", "dc-2", senderId: adapter.SenderId), caller);
        Assert.Equal(202, disconnect.StatusCode);
        var job = await WaitJobAsync(dispatcher, disconnect.JobId!);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Equal(1, adapter.DisconnectCalls);
    }

    [Fact]
    public async Task DisconnectReleasesOwnershipSoReceiverIsNoLongerOccupied()
    {
        var adapterA = new FakeSenderAdapter("windows-local", deviceId: "win-a");
        var adapterB = new FakeSenderAdapter("windows-second", deviceId: "win-b");
        await using var dispatcher = new CommandDispatcher([adapterA, adapterB], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();

        var connect = await dispatcher.ExecuteAsync(Env("sender.connect", "rel-1", new { receiverKey = "r1" }, senderId: adapterA.SenderId), caller);
        Assert.Equal(202, connect.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, connect.JobId!)).State);
        var occupied = Assert.Single(dispatcher.BuildSnapshot().Receivers, r => r.ReceiverKey == "r1");
        Assert.True(occupied.Occupied);
        Assert.Equal(adapterA.SenderId, occupied.OwnerSenderId);

        var disconnect = await dispatcher.ExecuteAsync(Env("sender.disconnect", "rel-2", senderId: adapterA.SenderId), caller);
        Assert.Equal(202, disconnect.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, disconnect.JobId!)).State);

        var released = Assert.Single(dispatcher.BuildSnapshot().Receivers, r => r.ReceiverKey == "r1");
        Assert.False(released.Occupied);
        Assert.Null(released.OwnerSenderId);
        Assert.Null(released.LeaseId);
        Assert.Null(dispatcher.Ownership.GetCurrentLease("r1")?.OwnerSenderId);

        // 另一发送端可立即普通连接，不再被已断开发送端的旧租约挡住
        var connectB = await dispatcher.ExecuteAsync(Env("sender.connect", "rel-3", new { receiverKey = "r1" }, senderId: adapterB.SenderId), caller);
        Assert.Equal(202, connectB.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, connectB.JobId!)).State);
    }

    [Fact]
    public async Task SwitchingReceiversReleasesThePreviousLease()
    {
        var first = new ReceiverView("r1", "客厅", false, null, null, 0);
        var second = new ReceiverView("r2", "卧室", false, null, null, 0);
        var adapter = new FakeSenderAdapter { Receivers = [first, second] };
        var other = new FakeSenderAdapter("windows-second") { Receivers = [first] };
        await using var dispatcher = new CommandDispatcher([adapter, other], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();
        await dispatcher.RefreshAsync();

        var senders = dispatcher.BuildSnapshot().Senders;
        Assert.Equal(new[] { "r1", "r2" }, Assert.Single(senders, s => s.SenderId == adapter.SenderId).ReceiverKeys);
        Assert.Equal(new[] { "r1" }, Assert.Single(senders, s => s.SenderId == other.SenderId).ReceiverKeys);

        var connect = await dispatcher.ExecuteAsync(Env("sender.connect", "switch-1", new { receiverKey = "r1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, connect.JobId!)).State);

        var change = await dispatcher.ExecuteAsync(Env("sender.connect", "switch-2", new { receiverKey = "r2" }, senderId: adapter.SenderId), caller);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, change.JobId!)).State);
        Assert.False(Assert.Single(dispatcher.BuildSnapshot().Receivers, r => r.ReceiverKey == "r1").Occupied);
        Assert.Equal(adapter.SenderId, dispatcher.Ownership.GetCurrentLease("r2")?.OwnerSenderId);

        var reuse = await dispatcher.ExecuteAsync(Env("sender.connect", "switch-3", new { receiverKey = "r1" }, senderId: other.SenderId), caller);
        Assert.Equal(202, reuse.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, reuse.JobId!)).State);
    }

    [Fact]
    public async Task ExternalDisconnectAndSenderDropReleaseOccupancy()
    {
        var adapterA = new FakeSenderAdapter("windows-local", deviceId: "win-a");
        var adapterB = new FakeSenderAdapter("windows-second", deviceId: "win-b");
        await using var dispatcher = new CommandDispatcher([adapterA, adapterB], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();
        var connect = await dispatcher.ExecuteAsync(Env("sender.connect", "ext-1", new { receiverKey = "r1" }, senderId: adapterA.SenderId), caller);
        Assert.Equal(202, connect.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, connect.JobId!)).State);

        // 模拟 Windows 端在网页之外断开：适配器状态变为 Idle
        adapterA.ConnectionState = "Idle";
        adapterA.CurrentReceiver = null;
        await dispatcher.RefreshAsync();
        var released = Assert.Single(dispatcher.BuildSnapshot().Receivers, r => r.ReceiverKey == "r1");
        Assert.False(released.Occupied);
        Assert.Null(released.OwnerSenderId);
        Assert.Null(dispatcher.Ownership.GetCurrentLease("r1")?.OwnerSenderId);

        var connectB = await dispatcher.ExecuteAsync(Env("sender.connect", "ext-2", new { receiverKey = "r1" }, senderId: adapterB.SenderId), caller);
        Assert.Equal(202, connectB.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, connectB.JobId!)).State);

        // 断线通知立即释放租约并清除接收端占用
        dispatcher.NotifySenderDisconnected(adapterB.SenderId);
        var afterDrop = Assert.Single(dispatcher.BuildSnapshot().Receivers, r => r.ReceiverKey == "r1");
        Assert.False(afterDrop.Occupied);
        Assert.Null(afterDrop.OwnerSenderId);
    }

    // ---------- 校验与统一管理员 ----------

    [Fact]
    public async Task ProtocolVersionUnknownActionAndUnifiedAdminRoleAreEnforced()
    {
        var adapter = new FakeSenderAdapter();
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var admin = Admin();

        var badVersion = await Assert.ThrowsAsync<WebHubException>(() =>
            dispatcher.ExecuteAsync(Env("sender.set_volume", "p-1", new { value = 1 }, senderId: adapter.SenderId, protocolVersion: 99), admin));
        Assert.Equal(400, badVersion.StatusCode);
        Assert.Equal("unsupported_protocol_version", badVersion.Code);

        var unknown = await Assert.ThrowsAsync<WebHubException>(() =>
            dispatcher.ExecuteAsync(Env("sender.explode", "p-2", senderId: adapter.SenderId), admin));
        Assert.Equal(400, unknown.StatusCode);
        Assert.Equal("unknown_action", unknown.Code);

        // 旧角色名不再限制权限：viewer 也能控制，controller 也能强制接管
        var legacyViewer = new HubCaller("dev-viewer", WebHubRoles.Viewer, "旧只读设备");
        var viewerVolume = await dispatcher.ExecuteAsync(
            Env("sender.set_volume", "p-3", new { value = 33 }, senderId: adapter.SenderId, deviceId: legacyViewer.DeviceId), legacyViewer);
        Assert.Equal(200, viewerVolume.StatusCode);
        Assert.True(viewerVolume.Body.GetProperty("confirmed").GetBoolean());
        Assert.Equal(1, adapter.VolumeCalls);

        var legacyController = new HubCaller("dev-controller", WebHubRoles.Controller, "旧控制设备");
        var takeover = await dispatcher.ExecuteAsync(
            Env("receiver.takeover", "p-4", new { receiverKey = "r1" }, senderId: adapter.SenderId, deviceId: legacyController.DeviceId), legacyController);
        Assert.Equal(202, takeover.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, takeover.JobId!)).State);

        var offlineAdapter = new FakeSenderAdapter("windows-offline", deviceId: "win-offline") { Online = false };
        dispatcher.RegisterAdapter(offlineAdapter);
        var offline = await dispatcher.ExecuteAsync(Env("sender.set_volume", "p-5", new { value = 1 }, senderId: offlineAdapter.SenderId), admin);
        Assert.Equal(409, offline.StatusCode);
        Assert.Equal("sender_offline", ErrorCode(offline));

        var noSender = await dispatcher.ExecuteAsync(Env("sender.set_volume", "p-6", new { value = 1 }, senderId: "windows-none"), admin);
        Assert.Equal(404, noSender.StatusCode);
        Assert.Equal("sender_not_found", ErrorCode(noSender));
        Assert.Equal(1, adapter.VolumeCalls);
    }

    // ---------- Android 适配器 ----------

    [Fact]
    public async Task AndroidAdapterNeverClaimsLiveLatencyMixerAndAlwaysConnectsWithoutForce()
    {
        var transport = new FakeAndroidTransport { State = AndroidState(canConnect: true, streaming: false, liveLatency: true) };
        await using var adapter = new AndroidSenderAdapter(AndroidPeer(), transport);

        var snap = await adapter.SnapshotAsync();
        Assert.Equal("android:phone-1", snap.Sender.SenderId);
        Assert.Equal("android", snap.Sender.Platform);
        Assert.True(snap.Sender.Online);
        Assert.False(snap.Sender.Capabilities.LiveLatency);
        Assert.False(snap.Sender.Capabilities.Mixer);
        Assert.True(snap.Sender.Capabilities.Connect);
        Assert.True(snap.Sender.Capabilities.Takeover);
        Assert.Null(snap.Mixer);

        await adapter.InitiateConnectAsync("spk1");
        var connectPost = transport.Posts[^1];
        Assert.Equal("/v1/connect", connectPost.Path);
        Assert.Equal("spk1", connectPost.Body.GetProperty("id").GetString());
        Assert.False(connectPost.Body.GetProperty("force").GetBoolean());

        await adapter.InitiateTakeoverAsync("spk1");
        var takeoverPost = transport.Posts[^1];
        Assert.Equal("/v1/connect", takeoverPost.Path);
        Assert.True(takeoverPost.Body.GetProperty("force").GetBoolean());

        var gainError = await Assert.ThrowsAsync<WebHubException>(() => adapter.SetMixerGainAsync("ch", 50));
        Assert.Equal(400, gainError.StatusCode);
        Assert.Equal("capability_unsupported", gainError.Code);
        var muteError = await Assert.ThrowsAsync<WebHubException>(() => adapter.SetMixerMutedAsync("ch", true));
        Assert.Equal("capability_unsupported", muteError.Code);

        // can_connect = false：不开放 takeover，调用也不会发出 force=true
        transport.State = AndroidState(canConnect: false);
        snap = await adapter.SnapshotAsync();
        Assert.False(snap.Sender.Capabilities.Takeover);
        int postsBefore = transport.Posts.Count;
        var takeoverDenied = await Assert.ThrowsAsync<WebHubException>(() => adapter.InitiateTakeoverAsync("spk1"));
        Assert.Equal(403, takeoverDenied.StatusCode);
        Assert.Equal("capability_unsupported", takeoverDenied.Code);
        Assert.Equal(postsBefore, transport.Posts.Count);

        // 离线：拒绝命令
        transport.State = null;
        snap = await adapter.SnapshotAsync();
        Assert.False(snap.Sender.Online);
        var offlineError = await Assert.ThrowsAsync<WebHubException>(() => adapter.InitiateConnectAsync("spk1"));
        Assert.Equal(409, offlineError.StatusCode);
        Assert.Equal("sender_offline", offlineError.Code);
        Assert.Equal(postsBefore, transport.Posts.Count);
    }

    [Fact]
    public async Task AndroidAdapterVolumeRequiresStreamingAndClampsValue()
    {
        var transport = new FakeAndroidTransport { State = AndroidState(streaming: false) };
        await using var adapter = new AndroidSenderAdapter(AndroidPeer(), transport);
        await adapter.SnapshotAsync();
        var notStreaming = await Assert.ThrowsAsync<WebHubException>(() => adapter.SetVolumeAsync(50));
        Assert.Equal(409, notStreaming.StatusCode);
        Assert.Equal("sender_not_streaming", notStreaming.Code);

        transport.State = AndroidState(streaming: true);
        await adapter.SnapshotAsync();
        await adapter.SetVolumeAsync(150);
        var post = transport.Posts[^1];
        Assert.Equal("/v1/volume", post.Path);
        Assert.Equal(100, post.Body.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task AndroidSenderThroughDispatcherExposesHonestCapabilities()
    {
        var transport = new FakeAndroidTransport { State = AndroidState(canConnect: true, streaming: false, liveLatency: true) };
        transport.PostResult = path => path == "/v1/connect" ? AndroidState(canConnect: true, streaming: true, liveLatency: true) : null;
        await using var adapter = new AndroidSenderAdapter(AndroidPeer(), transport);
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        await dispatcher.RefreshAsync();
        var caller = Admin();

        var snap = dispatcher.BuildSnapshot(caller);
        var sender = Assert.Single(snap.Senders);
        Assert.Equal("android", sender.Platform);
        Assert.False(sender.Capabilities.LiveLatency);
        Assert.False(sender.Capabilities.Mixer);
        Assert.DoesNotContain(snap.Mixers, m => m.SenderId == adapter.SenderId);

        var mixerResponse = await dispatcher.ExecuteAsync(
            Env("mixer.set_gain", "and-mixer", new { senderId = adapter.SenderId, channelId = "ch", gain = 50 }, senderId: adapter.SenderId), caller);
        Assert.Equal(400, mixerResponse.StatusCode);
        Assert.Equal("capability_unsupported", ErrorCode(mixerResponse));

        var connect = await dispatcher.ExecuteAsync(
            Env("sender.connect", "and-connect", new { receiverKey = "spk1" }, senderId: adapter.SenderId), caller);
        Assert.Equal(202, connect.StatusCode);
        var job = await WaitJobAsync(dispatcher, connect.JobId!);
        Assert.Equal(JobStates.Succeeded, job.State);
        var lastConnect = transport.Posts.Last(p => p.Path == "/v1/connect");
        Assert.False(lastConnect.Body.GetProperty("force").GetBoolean());
    }

    // ---------- Windows 适配器 / 混音器 ----------

    [Fact]
    public async Task WindowsAdapterMapsMixerGainMuteAndRejectsUnavailableChannels()
    {
        var bridge = new FakeWindowsBridge();
        await using var adapter = new WindowsSenderAdapter(bridge);

        var snap = await adapter.SnapshotAsync();
        Assert.True(snap.Sender.Capabilities.Mixer);
        Assert.True(snap.Sender.Capabilities.LiveLatency);
        Assert.NotNull(snap.Mixer);
        var ch1 = Assert.Single(snap.Mixer!.Channels, c => c.ChannelId == "ch1");
        Assert.True(ch1.Available);
        Assert.Equal(40, ch1.Gain);
        Assert.False(ch1.Muted);
        Assert.Equal(new[] { "gain", "mute" }, ch1.SupportedOperations);

        var ch2 = Assert.Single(snap.Mixer.Channels, c => c.ChannelId == "ch2");
        Assert.False(ch2.Available);
        Assert.Empty(ch2.SupportedOperations);

        await adapter.SetMixerGainAsync("ch1", 65);
        Assert.Equal(65, Assert.Single(bridge.Channels, c => c.ChannelId == "ch1").Volume);
        snap = await adapter.SnapshotAsync();
        ch1 = Assert.Single(snap.Mixer!.Channels, c => c.ChannelId == "ch1");
        Assert.Equal(65, ch1.Gain);
        Assert.False(ch1.Muted);

        await adapter.SetMixerMutedAsync("ch1", true);
        Assert.Equal(0, Assert.Single(bridge.Channels, c => c.ChannelId == "ch1").Volume);
        snap = await adapter.SnapshotAsync();
        ch1 = Assert.Single(snap.Mixer!.Channels, c => c.ChannelId == "ch1");
        Assert.Equal(0, ch1.Gain);
        Assert.True(ch1.Muted);

        await adapter.SetMixerMutedAsync("ch1", false);
        snap = await adapter.SnapshotAsync();
        ch1 = Assert.Single(snap.Mixer!.Channels, c => c.ChannelId == "ch1");
        Assert.Equal(65, ch1.Gain);
        Assert.False(ch1.Muted);

        var unavailable = await Assert.ThrowsAsync<WebHubException>(() => adapter.SetMixerGainAsync("ch2", 50));
        Assert.Equal(409, unavailable.StatusCode);
        Assert.Equal("channel_unavailable", unavailable.Code);
        Assert.Equal(3, bridge.ChannelVolumeCalls);

        var missing = await Assert.ThrowsAsync<WebHubException>(() => adapter.SetMixerGainAsync("ch-missing", 50));
        Assert.Equal(404, missing.StatusCode);
        Assert.Equal("channel_not_found", missing.Code);

        await adapter.InitiateConnectAsync("r1");
        Assert.False(bridge.LastForce);
        await adapter.InitiateTakeoverAsync("r1");
        Assert.True(bridge.LastForce);
    }

    [Fact]
    public async Task WindowsAdapterWaitsForConfirmedValueBeforeReturning()
    {
        var bridge = new FakeWindowsBridge { ApplyDelayReads = 3 };
        await using var adapter = new WindowsSenderAdapter(bridge);
        var sw = Stopwatch.StartNew();
        await adapter.SetMixerGainAsync("ch1", 35);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 100, $"适配器没有等待确认就返回：{sw.ElapsedMilliseconds}ms");
        Assert.Equal(35, Assert.Single(bridge.Channels, c => c.ChannelId == "ch1").Volume);
        var snap = await adapter.SnapshotAsync();
        Assert.Equal(35, Assert.Single(snap.Mixer!.Channels, c => c.ChannelId == "ch1").Gain);
    }

    [Fact]
    public async Task WindowsAdapterReportsConfirmationTimeout()
    {
        var bridge = new FakeWindowsBridge { NeverConfirm = true };
        await using var adapter = new WindowsSenderAdapter(bridge);
        var sw = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<WebHubException>(() => adapter.SetMixerGainAsync("ch1", 66));
        sw.Stop();
        Assert.Equal(504, error.StatusCode);
        Assert.Equal("confirmation_timeout", error.Code);
        Assert.True(sw.ElapsedMilliseconds >= 2500, $"确认超时触发过早：{sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task WindowsMixerThroughDispatcherConfirmsRevisionAndRejectsStaleOrUnavailable()
    {
        var bridge = new FakeWindowsBridge();
        await using var adapter = new WindowsSenderAdapter(bridge);
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        await dispatcher.RefreshAsync();
        var caller = Admin();

        var initialMixer = Assert.Single(dispatcher.BuildSnapshot().Mixers);
        Assert.Equal(1, initialMixer.Revision);
        Assert.Equal(40, Assert.Single(initialMixer.Channels, c => c.ChannelId == "ch1").Gain);

        var gain = await dispatcher.ExecuteAsync(
            Env("mixer.set_gain", "m-gain", new { senderId = adapter.SenderId, channelId = "ch1", gain = 55 }, senderId: adapter.SenderId), caller);
        Assert.Equal(200, gain.StatusCode);
        Assert.Equal("m-gain", gain.Body.GetProperty("requestId").GetString());
        Assert.True(gain.Body.GetProperty("confirmed").GetBoolean());
        Assert.Equal(2, gain.Body.GetProperty("stateRevision").GetInt64());
        Assert.Equal(55, Assert.Single(bridge.Channels, c => c.ChannelId == "ch1").Volume);

        var stale = await dispatcher.ExecuteAsync(
            Env("mixer.set_gain", "m-stale", new { senderId = adapter.SenderId, channelId = "ch1", gain = 70 }, expectedRevision: 1, senderId: adapter.SenderId), caller);
        Assert.Equal(409, stale.StatusCode);
        Assert.Equal("revision_conflict", ErrorCode(stale));
        Assert.Equal(JsonValueKind.Object, stale.Body.GetProperty("snapshot").ValueKind);
        Assert.Equal(55, Assert.Single(bridge.Channels, c => c.ChannelId == "ch1").Volume);

        var unavailable = await dispatcher.ExecuteAsync(
            Env("mixer.set_gain", "m-unavail", new { senderId = adapter.SenderId, channelId = "ch2", gain = 70 }, senderId: adapter.SenderId), caller);
        Assert.Equal(409, unavailable.StatusCode);
        Assert.Equal("channel_unavailable", ErrorCode(unavailable));

        var muted = await dispatcher.ExecuteAsync(
            Env("mixer.set_muted", "m-mute", new { senderId = adapter.SenderId, channelId = "ch1", muted = true }, senderId: adapter.SenderId), caller);
        Assert.Equal(200, muted.StatusCode);
        var mixerAfterMute = muted.Body.GetProperty("mixer");
        Assert.True(Assert.Single(mixerAfterMute.GetProperty("channels").EnumerateArray(), c => c.GetProperty("channelId").GetString() == "ch1").GetProperty("muted").GetBoolean());
        Assert.Equal(0, Assert.Single(bridge.Channels, c => c.ChannelId == "ch1").Volume);

        var invalidGain = await dispatcher.ExecuteAsync(
            Env("mixer.set_gain", "m-invalid", new { senderId = adapter.SenderId, channelId = "ch1", gain = 500 }, senderId: adapter.SenderId), caller);
        Assert.Equal(400, invalidGain.StatusCode);
        Assert.Equal("invalid_payload", ErrorCode(invalidGain));
    }

    // ---------- 所有权 / fencing ----------

    [Fact]
    public void OwnershipManagerEnforcesStereoGroupTakeoverFencingAndExpiry()
    {
        var now = DateTimeOffset.UtcNow;
        var manager = new WebHubOwnershipManager(TimeSpan.FromSeconds(30), () => now);
        var a = manager.ClaimForConnect("stereo:g1", ["r1", "r2"], "A");
        Assert.Equal(1, a.FencingToken);
        Assert.Equal("A", a.OwnerSenderId);
        Assert.Equal(new[] { "r1", "r2" }, a.MemberReceiverKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray());

        var conflict = Assert.Throws<WebHubException>(() => manager.ClaimForConnect("stereo:g1", ["r1", "r2"], "B"));
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal("OccupiedConflict", conflict.Code);

        var takeover = manager.BeginTakeover("stereo:g1", ["r1", "r2"], "B");
        Assert.Equal(2, takeover.FencingToken);
        Assert.NotEqual(a.LeaseId, takeover.LeaseId);
        Assert.Equal("B", takeover.OwnerSenderId);
        manager.ValidateFencing("stereo:g1", 2);
        var stale = Assert.Throws<WebHubException>(() => manager.ValidateFencing("stereo:g1", 1));
        Assert.Equal(409, stale.StatusCode);
        Assert.Equal("stale_fencing_token", stale.Code);

        manager.RollbackFailedTakeover(takeover, "A");
        var restored = manager.GetCurrentLease("stereo:g1")!;
        Assert.Equal("A", restored.OwnerSenderId);
        Assert.Equal(2, restored.FencingToken); // fencingToken 只增不减，失败回滚不回退

        now = now.AddSeconds(31);
        var expired = manager.GetCurrentLease("stereo:g1")!;
        Assert.Null(expired.OwnerSenderId);
        Assert.Equal(2, expired.FencingToken);
    }

    [Fact]
    public async Task OwnershipFencingBlocksOrdinaryConnectAndStaleCommandsAfterTakeover()
    {
        var adapterA = new FakeSenderAdapter("windows-local", deviceId: "win-a", displayName: "发送端 A");
        var adapterB = new FakeSenderAdapter("windows-second", deviceId: "win-b", displayName: "发送端 B");
        await using var dispatcher = new CommandDispatcher([adapterA, adapterB], pollInterval: TimeSpan.FromMilliseconds(15));
        var admin = Admin();
        // 现在不再区分角色：即使调用方带着旧的 controller 角色名，也按管理员执行。
        var legacyController = new HubCaller("dev-ctrl", WebHubRoles.Controller, "旧控制员角色");

        var respA = await dispatcher.ExecuteAsync(Env("sender.connect", "a-1", new { receiverKey = "r1" }, senderId: adapterA.SenderId), admin);
        Assert.Equal(202, respA.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, respA.JobId!)).State);
        var leaseA = dispatcher.Ownership.GetCurrentLease("r1")!;
        Assert.Equal(adapterA.SenderId, leaseA.OwnerSenderId);
        Assert.Equal(1, leaseA.FencingToken);

        // B 的普通连接得到 OccupiedConflict，且不会触发适配器连接
        var conflictResp = await dispatcher.ExecuteAsync(
            Env("sender.connect", "b-1", new { receiverKey = "r1" }, senderId: adapterB.SenderId, deviceId: legacyController.DeviceId), legacyController);
        Assert.Equal(409, conflictResp.StatusCode);
        Assert.Equal("OccupiedConflict", ErrorCode(conflictResp));
        Assert.Equal(JsonValueKind.Object, conflictResp.Body.GetProperty("snapshot").ValueKind);
        Assert.Equal(0, adapterB.ConnectCalls);

        // 旧 controller 角色也能强制接管（已统一为管理员）：fencingToken 递增，所有权切换到 B
        var respTake = await dispatcher.ExecuteAsync(
            Env("receiver.takeover", "b-2", new { receiverKey = "r1" }, senderId: adapterB.SenderId, deviceId: legacyController.DeviceId), legacyController);
        Assert.Equal(202, respTake.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, respTake.JobId!)).State);
        var leaseB = dispatcher.Ownership.GetCurrentLease("r1")!;
        Assert.Equal(adapterB.SenderId, leaseB.OwnerSenderId);
        Assert.Equal(2, leaseB.FencingToken);
        Assert.NotEqual(leaseA.LeaseId, leaseB.LeaseId);

        var snapshot = dispatcher.BuildSnapshot();
        var receiver = Assert.Single(snapshot.Receivers, r => r.ReceiverKey == "r1");
        Assert.Equal(adapterB.SenderId, receiver.OwnerSenderId);
        Assert.Equal(2, receiver.FencingToken);
        Assert.Equal(leaseB.LeaseId, receiver.LeaseId);

        // A 仍报告旧的 Streaming 状态，但带旧 fencingToken 的迟到命令必须被拒绝且无副作用
        var staleResp = await dispatcher.ExecuteAsync(
            Env("sender.set_volume", "a-stale", new { value = 80 }, senderId: adapterA.SenderId, fencingToken: 1), admin);
        Assert.Equal(409, staleResp.StatusCode);
        Assert.Equal("stale_fencing_token", ErrorCode(staleResp));
        Assert.Equal(0, adapterA.VolumeCalls);
        Assert.Equal(adapterB.SenderId, dispatcher.Ownership.GetCurrentLease("r1")!.OwnerSenderId);
        Assert.Equal(2, dispatcher.Ownership.CurrentToken("r1"));
    }

    [Fact]
    public async Task StereoGroupSharesLeaseAcrossMembersAndTakeoverUpdatesBoth()
    {
        ReceiverView[] StereoReceivers() =>
        [
            new ReceiverView("r1", "客厅 左", false, null, "living", 0),
            new ReceiverView("r2", "客厅 右", false, null, "living", 0)
        ];
        var adapterA = new FakeSenderAdapter("windows-local", deviceId: "win-a") { Receivers = StereoReceivers() };
        var adapterB = new FakeSenderAdapter("windows-second", deviceId: "win-b") { Receivers = StereoReceivers() };
        await using var dispatcher = new CommandDispatcher([adapterA, adapterB], pollInterval: TimeSpan.FromMilliseconds(15));
        var admin = Admin();

        var connect = await dispatcher.ExecuteAsync(Env("sender.connect", "s-1", new { receiverKey = "r1" }, senderId: adapterA.SenderId), admin);
        Assert.Equal(202, connect.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, connect.JobId!)).State);

        var leaseA = dispatcher.Ownership.GetCurrentLease("stereo:living")!;
        Assert.Equal("stereo:living", leaseA.GroupKey);
        Assert.Equal(adapterA.SenderId, leaseA.OwnerSenderId);
        Assert.Equal(new[] { "r1", "r2" }, leaseA.MemberReceiverKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray());

        var beforeTakeover = dispatcher.BuildSnapshot().Receivers;
        var r1A = Assert.Single(beforeTakeover, r => r.ReceiverKey == "r1");
        var r2A = Assert.Single(beforeTakeover, r => r.ReceiverKey == "r2");
        Assert.Equal(adapterA.SenderId, r1A.OwnerSenderId);
        Assert.Equal(adapterA.SenderId, r2A.OwnerSenderId);
        Assert.Equal(leaseA.LeaseId, r1A.LeaseId);
        Assert.Equal(leaseA.LeaseId, r2A.LeaseId);
        Assert.Equal(leaseA.FencingToken, r2A.FencingToken);

        // 连接立体声组另一个成员同样被占用
        var occupied = await dispatcher.ExecuteAsync(
            Env("sender.connect", "s-2", new { receiverKey = "r2" }, senderId: adapterB.SenderId), admin);
        Assert.Equal(409, occupied.StatusCode);
        Assert.Equal("OccupiedConflict", ErrorCode(occupied));

        var takeover = await dispatcher.ExecuteAsync(
            Env("receiver.takeover", "s-3", new { receiverKey = "r2" }, senderId: adapterB.SenderId), admin);
        Assert.Equal(202, takeover.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, takeover.JobId!)).State);
        var leaseB = dispatcher.Ownership.GetCurrentLease("stereo:living")!;
        Assert.Equal(adapterB.SenderId, leaseB.OwnerSenderId);
        Assert.Equal(leaseA.FencingToken + 1, leaseB.FencingToken);

        var afterTakeover = dispatcher.BuildSnapshot().Receivers;
        var r1B = Assert.Single(afterTakeover, r => r.ReceiverKey == "r1");
        var r2B = Assert.Single(afterTakeover, r => r.ReceiverKey == "r2");
        Assert.Equal(adapterB.SenderId, r1B.OwnerSenderId);
        Assert.Equal(adapterB.SenderId, r2B.OwnerSenderId);
        Assert.Equal(leaseB.LeaseId, r1B.LeaseId);
        Assert.Equal(leaseB.LeaseId, r2B.LeaseId);
        Assert.Equal(leaseB.FencingToken, r1B.FencingToken);
        Assert.Equal(leaseB.FencingToken, r2B.FencingToken);
    }

    [Fact]
    public async Task AutoReconnectNeverStealsOwnershipOrEscalatesToForce()
    {
        var adapterA = new FakeSenderAdapter("windows-local", deviceId: "win-a");
        var adapterB = new FakeSenderAdapter("windows-second", deviceId: "win-b");
        await using var dispatcher = new CommandDispatcher([adapterA, adapterB], pollInterval: TimeSpan.FromMilliseconds(15));
        var admin = Admin();

        var respA = await dispatcher.ExecuteAsync(Env("sender.connect", "ar-1", new { receiverKey = "r1" }, senderId: adapterA.SenderId), admin);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, respA.JobId!)).State);
        var respTake = await dispatcher.ExecuteAsync(Env("receiver.takeover", "ar-2", new { receiverKey = "r1" }, senderId: adapterB.SenderId), admin);
        Assert.Equal(202, respTake.StatusCode);
        Assert.Equal(JobStates.Succeeded, (await WaitJobAsync(dispatcher, respTake.JobId!)).State);

        // A 已失去播放，自动重连不得抢占 B 的所有权
        adapterA.ConnectionState = "Idle";
        adapterA.CurrentReceiver = null;
        int callsBefore = adapterA.ConnectCalls;
        long tokenBefore = dispatcher.Ownership.CurrentToken("r1");
        long cursor = dispatcher.Events.LastEventId;

        bool reconnected = await dispatcher.TryAutoReconnectAsync(adapterA.SenderId, "r1");
        Assert.False(reconnected);
        Assert.Equal(callsBefore, adapterA.ConnectCalls);
        Assert.Equal(tokenBefore, dispatcher.Ownership.CurrentToken("r1"));
        Assert.Equal(adapterB.SenderId, dispatcher.Ownership.GetCurrentLease("r1")!.OwnerSenderId);
        var batch = dispatcher.ReadEvents(cursor);
        Assert.Contains(batch.Events, e => e.Type == "ownership.conflict");
    }

    // ---------- 事件模型 ----------

    [Fact]
    public void EventLogMaintainsMonotonicIdsAndDetectsGapsAheadAndEpochChanges()
    {
        var log = new WebHubEventLog(16);
        for (int i = 1; i <= 16; i++) log.Publish("state", new { i }, i);
        Assert.Equal(16, log.LastEventId);
        var contiguous = log.ReadAfter(0);
        Assert.False(contiguous.ResyncRequired);
        Assert.Equal(Enumerable.Range(1, 16).Select(x => (long)x).ToArray(), contiguous.Events.Select(e => e.EventId).ToArray());

        var log2 = new WebHubEventLog(16);
        for (int i = 0; i < 8; i++) log2.Publish("telemetry", new { i }, i, isTelemetry: true);
        for (int i = 0; i < 8; i++) log2.Publish("state", new { i }, i);
        var seventeenth = log2.Publish("state", new { i = 99 }, 99);
        Assert.Equal(17, seventeenth.EventId);
        Assert.Equal(17, log2.LastEventId);

        // 环满时优先淘汰遥测事件（eventId=1），因此游标 0 出现空洞
        var gap = log2.ReadAfter(0);
        Assert.True(gap.ResyncRequired);
        Assert.Equal("event_gap", gap.Reason);
        Assert.Empty(gap.Events);
        Assert.Equal(17, gap.LastEventId);

        var fromOne = log2.ReadAfter(1);
        Assert.False(fromOne.ResyncRequired);
        Assert.Equal(16, fromOne.Events.Length);
        Assert.Equal(2, fromOne.Events[0].EventId);
        Assert.Equal(17, fromOne.Events[^1].EventId);
        Assert.True(fromOne.Events.Zip(fromOne.Events.Skip(1), (a, b) => b.EventId > a.EventId).All(x => x));

        var ahead = log2.ReadAfter(100);
        Assert.True(ahead.ResyncRequired);
        Assert.Equal("cursor_ahead", ahead.Reason);

        var wrongEpoch = log2.ReadAfter(17, "other-epoch");
        Assert.True(wrongEpoch.ResyncRequired);
        Assert.Equal("epoch_changed", wrongEpoch.Reason);

        var sameEpoch = log2.ReadAfter(17, log2.Epoch);
        Assert.False(sameEpoch.ResyncRequired);
        Assert.Empty(sameEpoch.Events);
    }

    [Fact]
    public async Task SubscriptionMergesTelemetryAndBoundsSlowConsumersWithResync()
    {
        var log = new WebHubEventLog(64);
        var e1 = log.Publish("cpu", new { v = 1 }, 1, isTelemetry: true);
        var e2 = log.Publish("cpu", new { v = 2 }, 2, isTelemetry: true);
        var e3 = log.Publish("net", new { v = 3 }, 3, isTelemetry: true);
        using var sub = new WebHubSubscription(64);
        sub.Enqueue(e1);
        sub.Enqueue(e2);
        sub.Enqueue(e3);
        Assert.Equal(2, sub.Count);
        var first = await sub.ReadAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(e2.EventId, first!.Event!.EventId);
        Assert.True(first.Event.IsTelemetry);
        var second = await sub.ReadAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(e3.EventId, second!.Event!.EventId);
        Assert.Null(await sub.ReadAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));

        var events = Enumerable.Range(1, 5).Select(i => log.Publish("state", new { i }, i)).ToArray();
        using var small = new WebHubSubscription(4);
        foreach (var ev in events.Take(4)) small.Enqueue(ev);
        Assert.Equal(4, small.Count);
        small.Enqueue(events[4]);
        Assert.True(small.ResyncPending);
        Assert.Equal(1, small.Count);
        small.Enqueue(events[0]); // 等待 resync 期间的新事件不再堆积
        Assert.Equal(1, small.Count);

        var resync = await small.ReadAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(resync);
        Assert.True(resync!.ResyncRequired);
        Assert.Null(resync.Event);
        Assert.Equal("subscriber_overflow", resync.Reason);
        Assert.False(small.ResyncPending);

        small.Enqueue(events[0]);
        Assert.Equal(1, small.Count);
        var resumed = await small.ReadAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(events[0].EventId, resumed!.Event!.EventId);
        Assert.False(resumed.ResyncRequired);
    }

    [Fact]
    public async Task DispatcherSubscriptionReceivesLiveEventsAndResyncOnBadEpoch()
    {
        var adapter = new FakeSenderAdapter();
        await using var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(15));
        var caller = Admin();
        long cursor = dispatcher.Events.LastEventId;
        using var live = dispatcher.Subscribe(cursor, dispatcher.ServerEpoch);
        using var badEpoch = dispatcher.Subscribe(0, "bogus-epoch");

        var resync = await badEpoch.ReadAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(resync);
        Assert.True(resync!.ResyncRequired);
        Assert.Equal("epoch_changed", resync.Reason);

        var response = await dispatcher.ExecuteAsync(Env("sender.set_volume", "sub-1", new { value = 44 }, senderId: adapter.SenderId), caller);
        Assert.Equal(200, response.StatusCode);
        var firstLive = await live.ReadAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(firstLive);
        Assert.False(firstLive!.ResyncRequired);
        Assert.NotNull(firstLive.Event);
        Assert.True(firstLive.Event!.EventId > cursor);
        Assert.Contains(firstLive.Event.Type, new[] { "sender.updated", "mixer.updated", "receiver.updated" });
    }

    // ---------- 配对、凭据与审计 ----------

    [Fact]
    public void PairingRequiresHostApprovalBeforeIssuingToken()
    {
        using var auth = new WebHubAuthManager();
        var request = auth.RequestPairing("办公室电脑", "192.168.1.50");
        Assert.Equal(8, request.Code.Length);

        var pending = Assert.Throws<WebHubException>(() => auth.ConfirmPairing(request.PairingId, request.Code, "192.168.1.50"));
        Assert.Equal(409, pending.StatusCode);
        Assert.Equal("pairing_pending_confirmation", pending.Code);
        var item = Assert.Single(auth.GetPendingPairings());
        Assert.False(item.Approved);
        Assert.Equal(5, item.AttemptsRemaining); // 正确的配对码在等待批准时不扣减失败次数

        var wrong = Assert.Throws<WebHubException>(() => auth.ConfirmPairing(request.PairingId, "WRONG123", "192.168.1.50"));
        Assert.Equal(403, wrong.StatusCode);
        Assert.Equal("pairing_code_invalid", wrong.Code);
        Assert.Equal(4, Assert.Single(auth.GetPendingPairings()).AttemptsRemaining);

        // 即使传入旧角色名，批准后也统一为管理员
        auth.ApprovePairingByHost(request.PairingId, WebHubRoles.Viewer);
        Assert.True(Assert.Single(auth.GetPendingPairings()).Approved);
        var confirmed = auth.ConfirmPairing(request.PairingId, request.Code, "192.168.1.50");
        Assert.Equal(WebHubRoles.Admin, confirmed.Role);
        Assert.True(confirmed.RawToken.Length >= 32);
        Assert.False(string.IsNullOrWhiteSpace(confirmed.CsrfToken));

        var (session, error) = auth.Authenticate(confirmed.RawToken);
        Assert.Null(error);
        Assert.NotNull(session);
        Assert.Equal(confirmed.DeviceId, session!.DeviceId);
        Assert.Equal(WebHubRoles.Admin, session.Role);
        Assert.Empty(auth.GetPendingPairings());

        var reuse = Assert.Throws<WebHubException>(() => auth.ConfirmPairing(request.PairingId, request.Code, "192.168.1.50"));
        Assert.Equal("pairing_not_found", reuse.Code);
        Assert.Equal("unauthenticated", auth.Authenticate("not-a-real-token").ErrorCode);
        Assert.Null(auth.Authenticate("not-a-real-token").Session);
    }

    [Fact]
    public void PairingCodeLockoutAndRequestRateLimitAreEnforced()
    {
        using var auth = new WebHubAuthManager();
        var request = auth.RequestPairing("客厅平板", "10.0.0.9");
        auth.ApprovePairingByHost(request.PairingId, WebHubRoles.Controller);
        for (int i = 0; i < 4; i++)
        {
            var invalid = Assert.Throws<WebHubException>(() => auth.ConfirmPairing(request.PairingId, "BADCODE1", "10.0.0.9"));
            Assert.Equal(403, invalid.StatusCode);
            Assert.Equal("pairing_code_invalid", invalid.Code);
        }
        var exhausted = Assert.Throws<WebHubException>(() => auth.ConfirmPairing(request.PairingId, "BADCODE1", "10.0.0.9"));
        Assert.Equal(429, exhausted.StatusCode);
        Assert.Equal("pairing_attempts_exceeded", exhausted.Code);
        Assert.Empty(auth.GetPendingPairings());

        var locked = Assert.Throws<WebHubException>(() => auth.ConfirmPairing(request.PairingId, request.Code, "10.0.0.9"));
        Assert.Equal(429, locked.StatusCode);
        Assert.Equal("pairing_attempts_exceeded", locked.Code);

        using var limited = new WebHubAuthManager();
        for (int i = 0; i < 8; i++) limited.RequestPairing("浏览器" + i, "10.0.0.8");
        var rateLimited = Assert.Throws<WebHubException>(() => limited.RequestPairing("浏览器-x", "10.0.0.8"));
        Assert.Equal(429, rateLimited.StatusCode);
        Assert.Equal("rate_limited", rateLimited.Code);
    }

    [Fact]
    public void RevocationDisablesTokenImmediatelyAndAuditIsRecorded()
    {
        var audit = new WebHubAuditLog();
        using var auth = new WebHubAuthManager(audit: audit);
        var firstPair = Pair(auth, "管理电脑", WebHubRoles.Admin);
        var revokedPair = Pair(auth, "旧只读平板", WebHubRoles.Viewer);
        Assert.Equal(WebHubRoles.Admin, revokedPair.Role);
        // 旧 controller 角色同样可以吊销（权限统一为管理员）
        var legacyController = new HubCaller("dev-controller", WebHubRoles.Controller, "旧控制员");

        var needsConfirm = Assert.Throws<WebHubException>(() => auth.RevokeDevice(legacyController, revokedPair.DeviceId, false));
        Assert.Equal(400, needsConfirm.StatusCode);
        Assert.Equal("confirmation_required", needsConfirm.Code);

        auth.RevokeDevice(legacyController, revokedPair.DeviceId, true, "revoke-req");
        var (session, error) = auth.Authenticate(revokedPair.RawToken);
        Assert.Null(session);
        Assert.Equal("device_revoked", error);
        Assert.False(auth.IsDeviceActive(revokedPair.DeviceId));
        Assert.True(auth.IsDeviceActive(firstPair.DeviceId));
        Assert.Contains(audit.Read(50), a => a.Action == "device.revoke" && a.Result == "succeeded" && a.Target == revokedPair.DeviceId);

        static WebHubPairingConfirmResult Pair(WebHubAuthManager manager, string name, string role)
        {
            var req = manager.RequestPairing(name, "127.0.0.1");
            manager.ApprovePairingByHost(req.PairingId, role);
            return manager.ConfirmPairing(req.PairingId, req.Code, "127.0.0.1");
        }
    }

    [Fact]
    public void DeviceStorePersistsOnlyHashesAndReloadsTokens()
    {
        string dir = Path.Combine(Path.GetTempPath(), "airtoss-webhub-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "devices.json");
            var store = new JsonWebHubDeviceStore(path);
            WebHubPairingConfirmResult confirmed;
            using (var auth = new WebHubAuthManager(store))
            {
                var req = auth.RequestPairing("持久化测试", "127.0.0.1");
                auth.ApprovePairingByHost(req.PairingId, WebHubRoles.Controller);
                confirmed = auth.ConfirmPairing(req.PairingId, req.Code, "127.0.0.1");
            }
            string text = File.ReadAllText(path);
            Assert.DoesNotContain(confirmed.RawToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(confirmed.RawToken, File.ReadAllText(path), StringComparison.Ordinal);
            Assert.Contains(confirmed.CsrfToken, text, StringComparison.Ordinal);
            Assert.Equal(WebHubRoles.Admin, confirmed.Role);

            using (var reloaded = new WebHubAuthManager(store))
            {
                var (session, error) = reloaded.Authenticate(confirmed.RawToken);
                Assert.Null(error);
                Assert.NotNull(session);
                Assert.Equal(confirmed.DeviceId, session!.DeviceId);
                Assert.Equal(WebHubRoles.Admin, session.Role);
            }

            // 旧版本写入的 viewer/controller 记录在加载时自动升级为管理员并回写
            var stored = store.Load();
            store.Save(new[] { Assert.Single(stored) with { Role = WebHubRoles.Viewer } });
            using var upgraded = new WebHubAuthManager(store);
            var (legacySession, legacyError) = upgraded.Authenticate(confirmed.RawToken);
            Assert.Null(legacyError);
            Assert.Equal(WebHubRoles.Admin, legacySession!.Role);
            var view = Assert.Single(upgraded.ListDevices(new HubCaller(confirmed.DeviceId, WebHubRoles.Viewer, "旧只读设备")));
            Assert.Equal(WebHubRoles.Admin, view.Role);
            Assert.Equal(WebHubRoles.Admin, Assert.Single(store.Load()).Role);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
