using System.Text;
using AirToss.Core;

namespace AirToss;

internal sealed class Journal
{
    const int MaxEvents = 160;
    const int MaxSamples = 300;
    const int MaxDiagnosticLogs = 200;

    readonly Queue<Entry> events = new();
    readonly List<Entry> preview = new(3);
    readonly Queue<Sample> samples = new();
    readonly Queue<(DateTime Time, string Source, string Line)> diagnosticLogs = new();
    string? connection, warning;
    PlaybackState? previous;
    long? underruns, expired, retransmits, lastRttSeq;
    long? captureDiscontinuities, senderSkippedPackets, receiverRetransmitExpired;
    (string? Session, long Seq)? confirmed;
    DateTime sampled;
    string? measuredConnection;
    long lastObservation;
    readonly AdaptiveDelay adaptiveDelay = new();
    (string RequestId, string Status)? lastReportLogged;

    public long Revision { get; private set; }

    public void Add(string kind, string summary, string details = "")
    {
        if (events.Count >= MaxEvents) events.Dequeue();
        var entry = new Entry(DateTime.Now, kind, summary, details);
        events.Enqueue(entry);
        if (kind == "音量") preview.RemoveAll(e => e.Kind == kind);
        if (preview.Count == 3) preview.RemoveAt(2);
        preview.Insert(0, entry);
        Revision++;
    }

    public void AddDiagnosticLog(string source, string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        string clean = line.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return;
        if (clean.Length > 480) clean = clean[..480];
        lock (diagnosticLogs)
        {
            while (diagnosticLogs.Count >= MaxDiagnosticLogs) diagnosticLogs.Dequeue();
            diagnosticLogs.Enqueue((DateTime.Now, source, clean));
        }
    }

    public string DiagnosticLogsText()
    {
        lock (diagnosticLogs)
            return string.Join(Environment.NewLine,
                diagnosticLogs.Select(entry => $"[{entry.Time:HH:mm:ss}] [{L.Z(entry.Source)}] {entry.Line}"));
    }

    /// <summary>Drops already-localized event text so a language switch never mixes old and new languages.</summary>
    public void ClearForLanguageChange()
    {
        events.Clear();
        preview.Clear();
        lastReportLogged = null;
        Revision++;
    }

    public Entry[] Events() => events.Reverse().ToArray();
    public Entry[] Latest() => preview.ToArray();
    public Sample[] Samples() => samples.ToArray();
    public Sample? LatestSample() => sampled != default && samples.Count > 0 ? samples.Last() : null;
    public PacketCounts ConnectionPacketCounts() => new(underruns, expired);

    public void ResetLatencyObservation()
    {
        measuredConnection = null;
        lastObservation = 0;
        lastRttSeq = null;
        retransmits = null;
        adaptiveDelay.Reset();
    }

    public AdaptiveDecision? EvaluateLatencyDecision(SessionSnapshot state, string policy, int preferredManualMs, int currentAdaptiveOffsetMs)
    {
        if (policy == "manual" || state.State != PlaybackState.Streaming || state.ConnectionId == null || state.TargetLatency is < 0 or > 2000)
        {
            ResetLatencyObservation();
            return null;
        }
        if (measuredConnection != state.ConnectionId)
        {
            ResetLatencyObservation();
            measuredConnection = state.ConnectionId;
        }
        var sample = LatestSample();
        if (sample is not { NewUnderruns: { } missed } || missed < 0)
        {
            return null;
        }
        long observation = sample.Time.Ticks;
        if (observation == lastObservation) return null;
        lastObservation = observation;
        long now = Environment.TickCount64;

        var members = state.Diagnostics?.Transport?.Members;
        bool feedbackHealthy = members is { Count: > 0 } && members.All(m => m.FeedbackDelayed == false);
        double? freshRtt = null;
        long? rttSeq = null;
        if (feedbackHealthy && members is { } ms)
        {
            var leader = ms.FirstOrDefault(m => m.FeedbackRttMs is not null);
            if (leader is not null)
            {
                rttSeq = leader.FeedbackRttSeq;
                if (rttSeq is null || lastRttSeq != rttSeq)
                    freshRtt = sample.NetworkMs;
            }
        }
        long? newRetransmits = null;
        if (members is { Count: > 0 } && members.Any(m => m.RetransmitRequests is not null))
        {
            long totalRetransmits = members.Sum(m => m.RetransmitRequests ?? 0);
            newRetransmits = TelemetryStats.CounterIncrease(retransmits, totalRetransmits);
            retransmits = totalRetransmits;
        }
        long? late = sample.NewExpired is >= 0 ? sample.NewExpired : null;
        bool inTransition = state.LatencyTransition is { State: "Transitioning" or "Prefilling" or "Recovering" or "Reconfiguring" };
        return adaptiveDelay.Observe(new AdaptiveContext(
            now, freshRtt, rttSeq, late, missed, newRetransmits, preferredManualMs,
            currentAdaptiveOffsetMs, policy, true, inTransition));
    }

