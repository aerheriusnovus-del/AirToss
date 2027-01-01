using AirToss.Core;

namespace AirToss;

public sealed record WindowsBridgeActionResult(string? ErrorCode, string? Message)
{
    public bool Ok => ErrorCode is null;
    public static WindowsBridgeActionResult Success() => new(null, null);
}

public sealed record WindowsBridgeReceiver(string Id, string Name, bool Busy, bool Complete, bool IsStereo, string? StereoGroupId);

public sealed record WindowsBridgeAppChannel(string ChannelId, string DisplayName, bool Active, int Volume, bool Muted);

public sealed record WindowsBridgeState(
    string DeviceId,
    string DisplayName,
    bool Online,
    string ConnectionState,
    string? CurrentReceiverId,
    string? CurrentReceiverName,
    string? SessionId,
    int? Volume,
    string? LastError,
    bool LiveLatencySupported,
    bool MixerAvailable,
    IReadOnlyList<WindowsBridgeReceiver> Receivers,
    IReadOnlyList<WindowsBridgeAppChannel> Channels);

public interface IWindowsSenderBridge
{
    Task<WindowsBridgeState> ReadAsync(CancellationToken ct = default);
    Task<WindowsBridgeActionResult> ConnectAsync(string receiverId, bool forceTakeover, CancellationToken ct = default);
    Task<WindowsBridgeActionResult> DisconnectAsync(CancellationToken ct = default);
    Task<WindowsBridgeActionResult> SetVolumeAsync(int volume, CancellationToken ct = default);
    Task<WindowsBridgeActionResult> SetChannelVolumeAsync(string channelId, int volume, CancellationToken ct = default);
}

public sealed class WindowsSenderAdapter : ISenderAdapter
{
    private readonly IWindowsSenderBridge _bridge;
    private readonly object _sync = new();
    private readonly Dictionary<string, bool> _muted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _lastNonZero = new(StringComparer.OrdinalIgnoreCase);
    private WindowsBridgeState? _lastState;

    public WindowsSenderAdapter(IWindowsSenderBridge bridge, string? senderId = null)
    {
        _bridge = bridge;
        SenderId = string.IsNullOrWhiteSpace(senderId) ? "windows-local" : senderId;
    }

    public string SenderId { get; }
    public string Platform => "windows";
    public string DeviceId { get; private set; } = "windows";
    public string DisplayName { get; private set; } = L.Z("Windows 发送端");

    public async Task<SenderAdapterSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        var state = await _bridge.ReadAsync(ct).ConfigureAwait(false);
        lock (_sync)
        {
            _lastState = state;
            DeviceId = state.DeviceId;
            DisplayName = state.DisplayName;
        }

        var capabilities = new HubCapabilities(
            Connect: state.Online,
            Disconnect: state.Online,
            Volume: state.Online,
            Mixer: state.MixerAvailable,
            Takeover: state.Online,
            LiveLatency: state.Online && state.LiveLatencySupported);

        var sender = new SenderView(
            SenderId,
            state.DeviceId,
            Platform,
            state.DisplayName,
            state.Online,
            state.Online ? state.ConnectionState : "Offline",
            state.CurrentReceiverId,
            state.SessionId,
            capabilities,
            0,
            state.LastError,
            state.Volume,
            state.CurrentReceiverName);

        var receivers = state.Receivers.Select(r => new ReceiverView(
            r.Id,
            r.Name,
            r.Busy || (state.CurrentReceiverId == r.Id && state.ConnectionState is "Streaming" or "Connecting" or "Standby"),
            state.CurrentReceiverId == r.Id && state.ConnectionState != "Idle" ? SenderId : null,
            r.IsStereo ? (string.IsNullOrWhiteSpace(r.StereoGroupId) ? r.Id : r.StereoGroupId) : null,
            0,
            Busy: r.Busy)).ToArray();

        MixerView? mixer = null;
        if (state.MixerAvailable)
        {
            var channels = state.Channels.Select(ch =>
            {
                bool muted = GetMuted(ch);
                string[] ops = ch.Active ? new[] { "gain", "mute" } : Array.Empty<string>();
                return new MixerChannel(ch.ChannelId, ch.DisplayName, ch.Active, ch.Volume, muted, ops);
            }).ToArray();
            mixer = new MixerView(SenderId, channels, 0);
        }

