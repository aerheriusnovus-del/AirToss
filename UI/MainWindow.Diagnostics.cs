using AirToss.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace AirToss.UI;

public sealed partial class MainWindow
{
    bool readingQuickOutput, showingDiagnostics;

    async void QuickOutputClick(object sender, RoutedEventArgs e)
    {
        if (readingQuickOutput || sender is not Button button) return;
        readingQuickOutput = true;
        button.Content = L.Z("读取中…");
        try
        {
            var stateRead = Wire.Send(new("state"));
            var studioRead = Wire.Send(new("studio"));
            await Task.WhenAll(stateRead, studioRead);
            if (closed || currentPage != AppPage.Playback) return;
            var stateReply = await stateRead;
            var studioReply = await studioRead;
            if (stateReply.State is not { } state || studioReply.Studio is not { } outputs)
            {
                ShowError(stateReply.Error ?? studioReply.Error ?? L.Z("暂时无法读取音频设备。"));
                return;
            }

            var menu = new MenuFlyout();
            foreach (var output in QuickOutput.List(state, outputs))
            {
                var item = new MenuFlyoutItem { Text = output.Label, IsEnabled = !output.Detail.StartsWith("当前") };
                item.Click += async (_, _) =>
                {
                    button.IsEnabled = false;
                    try { await Act(output.Command); }
                    finally { if (!closed) button.IsEnabled = true; }
                };
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = L.Z("当前没有可用播放设备"), IsEnabled = false });
            menu.ShowAt(button);
        }
        catch (Exception)
        {
            if (!closed) ShowError(L.Z("暂时无法读取音频设备，请重试。"));
        }
        finally
        {
            readingQuickOutput = false;
            if (!closed) button.Content = L.Z("输出");
        }
    }

    async void DiagnosticsClick(object sender, RoutedEventArgs e)
    {
        if (showingDiagnostics || sender is not Button button) return;
        showingDiagnostics = true;
        button.IsEnabled = false;
        try
        {
            while (!closed)
            {
                var reply = await Wire.Send(new("diagnose"));
                if (closed) return;
                if (reply.Checks is not { } checks)
                {
                    ShowError(reply.Error ?? L.Z("暂时无法执行自检。"));
                    return;
                }

                string report = string.Join(Environment.NewLine + Environment.NewLine,
                    checks.Select(check => $"{L.Z(check.Name)} · {L.Z(check.Result)}{Environment.NewLine}{L.Z(check.Detail)}"));
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = L.Z("诊断与修复"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 410,
                        Content = new TextBlock { Text = report, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                    },
                    CloseButtonText = L.Z("关闭"),
                    SecondaryButtonText = L.Z("复制报告"),
                    PrimaryButtonText = checks.Any(c => c.Name == "遗留输出恢复" && c.Result == "需处理") ? L.Z("恢复遗留输出") : "",
                    DefaultButton = ContentDialogButton.Close
                };
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    if (await Act(new("repair-output"))) continue;
                }
                if (result == ContentDialogResult.Secondary)
                {
                    var data = new DataPackage();
                    data.SetText(L.Z("AirToss 自检报告") + Environment.NewLine + Environment.NewLine + report);
                    Clipboard.SetContent(data);
                }
                return;
            }
        }
        catch (Exception)
        {
            if (!closed) ShowError(L.Z("暂时无法完成自检，请重试。"));
        }
        finally
        {
            showingDiagnostics = false;
            if (!closed) button.IsEnabled = true;
        }
    }

    void UpdateDiagnosis(Panel state)
    {
        var cutoff = DateTime.Now.AddMinutes(-2);
        var samples = state.Samples.Where(sample => sample.Time > cutoff).ToArray();
        long capture = samples.Sum(sample => sample.NewUnderruns ?? 0);
        long expired = samples.Sum(sample => sample.NewExpired ?? 0);
        var fault = state.Events.FirstOrDefault(entry => entry.Time > cutoff &&
            entry.Kind == "异常" && entry.Summary == "连接遇到问题");
        string window = samples.Length == 0 ? "" : L.Z("（{0:HH:mm:ss}–{1:HH:mm:ss}）", samples[0].Time, samples[^1].Time);
        DiagnosisSummary.Text = (capture > 0, expired > 0) switch
        {
            (true, true) => L.Z("采集与补发均出现异常{0}。采集欠载新增 {1}，过期包新增 {2}。可对照卡顿标记查看发生顺序。", window, capture, expired),
            (true, false) => L.Z("采集供给不连续{0}，欠载新增 {1}。可检查 Windows 音频设备和同时运行的程序。", window, capture),
            (false, true) => L.Z("部分补发已错过播放期限{0}，过期包新增 {1}。可检查网络路径，再试较高的延迟预设。", window, expired),
            _ when fault != null => L.Z("近期会话报告异常（{0:HH:mm:ss}）。可查看下方运行事件及自检结果。", fault.Time),
            _ when samples.Count(sample => sample.NewUnderruns != null || sample.NewExpired != null) < 2 =>
                L.Z("有效采样较少，暂时无法判断。可以先运行自检。"),
            _ => L.Z("近期有效采样中没有新增欠载或过期包{0}。", window)
        };
    }
}
