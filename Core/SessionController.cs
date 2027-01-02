using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
namespace AirToss.Core;

public enum PlaybackState { Idle, Connecting, Streaming, Standby, Pairing, Error }
public sealed record StreamMetrics(
    double? CaptureToSendP95 = null,
    double? MaxQueueAge = null,
    long? Underruns = null,
    long? DroppedFrames = null,
    int? InputRate = null,
    double? SilenceSeconds = null,
    double? BufferedQueueMs = null,
    double? AppliedExtraMs = null,
    double? ExtraTargetMs = null,
    double? ReceiverLatencyMs = null,
    double? AlgorithmLatencyMs = null,
    double? EstimatedEffectiveMs = null,
    long? CaptureDiscontinuities = null,
    double? SmoothMinMs = null);
public sealed record SessionSnapshot(PlaybackState State, Receiver? Receiver = null, string Message = "", StreamMetrics? Metrics = null, int TargetLatency = 0, PlaybackDiagnostics? Diagnostics = null, int StreamRate = 0, DeviceVolumeState? DeviceVolume = null, string? ConnectionId = null, string? CaptureEndpointId = null, LatencyTransitionInfo? LatencyTransition = null, EngineCapabilities? EngineCapabilities = null, DelayTransitionReport? LastTransitionReport = null, long ControlRevision = 0)
{
    public bool IsActive => State is PlaybackState.Connecting or PlaybackState.Streaming or PlaybackState.Standby or PlaybackState.Pairing;
}
public sealed record SessionTiming(TimeSpan Connect, TimeSpan Read, TimeSpan Pin, TimeSpan Retry)
{
    public static SessionTiming Default { get; } = new(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(1));
}
public sealed class SessionController(IEngineFactory factory, IAudioService audio, Action<string>? log = null, SessionTiming? timing = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly object _sync = new();
    private readonly SessionTiming _timing = timing ?? SessionTiming.Default;
    private CancellationTokenSource? _lifetime;
    private Task? _work;
    private IEngineConnection? _connection;
    private string? _sessionId;
    private string? _captureEndpointId;
    private int _experimentalBaseLatency;
    private AppSettings _settings = new();
    private Receiver? _receiver;
    private bool _forceTakeover;
    private long _generation;
    private bool _muted;
    private DeviceVolumeState _deviceVolume = new();
    private long _volumeSequence;
    private CancellationTokenSource? _volumeEdit;
    private long? _volumeSendDue;
    private long? _volumeLastSentAt;
    private long _volumeRequestedAt;
    private bool _volumeControlKnown;
    private PlaybackDiagnostics _diagnostics = new();
    private readonly Dictionary<string, EngineNotice> _warnings = [];
    private SessionSnapshot _snapshot = new(PlaybackState.Idle);
    private EngineCapabilities _caps = EngineCapabilities.Legacy;
    private LatencyTransitionInfo _transition = new();
    private string? _activeRequestId;
    private string? _startCommandId;
    private DelayTransitionReport? _lastReport;
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pendingCommands = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _latencySerial = new(1, 1);
    private readonly LatencyJobTracker _jobs = new();
    private long _controlRevision;
    private PlaybackState? _revState;
    private string? _revConnectionId;
    private int? _revTarget;
    private string? _revPolicy;
    private DateTime? _lastEstimateAtUtc;
    private string? _startupFallbackReason;

    public SessionSnapshot Snapshot { get { lock (_sync) return _snapshot; } }
    public event Action<SessionSnapshot>? Changed;
    public event Action<SessionSnapshot>? Ended;
    public bool Muted => _muted;

    public bool CanSmoothLatency(int targetMs)
    {
        lock (_sync)
        {
            if (_receiver is null) return false;
            return TransitionPlanner.Plan(targetMs, _settings.LatencySmoothProfile, _experimentalBaseLatency,
                true, true, _snapshot.State, _caps).Kind == LatencyPlanKind.Smooth;
        }
    }

    public async Task SetDeviceVolumeAsync(string receiverId, int value, int debounceMilliseconds = 200, bool immediateFirst = false)
    {
        CancellationToken token;
        long sequence, epoch, requestedAt;
        lock (_sync)
        {
            if (_receiver?.Id != receiverId || !_volumeControlKnown || _snapshot.State is not (PlaybackState.Streaming or PlaybackState.Standby)) return;
            _volumeEdit?.Cancel(); _volumeEdit?.Dispose();
            _volumeEdit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime!.Token);
            token = _volumeEdit.Token; sequence = ++_volumeSequence; epoch = _generation;
            _volumeRequestedAt = requestedAt = Stopwatch.GetTimestamp();
            var interval = (long)(Math.Clamp(debounceMilliseconds, 0, 1000) * (double)Stopwatch.Frequency / 1000);
            _volumeSendDue ??= immediateFirst
                ? Math.Max(_volumeRequestedAt, (_volumeLastSentAt ?? (_volumeRequestedAt - interval)) + interval)
                : _volumeRequestedAt + interval;
            _deviceVolume = _deviceVolume.Begin(Math.Clamp(value, 0, 100), sequence);
        }
        PublishCurrent(epoch);
        try
        {
            double remainingMilliseconds;
            lock (_sync) remainingMilliseconds = Math.Max(0, ((_volumeSendDue ?? Stopwatch.GetTimestamp()) - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency);
            await Task.Delay(TimeSpan.FromMilliseconds(remainingMilliseconds), token).ConfigureAwait(false);
            await _serial.WaitAsync(token).ConfigureAwait(false);
            try
            {
                IEngineConnection? connection; string? session;
                lock (_sync)
                {
                    if (epoch != _generation || sequence != _deviceVolume.Sequence) return;
                    connection = _connection; session = _sessionId;
                    _volumeSendDue = null;
                    if (connection is not null && session is not null) _volumeLastSentAt = Stopwatch.GetTimestamp();
                }
                if (connection is null || session is null) return;
                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                writeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                await connection.SendAsync(session, "set_device_volume", new { volume = Math.Clamp(value, 0, 100), sequence }, writeTimeout.Token).ConfigureAwait(false);
                log?.Invoke($"Device volume sent: sequence={sequence}, target={Math.Clamp(value, 0, 100)}%, input-to-engine={Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds:F0}ms.");
            }
            finally { _serial.Release(); }
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            lock (_sync)
            {
                if (epoch != _generation || sequence != _deviceVolume.Sequence || _deviceVolume.Target is null) return;
                _deviceVolume = _deviceVolume.Timeout();
            }
            log?.Invoke($"Device volume confirmation timed out: sequence={sequence}; further user edits remain enabled.");
            PublishCurrent(epoch);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            lock (_sync)
            {
                if (epoch != _generation || sequence != _deviceVolume.Sequence) return;
                _deviceVolume = _deviceVolume.Timeout() with { Available = false };
            }
            log?.Invoke($"Device volume command failed: {error.Message}");
            PublishCurrent(epoch);
        }
    }

    private void PublishCurrent(long epoch)
    {
        lock (_sync) { if (epoch == _generation) Publish(epoch, _snapshot.State, _snapshot.Message); }
    }

    private string RestartSignature(Receiver receiver, AppSettings settings) => $"{receiver.TransportKey}|{settings.EffectiveEndpoint}|{settings.StreamSampleRate}|{settings.NetworkProtectionProfile}";

    public LatencyJob? GetLatencyJob(string id) => _jobs.Get(id);

    public async Task StartAsync(Receiver receiver, AppSettings settings, bool forceTakeover = false)
    {
        if (!receiver.Complete) throw new InvalidOperationException(L.Get("Both stereo pair members must be online."));
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            await StartLockedAsync(receiver, settings, null, forceTakeover).ConfigureAwait(false);
        }
        finally { _serial.Release(); }
    }

    public async Task PairAsync(Receiver receiver, AppSettings settings, Func<Receiver, CancellationToken, Task<string?>> requestPin)
    {
        if (!receiver.Complete) throw new InvalidOperationException(L.Get("Wait until both stereo pair members are online before pairing."));
        await _serial.WaitAsync().ConfigureAwait(false);
        try { await StartLockedAsync(receiver, settings, requestPin, false).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private async Task StartLockedAsync(Receiver receiver, AppSettings settings, Func<Receiver, CancellationToken, Task<string?>>? requestPin, bool forceTakeover, string? fallbackReason = null)
    {
        if (requestPin is null && Snapshot.State == PlaybackState.Streaming) await FadeOutAsync().ConfigureAwait(false);
        await StopLockedAsync().ConfigureAwait(false);
        _startupFallbackReason = fallbackReason;
        _settings = settings.Clone(); _receiver = receiver; _forceTakeover = forceTakeover;
        _captureEndpointId = _settings.EffectiveEndpoint ?? await audio.GetDefaultEndpointIdAsync().ConfigureAwait(false)
            ?? throw new IOException("No active Windows playback endpoint.");
        log?.Invoke($"Capture endpoint bound: {_captureEndpointId}, mode={_settings.CaptureMode}.");
        if (_settings.SyncWindowsVolume) await audio.PrepareVolumeAsync(_captureEndpointId).ConfigureAwait(false);
        var epoch = ++_generation;
        lock (_sync)
        {
            _diagnostics = new(); _warnings.Clear(); _snapshot = new(PlaybackState.Idle);
            _transition = new LatencyTransitionInfo("Idle"); _activeRequestId = null; _startCommandId = null;
            _lastEstimateAtUtc = null;
            BumpControlRevisionLocked();
        }
        _lifetime = new();
        var cancellation = _lifetime.Token;
        Publish(epoch, requestPin is null ? PlaybackState.Connecting : PlaybackState.Pairing);
        _work = Task.Run(async () =>
        {
            try
            {
                if (requestPin is not null) await PairMembersAsync(receiver, requestPin, epoch, cancellation).ConfigureAwait(false);
                await RunStreamAsync(receiver, epoch, cancellation).ConfigureAwait(false);
            }
            catch (PairCancelledException) { }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) { log?.Invoke(error.ToString()); await RestoreAudioAsync().ConfigureAwait(false); Publish(epoch, PlaybackState.Error, error.Message); }
            finally {
                await RestoreAudioAsync().ConfigureAwait(false);
                lock(_sync){if(epoch==_generation && !cancellation.IsCancellationRequested)Ended?.Invoke(_snapshot);}
            }
        }, CancellationToken.None);
    }

    public async Task StopAsync(bool fade = false)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            if (fade) await FadeOutAsync().ConfigureAwait(false);
            await StopLockedAsync().ConfigureAwait(false);
            _receiver = null;
            Publish(_generation, PlaybackState.Idle);
        }
        finally { _serial.Release(); }
    }

    private async Task FadeOutAsync()
    {
        int ms = _settings.OutputFadeMs;
        if (ms is not (80 or 120 or 200) || Snapshot.State != PlaybackState.Streaming || _muted) return;
        IEngineConnection? connection;
        string? session;
        lock (_sync) { connection = _connection; session = _sessionId; }
        if (connection == null || session == null) return;
        try
        {
            using var timeout = new CancellationTokenSource(150);
            await connection.SendAsync(session, "fade_out", new { ms }, timeout.Token).ConfigureAwait(false);
            await Task.Delay(ms + 60).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException or ObjectDisposedException) { }
    }

    private async Task StopLockedAsync()
    {
        lock (_sync) { ++_generation; _volumeEdit?.Cancel(); _volumeEdit?.Dispose(); _volumeEdit = null; _deviceVolume = new(); _volumeSendDue = null; _volumeLastSentAt = null; _volumeControlKnown = false; }
        FailPendingCommands(L.Z("会话已结束"));
        if (_lifetime is not null) await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_work is not null) await _work.ConfigureAwait(false);
        _lifetime?.Dispose(); _lifetime = null; _work = null;
        await RestoreAudioAsync().ConfigureAwait(false);
        _captureEndpointId = null;
    }

    public async Task UpdateSettingsAsync(AppSettings settings, string? origin = null, string? requestId = null, long? expectedRevision = null)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            var old = _settings;
            long epoch = _generation;
            lock (_sync)
            {
                if (expectedRevision is { } expected && expected != _controlRevision)
                    throw new HubRevisionConflictException(expected, _controlRevision);
                _settings = settings.Clone();
            }
            bool restartChanged = _receiver is { } current && RestartSignature(current, old) != RestartSignature(current, settings);
            if (!restartChanged && _receiver is { } active && Snapshot.State is (PlaybackState.Streaming or PlaybackState.Standby) &&
                (old.Latency(active.Id) != settings.Latency(active.Id) || old.LatencySmoothProfile != settings.LatencySmoothProfile))
            {
                EngineCapabilities caps; int baseLatency; IEngineConnection? connection; string? session; CancellationToken lifetimeToken;
                lock (_sync)
                {
                    caps = _caps; baseLatency = _experimentalBaseLatency;
                    connection = _connection; session = _sessionId;
                    lifetimeToken = _lifetime?.Token ?? CancellationToken.None;
                }
                if (old.Latency(active.Id) == settings.Latency(active.Id) && settings.LatencySmoothProfile == "instant")
                {
                    await ApplyLocalAudioChangesAsync(old, settings).ConfigureAwait(false);
                    PublishCurrent(epoch);
                    return;
                }
                int targetLatency = settings.Latency(active.Id);
                var plan = TransitionPlanner.Plan(targetLatency, settings.LatencySmoothProfile, baseLatency,
                    endpointUnchanged: true, sampleRateUnchanged: true, state: Snapshot.State, caps: caps);
                int preferredBaseLatency = settings.SessionBaseLatency(targetLatency, caps.LatencyTransitionVersion);
                double? smoothMinMs = Snapshot.LatencyTransition?.SmoothMinMs ?? Snapshot.Metrics?.SmoothMinMs;
                if (plan.Kind == LatencyPlanKind.Smooth && preferredBaseLatency < baseLatency &&
                    smoothMinMs is { } minMs && targetLatency < minMs - 1.5)
                {
                    log?.Invoke($"Latency {targetLatency}ms is below the current smooth floor {minMs:F1}ms with base {baseLatency}ms; rebuilding with speaker base {preferredBaseLatency}ms (non-seamless).");
                    lock (_sync) BumpControlRevisionLocked();
                    await StartLockedAsync(active, settings, null, forceTakeover: false,
                        fallbackReason: L.Z("目标低于当前基座平滑下限，降低音箱基座缓冲以支持更低延迟")).ConfigureAwait(false);
                    return;
                }
                if (plan.Kind == LatencyPlanKind.Smooth && connection is not null && session is not null)
                {
                    string originLabel = origin ?? (settings.AdaptiveEnabled ? "adaptive" : "manual");
                    await RequestSmoothLatencyAsync(connection, session, active, settings, old.Latency(active.Id), plan.ExtraMs, baseLatency, originLabel, lifetimeToken, epoch, requestId).ConfigureAwait(false);
                    await ApplyLocalAudioChangesAsync(old, settings).ConfigureAwait(false);
                    PublishCurrent(epoch);
                    return;
                }
                if (plan.Kind == LatencyPlanKind.Reconfigure)
                {
                    log?.Invoke($"Latency change uses non-seamless fallback rebuild: {plan.Reason}.");
                    lock (_sync) BumpControlRevisionLocked();
                    await StartLockedAsync(active, settings, null, forceTakeover: false, fallbackReason: plan.Reason).ConfigureAwait(false);
                    return;
                }
            }
            if (Snapshot.State == PlaybackState.Connecting && !restartChanged)
            {
                await ApplyLocalAudioChangesAsync(old, settings).ConfigureAwait(false);
                PublishCurrent(epoch);
                return;
            }
            if (_receiver is { } receiver && Snapshot.IsActive && Snapshot.State != PlaybackState.Pairing && restartChanged)
                await StartLockedAsync(receiver, settings, null, forceTakeover: false).ConfigureAwait(false);
            else
                await ApplyLocalAudioChangesAsync(old, settings).ConfigureAwait(false);
        }
        finally { _serial.Release(); }
    }

    private async Task ApplyLocalAudioChangesAsync(AppSettings old, AppSettings settings)
    {
        if (!settings.MuteWhileStreaming || (old.MuteWhileStreaming && !settings.MuteWhileStreaming)) await RestoreAudioAsync().ConfigureAwait(false);
        else if (settings.MuteWhileStreaming && Snapshot.State is PlaybackState.Streaming or PlaybackState.Standby) await audio.MuteAsync(_captureEndpointId).ConfigureAwait(false);
        await SendGainAsync().ConfigureAwait(false);
    }

    private static double EstimateInitialEtaMs(int oldTarget, int newTarget, string profile)
    {
        double maxDelta = profile switch { "gentle" => 0.012, "quality" => 0.025, "fast" => 0.10, "resample" => 0.05, _ => 0.05 };
        double deltaSeconds = Math.Abs(newTarget - oldTarget) / 1000.0;
        return deltaSeconds / (maxDelta * 0.94) * 1000.0 + 400;
    }

    private async Task RequestSmoothLatencyAsync(
        IEngineConnection connection, string session, Receiver receiver, AppSettings settings, int oldTarget, int extraMs,
        int baseLatency, string origin, CancellationToken lifetimeToken, long epoch, string? callerRequestId = null)
    {
        string requestId = string.IsNullOrWhiteSpace(callerRequestId) ? Guid.NewGuid().ToString("N") : callerRequestId!;
        string payloadKey = $"{extraMs}|{settings.LatencySmoothProfile}|{baseLatency}|{settings.Latency(receiver.Id)}";
        string command;
        lock (_sync) command = _caps.LatencyTransitionVersion >= 1 ? "set_latency" : "experimental_delay";
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        bool serialHeld = false;
        try
        {
            await _latencySerial.WaitAsync(timeout.Token).ConfigureAwait(false);
            serialHeld = true;
            var begin = _jobs.TryBegin(requestId, payloadKey, session);
            if (begin.Kind == LatencyBeginKind.Conflict)
                throw new InvalidOperationException(L.Z("同一 requestId 已用于不同的延迟参数，请更换 requestId 后重试。"));
            if (begin.Kind == LatencyBeginKind.DuplicateExisting)
            {
                log?.Invoke($"Duplicate latency requestId replayed idempotently (no engine command resent): request={requestId}, job={begin.Job.JobId}, state={begin.Job.State}.");
                return;
            }

            string? previousActive;
            lock (_sync)
            {
                if (epoch != _generation || !ReferenceEquals(_connection, connection) || _sessionId != session)
                    return;
                previousActive = _activeRequestId;
            }
            if (previousActive is { Length: > 0 } prevId && prevId != requestId)
                _jobs.UpdateState(prevId, "Superseded", supersededBy: requestId);

            var report = new DelayTransitionReport(
                requestId, session, DateTime.UtcNow, origin, oldTarget, settings.Latency(receiver.Id), baseLatency, extraMs,
                settings.LatencySmoothProfile, InitialExtraMs: Snapshot.Metrics?.AppliedExtraMs, UnderrunsAtStart: Snapshot.Metrics?.Underruns,
                JobId: begin.Job.JobId);

            _jobs.UpdateState(requestId, "Running");
            lock (_sync)
            {
                _pendingCommands[requestId] = tcs;
                _activeRequestId = requestId;
                _lastReport = report;
                BumpControlRevisionLocked();
                SetTransitionLocked(_transition with
                {
                    State = "Transitioning",
                    RequestId = requestId,
                    JobId = begin.Job.JobId,
                    FromMs = _transition.EstimatedEffectiveMs ?? oldTarget,
                    TargetExtraMs = extraMs,
                    TargetTotalMs = settings.Latency(receiver.Id),
                    FailureReason = null,
                    SupersededBy = null,
                    EtaMs = EstimateInitialEtaMs(oldTarget, settings.Latency(receiver.Id), settings.LatencySmoothProfile)
                });
            }
            Publish(epoch, Snapshot.State, Snapshot.Message);
            try
            {
                object parameters = command == "set_latency"
                    ? new { extra_ms = extraMs, request_id = requestId, profile = settings.LatencySmoothProfile }
                    : new { extra_ms = extraMs };
                await connection.SendAsync(session, command, parameters, timeout.Token, requestId).WaitAsync(timeout.Token).ConfigureAwait(false);
                var reply = await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (reply.Text("event") == "error")
                {
                    string reason = reply.Text("message", L.Z("引擎拒绝了延迟命令"));
                    _jobs.UpdateState(requestId, "Failed", reason);
                    lock (_sync)
                    {
                        if (_activeRequestId == requestId) _activeRequestId = null;
                        _lastReport = report with { Status = "failed", FailureReason = reason, SettledAtUtc = DateTime.UtcNow };
                        SetTransitionLocked(_transition with { FailureReason = reason });
                    }
                    log?.Invoke($"Latency command rejected by engine (stream kept alive): {reason}");
                }
                else
                {
                    string algorithm = reply.Text("algorithm", _transition.Algorithm ?? (settings.LatencySmoothProfile == "resample" ? "resample" : "time_stretch"));
                    _jobs.UpdateState(requestId, "Running");
                    lock (_sync)
                    {
                        if (_activeRequestId == requestId)
                            SetTransitionLocked(_transition with { Algorithm = algorithm, State = "Transitioning" });
                        _lastReport = report with { Status = "accepted", AcceptedAtUtc = DateTime.UtcNow, Algorithm = algorithm };
                    }
                    log?.Invoke($"Latency transition accepted: request={requestId}, job={begin.Job.JobId}, extra={extraMs}ms, base={baseLatency}ms, algorithm={algorithm}.");
                }
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                string reason = lifetimeToken.IsCancellationRequested ? L.Z("会话已取消") : L.Z("命令发送或确认超时（音频保持播放，可沿用 requestId 查询任务）");
                _jobs.UpdateState(requestId, lifetimeToken.IsCancellationRequested ? "Cancelled" : "Failed", reason);
                lock (_sync)
                {
                    _pendingCommands.Remove(requestId);
                    if (_activeRequestId == requestId) _activeRequestId = null;
                    _lastReport = report with { Status = "failed", FailureReason = reason };
                    SetTransitionLocked(_transition with { FailureReason = reason });
                }
                log?.Invoke($"Latency command failed without restarting stream: {reason} ({error.GetType().Name})");
            }
        }
        catch (OperationCanceledException) when (!lifetimeToken.IsCancellationRequested)
        {
            log?.Invoke($"Latency transition serialization wait timed out without sending (request={requestId}); stream unaffected.");
        }
        finally
        {
            if (serialHeld) _latencySerial.Release();
        }
    }

    public async Task SetMutedAsync(bool muted)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try { _muted = muted; await SendGainAsync().ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private double Gain(Receiver receiver) => _muted ? 0 : _settings.Gain(receiver.Id);

    private async Task SendGainAsync()
    {
        IEngineConnection? connection; string? session;
        lock (_sync) { connection = _connection; session = _sessionId; }
        if (connection is null || session is null || _receiver is null || Snapshot.State == PlaybackState.Pairing) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await connection.SendAsync(session, "set_gain", new { gain = Gain(_receiver) }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { log?.Invoke(L.Format("Volume command deferred to the next session: {0}", error.Message)); }
    }

    private async Task<EngineCapabilities> NegotiateAsync(IEngineConnection connection, string session, CancellationToken cancellation)
    {
        string id = Guid.NewGuid().ToString("N");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await connection.SendAsync(session, "hello", new { }, timeout.Token, id).WaitAsync(timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var item = await connection.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (item is null) return EngineCapabilities.Legacy;
                var root = item.Value;
                if (root.Text("event") == "hello" && root.Text("id") == id)
                {
                    var caps = EngineCapabilities.Parse(root);
                    log?.Invoke($"Engine capabilities negotiated: latency_transition_version={caps.LatencyTransitionVersion}, max_extra_ms={caps.MaxExtraMs}, preroll={caps.SupportsPreroll}, algorithms={string.Join(",", caps.Algorithms)}.");
                    return caps;
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException or TimeoutException && !cancellation.IsCancellationRequested)
        {
            log?.Invoke($"Engine hello negotiation unavailable ({error.GetType().Name}); falling back to legacy controls.");
            return EngineCapabilities.Legacy;
        }
    }

    private async Task RunStreamAsync(Receiver receiver, long epoch, CancellationToken cancellation)
    {
        var attempts = 0;
        while (!cancellation.IsCancellationRequested)
        {
            var startedAt = 0L;
            try
            {
                var settings = _settings;
                var peers = new List<object>();
                string? volumeHost = null;
                foreach (var member in receiver.Peers.OrderByDescending(p => p.IsLeader))
                {
                    var host = await ResolveAsync(member.Address, cancellation).ConfigureAwait(false);
                    volumeHost ??= host;
                    peers.Add(new { host, port = member.Port, codecs = member.Codecs.Select(x => (int)x).ToArray() });
                }
                await using var connection = factory.Open();
                var session = Guid.NewGuid().ToString("N");
                SetConnection(connection, session);
                try
                {
                    lock (_sync) { if (epoch == _generation) { _diagnostics = _diagnostics with { Transport = null, Warnings = [] }; _warnings.Clear(); _deviceVolume = new(); _volumeEdit?.Cancel(); _volumeSendDue = null; _volumeLastSentAt = null; _volumeControlKnown = false; _snapshot = _snapshot with { Metrics = null }; } }
                    Publish(epoch, PlaybackState.Connecting, attempts > 0 ? L.Format("Reconnecting ({0}/{1})", attempts, settings.MaxReconnectAttempts) : L.Get("Connecting…"));

                    var caps = await NegotiateAsync(connection, session, cancellation).ConfigureAwait(false);
                    lock (_sync) { if (epoch == _generation) _caps = caps; }
                    int targetLatency = settings.Latency(receiver.Id);
                    int baseLatency = settings.SessionBaseLatency(targetLatency, caps.LatencyTransitionVersion);
                    int initialExtra = Math.Max(0, targetLatency - baseLatency);
                    lock (_sync)
                    {
                        _experimentalBaseLatency = baseLatency;
                        _transition = new LatencyTransitionInfo(caps.SupportsPreroll ? "Prefilling" : "Idle", TargetExtraMs: initialExtra, ReceiverBaseMs: baseLatency);
                    }
                    string startId = Guid.NewGuid().ToString("N");
                    string? startupFallbackReason = _startupFallbackReason;
                    string startupOrigin = startupFallbackReason is not null ? "fallback_restart" : "startup";
                    string startupStatus = _startupFallbackReason is not null ? "fallback_restart" : "requested";
                    var startParams = new Dictionary<string, object?>
                    {
                        ["peers"] = peers,
                        ["latency_ms"] = baseLatency,
                        ["gain"] = Gain(receiver),
                        ["timing"] = "ptp",
                        ["capture_endpoint"] = _captureEndpointId,
                        ["sample_rate"] = int.Parse(settings.StreamSampleRate),
                        ["force_takeover"] = attempts == 0 && (_forceTakeover || !settings.AvoidBusySpeaker),
                        ["fade_ms"] = settings.OutputFadeMs is 80 or 120 or 200 ? settings.OutputFadeMs : 0
                    };
                    if (caps.SupportsPreroll || caps.LatencyTransitionVersion >= 1)
                    {
                        startParams["initial_extra_ms"] = initialExtra;
                        startParams["latency_profile"] = settings.LatencySmoothProfile == "instant" ? "balanced" : settings.LatencySmoothProfile;
                    }
                    lock (_sync)
                    {
                        _startCommandId = startId;
                        _activeRequestId = caps.SupportsPreroll ? startId : null;
                        _transition = new LatencyTransitionInfo(_transition.State, startId, initialExtra, ReceiverBaseMs: baseLatency)
                        {
                            TargetTotalMs = targetLatency,
                            FromMs = _transition.EstimatedEffectiveMs ?? baseLatency + initialExtra
                        };
                        _lastReport = new DelayTransitionReport(startId, session, DateTime.UtcNow, startupOrigin, targetLatency, targetLatency,
                            baseLatency, initialExtra, settings.LatencySmoothProfile, Status: startupStatus,
                            FailureReason: startupFallbackReason);
                        _startupFallbackReason = null;
                        _jobs.UpdateState(startId, "Running");
                    }
                    Publish(epoch, PlaybackState.Connecting);
                    using (var startWrite = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    {
                        startWrite.CancelAfter(TimeSpan.FromSeconds(5));
                        await connection.SendAsync(session, "start", startParams, startWrite.Token, startId).ConfigureAwait(false);
                    }
                    var deadline = DateTime.UtcNow + _timing.Connect;
                    while (true)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var wait = startedAt == 0 ? deadline - DateTime.UtcNow : _timing.Read;
                        if (wait <= TimeSpan.Zero) throw new TimeoutException(L.Get("Timed out connecting to the audio device."));
                        var item = await ReadEventAsync(connection, session, wait, cancellation).ConfigureAwait(false);
                        var kind = item.Text("event");
                        if (kind == "error")
                        {
                            if (IsCommandError(item, _startCommandId)) { HandleCommandError(item, session); continue; }
                            throw new EngineFailure(EngineNotice.Parse(item));
                        }
                        if (kind == "stopped") throw new IOException(L.Get("The audio session ended unexpectedly."));
                        if (kind == "streaming")
                        {
                            startedAt = Stopwatch.GetTimestamp();
                            lock (_sync)
                            {
                                if (_transition.State == "Prefilling")
                                    SetTransitionLocked(_transition with { State = "Stable", TargetTotalMs = targetLatency }, bumpRevision: false);
                                if (_lastReport is { Origin: "startup" } startupReport)
                                    _lastReport = startupReport with
                                    {
                                        Status = caps.SupportsPreroll ? "accepted" : "requested",
                                        AcceptedAtUtc = DateTime.UtcNow,
                                        PrefillMs = item.Number("prefill_ms")
                                    };
                            }
                            if (!caps.SupportsPreroll && caps.LatencyTransitionVersion <= 0)
                            {
                                int legacyExtra = targetLatency - baseLatency;
                                if (baseLatency == 120 && legacyExtra is >= 0 and <= 380)
                                    _ = SendLegacyInitialExtraSafeAsync(connection, session, legacyExtra, cancellation);
                            }
                            if (_settings.MuteWhileStreaming) await audio.MuteAsync(_captureEndpointId).ConfigureAwait(false);
                            Publish(epoch, PlaybackState.Streaming);
                            AppSettings latestSettings; Receiver activeReceiver;
                            lock (_sync) { latestSettings = _settings; activeReceiver = _receiver!; }
                            int desiredExtra = latestSettings.Latency(receiver.Id) - baseLatency;
                            if (desiredExtra != initialExtra)
                            {
                                var pendingPlan = TransitionPlanner.Plan(latestSettings.Latency(receiver.Id), latestSettings.LatencySmoothProfile,
                                    baseLatency, true, true, PlaybackState.Streaming, caps);
                                if (pendingPlan.Kind == LatencyPlanKind.Smooth && pendingPlan.ExtraMs == desiredExtra)
                                {
                                    _ = Task.Run(async () =>
                                    {
                                        try
                                        {
                                            await RequestSmoothLatencyAsync(connection, session, activeReceiver, latestSettings,
                                                baseLatency + initialExtra, desiredExtra, baseLatency, "manual",
                                                cancellation, epoch).ConfigureAwait(false);
                                        }
                                        catch { }
                                    });
                                }
                            }
                        }
                        else if (kind == "latency_transition" && startedAt != 0)
                        {
                            HandleLatencyTransition(item, epoch);
                        }
                        else if (kind == "device_volume" && startedAt != 0 && item.Text("host") == volumeHost)
                        {
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                var wasPending = _deviceVolume.Target is not null;
                                var previous = _deviceVolume;
                                _deviceVolume = _deviceVolume.Receive(item);
                                if (_deviceVolume.Available) _volumeControlKnown = true;
                                if (_deviceVolume != previous && _deviceVolume.Sequence > 0 &&
                                    (wasPending || previous.Status != _deviceVolume.Status || previous.Actual != _deviceVolume.Actual))
                                    log?.Invoke($"Device volume readback: sequence={_deviceVolume.Sequence}, actual={_deviceVolume.Actual}%, status={_deviceVolume.Status}, latest-edit-age={Stopwatch.GetElapsedTime(_volumeRequestedAt).TotalMilliseconds:F0}ms, control-lock={item.Number("lock_wait_ms"):F0}ms, write-rtt={item.Number("write_rtt_ms"):F0}ms, read-rtt={item.Number("read_rtt_ms"):F0}ms.");
                                if (item.Text("message") is { Length: > 0 } volumeError &&
                                    (_deviceVolume != previous || wasPending))
                                    log?.Invoke($"Device volume transport detail: {volumeError}");
                                if (wasPending && _deviceVolume.Target is null) _volumeEdit?.Cancel();
                            }
                            PublishCurrent(epoch);
                        }
                        else if (kind == "warning" && startedAt != 0)
                        {
                            var notice = EngineNotice.Parse(item);
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                var key = notice.Host + ":" + notice.Channel;
                                if (item.Boolean("recovered") == true) _warnings.Remove(key); else _warnings[key] = notice;
                                _diagnostics = _diagnostics with { Warnings = _warnings.Values.ToArray() };
                            }
                            log?.Invoke($"Engine warning: {item}");
                            var current = Snapshot; Publish(epoch, current.State, current.Message);
                        }
                        else if (kind == "transport_metrics" && startedAt != 0)
                        {
                            lock (_sync) { if (epoch != _generation) continue; _diagnostics = _diagnostics with { Transport = TransportMetrics.Parse(item) }; }
                            var current = Snapshot; Publish(epoch, current.State, current.Message);
                        }
                        else if (kind == "capture_metrics" && startedAt != 0 && item.TryGetProperty("metrics", out var metrics))
                        {
                            var lastAudio = metrics.Number("last_audio_qpc_ns") ?? 0;
                            var silence = lastAudio > 0 ? (Stopwatch.GetTimestamp() * (1e9 / Stopwatch.Frequency) - lastAudio) / 1e9 : Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
                            var parsed = new StreamMetrics(metrics.Number("capture_to_send_p95_ms"), metrics.Number("max_queue_age_ms"), metrics.Integer("real_underruns") ?? metrics.Integer("underrun_packets"), metrics.Integer("dropped_frames"), metrics.Integer("input_rate") is { } rate ? (int)rate : null, silence,
                                metrics.Number("buffered_queue_ms"), metrics.Number("applied_extra_ms"), metrics.Number("extra_target_ms"), metrics.Number("receiver_latency_ms"), metrics.Number("algorithm_latency_ms"), metrics.Number("estimated_effective_latency_ms"),
                                metrics.Integer("capture_discontinuities"), metrics.Number("smooth_min_ms"));
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                if (parsed.EstimatedEffectiveMs is not null) _lastEstimateAtUtc = DateTime.UtcNow;
                                SetTransitionLocked(_transition with
                                {
                                    AppliedExtraMs = parsed.AppliedExtraMs ?? _transition.AppliedExtraMs,
                                    TargetExtraMs = parsed.ExtraTargetMs ?? _transition.TargetExtraMs,
                                    BufferedQueueMs = parsed.BufferedQueueMs ?? _transition.BufferedQueueMs,
                                    ReceiverBaseMs = parsed.ReceiverLatencyMs ?? _transition.ReceiverBaseMs,
                                    AlgorithmMs = parsed.AlgorithmLatencyMs ?? _transition.AlgorithmMs,
                                    EstimatedEffectiveMs = parsed.EstimatedEffectiveMs ?? _transition.EstimatedEffectiveMs,
                                    SmoothMinMs = parsed.SmoothMinMs ?? _transition.SmoothMinMs,
                                    TargetTotalMs = settings.Latency(receiver.Id)
                                }, bumpRevision: false);
                                UpdateReportProgressLocked(_snapshot.Metrics, parsed);
                            }
                            double standbyThreshold = _settings.ReadOptions(receiver.Id).StandbySeconds ?? _settings.StandbySilenceSeconds;
                            Publish(epoch, _settings.StandbyEnabled && silence >= standbyThreshold ? PlaybackState.Standby : PlaybackState.Streaming, metrics: parsed);
                        }
                    }
                }
                finally { FailPendingCommands(L.Z("连接已断开")); ClearConnection(connection); await RequestStopAsync(connection, session).ConfigureAwait(false); }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // Keep local mute and volume ownership across transient retries; the session finally block restores once.
                if (cancellation.IsCancellationRequested) return;
                if (startedAt != 0 && Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromSeconds(10)) attempts = 0;
                ++attempts;
                var notice = error is EngineFailure engineFailure ? engineFailure.Notice : new EngineNotice("host_error", "", "desktop", error.Message);
                lock (_sync)
                {
                    if (epoch != _generation) return;
                    _diagnostics = _diagnostics with { LastFault = notice, CaptureBeforeFault = _snapshot.Metrics ?? _diagnostics.CaptureBeforeFault, TransportBeforeFault = _diagnostics.Transport ?? _diagnostics.TransportBeforeFault };
                    if (_lastReport is { } report && report.Status is "requested" or "accepted")
                        _lastReport = report with { Status = "interrupted", FailureReason = notice.Detail };
                }
                log?.Invoke($"Session failure: {JsonSerializer.Serialize(_diagnostics)}\n{error}");
                bool willRetry = _settings.ForceReconnect && attempts <= _settings.MaxReconnectAttempts &&
                    notice.Retryable != false && !(notice.Retryable is null && IsAuthenticationFailure(error.Message));
                if (!willRetry)
                {
                    // Restore local mute/volume before announcing the terminal error so the UI never
                    // reports "failed" while the local speaker is still muted. RestoreAsync is idempotent
                    // and the session finally block / StopLockedAsync will call it again harmlessly.
                    await RestoreAudioAsync().ConfigureAwait(false);
                    Publish(epoch, PlaybackState.Error, notice.Detail);
                    return;
                }
            }
            var delay = TimeSpan.FromMilliseconds(Math.Min(_timing.Retry.TotalMilliseconds * Math.Pow(2, attempts - 1), 8000));
            Publish(epoch, PlaybackState.Connecting, L.Format("Disconnected; reconnecting ({0}/{1})", attempts, _settings.MaxReconnectAttempts));
            await Task.Delay(delay, cancellation).ConfigureAwait(false);
            lock (_sync) { if (epoch == _generation) _diagnostics = _diagnostics with { ReconnectCount = _diagnostics.ReconnectCount + 1 }; }
        }
    }

    private async Task SendLegacyInitialExtraSafeAsync(IEngineConnection connection, string session, int extraMs, CancellationToken cancellation)
    {
        string id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync) _pendingCommands[id] = tcs;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await connection.SendAsync(session, "experimental_delay", new { extra_ms = extraMs }, timeout.Token, id).ConfigureAwait(false);
            await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            lock (_sync) _pendingCommands.Remove(id);
            log?.Invoke($"Legacy initial delay command was not confirmed: {error.Message}");
        }
    }

    private static bool IsCommandError(JsonElement item, string? startCommandId)
    {
        string id = item.Text("id");
        if (!string.IsNullOrEmpty(startCommandId) && id == startCommandId) return false;
        if (item.Boolean("command_error") == true) return true;
        string code = item.Text("code");
        return code is "command_error" or "invalid_extra_ms" or "no_active_stream" or "unsupported_profile" or "unknown_command";
    }

    private void HandleCommandError(JsonElement item, string session)
    {
        string id = item.Text("id");
        string reason = item.Text("message", L.Z("延迟命令失败"));
        log?.Invoke($"Engine command error (not a stream fault): code={item.Text("code")}, id={id}, message={reason}");
        if (id.Length > 0)
        {
            TaskCompletionSource<JsonElement>? tcs = null;
            lock (_sync) { if (_pendingCommands.Remove(id, out var found)) tcs = found; }
            if (tcs is not null)
            {
                tcs.TrySetResult(item);
                return;
            }
            if (_activeRequestId == id)
            {
                lock (_sync)
                {
                    if (_activeRequestId == id) _activeRequestId = null;
                    if (_lastReport is { } r && r.RequestId == id) _lastReport = r with { Status = "failed", FailureReason = reason, SettledAtUtc = DateTime.UtcNow };
                    _transition = _transition with { State = "Stable", FailureReason = reason };
                }
                PublishCurrent(_generation);
            }
        }
    }

    private void SetTransitionLocked(LatencyTransitionInfo next, bool bumpRevision = true)
    {
        if (next.EstimatedEffectiveMs is not null && _lastEstimateAtUtc is null) _lastEstimateAtUtc = DateTime.UtcNow;
        bool sessionActive = _snapshot.State is PlaybackState.Streaming or PlaybackState.Standby or PlaybackState.Connecting;
        string quality = next.EstimatedEffectiveMs is null ? "unknown"
            : !sessionActive || (_lastEstimateAtUtc is { } t && (DateTime.UtcNow - t).TotalSeconds > 4) ? "stale" : "estimated";
        double? lastStable = next.State == "Stable" && next.EstimatedEffectiveMs is { } stable && sessionActive
            ? stable
            : _transition.LastStableEffectiveMs ?? next.LastStableEffectiveMs;
        double? progress = LatencyTimelineMath.CalculateProgress(next.FromMs, next.TargetTotalMs, next.EstimatedEffectiveMs, next.State == "Stable");
        _transition = next with
        {
            LastStableEffectiveMs = lastStable,
            EstimateQuality = quality,
            Progress = progress,
            UpdatedAtUtc = DateTime.UtcNow,
            TransitionRevision = bumpRevision ? _transition.TransitionRevision + 1 : _transition.TransitionRevision
        };
    }

    private void BumpControlRevisionLocked()
    {
        _controlRevision++;
        _revState = _snapshot.State;
        _revConnectionId = _sessionId;
        _revTarget = _receiver is null ? 0 : _settings.Latency(_receiver.Id);
        _revPolicy = _settings.LatencyPolicy;
    }

    private void HandleLatencyTransition(JsonElement item, long epoch)
    {
        string requestId = item.Text("request_id");
        string lifecycle = item.Text("lifecycle");
        string state = item.Text("state", "Stable");
        string? logLine = null;
        string supersededBy = item.Text("superseded_by");
        lock (_sync)
        {
            if (epoch != _generation) return;
            if (lifecycle == "Superseded")
            {
                if (requestId.Length > 0)
                {
                    _jobs.UpdateState(requestId, "Superseded", supersededBy: supersededBy.Length > 0 ? supersededBy : null);
                    if (_lastReport is { } oldReport && oldReport.RequestId == requestId && oldReport.Status is "requested" or "accepted")
                        _lastReport = oldReport with { Status = "superseded", SupersededBy = supersededBy.Length > 0 ? supersededBy : null };
                }
                Publish(epoch, _snapshot.State, _snapshot.Message);
                return;
            }
            if (_activeRequestId is { Length: > 0 } activeId && requestId.Length > 0 && requestId != activeId) return;
            string effectiveRequest = requestId.Length > 0 ? requestId : _activeRequestId ?? "";
            if (_lastReport is { } finishedReport && finishedReport.RequestId == effectiveRequest &&
                LatencyTimelineMath.IsTerminalReportStatus(finishedReport.Status))
                return;
            double? targetExtra = item.Number("extra_target_ms") ?? _transition.TargetExtraMs;
            double? appliedExtra = item.Number("applied_extra_ms") ?? _transition.AppliedExtraMs;
            string mappedState = lifecycle switch
            {
                "Settled" => "Stable",
                "Accepted" or "Started" => "Transitioning",
                "Failed" => "Failed",
                "Cancelled" => "Transitioning",
                _ when state.Length > 0 => state,
                _ => _transition.State
            };
            if (item.Number("estimated_effective_latency_ms") is not null) _lastEstimateAtUtc = DateTime.UtcNow;
            SetTransitionLocked(_transition with
            {
                State = mappedState,
                RequestId = requestId.Length > 0 ? requestId : _transition.RequestId,
                TargetExtraMs = targetExtra,
                AppliedExtraMs = appliedExtra,
                EstimatedEffectiveMs = item.Number("estimated_effective_latency_ms") ?? _transition.EstimatedEffectiveMs,
                ReceiverBaseMs = item.Number("receiver_latency_ms") ?? _transition.ReceiverBaseMs,
                AlgorithmMs = item.Number("algorithm_latency_ms") ?? _transition.AlgorithmMs,
                BufferedQueueMs = item.Number("buffered_queue_ms") ?? _transition.BufferedQueueMs,
                Algorithm = item.Text("algorithm") is { Length: > 0 } alg ? alg : _transition.Algorithm,
                RateRatio = item.Number("rate_ratio") ?? _transition.RateRatio,
                ErrorMs = item.Number("error_ms") ?? _transition.ErrorMs,
                EtaMs = lifecycle == "Settled" ? 0.0 : item.Number("eta_ms") ?? _transition.EtaMs,
                DriftPpm = item.Number("drift_ppm") ?? _transition.DriftPpm,
                TargetTotalMs = item.Number("user_target_ms") ?? _transition.TargetTotalMs,
                SmoothMinMs = item.Number("smooth_min_ms") ?? _transition.SmoothMinMs,
                FailureReason = item.Text("failure_reason") is { Length: > 0 } fail ? fail : null
            });

            if (effectiveRequest.Length > 0)
            {
                if (lifecycle == "Settled") _jobs.UpdateState(effectiveRequest, "Succeeded");
                else if (lifecycle == "Failed") _jobs.UpdateState(effectiveRequest, "Failed", _transition.FailureReason);
                else if (lifecycle == "Cancelled") _jobs.UpdateState(effectiveRequest, "Cancelled");
            }

            if (_lastReport is { } report && (report.RequestId == effectiveRequest || requestId.Length == 0 && report.RequestId == _activeRequestId))
            {
                if (report.Origin == "fallback_restart")
                {
                    var nowFb = DateTime.UtcNow;
                    string fbStatus = lifecycle switch { "Settled" => "fallback_completed", "Failed" => "failed", _ => report.Status };
                    _lastReport = report with
                    {
                        Status = fbStatus,
                        SettledAtUtc = fbStatus is "fallback_completed" or "failed" ? nowFb : report.SettledAtUtc,
                        ConvergenceMs = fbStatus is "fallback_completed" or "failed" ? (nowFb - report.RequestedAtUtc).TotalMilliseconds : report.ConvergenceMs,
                        FinalAppliedExtraMs = appliedExtra ?? report.FinalAppliedExtraMs,
                        Algorithm = _transition.Algorithm ?? report.Algorithm,
                        MaxQueueMs = MaxNullable(report.MaxQueueMs, _transition.BufferedQueueMs)
                    };
                    if (fbStatus == "fallback_completed")
                        logLine = $"Latency fallback reconfiguration completed (non-seamless): request={report.RequestId}, reason={report.FailureReason}.";
                }
                else
                {
                    string? newStatus = LatencyTimelineMath.MapReportStatus(report.Status, lifecycle);
                    if (newStatus is not null)
                    {
                        var now = DateTime.UtcNow;
                        double? convergence = newStatus is "settled" or "failed" or "cancelled" ? (now - report.RequestedAtUtc).TotalMilliseconds : report.ConvergenceMs;
                        _lastReport = report with
                        {
                            Status = newStatus,
                            SettledAtUtc = newStatus is "settled" or "failed" or "cancelled" ? now : report.SettledAtUtc,
                            ConvergenceMs = convergence,
                            FinalAppliedExtraMs = appliedExtra ?? report.FinalAppliedExtraMs,
                            Algorithm = _transition.Algorithm ?? report.Algorithm,
                            FailureReason = _transition.FailureReason ?? report.FailureReason,
                            MaxQueueMs = MaxNullable(report.MaxQueueMs, _transition.BufferedQueueMs)
                        };
                        if (newStatus is "settled" or "failed" or "cancelled")
                            logLine = $"Latency transition {newStatus}: request={report.RequestId}, job={report.JobId}, target_extra={targetExtra:F1}ms, applied_extra={appliedExtra:F2}ms, convergence={convergence:F0}ms, max_queue={_transition.BufferedQueueMs:F1}ms, algorithm={_transition.Algorithm}.";
                    }
                }
            }
        }
        if (logLine is not null) log?.Invoke(logLine);
        Publish(epoch, _snapshot.State, _snapshot.Message);
    }

    private void UpdateReportProgressLocked(StreamMetrics? previousMetrics, StreamMetrics current)
    {
        if (_lastReport is not { } report) return;
        double? maxQueue = MaxNullable(report.MaxQueueMs, _transition.BufferedQueueMs);
        if (report.Status is "requested" or "accepted")
        {
            if (report.InitialExtraMs is null && current.AppliedExtraMs is { } initExtra)
                report = report with { InitialExtraMs = initExtra };
            bool converged = report.ExtraTargetMs is { } target && current.AppliedExtraMs is { } applied && Math.Abs(applied - target) <= 1.0 && _caps.SupportsProgress == false;
            _lastReport = report with
            {
                MaxQueueMs = maxQueue,
                FinalAppliedExtraMs = current.AppliedExtraMs,
                Status = converged ? "settled" : report.Status,
                SettledAtUtc = converged ? DateTime.UtcNow : report.SettledAtUtc,
                ConvergenceMs = converged ? (DateTime.UtcNow - report.RequestedAtUtc).TotalMilliseconds : report.ConvergenceMs
            };
        }
        else if (report.MaxQueueMs != maxQueue)
        {
            _lastReport = report with { MaxQueueMs = maxQueue, FinalAppliedExtraMs = current.AppliedExtraMs };
        }
    }

    private static double? MaxNullable(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private void FailPendingCommands(string reason)
    {
        List<TaskCompletionSource<JsonElement>> list;
        lock (_sync)
        {
            list = _pendingCommands.Values.ToList();
            _pendingCommands.Clear();
        }
        foreach (var job in _jobs.ActiveJobs())
            _jobs.UpdateState(job.RequestId, "Cancelled", L.Z("会话已切换、断开或重建"));
        foreach (var tcs in list) tcs.TrySetCanceled();
    }

    private async Task PairMembersAsync(Receiver receiver, Func<Receiver, CancellationToken, Task<string?>> requestPin, long epoch, CancellationToken cancellation)
    {
        foreach (var member in receiver.Peers.OrderByDescending(p => p.IsLeader))
        {
            await using var connection = factory.Open();
            var session = Guid.NewGuid().ToString("N");
            SetConnection(connection, session);
            try
            {
                Publish(epoch, PlaybackState.Pairing, L.Format("Pairing {0} ({1})", member.Name, member.Address));
                using (var pairWrite = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    pairWrite.CancelAfter(TimeSpan.FromSeconds(5));
                    await connection.SendAsync(session, "pair", new { peer = new { host = await ResolveAsync(member.Address, cancellation).ConfigureAwait(false), port = member.Port } }, pairWrite.Token).ConfigureAwait(false);
                }
                while (true)
                {
                    var item = await ReadEventAsync(connection, session, _timing.Connect, cancellation).ConfigureAwait(false);
                    switch (item.Text("event"))
                    {
                        case "pin_required":
                            using (var pinTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                            {
                                pinTimeout.CancelAfter(_timing.Pin);
                                var pin = await requestPin(member, pinTimeout.Token).ConfigureAwait(false);
                                if (string.IsNullOrWhiteSpace(pin)) { Publish(epoch, PlaybackState.Idle, L.Get("Pairing cancelled.")); throw new PairCancelledException(); }
                                await connection.SendAsync(session, "pair_pin", new { pin }, cancellation).ConfigureAwait(false);
                            }
                            break;
                        case "paired": goto Paired;
                        case "error": throw new IOException(item.Text("message", L.Get("Pairing failed.")));
                    }
                }
            Paired:;
            }
            finally { ClearConnection(connection); await RequestStopAsync(connection, session).ConfigureAwait(false); }
        }
    }

    private sealed class EngineFailure(EngineNotice notice) : IOException(notice.Detail) { public EngineNotice Notice { get; } = notice; }
    private sealed class PairCancelledException : OperationCanceledException;
    private static bool IsAuthenticationFailure(string message) => new[] { "pairing", "srp", "verification", "credentials", "signature", "identity", "authentication" }.Any(word => message.Contains(word, StringComparison.OrdinalIgnoreCase));
    private void SetConnection(IEngineConnection connection, string session) { lock (_sync) { _connection = connection; _sessionId = session; } }
    private void ClearConnection(IEngineConnection connection) { lock (_sync) if (ReferenceEquals(_connection, connection)) { _connection = null; _sessionId = null; } }
    private static async Task RequestStopAsync(IEngineConnection connection, string session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await connection.SendAsync(session, "stop", null, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
    }

    private async Task<JsonElement> ReadEventAsync(IEngineConnection connection, string session, TimeSpan wait, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(wait);
        try
        {
            while (true)
            {
                var item = await connection.ReadAsync(timeout.Token).ConfigureAwait(false) ?? throw new IOException(L.Get("The audio engine exited."));
                if (item.Number("version") != 1 || item.Text("session_id") != session) continue;
                string id = item.Text("id");
                if (id.Length > 0 && item.Text("event") != "latency_transition")
                {
                    TaskCompletionSource<JsonElement>? tcs = null;
                    lock (_sync) { if (_pendingCommands.Remove(id, out var found)) tcs = found; }
                    if (tcs is not null)
                    {
                        tcs.TrySetResult(item);
                        continue;
                    }
                }
                return item;
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new TimeoutException(L.Get("The audio engine response timed out.")); }
    }

    private static async Task<string> ResolveAsync(string host, CancellationToken cancellation)
    {
        if (IPAddress.TryParse(host, out var literal) && literal.AddressFamily == AddressFamily.InterNetwork) return host;
        var addresses = await Dns.GetHostAddressesAsync(host, cancellation).ConfigureAwait(false);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? throw new IOException(L.Format("Cannot resolve IPv4 address: {0}", host));
    }

    private async Task RestoreAudioAsync()
    {
        try { await audio.RestoreAsync().ConfigureAwait(false); } catch (Exception error) { log?.Invoke(L.Format("Failed to restore local mute state: {0}", error.Message)); }
    }

    private void Publish(long epoch, PlaybackState state, string message = "", StreamMetrics? metrics = null)
    {
        SessionSnapshot snapshot;
        lock (_sync)
        {
            if (epoch != _generation) return;
            int targetNow = _receiver is null ? 0 : _settings.Latency(_receiver.Id);
            if (_revState != state || _revConnectionId != _sessionId || _revTarget != targetNow || _revPolicy != _settings.LatencyPolicy)
                BumpControlRevisionLocked();
            SetTransitionLocked(_transition, bumpRevision: false);
            snapshot = new(state, _receiver, message, metrics ?? _snapshot.Metrics, targetNow, _diagnostics, int.TryParse(_settings.StreamSampleRate, out var streamRate) ? streamRate : 0, _deviceVolume, _sessionId, _captureEndpointId, _transition, _caps, _lastReport, _controlRevision);
            _snapshot = snapshot;
        }
        Changed?.Invoke(snapshot);
    }

    public async ValueTask DisposeAsync() { await StopAsync().ConfigureAwait(false); _serial.Dispose(); _latencySerial.Dispose(); }
}
