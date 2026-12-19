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
        if (DetailCards == null || largePlayback == large) return;
        largePlayback = large;
        foreach (var card in DetailCards.Children.OfType<Border>())
        {
            card.Padding = large ? new Thickness(24, 20, 24, 20) : new Thickness(20, 16, 20, 16);
        }
        foreach (var heading in new[] { InfoHeading, VolumeHeading, LatencyHeading, VolumeValue })
        {
            heading.FontSize = large ? 20 : 16;
        }
        OutputLabel.FontSize = large ? 14 : 13;
        VolumeControls.Spacing = LatencyControls.Spacing = large ? 12 : 8;
        DetailCards.Spacing = 12;
        ConnectButton.MinWidth = large ? 96 : 88;
        ConnectButton.FontSize = 14;
        Mute.FontSize = large ? 14 : 13;
        LatencyNumber.Width = large ? 80 : 72;
        foreach (var button in LatencyPresets.Children.OfType<ToggleButton>())
        {
            button.FontSize = large ? 13 : 12;
            button.Padding = large ? new Thickness(8, 6, 8, 6) : new Thickness(4, 6, 4, 6);
        }
        PhotoArea.Height = stackedPlayback == true ? 84 : large ? 216 : 180;
        PlayingName.FontSize = large ? 22 : 20;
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
                CornerRadius = new CornerRadius(8),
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
        FinishLabel.Text = finish?.Name ?? "";
        FinishLabel.Visibility = finish == null ? Visibility.Collapsed : Visibility.Visible;
        EditSpeaker.IsEnabled = EditSpeakerMenuItem.IsEnabled = device != null;
        AutomationProperties.SetName(SpeakerPhoto, product.Name + " " + finish?.Name);
        var sampleRate = state.Rate == "48000" ? "48 kHz" : "44.1 kHz";
        var stereoTag = device?.IsStereo == true ? " · 立体声对" : "";
        var busyNote = !state.Active && device?.Busy == true ? " · 正被占用" : "";
        OutputLabel.Text = device == null
            ? "前往设备页选择局域网音箱"
            : product.Name + stereoTag + "  ·  " + (state.Active ? "AirPlay  ·  " + sampleRate : state.Status + busyNote);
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
        if (DetailCards == null || e.NewSize.Width < 1) return;
        bool stack = e.NewSize.Width < 560;
        if (stackedPlayback == stack) return;
        stackedPlayback = stack;
        Grid.SetColumnSpan(PortraitCard, stack ? 2 : 1);
        Grid.SetColumn(DetailCards, stack ? 0 : 1);
        Grid.SetColumnSpan(DetailCards, stack ? 2 : 1);
        Grid.SetRow(DetailCards, stack ? 1 : 0);
        DetailCards.Margin = stack ? new Thickness(0, 5, 0, 0) : new Thickness(0);
        PortraitLayout.ColumnDefinitions[0].Width = stack ? new GridLength(88) : new GridLength(1, GridUnitType.Star);
        PortraitLayout.ColumnDefinitions[1].Width = stack ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        Grid.SetColumnSpan(PhotoArea, stack ? 1 : 2);
        PhotoArea.Height = stack ? 84 : largePlayback == true ? 216 : 180;
        Grid.SetColumn(PortraitCaption, stack ? 1 : 0);
        Grid.SetRow(PortraitCaption, stack ? 0 : 1);
        Grid.SetColumnSpan(PortraitCaption, stack ? 1 : 2);
        PortraitCaption.Margin = stack ? new Thickness(12, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        Grid.SetRow(SpeakerSection, stack ? 1 : 2);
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
