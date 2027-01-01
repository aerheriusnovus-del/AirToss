namespace AirToss.Core;

public interface ISenderAdapter : IAsyncDisposable
{
    string SenderId { get; }
    string Platform { get; }
    string DeviceId { get; }
    string DisplayName { get; }

    Task<SenderAdapterSnapshot> SnapshotAsync(CancellationToken ct = default);
    Task InitiateConnectAsync(string receiverKey, CancellationToken ct = default);
    Task InitiateDisconnectAsync(CancellationToken ct = default);
    Task SetVolumeAsync(int volume, CancellationToken ct = default);

    async Task InitiateTakeoverAsync(string receiverKey, CancellationToken ct = default) =>
        await InitiateConnectAsync(receiverKey, ct).ConfigureAwait(false);

    Task SetMixerGainAsync(string channelId, double gain, CancellationToken ct = default) =>
        throw new WebHubException(400, "capability_unsupported", "该发送端不支持混音器增益控制。");

    Task SetMixerMutedAsync(string channelId, bool muted, CancellationToken ct = default) =>
        throw new WebHubException(400, "capability_unsupported", "该发送端不支持混音器静音控制。");

    ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;
}

public interface IAndroidLanTransport
{
    Task<LanRemoteState?> RefreshAsync(CancellationToken ct = default);
    Task<LanRemoteState?> PostAsync(string path, object? body, CancellationToken ct = default);
}

public sealed class AndroidSenderAdapter : ISenderAdapter
{
    private readonly Func<LanSavedPeer?> _peerProvider;
    private readonly IAndroidLanTransport _transport;
    private readonly object _sync = new();
    private LanRemoteState? _lastState;
    private bool _online;
    private string _displayName;

    public AndroidSenderAdapter(LanSavedPeer peer, IAndroidLanTransport transport)
        : this(() => peer, transport) { }

    public AndroidSenderAdapter(Func<LanSavedPeer?> peerProvider, IAndroidLanTransport transport)
    {
        _peerProvider = peerProvider;
        _transport = transport;
        var peer = peerProvider();
        DeviceId = peer?.DeviceId ?? "unknown-android";
        SenderId = "android:" + DeviceId;
        _displayName = peer?.Name ?? "Android 发送端";
    }

    public string SenderId { get; }
    public string Platform => "android";
    public string DeviceId { get; }

    public string DisplayName { get { lock (_sync) return _displayName; } }

    public async Task<SenderAdapterSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        var peer = _peerProvider();
        LanRemoteState? state = null;
        try { state = await _transport.RefreshAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { state = null; }

        bool online = state is not null;
        lock (_sync)
        {
            _online = online;
            if (state is not null)
            {
                _lastState = state;
                _displayName = string.IsNullOrWhiteSpace(state.DeviceName) ? (_peerProvider()?.Name ?? _displayName) : state.DeviceName;
            }
            else state = _lastState;
        }

        var caps = new HubCapabilities(true, true, true, false, online && state?.CanConnect == true, false);
        string connState = !online || state is null ? "Offline"
            : state.Streaming || state.Active ? "Streaming"
            : state.SessionActive ? "Connecting" : "Idle";
        var sender = new SenderView(
            SenderId,
            DeviceId,
            Platform,
            DisplayName,
            online,
            connState,
            online ? state?.CurrentReceiverId : state?.CurrentReceiverId,
            null,
            caps,
            0,
            online ? null : "安卓发送端离线或状态请求失败。",
            online ? state?.Volume : null,
            online ? state?.CurrentReceiverName : null);

        LanRemoteDevice[] devices = state?.Devices ?? [];
        var receivers = devices.Where(d => d is not null).Select(d => new ReceiverView(
            d.Id,
            d.Name,
            d.Busy || (online && (state!.Streaming || state.Active) && state.CurrentReceiverId == d.Id),
            online && (state!.Streaming || state.Active) && state.CurrentReceiverId == d.Id ? SenderId : null,
            d.IsStereo ? "android-stereo:" + d.Id : null,
            0,
            Busy: d.Busy)).ToArray();

        return new SenderAdapterSnapshot(sender, receivers, null);
    }

    public async Task InitiateConnectAsync(string receiverKey, CancellationToken ct = default)
    {
        RequireOnlineCapability();
        if (string.IsNullOrWhiteSpace(receiverKey))
            throw new WebHubException(400, "invalid_payload", "缺少要连接的音箱标识。");
        await _transport.PostAsync("/v1/connect", new { id = receiverKey, force = false }, ct).ConfigureAwait(false);
    }

    public async Task InitiateTakeoverAsync(string receiverKey, CancellationToken ct = default)
    {
        var snapshot = await SnapshotAsync(ct).ConfigureAwait(false);
        if (!snapshot.Sender.Capabilities.Takeover)
            throw new WebHubException(403, "capability_unsupported", "该安卓设备当前不支持远程直接接管（可能需要手机端确认或未启用 Shizuku 子混合采集）。");
        await _transport.PostAsync("/v1/connect", new { id = receiverKey, force = true }, ct).ConfigureAwait(false);
    }

    public async Task InitiateDisconnectAsync(CancellationToken ct = default)
    {
        RequireOnlineCapability();
        await _transport.PostAsync("/v1/disconnect", null, ct).ConfigureAwait(false);
    }

    public async Task SetVolumeAsync(int volume, CancellationToken ct = default)
    {
        RequireOnlineCapability();
        var snapshot = await SnapshotAsync(ct).ConfigureAwait(false);
        if (snapshot.Sender.ConnectionState != "Streaming")
            throw new WebHubException(409, "sender_not_streaming", "安卓发送端仅在播放中可以调节音箱音量。", false);
        await _transport.PostAsync("/v1/volume", new { value = Math.Clamp(volume, 0, 100) }, ct).ConfigureAwait(false);
    }

    public Task SetMixerGainAsync(string channelId, double gain, CancellationToken ct = default) =>
        throw new WebHubException(400, "capability_unsupported", "安卓发送端不支持网页远程混音器。");

    public Task SetMixerMutedAsync(string channelId, bool muted, CancellationToken ct = default) =>
        throw new WebHubException(400, "capability_unsupported", "安卓发送端不支持网页远程混音器。");

    private void RequireOnlineCapability()
    {
        lock (_sync)
        {
            if (!_online || _lastState is null)
                throw new WebHubException(409, "sender_offline", "安卓发送端离线或未获取到状态，请先刷新。", true);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
