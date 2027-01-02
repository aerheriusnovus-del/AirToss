namespace AirToss.Core;

public sealed record AdaptiveContext(
    long NowMs,
    double? RttSampleMs,
    long? RttSeq,
    long? NewlyExpired,
    long? NewlyUnderrun,
    long? NewlyRetransmits,
    int PreferredManualMs,
    int CurrentOffsetMs,
    string Policy,
    bool SmoothEnabled,
    bool InTransition,
    int MinTargetMs = 120,
    int MaxTargetMs = 2000);

public sealed record AdaptiveDecision(
    int TargetMs,
    int NewOffsetMs,
    string Reason,
    string Category,
    bool SuggestNetworkProtection);

/// <summary>Estimates a sender buffer target from observed transport health.</summary>
public sealed class AdaptiveDelay
{
    private readonly List<double> feedback = [];
    private readonly List<(long Ts, double Value)> rttHistory = [];
    private long windowStarted;
    private long lastAdjustment;
    private int stableWindows;
    private long expired;
    private long underruns;
    private long retransmits;
    private long? lastRttSeq;

    public AdaptiveDecision? Observe(AdaptiveContext ctx)
    {
        if (!ctx.SmoothEnabled || ctx.Policy is not ("aggressive" or "balanced" or "stable"))
        {
            Reset();
            return null;
        }
        if (ctx.InTransition) return null;

        if (ctx.RttSeq is { } seq)
        {
            if (lastRttSeq == seq) ctx = ctx with { RttSampleMs = null };
            else lastRttSeq = seq;
        }
        if (ctx.RttSampleMs is >= 0 and <= 10000)
        {
            rttHistory.Add((ctx.NowMs, ctx.RttSampleMs.Value));
        }
        rttHistory.RemoveAll(p => ctx.NowMs - p.Ts > 60_000);

        if (windowStarted == 0) windowStarted = ctx.NowMs;
        if (ctx.NewlyExpired is >= 0) expired += ctx.NewlyExpired.Value;
        if (ctx.NewlyUnderrun is >= 0) underruns += ctx.NewlyUnderrun.Value;
        if (ctx.NewlyRetransmits is >= 0) retransmits += ctx.NewlyRetransmits.Value;
        if (ctx.NowMs - windowStarted < 10_000) return null;

        bool localUnderrun = underruns > 0;
        bool networkLoss = expired >= 2 || retransmits >= 8;
        double variability = WeightedSpread(ctx.NowMs, 0.95) - WeightedSpread(ctx.NowMs, 0.50);
        bool jitter = rttHistory.Count >= 5 && variability > 35;
        bool sufficient = rttHistory.Count >= 3 || localUnderrun;
        int prevExpired = (int)Math.Min(expired, int.MaxValue);
        int prevUnderruns = (int)Math.Min(underruns, int.MaxValue);
        int prevRetransmits = (int)Math.Min(retransmits, int.MaxValue);
        ResetWindow(ctx.NowMs);

        int minOffset = ctx.MinTargetMs - ctx.PreferredManualMs;
        int maxOffset = ctx.MaxTargetMs - ctx.PreferredManualMs;
        int currentTarget = Math.Clamp(ctx.PreferredManualMs + ctx.CurrentOffsetMs, ctx.MinTargetMs, ctx.MaxTargetMs);

        if (localUnderrun)
        {
            stableWindows = 0;
            int step = ctx.Policy == "stable" ? 40 : 30;
            return Raise(ctx, minOffset, maxOffset, currentTarget, step, ctx.Policy == "stable" ? 15_000 : 10_000,
                "local_underrun", L.Z("本机采集欠载（+{0}），本地补偿上调", prevUnderruns), true);
        }

        if (sufficient && (networkLoss || jitter))
        {
            stableWindows = 0;
            int step = ctx.Policy == "stable" ? 60 : 40;
            string category = networkLoss ? "network_loss" : "network_jitter";
            string reason = networkLoss
                ? L.Z("网络重传/过期增多（过期 {0}、重传 {1}），网络保护目标上调", prevExpired, prevRetransmits)
                : L.Z("RTT 抖动分位差增大（P95−P50 约 {0:F0} ms），网络保护目标上调", variability);
            var decision = Raise(ctx, minOffset, maxOffset, currentTarget, step, 15_000, category, reason, false);
            if (decision is null) return null;
            bool suggestNetwork = decision.NewOffsetMs >= 120;
            return decision with { SuggestNetworkProtection = suggestNetwork };
        }

        if (!sufficient) { stableWindows = 0; return null; }
        stableWindows++;
        int required = ctx.Policy switch { "aggressive" => 6, "stable" => 30, _ => 18 };
        if (stableWindows < required || (lastAdjustment != 0 && ctx.NowMs - lastAdjustment < 30_000)) return null;
        stableWindows = 0;
        int loweredTarget = Math.Max(ctx.MinTargetMs, currentTarget - 20);
        if (loweredTarget == currentTarget) return null;
        lastAdjustment = ctx.NowMs;
        return new AdaptiveDecision(loweredTarget, loweredTarget - ctx.PreferredManualMs,
            L.Z("链路持续稳定，本地补偿 -{0} ms", currentTarget - loweredTarget), "stable", false);
    }

