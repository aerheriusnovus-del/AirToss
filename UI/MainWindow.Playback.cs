using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;

namespace WinPod.UI;

public sealed partial class MainWindow
{
    private enum AppPage { Playback, Mixer, Logs, Settings }
    private enum SettingsTab { General, Audio, Automation, Appearance }

    static readonly string[] PageNames = ["播放", "混音台", "运行记录", "设置"];
    static readonly string[] PresetScenes = ["游戏", "观影", "听歌", "稳妥"];
    readonly DispatcherTimer latencyTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    (string? Id, int Value)? pendingLatency, sendingLatency;
    bool paintingLatency, draggingLatency;
    bool? stackedPlayback;
    Uri? portraitUri;
    bool? largePlayback;
    Entry? recentHead;
    string expandedRecent = "";
    bool IsMaximized => AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };

    static string ActivityLine(Entry e) => $"{e.Time:HH:mm:ss}   {e.Summary}";

    static string FormatRecent(Entry[] newestFirst)
    {
        var lines = new List<string>(3);
        bool includedVolume = false;
        foreach (var entry in newestFirst)
        {
            if (entry.Kind == "音量")
            {
                if (includedVolume) continue;
                includedVolume = true;
            }
            lines.Add(ActivityLine(entry));
            if (lines.Count == 3) break;
        }
        return string.Join(Environment.NewLine, lines);
    }

    void ShowRecent(Panel state)
    {
        var latest = state.Events.FirstOrDefault();
        string text = latest == null
            ? "等待连接记录"
            : IsMaximized && latest == recentHead
                ? expandedRecent
                : ActivityLine(latest);
        if (Recent.Text != text) Recent.Text = text;
    }

    void SetPlaybackScale(bool large)
    {
        if (ControlConsole == null || largePlayback == large) return;
        largePlayback = large;
        VolumeHeading.FontSize = LatencyHeading.FontSize = large ? 16 : 15;
        VolumeValue.FontSize = large ? 28 : 24;
        PlayingName.FontSize = stackedPlayback == true ? 18 : large ? 24 : 22;
        LatencyNumber.Width = large ? 80 : 72;
        ConnectButton.MinWidth = stackedPlayback == true ? 120 : large ? 196 : 168;
        foreach (var button in LatencyPresets.Children.OfType<ToggleButton>())
        {
            button.FontSize = large ? 13 : 12;
            button.Padding = large ? new Thickness(8, 6, 8, 6) : new Thickness(4, 6, 4, 6);
        }
        PhotoArea.Height = stackedPlayback == true ? 80 : large ? 252 : 204;
    }

    void InitializePlayback()
    {
        for (int i = 0; i < Presets.Length; i++)
        {
            int value = Presets[i];
            string scene = PresetScenes[i];
            var button = new ToggleButton
            {
                Content = $"{scene} {value}",
                Tag = value,
                FontSize = 12,
                MinWidth = 0,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 6, 4, 6),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, $"{value} ms");
            ToolTipService.SetToolTip(button, $"{scene}模式（{value} ms）");
            button.Click += ChoosePreset;
            Grid.SetColumn(button, i);
            LatencyPresets.Children.Add(button);
        }

        latencyTimer.Tick += async (_, _) =>
        {
            latencyTimer.Stop();
            await CommitLatency();
        };
        LatencySlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            draggingLatency = true;
            latencyTimer.Stop();
        }), true);
        PointerEventHandler release = (_, _) =>
        {
            draggingLatency = false;
            if (pendingLatency.HasValue)
            {
                latencyTimer.Stop();
                latencyTimer.Start();
            }
        };
        LatencySlider.AddHandler(UIElement.PointerReleasedEvent, release, true);
        LatencySlider.AddHandler(UIElement.PointerCaptureLostEvent, release, true);
        LatencySlider.AddHandler(UIElement.PointerCanceledEvent, release, true);
    }

    Device? PortraitDevice => panel?.Devices.FirstOrDefault(d => panel.Active && d.Id == panel.Current) ?? Selected ?? panel?.LastDevice;

    void RenderPortrait(Panel state)
    {
        var device = PortraitDevice;
        var product = HomePodCatalog.Resolve(device?.Model);
        var saved = DisplayFinish(device);
        var finish = product.Colors.FirstOrDefault(x => x.Key == saved) ?? product.Colors.FirstOrDefault();
        var uri = product.ImageUri(finish?.Key);
        if (uri != portraitUri)
        {
            portraitUri = uri;
            SpeakerPhoto.Source = uri == null ? null : new BitmapImage(uri) { DecodePixelWidth = 512 };
        }
        PhotoFallback.Visibility = uri == null ? Visibility.Visible : Visibility.Collapsed;
        var name = device == null ? "选择音箱" : DisplayName(device);
        PlayingName.Text = name;
        var finishParts = new List<string>();
        if (device != null) finishParts.Add(product.Name);
        if (device?.IsStereo == true) finishParts.Add("立体声对");
        if (finish?.Name is { Length: > 0 } finishName) finishParts.Add(finishName);
        FinishLabel.Text = string.Join(" · ", finishParts);
        FinishLabel.Visibility = finishParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EditSpeaker.IsEnabled = EditSpeakerMenuItem.IsEnabled = device != null;
        AutomationProperties.SetName(SpeakerPhoto, product.Name + " " + finish?.Name);
        var sampleRate = state.Rate == "48000" ? "48 kHz" : "44.1 kHz";
        OutputLabel.Text = device == null
            ? "请先添加局域网音箱"
            : state.Active
                ? $"{state.Status} · AirPlay · {sampleRate}"
                : device.Busy
                    ? "正被其他设备占用"
                    : state.Status;
    }

    async void EditPortrait(object sender, RoutedEventArgs e)
    {
        if (PortraitDevice is not { } device) return;
        try
        {
            if (await EditDeviceAppearance(device) && panel != null)
            {
                RenderPortrait(panel);
            }
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    void DetailSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ControlConsole == null || e.NewSize.Width < 1) return;
        bool stack = e.NewSize.Width < 640;
        if (stackedPlayback == stack) return;
        stackedPlayback = stack;
        Grid.SetColumnSpan(PortraitCard, stack ? 2 : 1);
        Grid.SetColumn(ControlConsole, stack ? 0 : 1);
        Grid.SetColumnSpan(ControlConsole, stack ? 2 : 1);
        Grid.SetRow(ControlConsole, stack ? 1 : 0);
        PlaybackDetails.RowSpacing = stack ? 12 : 16;
        PortraitCard.Padding = stack ? new Thickness(16) : new Thickness(24);
        VolumeControls.Padding = LatencyControls.Padding = stack ? new Thickness(20, 14, 20, 14) : new Thickness(24, 20, 24, 20);
        RecentControls.Padding = stack ? new Thickness(20, 12, 20, 14) : new Thickness(24, 16, 24, 20);

        PortraitLayout.ColumnDefinitions[0].Width = stack ? new GridLength(88) : new GridLength(1, GridUnitType.Star);
        PortraitLayout.ColumnDefinitions[1].Width = stack ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        Grid.SetColumnSpan(PhotoArea, stack ? 1 : 2);
        Grid.SetRowSpan(PhotoArea, stack ? 2 : 1);
        PhotoArea.Height = stack ? 80 : largePlayback == true ? 252 : 204;
        PhotoArea.Width = stack ? 80 : double.NaN;

        Grid.SetColumn(HeroTextBlock, stack ? 1 : 0);
        Grid.SetRow(HeroTextBlock, stack ? 0 : 1);
        Grid.SetColumnSpan(HeroTextBlock, stack ? 1 : 2);
        HeroTextBlock.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        HeroTextBlock.Margin = stack ? new Thickness(12, 0, 36, 0) : new Thickness(0, 12, 0, 0);
        var align = stack ? TextAlignment.Left : TextAlignment.Center;
        PlayingName.TextAlignment = align;
        FinishLabel.TextAlignment = align;
        DeviceNote.TextAlignment = align;
        StereoMembersNote.TextAlignment = align;
        HeroStatusRow.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Center;

        Grid.SetColumn(HeroActionBlock, stack ? 1 : 0);
        Grid.SetRow(HeroActionBlock, stack ? 1 : 2);
        Grid.SetColumnSpan(HeroActionBlock, stack ? 1 : 2);
        HeroActionBlock.Orientation = stack ? Orientation.Horizontal : Orientation.Vertical;
        HeroActionBlock.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        HeroActionBlock.Margin = stack ? new Thickness(12, 8, 0, 0) : new Thickness(0, 20, 0, 0);

        ConnectButton.MinWidth = stack ? 120 : largePlayback == true ? 196 : 168;
        ConnectButton.Height = stack ? 36 : 40;
        PlayingName.FontSize = stack ? 18 : largePlayback == true ? 24 : 22;
    }

    string? LatencyId => Selected?.Id ?? panel?.Current ?? panel?.Last;
    int CurrentLatency => Selected?.Latency ?? panel?.Latency ?? 240;

    void SyncLatency()
    {
        var pending = pendingLatency ?? sendingLatency;
        SetLatencyControls(pending is { } edit && edit.Id == LatencyId ? edit.Value : CurrentLatency);
    }

    void SetLatencyControls(int value)
    {
        paintingLatency = true;
        try
        {
            if (LatencySlider.Value != value) LatencySlider.Value = value;
            if (LatencyNumber.Value != value) LatencyNumber.Value = value;
            foreach (var button in LatencyPresets.Children.OfType<ToggleButton>())
            {
                button.IsChecked = (int)button.Tag == value;
            }
        }
        finally
        {
            paintingLatency = false;
        }
    }

    void EditLatency(int value, bool immediate)
    {
        if (paintingLatency || rendering || panel == null) return;
        SetLatencyControls(value);
        pendingLatency = (LatencyId, value);
        latencyTimer.Stop();
        if (immediate) _ = CommitLatency();
        else if (!draggingLatency) latencyTimer.Start();
    }

    void ChoosePreset(object sender, RoutedEventArgs e) => EditLatency((int)((ToggleButton)sender).Tag, true);

    void LatencySliderChanged(object sender, RangeBaseValueChangedEventArgs e) => EditLatency((int)Math.Round(e.NewValue), false);

    void LatencyNumberChanged(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (panel == null || paintingLatency || rendering) return;
        if (!double.IsFinite(e.NewValue))
        {
            SyncLatency();
            return;
        }
        EditLatency((int)Math.Clamp(Math.Round(e.NewValue), 0, 2000), true);
    }

    async Task CommitLatency()
    {
        if (sendingLatency.HasValue) return;
        while (pendingLatency is { } edit)
        {
            sendingLatency = edit;
            pendingLatency = null;
            try
            {
                if (edit.Id != LatencyId || edit.Value != CurrentLatency)
                {
                    await Act(new("latency", edit.Id, edit.Value), false);
                }
                if (!closed) await Refresh();
            }
            finally
            {
                sendingLatency = null;
            }
            if (draggingLatency) break;
        }
        if (!closed && !pendingLatency.HasValue && !refreshing) SyncLatency();
    }

    void OpenLogsClick(object sender, RoutedEventArgs e) => SelectPage(AppPage.Logs);
    void BackToPlayback(object sender, RoutedEventArgs e) => SelectPage(AppPage.Playback);
}