    public static string Label(PlaybackState state) => state switch
    {
        PlaybackState.Streaming => L.Z("正在播放"),
        PlaybackState.Connecting => L.Z("正在连接"),
        PlaybackState.Pairing => L.Z("正在配对"),
        PlaybackState.Standby => L.Z("静音待机"),
        PlaybackState.Error => L.Z("连接遇到问题"),
        _ => L.Z("未连接")
    };

    public void Observe(SessionSnapshot state)
    {
        if (previous != state.State)
        {
            Add(state.State == PlaybackState.Error ? "异常" : "连接", Label(state.State), state.Message);
            previous = state.State;
        }
        if (connection != state.ConnectionId)
        {
            connection = state.ConnectionId;
            underruns = expired = retransmits = null;
            captureDiscontinuities = senderSkippedPackets = receiverRetransmitExpired = null;
            lastRttSeq = null;
            warning = null;
            sampled = default;
        }
        var notice = state.Diagnostics?.Warnings?.LastOrDefault();
        if (warning != notice?.Detail)
        {
            Add(notice == null ? "恢复" : "提醒", notice == null ? L.Z("传输提醒已解除") : L.Z("音箱反馈出现波动"), notice?.Detail ?? "");
            warning = notice?.Detail;
        }
        if (state.DeviceVolume is { Sequence: > 0, Status: "confirmed", Actual: { } actual } volume &&
            confirmed != (state.ConnectionId, volume.Sequence))
        {
            confirmed = (state.ConnectionId, volume.Sequence);
            Add("音量", L.Z("HomePod 已确认音量为 {0}%", actual), L.Z("设备回读已收到。"));
        }
        ObserveTransitionReport(state);
        if (state.Metrics == null || !state.IsActive || (DateTime.Now - sampled).TotalMilliseconds < 950)
        {
            return;
        }
        sampled = DateTime.Now;
        var members = state.Diagnostics?.Transport?.Members;
        var missed = state.Metrics.Underruns;
        long? late = members?.Any(m => m.MediaRetry?.Expired != null) == true
            ? members.Sum(m => m.MediaRetry?.Expired ?? 0)
            : null;
        long? newUnderruns = TelemetryStats.CounterIncrease(underruns, missed);
        long? newExpired = TelemetryStats.CounterIncrease(expired, late);
        if (newUnderruns is > 0) Add("提醒", L.Z("本次采集缺少 {0} 个音频包", newUnderruns), L.Z("Windows 没有及时交付足够的采集数据。"));
        if (newExpired is > 0) Add("提醒", L.Z("发送端有 {0} 个本地重试包已过期", newExpired), L.Z("音频数据在发送端排队时超过期限。"));
        NoteIncrease(ref captureDiscontinuities, state.Metrics.CaptureDiscontinuities,
            L.Z("Windows 标记采集数据不连续"), L.Z("音频端点报告了采集时间线中断。"));
        NoteIncrease(ref senderSkippedPackets, state.Diagnostics?.Transport?.SkippedPackets,
            L.Z("发送调度跳过音频包"), L.Z("发包线程恢复时跳过了已经过期的发送时隙。"));
        long? receiverExpired = members?.Any(m => m.RetransmitExpired is not null) == true
            ? members.Sum(m => m.RetransmitExpired ?? 0) : null;
        NoteIncrease(ref receiverRetransmitExpired, receiverExpired,
            L.Z("音箱请求重传的音频包已过期"), L.Z("已超过这些 RTP 包的重传期限。"));
        underruns = missed;
        expired = late;
        if (samples.Count >= MaxSamples) samples.Dequeue();
        samples.Enqueue(new(sampled, state.Metrics.CaptureToSendP95, members?.Max(m => m.FeedbackRttMs),
            missed, late, newUnderruns, newExpired, state.Metrics.BufferedQueueMs, state.Metrics.EstimatedEffectiveMs));
        Revision++;
    }

