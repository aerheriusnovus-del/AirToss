using System.Text.Json;

namespace AirToss.Core;

public sealed record EngineCapabilities(
    int LatencyTransitionVersion,
    int MaxExtraMs,
    string[] Algorithms,
    bool SupportsPreroll,
    bool SupportsProgress,
    int[] SupportedSampleRates,
    string[] Profiles)
{
    public static EngineCapabilities Legacy { get; } = new(
        0, 380, ["resample"], false, false, [44100, 48000], ["resample"]);

    public static EngineCapabilities Current { get; } = new(
        2, 2000, ["resample", "time_stretch", "silence"], true, true, [44100, 48000], ["quality", "balanced", "fast", "gentle", "resample"]);

    public static EngineCapabilities Parse(JsonElement item)
    {
        int version = (int)(item.Integer("latency_transition_version") ?? 0);
        if (version <= 0) return Legacy;
        int maxExtra = (int)(item.Integer("max_extra_ms") ?? 380);
        if (maxExtra is < 1 or > 2000) maxExtra = 380;
        return new EngineCapabilities(
            version,
            maxExtra,
            Strings(item, "algorithms", ["resample"]),
            item.Boolean("supports_preroll") == true,
            item.Boolean("supports_progress") == true,
            item.TryGetProperty("supported_sample_rates", out var rates) && rates.ValueKind == JsonValueKind.Array
                ? rates.EnumerateArray().Where(r => r.TryGetInt32(out var v) && v > 0).Select(r => r.GetInt32()).ToArray()
                : [44100, 48000],
            Strings(item, "profiles", ["resample"]));
    }

    private static string[] Strings(JsonElement item, string name, string[] fallback) =>
        item.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray() is { Length: > 0 } list ? list : fallback
            : fallback;
}

public sealed record LatencyTransitionInfo(
    string State = "Idle",
    string? RequestId = null,
    double? TargetExtraMs = null,
    double? AppliedExtraMs = null,
    double? EstimatedEffectiveMs = null,
    double? ReceiverBaseMs = null,
    double? AlgorithmMs = null,
    double? BufferedQueueMs = null,
    string? Algorithm = null,
    double? RateRatio = null,
    double? ErrorMs = null,
    double? EtaMs = null,
    double? DriftPpm = null,
    string? FailureReason = null)
{
    public double? FromMs { get; init; }
    public double? TargetTotalMs { get; init; }
    public double? Progress { get; init; }
    public double? LastStableEffectiveMs { get; init; }
    public double? SmoothMinMs { get; init; }
    public string EstimateQuality { get; init; } = "unknown";
    public string? JobId { get; init; }
    public string? SupersededBy { get; init; }
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
    public long TransitionRevision { get; init; }
}

public static class LatencyTimelineMath
{
    public static double? CalculateProgress(double? fromMs, double? targetMs, double? currentMs, bool isStable)
    {
        if (isStable) return 1.0;
        if (fromMs is not { } from || targetMs is not { } target || currentMs is not { } current) return null;
        double span = target - from;
        if (Math.Abs(span) < 0.5) return 0.0;
        return Math.Clamp((current - from) / span, 0.0, 1.0);
    }

    public static bool IsTerminalReportStatus(string status) =>
        status is "settled" or "failed" or "cancelled" or "interrupted" or "superseded" or "fallback_completed";

