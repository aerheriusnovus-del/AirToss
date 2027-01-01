using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AirToss.Core;

namespace AirToss;

internal record Command(string Action, string? Id = null, int Value = 0, string? Text = null, string? RequestId = null, long? ExpectedRevision = null);
internal record Device(
    string Id,
    string Name,
    int Latency,
    string Model = "",
    bool Busy = false,
    bool IsStereo = false,
    bool IsCustomStereo = false,
    bool Complete = true,
    string[]? Members = null);
internal record AutomationPayload(
    bool StartAtLogin,
    bool AutoConnect,
    bool IdleDisconnect,
    int IdleDisconnectMinutes,
    bool IdleScheduleOnly,
    string IdleStart,
    string IdleEnd);
internal record StereoPairPayload(string Name, string PrimaryId, string SecondaryId);
internal record WebHubPendingItem(string PairingId, string DeviceName, string? RemoteIp, DateTimeOffset ExpiresAt, bool Approved);
internal record WebHubDeviceItem(string DeviceId, string Name, string Role, bool Revoked, DateTimeOffset? LastActivityAt);
internal record WebHubPanelInfo(
    bool Enabled,
    bool Running,
    string LoopbackUrl,
    string Status,
    bool LanEnabled,
    bool LanRunning,
    string LanUrl,
    string LanStatus,
    string CertificateThumbprint,
    int PendingCount,
    int DeviceCount,
    WebHubPendingItem[] Pending,
    WebHubDeviceItem[] Devices);
internal record LanPairPeerPayload(string Host, int Port, string Pin);
internal record Entry(DateTime Time, string Kind, string Summary, string Details);
internal record Sample(DateTime Time, double? LocalMs, double? NetworkMs, long? Underruns, long? Expired,
    long? NewUnderruns = null, long? NewExpired = null, double? QueueMs = null, double? EffectiveMs = null);
internal record PacketCounts(long? Underruns, long? Expired);

internal record Panel(
    string Status,
    bool Active,
    string? Current,
    string? Last,
    Device[] Devices,
    int Latency,
    int? Volume,
    bool CanMute,
    string Hotkey,
    bool HotkeyReady,
    bool Reconnect,
    bool Standby,
    string Rate,
    string? PinDevice,
    Entry[] Events,
    Sample[] Samples,
    long Revision,
    string WindowHotkey = "",
    bool WindowHotkeyReady = false,
    Device? LastDevice = null,
    bool HotkeyToast = true,
    bool AvoidBusy = true,
    bool AutoGameLatency = false,
    string? BusyDeviceId = null,
    string? BusyDeviceName = null,
    bool StartAtLogin = false,
    bool AutoConnect = false,
    bool IdleDisconnect = false,
    int IdleDisconnectMinutes = 15,
    bool IdleScheduleOnly = true,
    string IdleStart = "23:00",
    string IdleEnd = "07:00",
    int? CalibratedOffsetMs = null,
    PacketCounts? ConnectionPacketCounts = null,
    int OutputFadeMs = 0,
    string LatencyPolicy = "manual",
    int? SuggestedLatency = null,
    LanControlView? LanControl = null,
    string LatencyState = "Idle",
    double? AppliedExtraMs = null,
    double? TargetExtraMs = null,
    double? EstimatedEffectiveMs = null,
    double? ReceiverBaseMs = null,
    double? AlgorithmLatencyMs = null,
    double? BufferedQueueMs = null,
    double? LatencyErrorMs = null,
    double? LatencyEtaMs = null,
    string? LatencyAlgorithm = null,
    double? LatencyRateRatio = null,
    double? DriftPpm = null,
    string? LatencyFailureReason = null,
    string? LatencyReportText = null,
    string LatencySmoothProfile = "balanced",
    string NetworkProtectionProfile = "auto",
    bool CanCalibrateNow = true,
    int SmoothMinMs = 120,
    int SmoothMaxMs = 500,
    long ControlRevision = 0,
    string? LatencyTransitionId = null,
    string? LatencyJobId = null,
    double? LatencyFromMs = null,
    double? LatencyProgress = null,
    double? LastStableEffectiveMs = null,
    string EstimateQuality = "unknown",
    string LatencyReportStatus = "",
    bool GameLatencyManualOverride = false,
    bool GameLatencyActive = false,
    WebHubPanelInfo? WebHub = null,
    string UiLanguage = "system");

internal record DiagnosticCheck(string Name, string Result, string Detail);
internal enum LanCommandStatus { Pending, Unknown }
internal record Reply(string? Error = null, Panel? State = null, StudioView? Studio = null,
    DiagnosticCheck[]? Checks = null, bool Conflict = false, long? CurrentRevision = null,
    LanCommandStatus? LanStatus = null);

internal static class Wire
{
    public const uint ShowSettingsMessage = 0x8000 + 0x291;

    static readonly string? TestInstance = Guid.TryParse(
        Environment.GetEnvironmentVariable("AIRTOSS_TEST_INSTANCE")
            ?? Environment.GetEnvironmentVariable("WINPOD_TEST_INSTANCE"),
        out var id)
        ? id.ToString("N")
        : null;

    public static bool IsTestInstance => TestInstance != null;

    public static string Name => PipeName.Value;
    static readonly Lazy<string> PipeName = new(() =>
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return $"AirToss.v1.{WindowsIdentity.GetCurrent().User!.Value}.{Process.GetCurrentProcess().SessionId}" +
            (TestInstance == null ? "" : "." + TestInstance);
    });

    public static readonly string Profile = TestInstance == null
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirToss")
        : Path.Combine(Path.GetTempPath(), "AirToss-tests", TestInstance);

    public static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static int Budget(string action) => action switch
    {
        "app-rule" or "studio" or "stop" or "connect" => 25,
        _ => 10
    };

    public const string LanResultAction = "lan-command-result";

    public static bool IsLanAction(string action) =>
        action.StartsWith("lan-", StringComparison.Ordinal) || action.StartsWith("web-hub-", StringComparison.Ordinal);

    public static async Task<Reply> SendLanAsync(Command command, Action onWaiting)
    {
        var tracked = command with { RequestId = Guid.NewGuid().ToString("N") };
        try
        {
            return await Send(tracked);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
        {
            onWaiting();
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var lookup = new Command(LanResultAction, RequestId: tracked.RequestId);
        while (!deadline.IsCancellationRequested)
        {
            try
            {
                var result = await Send(lookup, deadline.Token);
                if (result.LanStatus != LanCommandStatus.Pending) return result;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException) { }

            try { await Task.Delay(500, deadline.Token); }
            catch (OperationCanceledException) { break; }
        }
        return new Reply(LanStatus: LanCommandStatus.Unknown);
    }

    public static async Task<Reply> Send(Command command, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Budget(command.Action)));
        using var pipe = new NamedPipeClientStream(
            ".",
            Name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        await pipe.ConnectAsync(3000, timeout.Token).ConfigureAwait(false);

        using var output = new StreamWriter(pipe, Utf8, leaveOpen: true) { AutoFlush = true };
        using var input = new StreamReader(pipe, Utf8, leaveOpen: true);

        await output.WriteLineAsync(JsonSerializer.Serialize(command).AsMemory(), timeout.Token).ConfigureAwait(false);
        var line = await input.ReadLineAsync(timeout.Token).ConfigureAwait(false) ?? throw new EndOfStreamException();
        return JsonSerializer.Deserialize<Reply>(line) ?? throw new InvalidDataException();
    }
}