    void NoteIncrease(ref long? previousValue, long? currentValue, string name, string detail)
    {
        if (currentValue is null) return;
        long? increase = TelemetryStats.CounterIncrease(previousValue, currentValue);
        previousValue = currentValue;
        if (increase is > 0) Add("提醒", L.Z("{0}（{1}）", name, increase), detail);
    }

    void ObserveTransitionReport(SessionSnapshot state)
    {
        if (state.LastTransitionReport is not { } report) return;
        if (report.Status is not ("accepted" or "settled" or "failed" or "cancelled" or "reconfiguring" or "fallback_restart" or "fallback_completed" or "superseded")) return;
        if (lastReportLogged == (report.RequestId, report.Status)) return;
        lastReportLogged = (report.RequestId, report.Status);
        string origin = report.Origin switch
        {
            "startup" => L.Z("开流预缓冲"),
            "adaptive" => L.Z("智能延迟"),
            "game" => L.Z("游戏模式"),
            "lan" => L.Z("局域网控制"),
            _ => L.Z("手动延迟")
        };
        string summary = report.Status switch
        {
            "fallback_restart" => L.Z("目标调整采用兼容性重配置（非无缝）：{0} → {1} ms", report.OldTargetMs, report.NewTargetMs),
            "fallback_completed" => L.Z("兼容性受控重配置完成（非无缝）：{0} → {1} ms", report.OldTargetMs, report.NewTargetMs),
            "superseded" => L.Z("旧延迟目标已被更新目标取代（{0} → {1} ms）", report.OldTargetMs, report.NewTargetMs),
            "settled" => L.Z("{0}切换完成：{1} → {2} ms", origin, report.OldTargetMs, report.NewTargetMs),
            "failed" => L.Z("{0}切换未完成：{1} → {2} ms", origin, report.OldTargetMs, report.NewTargetMs),
            "cancelled" => L.Z("{0}切换已取消：{1} → {2} ms", origin, report.OldTargetMs, report.NewTargetMs),
            "reconfiguring" => L.Z("受控重配置：目标 {0} ms", report.NewTargetMs),
            _ => L.Z("{0}切换已接收：{1} → {2} ms", origin, report.OldTargetMs, report.NewTargetMs)
        };
        var details = new StringBuilder();
        details.Append(L.Z("基座 {0} ms · 附加目标 {1} ms · 模式 {2}", report.BaseLatencyMs, report.ExtraTargetMs, report.Profile));
        if (!string.IsNullOrWhiteSpace(report.Algorithm)) details.Append(L.Z(" · 算法 {0}", report.Algorithm));
        if (report.ConvergenceMs is { } conv && report.Status is "settled" or "failed" or "cancelled")
            details.Append(L.Z(" · 收敛 {0:F2} s", conv / 1000.0));
        if (report.FinalAppliedExtraMs is { } applied && report.Status == "settled")
            details.Append(L.Z(" · 实测附加 {0:F2} ms", applied));
        if (!string.IsNullOrWhiteSpace(report.FailureReason)) details.Append($" · {DelayTransitionReport.DisplayFailureReason(report.FailureReason)}");
        if (report.Status is "fallback_restart" or "fallback_completed") details.Append(L.Z(" · 此路径有会话重建，不计为无感切换"));
        Add(report.Status == "failed" ? "异常" : "延迟", summary, details.ToString());
    }
}