    /// Maps an engine latency lifecycle event onto the report status. Progress-only events must
    /// never reopen or re-stamp a report that already reached a terminal state (otherwise late
    /// Progress frames after settlement repeat "settled" log lines with growing convergence).
    public static string? MapReportStatus(string currentStatus, string lifecycle)
    {
        if (IsTerminalReportStatus(currentStatus)) return null;
        return lifecycle switch
        {
            "Settled" => "settled",
            "Failed" => "failed",
            "Cancelled" => "cancelled",
            "Accepted" or "Started" or "Progress" => currentStatus == "requested" ? "accepted" : currentStatus,
            _ => null
        };
    }
}
public sealed record DelayTransitionReport(
    string RequestId,
    string ConnectionId,
    DateTime RequestedAtUtc,
    string Origin,
    int OldTargetMs,
    int NewTargetMs,
    int BaseLatencyMs,
    int ExtraTargetMs,
    string Profile,
    string Algorithm = "",
    string Status = "requested",
    string? FailureReason = null,
    DateTime? AcceptedAtUtc = null,
    DateTime? SettledAtUtc = null,
    double? InitialExtraMs = null,
    double? FinalAppliedExtraMs = null,
    double? ConvergenceMs = null,
    double? MaxQueueMs = null,
    long? UnderrunsAtStart = null,
    long? UnderrunsAtEnd = null,
    double? PrefillMs = null,
    string? JobId = null,
    string? SupersededBy = null)
{
    public string StatusLabel => Status switch
    {
        "requested" => L.Z("已请求"),
        "accepted" => L.Z("已受理"),
        "settled" => L.Z("平滑收敛完成"),
        "failed" => L.Z("失败"),
        "cancelled" => L.Z("已取消"),
        "superseded" => L.Z("已被更新目标取代"),
        "interrupted" => L.Z("因会话断开或重配置中断"),
        "fallback_restart" => L.Z("兼容性受控重配置中（非无缝）"),
        "fallback_completed" => L.Z("兼容性受控重配置完成（非无缝）"),
        _ => Status
    };

    public static string? DisplayFailureReason(string? reason) => LatencyReasonText.Localize(reason);

    public string ToReadableText() =>
        L.Z("AirToss 延迟切换报告{0}", Environment.NewLine) +
        L.Z("结果：{0}{1}{2}", StatusLabel, (Status == "failed" && FailureReason is not null ? L.Z("（{0}）", DisplayFailureReason(FailureReason)) : ""), Environment.NewLine) +
        L.Z("目标：{0} → {1} ms（会话基座 {2} ms，附加目标 {3} ms）{4}", OldTargetMs, NewTargetMs, BaseLatencyMs, ExtraTargetMs, Environment.NewLine) +
        L.Z("来源：{0} · 音质模式：{1} · 算法：{2}{3}", Origin, Profile, (string.IsNullOrWhiteSpace(Algorithm) ? "—" : Algorithm), Environment.NewLine) +
        L.Z("请求时间：{0:yyyy-MM-dd HH:mm:ss.fff}{1}", RequestedAtUtc.ToLocalTime(), Environment.NewLine) +
        (AcceptedAtUtc is { } acc ? L.Z("确认接收：+{0:F0} ms{1}", (acc - RequestedAtUtc).TotalMilliseconds, Environment.NewLine) : "") +
        (SettledAtUtc is { } done ? L.Z("完成时间：+{0:F0} ms（收敛耗时 {1} ms）{2}", (done - RequestedAtUtc).TotalMilliseconds, ConvergenceMs?.ToString("F0") ?? "—", Environment.NewLine) : "") +
        L.Z("附加延迟：{0} → {1} ms（实测误差 {2} ms）{3}", InitialExtraMs?.ToString("F2") ?? "—", FinalAppliedExtraMs?.ToString("F2") ?? "—", (FinalAppliedExtraMs.HasValue ? (ExtraTargetMs - FinalAppliedExtraMs.Value).ToString("F2") : "—"), Environment.NewLine) +
        (PrefillMs is { } pf ? L.Z("开流预缓冲：{0:F0} ms{1}", pf, Environment.NewLine) : "") +
        (MaxQueueMs is { } mq ? L.Z("过渡中最大队列：{0:F1} ms{1}", mq, Environment.NewLine) : "") +
        (UnderrunsAtStart is { } u0 && UnderrunsAtEnd is { } u1 ? L.Z("期间新增欠载：{0}{1}", Math.Max(0, u1 - u0), Environment.NewLine) : "") +
        L.Z("transition_id：{0} · job_id：{1} · session_id：{2}", RequestId, JobId ?? "—", ConnectionId);
}