        return new SenderAdapterSnapshot(sender, receivers, mixer);
    }

    public async Task InitiateConnectAsync(string receiverKey, CancellationToken ct = default)
    {
        var result = await _bridge.ConnectAsync(receiverKey, forceTakeover: false, ct).ConfigureAwait(false);
        ThrowIfFailed(result, "connect_failed");
    }

    public async Task InitiateTakeoverAsync(string receiverKey, CancellationToken ct = default)
    {
        var result = await _bridge.ConnectAsync(receiverKey, forceTakeover: true, ct).ConfigureAwait(false);
        ThrowIfFailed(result, "takeover_failed");
    }

    public async Task InitiateDisconnectAsync(CancellationToken ct = default)
    {
        var result = await _bridge.DisconnectAsync(ct).ConfigureAwait(false);
        ThrowIfFailed(result, "disconnect_failed");
    }

    public async Task SetVolumeAsync(int volume, CancellationToken ct = default)
    {
        if (volume is < 0 or > 100)
            throw new WebHubException(400, "invalid_payload", L.Z("音量必须在 0–100 之间。"));
        var result = await _bridge.SetVolumeAsync(volume, ct).ConfigureAwait(false);
        ThrowIfFailed(result, "volume_unavailable");
    }

    public async Task SetMixerGainAsync(string channelId, double gain, CancellationToken ct = default)
    {
        int target = (int)Math.Round(Math.Clamp(gain, 0, 100));
        await ApplyChannelVolumeAsync(channelId, target, ct).ConfigureAwait(false);
        lock (_sync) _muted[channelId] = target == 0;
    }

    public async Task SetMixerMutedAsync(string channelId, bool muted, CancellationToken ct = default)
    {
        int target;
        lock (_sync)
            target = muted ? 0 : (_lastNonZero.GetValueOrDefault(channelId, 80) is > 0 and var n ? n : 80);
        await ApplyChannelVolumeAsync(channelId, target, ct).ConfigureAwait(false);
        lock (_sync) _muted[channelId] = muted;
    }

    private async Task ApplyChannelVolumeAsync(string channelId, int targetVolume, CancellationToken ct)
    {
        var before = await _bridge.ReadAsync(ct).ConfigureAwait(false);
        var channel = before.Channels.FirstOrDefault(c => string.Equals(c.ChannelId, channelId, StringComparison.Ordinal))
            ?? throw new WebHubException(404, "channel_not_found", L.Z("未找到混音器通道。"));
        if (!channel.Active)
            throw new WebHubException(409, "channel_unavailable", L.Z("混音器通道「{0}」当前不可用（应用未在运行或未输出音频）。", channel.DisplayName), true);

        var result = await _bridge.SetChannelVolumeAsync(channelId, targetVolume, ct).ConfigureAwait(false);
        ThrowIfFailed(result, "mixer_apply_failed", 409);

        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var after = await _bridge.ReadAsync(ct).ConfigureAwait(false);
            var confirmed = after.Channels.FirstOrDefault(c => string.Equals(c.ChannelId, channelId, StringComparison.Ordinal));
            if (confirmed is not null && confirmed.Active && Math.Abs(confirmed.Volume - targetVolume) < 0.5)
            {
                if (targetVolume > 0) lock (_sync) _lastNonZero[channelId] = targetVolume;
                return;
            }
            await Task.Delay(80, ct).ConfigureAwait(false);
        }
        throw new WebHubException(504, "confirmation_timeout", L.Z("通道「{0}」的修改尚未获得发送端确认，请刷新实际状态。", channel.DisplayName), true);
    }

    private bool GetMuted(WindowsBridgeAppChannel ch)
    {
        lock (_sync) return _muted.TryGetValue(ch.ChannelId, out bool m) ? m : ch.Muted || ch.Volume == 0;
    }

    private static void ThrowIfFailed(WindowsBridgeActionResult result, string fallbackCode, int defaultStatus = 502)
    {
        if (result.Ok) return;
        string code = result.ErrorCode ?? fallbackCode;
        int status = code switch
        {
            "OccupiedConflict" => 409,
            "channel_unavailable" or "volume_unavailable" or "mixer_apply_failed" => 409,
            "channel_not_found" or "receiver_not_found" => 404,
            "sender_offline" => 409,
            _ => defaultStatus
        };
        throw new WebHubException(status, code == fallbackCode ? "engine_failed" : code,
            string.IsNullOrWhiteSpace(result.Message) ? L.Z("发送端执行失败。") : result.Message);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
