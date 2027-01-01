using System.Text.Json.Serialization;

namespace AirToss.Core;

public static class WebHubProtocol
{
    public const int ProtocolVersion = 1;
    public const string DefaultSenderAction = "sender.connect";
    public static readonly string[] Actions =
        ["sender.connect", "sender.disconnect", "sender.set_volume", "mixer.set_gain", "mixer.set_muted", "receiver.takeover"];
    public static readonly string[] LongActions = ["sender.connect", "sender.disconnect", "receiver.takeover"];
    public static bool IsLongAction(string action) => LongActions.Contains(action, StringComparer.Ordinal);
}

public sealed record HubCapabilities(
    bool Connect,
    bool Disconnect,
    bool Volume,
    bool Mixer,
    bool Takeover,
    bool LiveLatency);

public sealed record SenderView(
    string SenderId,
    string DeviceId,
    string Platform,
    string DisplayName,
    bool Online,
    string ConnectionState,
    string? CurrentReceiver,
    string? CurrentSessionId,
    HubCapabilities Capabilities,
    long Revision,
    string? LastError,
    int? Volume = null,
    string? CurrentReceiverName = null,
    string? ControlOwner = null,
    string[]? ReceiverKeys = null);

public sealed record ReceiverView(
    string ReceiverKey,
    string DisplayName,
    bool Occupied,
    string? OwnerSenderId,
    string? StereoGroupId,
    long Revision,
    bool Busy = false,
    string? LeaseId = null,
    long? FencingToken = null,
    DateTimeOffset? ExpiresAt = null,
    string? TakeoverPolicy = null);

public sealed record MixerView(
    string SenderId,
    MixerChannel[] Channels,
    long Revision);

public sealed record MixerChannel(
    string ChannelId,
    string DisplayName,
    bool Available,
    double Gain,
    bool Muted,
    string[] SupportedOperations);

public static class JobStates
{
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
    public const string Superseded = "Superseded";

    public static bool IsTerminal(string state) => state is Succeeded or Failed or Cancelled or Superseded;
}

public sealed record HubError(string Code, string Message, bool Retryable = false);

public sealed record JobView(
    string JobId,
    string RequestId,
    string Action,
    string State,
    double? Progress,
    HubError? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? SenderId = null,
    string? Target = null,
    string? SupersededBy = null);

public sealed record OwnershipLease(
    string GroupKey,
    string? OwnerSenderId,
    string? LeaseId,
    long FencingToken,
    DateTimeOffset? ExpiresAt,
    string TakeoverPolicy,
    string[] MemberReceiverKeys);

public sealed record WebHubDeviceView(
    string DeviceId,
    string Name,
    string Role,
    bool Revoked,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastActivityAt,
    string? Platform = null);

public sealed record WebHubPrincipal(string DeviceId, string Name, string Role);

public sealed record WebHubAuditView(
    DateTimeOffset Time,
    string DeviceId,
    string Role,
    string Action,
    string Target,
    string RequestId,
    string Result,
    string? ErrorCode = null);

public sealed record HubSnapshot(
    int ProtocolVersion,
    string ServerEpoch,
    DateTimeOffset ServerTime,
    SenderView[] Senders,
    ReceiverView[] Receivers,
    MixerView[] Mixers,
    JobView[] Jobs,
    OwnershipLease[] Ownerships,
    WebHubDeviceView[] Devices,
    long LastEventId,
    string? CsrfToken = null,
    WebHubPrincipal? Principal = null,
    string[]? HubActions = null);

public sealed record WebHubPendingPairingView(
    string PairingId,
    string DeviceName,
    string? RemoteIp,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    bool Approved,
    int AttemptsRemaining);

public sealed class WebHubException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public bool Retryable { get; }
    public object? Details { get; }

    public WebHubException(int statusCode, string code, string message, bool retryable = false, object? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Retryable = retryable;
        Details = details;
    }

    public HubError ToHubError() => new(Code, Message, Retryable);
}

public sealed record HubCaller(string DeviceId, string Role, string Name = "")
{
    // 已取消角色权限划分：所有已配对浏览器统一按管理员处理。
    public bool IsAdmin => true;
}

public sealed record HubCommandResponse(int StatusCode, System.Text.Json.JsonElement Body)
{
    public string? JobId
    {
        get
        {
            if (Body.ValueKind == System.Text.Json.JsonValueKind.Object &&
                Body.TryGetProperty("jobId", out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String)
                return el.GetString();
            return null;
        }
    }
}

public sealed record SenderAdapterSnapshot(
    SenderView Sender,
    ReceiverView[] Receivers,
    MixerView? Mixer);
