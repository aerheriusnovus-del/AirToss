using AirToss.Core;

namespace AirToss;

internal sealed partial class TrayHost : ILanControlHandler
{
    readonly object lanListsLock = new();

    List<T> SafeCopyList<T>(List<T>? source)
    {
        if (source is null) return [];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                lock (lanListsLock)
                    return source.Where(x => x is not null).ToList()!;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or IndexOutOfRangeException or NullReferenceException)
            {
                Thread.Sleep(5);
            }
        }
        try { lock (lanListsLock) return source.ToList(); }
        catch { return []; }
    }

    void EnsureLanIdentity()
    {
        bool changed = false;
        if (string.IsNullOrWhiteSpace(settings.LanDeviceId))
        {
            settings.LanDeviceId = Guid.NewGuid().ToString("N");
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(settings.LanDeviceName))
        {
            settings.LanDeviceName = Environment.MachineName;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(settings.LanPairingPin) || settings.LanPairingPin.Length != 6)
        {
            settings.LanPairingPin = LanControlAuth.GeneratePin();
            changed = true;
        }
        if (changed) PersistSettings();
    }

    void StartLanControl()
    {
        if (lanServer is not null) return;
        lanServer = new LanControlServer(
            this,
            msg => Post(() => journal.Add("提醒", L.Z("局域网中控未启动"), msg)));
        if (lanServer.Port > 0) lanPeers.StartBeacon();
    }

    void StopLanControl()
    {
        lanPeers.StopBeacon();
        lanServer?.Dispose();
        lanServer = null;
    }

    LanControlView BuildLanControlView() => new(
        settings.LanControlEnabled,
        settings.LanDeviceId,
        settings.LanDeviceName,
        lanServer?.Port ?? LanControlProtocol.ControlPort,
        LanPeerManager.LocalIpv4Addresses(),
        settings.LanPairingPin,
        SafeCopyList(settings.LanPairedClients).Count,
        lanPeers.BuildSnapshots(SafeCopyList(settings.LanSavedPeers)));

    string ILanControlHandler.DeviceId => settings.LanDeviceId;
    string ILanControlHandler.DeviceName => settings.LanDeviceName;
    string ILanControlHandler.Platform => "windows";
    string ILanControlHandler.ExpectedPin => settings.LanPairingPin;

    IReadOnlyList<LanPairedClient> ILanControlHandler.GetPairedClients() =>
        SafeCopyList(settings.LanPairedClients).ToArray();

    LanPairedClient ILanControlHandler.AddPairedClient(LanPairedClient client)
    {
        if (closing || window.IsDisposed)
            throw new InvalidOperationException(L.Z("AirToss 正在关闭，无法保存配对。"));

        LanPairedClient? added = null;
        Exception? failure = null;
        if (InvokeRequiredOnWindow())
        {
            var done = new ManualResetEventSlim(false);
            Post(() =>
            {
                try
                {
                    lock (lanListsLock) added = UpsertLanClient(client);
                }
                catch (Exception e) { failure = e; }
                finally { try { done.Set(); } catch (ObjectDisposedException) { } }
            });
            if (!done.Wait(TimeSpan.FromSeconds(3)))
                throw new TimeoutException(L.Z("保存配对信息超时，未签发访问令牌。"));
            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        else
        {
            lock (lanListsLock) added = UpsertLanClient(client);
        }
        return added ?? throw new InvalidOperationException(L.Z("配对信息未能保存。"));
    }

    bool InvokeRequiredOnWindow() => !window.IsDisposed && window.InvokeRequired;

    LanPairedClient UpsertLanClient(LanPairedClient client)
    {
        settings.LanPairedClients.RemoveAll(c => string.Equals(c.ClientId, client.ClientId, StringComparison.OrdinalIgnoreCase));
        settings.LanPairedClients.Add(client);
        PersistSettings();
        revision++;
        journal.Add("中控", L.Z("已授权局域网设备 {0}（{1}）", client.Name, client.Platform));
        return client;
    }

    LanRemoteState ILanControlHandler.GetState() =>
        InvokeRequiredOnWindow() ? (LanRemoteState)window.Invoke(BuildLanRemoteState) : BuildLanRemoteState();

    LanRemoteState BuildLanRemoteState()
    {
        var s = session.Snapshot;
        var id = s.Receiver?.Id;
        var devices = Devices()
            .Where(d => d.Complete)
            .Select(d => new LanRemoteDevice(d.Id, d.Name, d.IsBusy && !(s.IsActive && id == d.Id), d.IsGroup))
            .ToArray();
        int latencyMs = settings.Latency(id ?? settings.LastReceiverId ?? "");
        bool streaming = s.State == PlaybackState.Streaming;
        bool liveLatency = s.State is PlaybackState.Streaming or PlaybackState.Standby
            && session.CanSmoothLatency(latencyMs);
        long packetsSent = 0;
        var members = s.Diagnostics?.Transport?.Members;
        if (members is { Count: > 0 })
        {
            var counts = members.Where(m => m.PacketsSent is not null).Select(m => Math.Max(0L, m.PacketsSent ?? 0L)).ToArray();
            if (counts.Length > 0) packetsSent = counts.Min();
        }
        return new LanRemoteState(
            settings.LanDeviceId,
            settings.LanDeviceName,
            "windows",
            streaming,
            Journal.Label(s.State),
            id,
            s.Receiver?.Name,
            id == null ? null : sync.WindowsTarget(id),
            latencyMs,
            devices,
            CanConnect: true,
            LiveLatency: liveLatency,
            CanRequestConnect: true,
            Streaming: streaming,
            SessionActive: s.IsActive,
            PacketsSent: packetsSent,
            TargetLatencyMs: latencyMs,
            AppliedLatencyMs: s.LatencyTransition?.EstimatedEffectiveMs is { } estimated
                ? (int)Math.Round(estimated)
                : latencyMs,
            StateRevision: s.ControlRevision,
            TransitionId: s.LatencyTransition?.RequestId,
            EstimatedEffectiveMs: s.LatencyTransition?.EstimatedEffectiveMs is { } estMs ? (int)Math.Round(estMs) : null,
            LastStableEffectiveMs: s.LatencyTransition?.LastStableEffectiveMs is { } lastStable ? (int)Math.Round(lastStable) : null,
            EstimateQuality: s.LatencyTransition?.EstimateQuality ?? "unknown",
            LatencyState: s.LatencyTransition?.State ?? "Idle",
            JobId: s.LatencyTransition?.JobId);
    }


    async Task<string?> ILanControlHandler.ConnectAsync(string? receiverId, bool force)
    {
        var reply = await Dispatch(new Command("connect", receiverId, force ? 1 : 0)).ConfigureAwait(false);
        if (reply.Error is not null) return reply.Error;
        var after = session.Snapshot;
        if (after.IsActive) return null;
        if (after.State == PlaybackState.Error && !string.IsNullOrWhiteSpace(after.Message)) return after.Message;
        var targetId = receiverId ?? settings.LastReceiverId;
        var target = Devices().FirstOrDefault(d => d.Complete && d.Id == targetId);
        if (!force && settings.AvoidBusySpeaker && target?.IsBusy == true)
            return L.Z("{0} 正被其他设备使用，已避让未连接（如需强制接管请传 force=true）。", target.Name);
        return null;
    }

    async Task<string?> ILanControlHandler.DisconnectAsync()
    {
        var reply = await Dispatch(new Command("stop")).ConfigureAwait(false);
        return reply.Error;
    }

    async Task<string?> ILanControlHandler.ReleaseForHandoffAsync(string? receiverId)
    {
        var activeId = session.Snapshot.Receiver?.Id;
        if (!session.Snapshot.IsActive && activeId == null) return null;
        if (!string.IsNullOrEmpty(receiverId) && activeId != null && !string.Equals(activeId, receiverId, StringComparison.OrdinalIgnoreCase))
        {
            return L.Z("原设备现已连接另一台音箱，请重新发起接力。");
        }
        var reply = await Dispatch(new Command("stop")).ConfigureAwait(false);
        return reply.Error;
    }

    async Task<string?> ILanControlHandler.SetVolumeAsync(int volume)
    {
        var reply = await Dispatch(new Command("volume", Value: Math.Clamp(volume, 0, 100))).ConfigureAwait(false);
        return reply.Error;
    }

    async Task<string?> ILanControlHandler.ToggleMuteAsync()
    {
        var reply = await Dispatch(new Command("mute")).ConfigureAwait(false);
        return reply.Error;
    }

    async Task<string?> ILanControlHandler.SetLatencyAsync(int latencyMs)
    {
        var reply = await Dispatch(new Command("latency", Value: Math.Clamp(latencyMs, 0, 2000))).ConfigureAwait(false);
        return reply.Error;
    }

    readonly HubEventRing hubEventRing = new(256);

    HubEventBatch ILanControlHandler.GetEventBatch(long afterEventId) => hubEventRing.ReadAfter(afterEventId);

    async Task<LanLatencyOutcome> ILanControlHandler.SetLatencyWithOptionsAsync(int latencyMs, string? requestId, long? expectedRevision)
    {
        var reply = await Dispatch(new Command("latency", Value: Math.Clamp(latencyMs, 0, 2000), RequestId: requestId, ExpectedRevision: expectedRevision)).ConfigureAwait(false);
        return new LanLatencyOutcome(reply.Error, reply.Conflict, reply.CurrentRevision);
    }
}
