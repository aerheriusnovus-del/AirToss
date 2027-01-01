using AirToss.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AirToss.UI;

public sealed partial class MainWindow
{
    bool savingPhaseTwoOption, editingApplicationAutomation;

    void RenderPhaseTwoOptions(Panel state)
    {
        if (!savingPhaseTwoOption)
        {
            SelectComboTag(OutputFade, state.OutputFadeMs.ToString(), "0");
            SelectComboTag(LatencyPolicyPicker, state.LatencyPolicy, "manual");
            SelectComboTag(NetworkProtectionPicker, state.NetworkProtectionProfile, "auto");
            SelectComboTag(LatencySmoothProfilePicker, state.LatencySmoothProfile, "balanced");
        }
        LatencySuggestionText.Text = state.LatencyPolicy == "manual"
            ? L.Z("手动选择目标延迟")
            : L.Z("当前目标 {0} ms，根据播放反馈调整", state.Latency);
        ApplyLatencySuggestion.Visibility = Visibility.Collapsed;
    }

    async void OutputFadeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || savingPhaseTwoOption || panel == null ||
            !int.TryParse(SelectedTag(OutputFade, ""), out int ms)) return;
        await SavePhaseTwoOption(new("output-fade", Value: ms));
    }

    async void LatencyPolicyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || savingPhaseTwoOption || panel == null) return;
        await SavePhaseTwoOption(new("latency-policy", Text: SelectedTag(LatencyPolicyPicker, "manual")));
        if (!closed && uiSettings.AnimationsEnabled)
        {
            DelayModeEntrance.Stop();
            DelayModeEntrance.Begin();
        }
    }

    async void NetworkProtectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || savingPhaseTwoOption || panel == null) return;
        await SavePhaseTwoOption(new Command("network-protection", Text: SelectedTag(NetworkProtectionPicker, "auto")));
    }

    async void LatencySmoothProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || savingPhaseTwoOption || panel == null) return;
        await SavePhaseTwoOption(new Command("latency-smooth-profile", Text: SelectedTag(LatencySmoothProfilePicker, "balanced")));
    }

    async Task SavePhaseTwoOption(Command command)
    {
        savingPhaseTwoOption = true;
        OutputFade.IsEnabled = LatencyPolicyPicker.IsEnabled = false;
        NetworkProtectionPicker.IsEnabled = LatencySmoothProfilePicker.IsEnabled = false;
        try { await Act(command); }
        finally
        {
            savingPhaseTwoOption = false;
            if (!closed)
            {
                OutputFade.IsEnabled = LatencyPolicyPicker.IsEnabled = true;
                NetworkProtectionPicker.IsEnabled = LatencySmoothProfilePicker.IsEnabled = true;
                if (panel is { } state)
                {
                    bool wasRendering = rendering;
                    rendering = true;
                    try { RenderPhaseTwoOptions(state); }
                    finally { rendering = wasRendering; }
                }
            }
        }
    }

    async void ApplyLatencySuggestionClick(object sender, RoutedEventArgs e)
    {
        if (panel is not { SuggestedLatency: int ms } state) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = L.Z("立即应用 {0} ms？", ms),
            Content = state.Active ? L.Z("应用后 HomePod 会短暂重连。") : L.Z("下次连接将使用这个目标延迟。"),
            PrimaryButtonText = L.Z("应用"),
            CloseButtonText = L.Z("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !closed)
            await Act(new("apply-latency-suggestion", state.Current ?? state.Last, ms));
    }

    async void ApplicationAutomationClick(object sender, RoutedEventArgs e)
    {
        if (editingApplicationAutomation || studio is not { } current || AppList.SelectedItem is not MixerApp app) return;
        editingApplicationAutomation = true;
        try
        {
            var options = new List<Choice>
            {
                new("speaker", current.DirectSpeakerConflict
                    ? L.Z("电脑扬声器（与直连采集冲突）")
                    : L.Z("电脑扬声器")),
                new("homepod", L.Z("HomePod 采集总线（断开时用扬声器）"))
            };
            options.AddRange(current.Outputs.Where(output => !output.Cable && !output.Auxiliary)
                .Select(output => new Choice(output.Id, output.Name)));
            string? prior = current.Settings.ApplicationOutputs.GetValueOrDefault(app.Key);
            var outputPicker = new ComboBox
            {
                ItemsSource = options,
                DisplayMemberPath = nameof(Choice.Name),
                SelectedItem = options.FirstOrDefault(choice => choice.Id == prior) ?? options[0],
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock
            {
                Text = L.Z("检测到应用发声时切换该应用的输出。持续无声约 8 秒后恢复原路由。已有手动混音规则优先。"),
                TextWrapping = TextWrapping.Wrap
            });
            body.Children.Add(outputPicker);
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = L.Z("应用自动化 · {0}", app.Name),
                Content = body,
                PrimaryButtonText = L.Z("保存"),
                SecondaryButtonText = prior == null ? "" : L.Z("移除规则"),
                CloseButtonText = L.Z("取消"),
                DefaultButton = ContentDialogButton.Close
            };
            var result = await dialog.ShowAsync();
            if (closed || result == ContentDialogResult.None) return;
            string output = result == ContentDialogResult.Secondary ? "" : ((Choice)outputPicker.SelectedItem).Id;
            if (await Act(new("app-automation", app.Key, Text: output))) await LoadStudio();
        }
        finally { editingApplicationAutomation = false; }
    }
}