    private AdaptiveDecision? Raise(AdaptiveContext ctx, int minOffset, int maxOffset, int currentTarget, int step,
        int cooldownMs, string category, string reason, bool localOnly)
    {
        if (lastAdjustment != 0 && ctx.NowMs - lastAdjustment < cooldownMs) return null;
        int raisedTarget = Math.Clamp(currentTarget + step, ctx.MinTargetMs, ctx.MaxTargetMs);
        int clampedOffset = Math.Clamp(raisedTarget - ctx.PreferredManualMs, minOffset, maxOffset);
        raisedTarget = ctx.PreferredManualMs + clampedOffset;
        if (raisedTarget == currentTarget) return null;
        lastAdjustment = ctx.NowMs;
        string label = localOnly ? L.Z("本地补偿") : L.Z("目标延迟");
        return new AdaptiveDecision(raisedTarget, clampedOffset, L.Z("{0}：{1} +{2} ms", reason, label, raisedTarget - currentTarget), category, false);
    }

    private double WeightedSpread(long nowMs, double quantile)
    {
        if (rttHistory.Count == 0) return 0;
        const double tauMs = 30_000.0;
        var weighted = rttHistory
            .Select(p => (p.Value, Weight: Math.Exp(-(nowMs - p.Ts) / tauMs)))
            .OrderBy(p => p.Value)
            .ToArray();
        double total = weighted.Sum(p => p.Weight);
        double target = total * quantile;
        double cumulative = 0;
        foreach (var (value, weight) in weighted)
        {
            cumulative += weight;
            if (cumulative >= target) return value;
        }
        return weighted[^1].Value;
    }

    public int? Observe(long nowMs, double? feedbackRttMs, long? newlyExpired, long? newlyUnderrun,
        int currentTarget, string policy, bool smoothEnabled)
    {
        if (!smoothEnabled || policy is not ("aggressive" or "balanced" or "stable"))
        {
            Reset();
            return null;
        }
        if (windowStarted == 0) windowStarted = nowMs;
        if (feedbackRttMs is >= 0 and <= 10000) feedback.Add(feedbackRttMs.Value);
        if (newlyExpired is >= 0) expired += newlyExpired.Value;
        if (newlyUnderrun is >= 0) underruns += newlyUnderrun.Value;
        if (nowMs - windowStarted < 10000) return null;

        bool sufficient = feedback.Count >= 5 && newlyExpired.HasValue && newlyUnderrun.HasValue;
        bool poor = expired >= 2 || underruns > 0;
        double variability = 0;
        if (feedback.Count >= 2)
        {
            var ordered = feedback.OrderBy(value => value).ToArray();
            variability = ordered[(ordered.Length - 1) * 95 / 100] - ordered[(ordered.Length - 1) / 2];
        }
        ResetWindow(nowMs);
        if (!sufficient) { stableWindows = 0; return null; }
        if (poor || variability > 35)
        {
            stableWindows = 0;
            if (lastAdjustment != 0 && nowMs - lastAdjustment < 15000) return null;
            int raised = Math.Clamp(currentTarget + (policy == "stable" ? 60 : 40), 120, 500);
            if (raised == currentTarget) return null;
            lastAdjustment = nowMs;
            return raised;
        }

        stableWindows++;
        int required = policy switch { "aggressive" => 6, "stable" => 30, _ => 18 };
        if (stableWindows < required || (lastAdjustment != 0 && nowMs - lastAdjustment < 30000)) return null;
        stableWindows = 0;
        lastAdjustment = nowMs;
        int lowered = Math.Clamp(currentTarget - 20, 120, 500);
        return lowered == currentTarget ? null : lowered;
    }

    private void ResetWindow(long nowMs)
    {
        feedback.Clear();
        expired = underruns = retransmits = 0;
        windowStarted = nowMs;
    }

    public void Reset()
    {
        ResetWindow(0);
        rttHistory.Clear();
        lastRttSeq = null;
        stableWindows = 0;
        lastAdjustment = 0;
    }
}
