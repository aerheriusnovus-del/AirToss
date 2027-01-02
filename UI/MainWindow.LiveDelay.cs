using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using AirToss;
using AirToss.Core;

namespace AirToss.UI;

public sealed partial class MainWindow
{
    DispatcherTimer? latencyReportCopyReset;
    Button? latencyReportCopyButton;

    void DelayCanvasSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (panel != null && currentPage == AppPage.LiveDelay) DrawLiveDelay(panel);
    }

    void OpenLiveDelayClick(object sender, RoutedEventArgs args) => SelectPage(AppPage.LiveDelay);

    static string FormatAlgorithm(string? algorithm) => algorithm switch
    {
        "time_stretch" => L.Z("音高保持时间拉伸"),
        "silence" => L.Z("静音快速通道"),
        "resample" => L.Z("重采样"),
        _ => "—"
    };

    static string FormatPhase(string? state) => state switch
    {
        "Stable" => L.Z("Stable（稳定）"),
        "Transitioning" => L.Z("Transitioning（过渡中）"),
        "Prefilling" => L.Z("Prefilling（预缓冲中）"),
        "Reconfiguring" => L.Z("Reconfiguring（受控重配置）"),
        "Recovering" => L.Z("Recovering（异常恢复中）"),
        "Failed" => L.Z("Failed（失败）"),
        _ => state ?? "Idle"
    };

    void DrawLiveDelay(Panel state)
    {
        if (DelayCanvas == null) return;
        var samples = state.Samples.Where(s => s.Time >= DateTime.Now.AddSeconds(-60) &&
            (s.EffectiveMs.HasValue || s.LocalMs.HasValue)).ToArray();
        var latest = state.Samples.LastOrDefault(s => s.EffectiveMs.HasValue || s.LocalMs.HasValue);
        DelayOverview.Text = state.Active
            ? L.Z("目标 {0} ms  ·  估算有效 {1} ms  ·  {2}", state.Latency, state.EstimatedEffectiveMs?.ToString("F0") ?? latest?.EffectiveMs?.ToString("F0") ?? "—", FormatPhase(state.LatencyState))
            : L.Z("等待连接");
        DelayModeDetail.Text = (state.LatencyPolicy switch
        {
            "aggressive" => L.Z("智能激进 · 仅调整智能偏移，保留手动偏好"),
            "balanced" => L.Z("智能平衡 · 仅调整智能偏移，保留手动偏好"),
            "stable" => L.Z("智能稳妥 · 仅调整智能偏移，保留手动偏好"),
            _ => L.Z("手动选择目标延迟")
        }) + L.Z(" · 网络保护 {0}", state.NetworkProtectionProfile == "auto" ? L.Z("自动") : state.NetworkProtectionProfile + " ms") +
            L.Z(" · 估算质量 {0}", state.EstimateQuality) + (state.LastStableEffectiveMs is { } ls ? L.Z("（上次稳定 {0:F0} ms）", ls) : "");

        DelayExtraValue.Text = state.Active
            ? $"{state.AppliedExtraMs?.ToString("F1") ?? "—"} / {state.TargetExtraMs?.ToString("F1") ?? "—"} ms"
            : "—";
        DelayBaseValue.Text = state.Active
            ? $"{state.ReceiverBaseMs?.ToString("F0") ?? "—"} ms / {state.AlgorithmLatencyMs?.ToString("F1") ?? "—"} ms"
            : "—";
        DelayQueueValue.Text = state.BufferedQueueMs is { } bq ? $"{bq:F1} ms" : "—";
        DelayErrorValue.Text = state.LatencyState == "Transitioning" || state.LatencyState == "Prefilling"
            ? L.Z("{0} ms · 预计 {1}", state.LatencyErrorMs is { } err ? (err >= 0 ? "+" : "") + err.ToString("F2") : "—", FormatEta(state.LatencyEtaMs))
            : state.Active ? L.Z("稳定（误差 {0} ms）", state.LatencyErrorMs?.ToString("F2") ?? "0.00") : "—";
        DelayBackendValue.Text = state.LatencyAlgorithm is { } alg
            ? $"{FormatAlgorithm(alg)}{(state.LatencyRateRatio is { } rr ? $" · {rr:F3}x" : "")}"
            : "—";
        DelayDriftValue.Text = $"{(state.DriftPpm is { } ppm ? $"{ppm:+0;-0;0} ppm" : "—")} · {FormatPhase(state.LatencyState)}";
        DelayTransportValue.Text = $"{latest?.LocalMs?.ToString("F1") ?? "—"} ms / {latest?.NetworkMs?.ToString("F1") ?? "—"} ms";
        DelayFailureValue.Text = state.LatencyFailureReason ?? L.Z("无");

        string latencyWord = L.Z("延迟");
        var activity = state.Events.FirstOrDefault(e => e.Kind is "延迟" or "设置" &&
            (e.Kind == "延迟" || e.Summary.Contains(latencyWord, StringComparison.OrdinalIgnoreCase) || e.Summary.Contains("latency", StringComparison.OrdinalIgnoreCase)));
        DelayActivity.Text = activity == null ? L.Z("等待调整记录") : $"{activity.Time:HH:mm:ss}  {activity.Summary}  {activity.Details}";
        DelayReportPreview.Text = state.LatencyReportText is { Length: > 0 } report
            ? report.Length > 520 ? report[..520] + "…" : report
            : L.Z("连接并完成一次延迟调整后生成结构化切换报告。");

        DelayCanvas.Children.Clear();
        if (samples.Length < 2)
        {
            DelayRange.Text = L.Z("等待足够的采样数据");
            DelayStats.Text = state.Active ? L.Z("采集数据正在积累") : L.Z("连接后显示统计");
            return;
        }
        double width = Math.Max(1, DelayCanvas.ActualWidth - 54);
        double height = Math.Max(1, DelayCanvas.Height - 20);
        var plotValues = samples.Select(s => s.EffectiveMs ?? s.LocalMs ?? 0).ToArray();
        double rawMax = plotValues.Max();
        if (state.EstimatedEffectiveMs is { } currentEff) rawMax = Math.Max(rawMax, currentEff);
        double max = Math.Max(50, Math.Ceiling(Math.Max(rawMax, state.Latency) * 1.15 / 50) * 50);
        double span = Math.Max(1, (samples[^1].Time - samples[0].Time).TotalSeconds);
        var palette = DelayCanvas.ActualTheme == ElementTheme.Dark ? darkPalette : lightPalette;
        bool dark = DelayCanvas.ActualTheme == ElementTheme.Dark;
        var guide = new SolidColorBrush(Color.FromArgb(35, dark ? (byte)255 : (byte)0, dark ? (byte)255 : (byte)0, dark ? (byte)255 : (byte)0));
        var labels = new SolidColorBrush(dark ? Color.FromArgb(220, 210, 210, 210) : Color.FromArgb(220, 75, 75, 75));
        foreach (var fraction in new[] { 0.0, 0.5, 1.0 })
        {
            double y = 8 + height * fraction;
            DelayCanvas.Children.Add(new Line { X1 = 0, X2 = width, Y1 = y, Y2 = y, Stroke = guide, StrokeThickness = 1 });
            var label = new TextBlock { Text = $"{max * (1 - fraction):F0}", FontSize = 11, Foreground = labels };
            Canvas.SetLeft(label, width + 8);
            Canvas.SetTop(label, Math.Clamp(y - 8, 0, DelayCanvas.Height - 18));
            DelayCanvas.Children.Add(label);
        }

        double targetY = 8 + height * (1 - Math.Clamp(state.Latency / max, 0, 1));
        var targetBrush = new SolidColorBrush(dark ? Color.FromArgb(160, 140, 200, 255) : Color.FromArgb(160, 20, 100, 200));
        DelayCanvas.Children.Add(new Line
        {
            X1 = 0, X2 = width, Y1 = targetY, Y2 = targetY, Stroke = targetBrush, StrokeThickness = 1.2,
            StrokeDashArray = new DoubleCollection { 4, 4 }
        });

        Polyline? queueLine = null;
        DateTime? previousQueueTime = null;
        foreach (var sample in samples)
        {
            if (sample.QueueMs is not { } q) continue;
            if (queueLine == null || (previousQueueTime.HasValue && (sample.Time - previousQueueTime.Value).TotalSeconds > 3))
            {
                queueLine = new Polyline { Stroke = guide, StrokeThickness = 1.6 };
                DelayCanvas.Children.Add(queueLine);
            }
            queueLine.Points.Add(new Windows.Foundation.Point((sample.Time - samples[0].Time).TotalSeconds / span * width,
                8 + height * (1 - Math.Clamp(q / max, 0, 1))));
            previousQueueTime = sample.Time;
        }

        Polyline? line = null;
        DateTime? previous = null;
        foreach (var sample in samples)
        {
            double? value = sample.EffectiveMs ?? sample.LocalMs;
            if (value is not { } v) { line = null; previous = null; continue; }
            if (line == null || (previous.HasValue && (sample.Time - previous.Value).TotalSeconds > 3))
            {
                line = new Polyline { Stroke = (Brush)palette.Brushes["AccentFillColorDefaultBrush"], StrokeThickness = 2.5 };
                DelayCanvas.Children.Add(line);
            }
            line.Points.Add(new Windows.Foundation.Point((sample.Time - samples[0].Time).TotalSeconds / span * width,
                8 + height * (1 - Math.Clamp(v / max, 0, 1))));
            previous = sample.Time;
        }
        var stats = AirToss.TelemetryStats.Summarize(plotValues);
        var feedback = latest?.NetworkMs;
        DelayRange.Text = L.Z("{0:HH:mm:ss} — {1:HH:mm:ss}  ·  单位 ms  ·  估算有效延迟统计", samples[0].Time, samples[^1].Time);
        DelayStats.Text = stats is { } s
            ? L.Z("最新 {0:F1}  ·  平均 {1:F1}  ·  采样 P95 {2:F1}  ·  最大 {3:F1}  ·  最近网络往返 {4} ms\n本次连接欠载 {5}  ·  过期包 {6}", s.Latest, s.Avg, s.P95, s.Max, feedback?.ToString("F1") ?? "—", state.ConnectionPacketCounts?.Underruns?.ToString() ?? "—", state.ConnectionPacketCounts?.Expired?.ToString() ?? "—")
            : L.Z("采样统计暂不可用");
    }

    static string FormatEta(double? etaMs) => etaMs switch
    {
        null => "—",
        <= 0 => L.Z("即将完成"),
        < 1000 => $"{etaMs.Value:F0} ms",
        _ => $"{etaMs.Value / 1000.0:F1} s"
    };

    async void CopyLatencyReportClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        string? text = panel?.LatencyReportText;
        if (string.IsNullOrWhiteSpace(text))
        {
            var firstEvent = panel?.Events.FirstOrDefault();
            text = firstEvent is null
                ? L.Z("当前还没有延迟切换报告，请先调整一次目标延迟。")
                : L.Z("AirToss 延迟记录\n{0:HH:mm:ss} {1}\n{2}", firstEvent.Time, firstEvent.Summary, firstEvent.Details);
        }
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        latencyReportCopyReset ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        latencyReportCopyReset.Tick -= LatencyReportCopyResetTick;
        latencyReportCopyButton = button;
        latencyReportCopyReset.Tick += LatencyReportCopyResetTick;
        button.Content = L.Z("已复制");
        latencyReportCopyReset.Stop();
        latencyReportCopyReset.Start();
    }

    void LatencyReportCopyResetTick(object? sender, object e)
    {
        latencyReportCopyReset?.Stop();
        if (latencyReportCopyButton is { } button) button.Content = L.Z("复制最近一次切换报告");
    }
}