public static class LatencyReasonText
{
    private static readonly System.Text.RegularExpressions.Regex FloorReason = new(
        @"^目标 (\d+) ms 低于当前平滑下限约 (\d+) ms（音箱缓冲与算法固定延迟），已平滑降至最低可达延迟$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Localizes engine failure reasons at display time so switching UI language does not leave mixed text.</summary>
    public static string? Localize(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return reason;
        string canonical = L.CanonicalKey(reason);
        if (L.IsChinese) return canonical;
        var match = FloorReason.Match(canonical);
        return match.Success
            ? L.Z("目标 {0} ms 低于当前平滑下限约 {1} ms（音箱缓冲与算法固定延迟），已平滑降至最低可达延迟", match.Groups[1].Value, match.Groups[2].Value)
            : L.Z(canonical);
    }
}

public enum LatencyPlanKind { None, Smooth, Reconfigure }

public readonly record struct LatencyPlan(LatencyPlanKind Kind, int ExtraMs, string Reason);

public static class TransitionPlanner
{
    public static LatencyPlan PlanRuntime(
        AppSettings settings,
        string receiverId,
        int sessionBaseLatencyMs,
        bool endpointUnchanged,
        bool sampleRateUnchanged,
        PlaybackState state,
        EngineCapabilities caps,
        int extraMsOverride = -1)
    {
        int target = settings.Latency(receiverId);
        return Plan(target, settings.LatencySmoothProfile, sessionBaseLatencyMs, endpointUnchanged, sampleRateUnchanged, state, caps, extraMsOverride);
    }

    public static LatencyPlan Plan(
        int targetMs,
        string profile,
        int sessionBaseLatencyMs,
        bool endpointUnchanged,
        bool sampleRateUnchanged,
        PlaybackState state,
        EngineCapabilities caps,
        int extraMsOverride = -1)
    {
        if (state is not (PlaybackState.Streaming or PlaybackState.Standby))
            return new(LatencyPlanKind.None, 0, L.Z("当前不在稳定播放状态"));
        if (profile == "instant")
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("已选择瞬时断开切换（非无缝）"));
        if (!endpointUnchanged)
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("采集端点变化"));
        if (!sampleRateUnchanged)
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("采样率变化"));
        if (!caps.SupportedSampleRates.Contains(44100) && caps.LatencyTransitionVersion <= 0 && sessionBaseLatencyMs != 120)
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("旧引擎仅支持 120 ms 基座平滑"));

        int extra = extraMsOverride >= 0 ? extraMsOverride : targetMs - sessionBaseLatencyMs;
        if (caps.LatencyTransitionVersion <= 0)
        {
            if (sessionBaseLatencyMs == 120 && targetMs is >= 120 and <= 500 && extra is >= 0 and <= 380)
                return new(LatencyPlanKind.Smooth, extra, L.Z("兼容旧引擎重采样平滑"));
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("旧引擎超出 120–500 ms 平滑范围"));
        }

        if (!caps.Algorithms.Contains("resample") && !caps.Algorithms.Contains("time_stretch"))
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("引擎不支持平滑算法"));

        if (extra < 0)
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("目标低于当前会话基础缓冲（{0} ms）", sessionBaseLatencyMs));
        if (extra > caps.MaxExtraMs)
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("所需本地附加缓冲超过引擎上限（{0} ms）", caps.MaxExtraMs));
        if (sessionBaseLatencyMs <= 0)
            return new(LatencyPlanKind.Reconfigure, 0, L.Z("会话基础缓冲无效"));
        return new(LatencyPlanKind.Smooth, extra, L.Z("本地弹性队列平滑调整"));
    }

    public static bool CanCalibrate(SessionSnapshot snapshot) =>
        snapshot.State == PlaybackState.Streaming &&
        (snapshot.LatencyTransition is null || snapshot.LatencyTransition.State is "Stable" or "Idle");
}
