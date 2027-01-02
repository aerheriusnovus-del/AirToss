using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using System.IO;
using System.Text;
using System.Text.Json;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.UI;
using AirToss.Core;
using WinRT.Interop;
using Path = System.IO.Path;

namespace AirToss.UI;

public sealed partial class MainWindow : Microsoft.UI.Xaml.Window
{
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    readonly DispatcherTimer idleMinutesTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    static readonly int[] Presets = [120, 180, 240, 300];
    readonly string placement = Path.Combine(Wire.Profile, "window-wide.json");

    Panel? panel;
    bool rendering, refreshing, refreshPending, volumeSending, pinDialog, busyDialog, closed;
    readonly PendingSaveCoalescer<Command> generalSaves;
    readonly PendingSaveCoalescer<Command> automationSaves;
    int? pendingVolume;
    long historyRevision = -1;
    DateTime? nextChartExpiry;
    string? optionsKey, speakerKey;
    string appliedUiLanguage = "system";
    bool uiLanguageInitializing;
    int missedPolls;
    static string ContactWarning => L.Z("暂时无法读取托盘状态，窗口将自动重试。");
    bool motionPaused;
    bool windowMinimized;
    bool? compactLayout;
    AppPage currentPage = AppPage.Playback;
    SettingsTab currentSettingsTab = SettingsTab.General;
    Storyboard? settingsTabTransition;
    Storyboard? navIndicatorTransition;
    bool navigating;
    DateTime lastTimelineEvent;
    WindowMotion? motion;
    RectInt32 normal;

    public MainWindow()
    {
        L.SetLanguage("system");
        L.LanguageChanged += OnLanguageChanged;
        generalSaves = new(SendSaveCommandAsync, OnSavesIdle);
        automationSaves = new(SendSaveCommandAsync, OnSavesIdle);
        var assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        AppWindow.SetIcon(Path.Combine(assets, "AirToss.ico"));
        RestorePosition();

        if (Environment.GetCommandLineArgs().Contains("--warm"))
        {
            LoadMainView(assets);
            return;
        }

        Title = L.Z("AirToss 平滑延迟实验版");
        string mode = "system";
        try
        {
            mode = AppearancePreferences.Load().Mode;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        bool dark = mode == "dark" ||
            (mode == "system" && uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground).G > 128);

        var splash = new Grid
        {
            Background = new SolidColorBrush(dark ? Color.FromArgb(255, 32, 32, 32) : Colors.White)
        };
        var logo = new Image
        {
            Width = 112,
            Height = 112,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(assets, "AirToss.png")))
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(logo, "StartupLogo");
        splash.Children.Add(logo);
        Content = splash;

        Closed += (_, _) => { closed = true; L.LanguageChanged -= OnLanguageChanged; };
        splash.Loaded += async (_, _) =>
        {
            await Task.Delay(160);
            if (!closed && Content == splash)
            {
                LoadMainView(assets);
            }
        };
    }

    void LoadMainView(string assets)
    {
        InitializeComponent();
        SyncUiLanguageCombo(appliedUiLanguage);
        VersionHeading.Text = $"AirToss v{UpdateChecker.CurrentAppVersion()}";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragArea);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }
        InitializeAppearance(AppearancePage);
        InitializeChartOptions();
        InitializePlayback();
        Brand.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(assets, "AirToss.png")));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 590;
            presenter.PreferredMinimumHeight = 380;
            windowMinimized = presenter.State == OverlappedPresenterState.Minimized;
        }

        SelectPage(Environment.GetCommandLineArgs().Contains("--settings") ? AppPage.Settings : AppPage.Playback);
        BuildEqualizer();
        timer.Tick += async (_, _) => await Refresh();
        idleMinutesTimer.Tick += (_, _) =>
        {
            idleMinutesTimer.Stop();
            if (!closed && panel != null)
            {
                _ = automationSaves.FlushAsync();
            }
        };

        motion = new WindowMotion(
            WindowNative.GetWindowHandle(this),
            paused =>
            {
                motionPaused = paused;
                if (paused)
                {
                    timer.Stop();
                }
                else if (!closed && !windowMinimized)
                {
                    timer.Start();
                    _ = Refresh();
                }
            },
            RememberPosition,
            () => SelectPage(AppPage.Settings));

        AppWindow.Changed += (_, _) =>
        {
            if (AppWindow.Presenter is OverlappedPresenter p)
            {
                bool isMin = p.State == OverlappedPresenterState.Minimized;
                if (isMin != windowMinimized)
                {
                    windowMinimized = isMin;
                    if (windowMinimized)
                    {
                        timer.Stop();
                    }
                    else if (!closed && !motionPaused)
                    {
                        timer.Start();
                        _ = Refresh();
                    }
                }
            }
        };

        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated &&
                !closed &&
                !motionPaused &&
                !windowMinimized)
            {
                _ = Refresh();
            }
        };

        Closed += (_, _) =>
        {
            closed = true;
            L.LanguageChanged -= OnLanguageChanged;
            timer.Stop();
            latencyTimer.Stop();
            idleMinutesTimer.Stop();
            if (panel != null)
            {
                if (automationSaves.HasPending)
                {
                    automationSaves.Stage(BuildAutomationCommand());
                }
                if (generalSaves.HasPending)
                {
                    generalSaves.Stage(BuildGeneralOptionsCommand());
                }
            }
            var flushes = new[]
            {
                generalSaves.FlushAsync(),
                automationSaves.FlushAsync(),
                FlushLatencyOnCloseAsync()
            };
            try
            {
                Task.WhenAll(flushes).Wait(1500);
            }
            catch
            {
            }
            RememberPosition();
            motion?.Dispose();
            SavePosition();
        };

        Root.Loaded += async (_, _) =>
        {
            if (!windowMinimized && !motionPaused)
            {
                timer.Start();
            }
            await Refresh();
        };

        RefreshLanguageUi();
    }

    void RestorePosition()
    {
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var w = Math.Min(1150, work.Width);
        var h = Math.Min(680, work.Height);
        var desired = new RectInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h);
        bool maximize = false;

        try
        {
            if (File.Exists(placement) &&
                JsonSerializer.Deserialize<int[]>(File.ReadAllText(placement)) is { Length: 5 } v &&
                v[2] >= 500 &&
                v[3] >= 320)
            {
                var candidate = new RectInt32(v[0], v[1], v[2], v[3]);
                var screen = DisplayArea.GetFromRect(candidate, DisplayAreaFallback.Nearest).WorkArea;
                if (candidate.X + 100 <= screen.X + screen.Width &&
                    candidate.X + candidate.Width - 100 >= screen.X &&
                    candidate.Y >= screen.Y &&
                    candidate.Y + 64 <= screen.Y + screen.Height)
                {
                    desired = candidate;
                }
                maximize = v[4] == 1;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        AppWindow.MoveAndResize(desired);
        normal = desired;
        if (maximize && AppWindow.Presenter is OverlappedPresenter p)
        {
            p.Maximize();
        }
    }

    void RememberPosition()
    {
        if (AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            return;
        }
        var origin = AppWindow.Position;
        var size = AppWindow.Size;
        normal = new RectInt32(origin.X, origin.Y, size.Width, size.Height);
    }

    void SavePosition()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(placement)!);
            int maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } ? 1 : 0;
            AtomicFile.WriteAllText(placement, JsonSerializer.Serialize(new[] { normal.X, normal.Y, normal.Width, normal.Height, maximized }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    async Task HandleCommandConflictAsync(Command cmd, Reply reply)
    {
        string choice = "refresh";
        var dialog = new ContentDialog
        {
            Title = L.Z("控制状态已被其他客户端更新"),
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            CloseButtonText = L.Z("取消")
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var panel = new StackPanel { Spacing = 14, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = L.Z("{0}\n当前版本 {1}，可选择保留当前连接处理方式，或明确申请覆盖（接管）。", reply.Error, reply.CurrentRevision?.ToString() ?? "—"),
            TextWrapping = TextWrapping.Wrap
        });
        var bRefresh = new Button { Content = L.Z("刷新状态"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var bRetry = new Button { Content = L.Z("重试"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var bTakeover = new Button { Content = L.Z("申请接管"), HorizontalAlignment = HorizontalAlignment.Stretch };
        bRefresh.Click += (_, _) => { choice = "refresh"; dialog.Hide(); };
        bRetry.Click += (_, _) => { choice = "retry"; dialog.Hide(); };
        bTakeover.Click += (_, _) => { choice = "takeover"; dialog.Hide(); };
        buttons.Children.Add(bRefresh);
        buttons.Children.Add(bRetry);
        buttons.Children.Add(bTakeover);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        await dialog.ShowAsync();

        var fresh = await Wire.Send(new Command("state", Value: 0));
        long? freshRev = fresh.State?.ControlRevision;
        if (choice == "refresh")
        {
            await Refresh();
        }
        else if (choice == "retry")
        {
            var retryCmd = cmd with { ExpectedRevision = freshRev };
            await Act(retryCmd, true);
        }
        else if (choice == "takeover")
        {
            var takeoverCmd = cmd.Action == "connect"
                ? cmd with { Value = 1, RequestId = Guid.NewGuid().ToString("N"), ExpectedRevision = freshRev }
                : cmd with { RequestId = Guid.NewGuid().ToString("N"), ExpectedRevision = freshRev };
            await Act(takeoverCmd, true);
        }
    }

    async Task Refresh()
    {
        if (closed || motionPaused || windowMinimized) return;
        if (refreshing)
        {
            refreshPending = true;
            return;
        }
        refreshing = true;
        try
        {
            bool history = currentPage is AppPage.Logs or AppPage.LiveDelay;
            var reply = await Wire.Send(new Command("state", Value: currentPage == AppPage.Hub ? 2 : history ? 1 : 0));
            if (!closed && !motionPaused && !windowMinimized && reply.State is { } state)
            {
                if (state.UiLanguage is "system" or "zh" or "en")
                {
                    if (!string.Equals(state.UiLanguage, appliedUiLanguage, StringComparison.Ordinal))
                    {
                        appliedUiLanguage = state.UiLanguage;
                        L.SetLanguage(state.UiLanguage);
                    }
                    SyncUiLanguageCombo(state.UiLanguage);
                }
                if (currentPage == AppPage.Logs && !history) return;
                if (recentHead != state.Events.FirstOrDefault())
                {
                    recentHead = state.Events.FirstOrDefault();
                    expandedRecent = FormatRecent(state.Events);
                }
                if (currentPage == AppPage.Playback)
                {
                    ShowRecent(state);
                }
                missedPolls = 0;
                ClearWarning(ContactWarning);
                if (panel?.Revision != state.Revision || (currentPage == AppPage.Logs && historyRevision != state.Revision) ||
                    (currentPage == AppPage.Hub && panel?.LanControl is null && state.LanControl is not null))
                {
                    Render(state);
                }
                else if (currentPage == AppPage.Hub && state.LanControl?.Enabled == true &&
                    !refreshingLan && DateTime.UtcNow >= nextLanRefresh)
                {
                    _ = RefreshLanPeersAsync(background: true);
                }
                else if (currentPage == AppPage.Logs && nextChartExpiry is { } expiry && DateTime.Now >= expiry)
                {
                    DrawChart();
                }
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException)
        {
            if (!closed && ++missedPolls >= 2)
            {
                ShowError(ContactWarning);
            }
        }
        catch (Exception ex)
        {
            if (!closed)
            {
                ShowExceptionError("Refresh", ex, L.Z("刷新状态暂时中断，请稍后重试。"));
            }
        }
        finally
        {
            refreshing = false;
            if (refreshPending && !closed)
            {
                refreshPending = false;
                _ = Refresh();
            }
        }
    }

    async Task<bool> Act(Command cmd, bool refresh = true)
    {
        try
        {
            var reply = await Wire.Send(cmd);
            if (reply.Error != null)
            {
                if (reply.Conflict) await HandleCommandConflictAsync(cmd, reply);
                else ShowError(reply.Error);
                return false;
            }
            if (refresh)
            {
                await Refresh();
            }
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException)
        {
            if (!closed)
            {
                ShowError(L.Z("托盘未能及时确认操作，请刷新查看当前设置。"));
            }
            return false;
        }
        catch (Exception e)
        {
            if (!closed)
            {
                ShowExceptionError("Act", e, L.Z("操作暂时未完成，请稍后重试。"));
            }
            return false;
        }
    }

    void ClearWarning(string text)
    {
        if (ErrorBar.IsOpen && ErrorBar.Message == text)
        {
            ErrorBar.IsOpen = false;
        }
    }

    void ShowExceptionError(string origin, Exception error, string fallbackMessage)
    {
        try
        {
            Directory.CreateDirectory(Wire.Profile);
            string path = Path.Combine(Wire.Profile, "ui-errors.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024) File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{origin}] {error.GetType().FullName}: {error.Message}{Environment.NewLine}{error.StackTrace}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
        }
        string text = error is OperationCanceledException
            ? fallbackMessage
            : string.IsNullOrWhiteSpace(error.Message) ? fallbackMessage : error.Message;
        ShowError(text);
    }

    void ShowError(string message, InfoBarSeverity severity = InfoBarSeverity.Warning)
    {
        if (message is "The operation was canceled." or "A task was canceled.")
            message = L.Z("操作已取消或响应超时，请稍后重试。");
        ErrorBar.Severity = severity;
        ErrorBar.Message = message;
        ErrorBar.Visibility = Visibility.Visible;
        ErrorBar.IsOpen = true;
    }

    void DismissError(InfoBar sender, InfoBarClosedEventArgs args) => sender.Visibility = Visibility.Collapsed;

    Device? Selected => Speakers.SelectedItem as Device;

    void Render(Panel state)
    {
        rendering = true;
        try
        {
            var prev = panel;
            panel = state;
            var key = string.Join("|", state.Devices.Select(d => $"{d.Id}={d.Name}={d.Model}={d.Latency}={d.Busy}={d.IsStereo}={d.IsCustomStereo}={d.Complete}={d.Members?.Length ?? 0}"));
            if (speakerKey != key || prev?.Current != state.Current)
            {
                var selected = Selected?.Id;
                speakerKey = key;
                Speakers.ItemsSource = state.Devices;
                Speakers.SelectedItem = state.Devices.FirstOrDefault(d => d.Id == (state.Active ? state.Current : selected))
                    ?? state.Devices.FirstOrDefault(d => d.Id == state.Last)
                    ?? state.Devices.FirstOrDefault();
            }

            Speakers.IsEnabled = !state.Active;
            RenderPortrait(state);
            if (state.Devices.Length == 0)
            {
                DeviceNote.Text = L.Z("请确认音箱与电脑在同一局域网，或通过「管理」手动添加");
                DeviceNote.Visibility = Visibility.Visible;
            }
            else if (Selected is { IsStereo: true, Complete: false })
            {
                DeviceNote.Text = L.Z("立体声成员 {0}/2 在线，需全部在线后连接", Selected.Members?.Length ?? 0);
                DeviceNote.Visibility = Visibility.Visible;
            }
            else
            {
                DeviceNote.Visibility = Visibility.Collapsed;
            }
            if (Selected is { IsStereo: true, Complete: false } stereo)
            {
                string memberText = stereo.Members is { Length: > 0 } ? string.Join(" / ", stereo.Members) : L.Z("暂无在线成员");
                StereoMembersNote.Text = memberText;
                StereoMembersNote.Visibility = Visibility.Visible;
            }
            else
            {
                StereoMembersNote.Visibility = Visibility.Collapsed;
            }

            Status.Text = state.Status;
            bool darkTheme = Root.RequestedTheme == ElementTheme.Dark;
            bool transitional = state.Status.Contains(L.Z("正在连接"), StringComparison.Ordinal) || state.Status.Contains(L.Z("正在配对"), StringComparison.Ordinal);
            Color statusColor = !state.Active
                ? Color.FromArgb(140, 142, 142, 147)
                : transitional
                    ? (darkTheme ? Color.FromArgb(255, 255, 159, 10) : Color.FromArgb(255, 201, 112, 0))
                    : (darkTheme ? Color.FromArgb(255, 48, 209, 88) : Color.FromArgb(255, 36, 138, 61));
            var statusBrush = new SolidColorBrush(statusColor);
            Light.Fill = statusBrush;
            HeroLight.Fill = statusBrush;
            ConnectButton.Content = state.Active ? L.Z("断开") : Selected != null ? L.Z("连接") : L.Z("添加音箱");
            ConnectButton.IsEnabled = state.Active || Selected == null || Selected.Complete;
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentRes) && accentRes is Style accentStyle)
            {
                ConnectButton.Style = state.Active ? null : accentStyle;
            }
            string hotkeyText = state.HotkeyReady && state.Hotkey.Length > 0 ? Chord.Label(state.Hotkey) : "";
            HotkeyBadge.Text = hotkeyText;
            HotkeyPill.Visibility = hotkeyText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Pair.IsEnabled = !state.Active && Selected != null && Selected.Complete;
            Forget.Visibility = Selected?.Id.StartsWith("manual:") == true && !state.Active ? Visibility.Visible : Visibility.Collapsed;
            RemoveStereo.Visibility = Selected?.IsCustomStereo == true && !state.Active ? Visibility.Visible : Visibility.Collapsed;
            SpeakerDestructiveSep.Visibility = (Forget.Visibility == Visibility.Visible || RemoveStereo.Visibility == Visibility.Visible)
                ? Visibility.Visible
                : Visibility.Collapsed;

            Volume.IsEnabled = state.Volume.HasValue;
            if (!volumeSending && !pendingVolume.HasValue && state.Volume.HasValue)
            {
                Volume.Value = state.Volume.Value;
            }
            if (!volumeSending)
            {
                VolumeValue.Text = state.Volume is int level ? $"{level}" : "—";
            }

            MuteIcon.Glyph = state.Volume == 0 ? "\uE74F" : "\uE767";
            string muteLabel = state.Volume == 0 ? L.Z("恢复音量") : L.Z("静音");
            ToolTipService.SetToolTip(Mute, muteLabel);
            AutomationProperties.SetName(Mute, muteLabel);
            Mute.IsEnabled = state.CanMute;
            Mark.IsEnabled = LogMark.IsEnabled = state.Active;
            CalibrateButton.IsEnabled = SettingsCalibrateButton.IsEnabled = state.CanCalibrateNow;
            string calTip = state.CanCalibrateNow ? L.Z("在 Stable 稳定播放状态下校准音画同步") : L.Z("需处于 Stable 稳定播放状态（过渡或连接中不可校准）");
            ToolTipService.SetToolTip(CalibrateButton, calTip);
            ToolTipService.SetToolTip(SettingsCalibrateButton, calTip);
            SyncLatency();
            RenderPhaseTwoOptions(state);
            VolumeSubhead.Text = state.Active ? L.Z("键盘音量键与系统混音台已同步") : L.Z("连接后同步 HomePod 音量与系统音量键");
            var sample = state.Samples.LastOrDefault();
            if (currentPage == AppPage.LiveDelay) DrawLiveDelay(state);
            if (currentPage == AppPage.Hub) RenderLanControl(state);
            LiveLatencyValue.Text = !state.Active
                ? L.Z("待机就绪")
                : sample?.LocalMs != null || sample?.NetworkMs != null
                    ? $"{sample?.LocalMs?.ToString("F1") ?? "—"} / {sample?.NetworkMs?.ToString("F1") ?? "—"} ms"
                    : L.Z("采集预热中");
            LiveCalibrationValue.Text = state.CalibratedOffsetMs is int calOffset
                ? L.Z("已校准 {0} ms", calOffset)
                : L.Z("跟随 {0} ms", state.Latency);
            var rules = new List<string>();
            if (state.Reconnect) rules.Add(L.Z("自动重连"));
            if (state.AvoidBusy) rules.Add(L.Z("避让"));
            if (state.AutoGameLatency) rules.Add(L.Z("游戏低延迟"));
            if (state.IdleDisconnect) rules.Add(L.Z("定时断开"));
            LiveRulesValue.Text = rules.Count > 0 ? string.Join(" · ", rules) : L.Z("手动控制");

            var optionState = $"{state.Hotkey}/{state.WindowHotkey}/{state.HotkeyReady}/{state.WindowHotkeyReady}/{state.Reconnect}/{state.Standby}/{state.Rate}/{state.HotkeyToast}/{state.AvoidBusy}/{state.AutoGameLatency}/{state.StartAtLogin}/{state.AutoConnect}/{state.IdleDisconnect}/{state.IdleDisconnectMinutes}/{state.IdleScheduleOnly}/{state.IdleStart}/{state.IdleEnd}/{state.CalibratedOffsetMs}";
            if (!generalSaves.IsBusy && !automationSaves.IsBusy && optionState != optionsKey)
            {
                optionsKey = optionState;
                ShowChords();
                Reconnect.IsOn = state.Reconnect;
                Standby.IsOn = state.Standby;
                HotkeyToast.IsOn = state.HotkeyToast;
                AvoidBusy.IsOn = state.AvoidBusy;
                AutoGameLatency.IsOn = state.AutoGameLatency;
                StartAtLogin.IsOn = state.StartAtLogin;
                AutoConnect.IsOn = state.AutoConnect;
                IdleDisconnect.IsOn = state.IdleDisconnect;
                IdleMinutes.Value = state.IdleDisconnectMinutes;
                IdleScheduleOnly.IsOn = state.IdleScheduleOnly;
                if (TimeSpan.TryParse(state.IdleStart, out var startSpan)) IdleStartTime.Time = startSpan;
                if (TimeSpan.TryParse(state.IdleEnd, out var endSpan)) IdleEndTime.Time = endSpan;
                SyncIdleScheduleUi();
                CalibrationStatus.Text = state.CalibratedOffsetMs is int cal
                    ? L.Z("已校准：{0} ms（已向配套浏览器扩展同步，清除后跟随目标延迟）", cal)
                    : L.Z("未校准（浏览器扩展默认跟随目标延迟）");
                Rate.SelectedIndex = state.Rate == "48000" ? 1 : 0;
                if (!state.HotkeyReady)
                {
                    ShowError(L.Z("连接快捷键已被其他应用占用，可在设置中更换。"));
                }
            }

            if (currentPage == AppPage.Logs && historyRevision != state.Revision)
            {
                historyRevision = state.Revision;
                EventCountLabel.Text = state.Events.Length > 0 ? L.Z("共 {0} 条", state.Events.Length) : L.Z("暂无记录");
                if (state.Events.FirstOrDefault()?.Time is { } newest && newest != lastTimelineEvent)
                {
                    Timeline.ItemsSource = state.Events
                        .Select(x => new LogLine($"{x.Time:HH:mm:ss}   {L.Z(x.Kind)} · {x.Summary}", x.Details))
                        .ToArray();
                    lastTimelineEvent = newest;
                }
                DrawChart();
            }

            if (state.PinDevice != null && !pinDialog)
            {
                _ = ShowPin(state.PinDevice);
            }
            if (state.BusyDeviceId != null && !busyDialog)
            {
                _ = ShowBusyPrompt(state.BusyDeviceId, state.BusyDeviceName ?? "HomePod");
            }
        }
        finally
        {
            rendering = false;
        }
    }

    void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering && panel != null)
        {
            Render(panel);
        }
    }

    async void ConnectClick(object sender, RoutedEventArgs e)
    {
        if (panel?.Active != true && Selected == null)
        {
            AddSpeaker(sender, e);
            return;
        }
        await Act(panel?.Active == true ? new Command("stop") : new Command("connect", Selected?.Id));
    }

    async void PairClick(object sender, RoutedEventArgs e) => await Act(new Command("pair", Selected?.Id));
    async void ForgetClick(object sender, RoutedEventArgs e) => await Act(new Command("forget", Selected?.Id));
    async void RemoveStereoClick(object sender, RoutedEventArgs e) => await Act(new Command("stereo-remove", Selected?.Id));
    async void MuteClick(object sender, RoutedEventArgs e) => await Act(new Command("mute"));
    async void MarkClick(object sender, RoutedEventArgs e) => await Act(new Command("mark"));

    async void VolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (rendering || !Volume.IsEnabled || panel?.Volume == null)
        {
            return;
        }
        pendingVolume = (int)Math.Round(e.NewValue);
        VolumeValue.Text = $"{pendingVolume}";
        if (volumeSending)
        {
            return;
        }
        volumeSending = true;
        try
        {
            while (pendingVolume is { } value)
            {
                pendingVolume = null;
                if (!await Act(new Command("volume", Value: value), false))
                {
                    break;
                }
            }
        }
        finally
        {
            volumeSending = false;
        }
    }

    void UiLanguageComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (uiLanguageInitializing || closed) return;
        if (UiLanguageCombo?.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (tag is not ("system" or "zh" or "en")) return;
        appliedUiLanguage = tag;
        L.SetLanguage(tag);
        _ = SendUiLanguageAsync(tag);
    }

    async Task SendUiLanguageAsync(string tag)
    {
        try
        {
            await Wire.Send(new Command("ui-language", Text: tag));
        }
        catch
        {
            return;
        }
        if (!closed && !motionPaused)
        {
            if (DispatcherQueue.HasThreadAccess) await Refresh();
            else DispatcherQueue.TryEnqueue(() => _ = Refresh());
        }
    }

    void SyncUiLanguageCombo(string? tag)
    {
        if (UiLanguageCombo == null) return;
        uiLanguageInitializing = true;
        try
        {
            SelectComboTag(UiLanguageCombo, tag, "system");
        }
        finally
        {
            uiLanguageInitializing = false;
        }
    }

    void OnLanguageChanged()
    {
        void Apply()
        {
            if (closed) return;
            Title = L.Z("AirToss 平滑延迟实验版");
            RefreshLanguageUi();
        }
        if (DispatcherQueue.HasThreadAccess) Apply();
        else DispatcherQueue.TryEnqueue(Apply);
    }

    void RefreshLanguageUi()
    {
        if (closed || Root == null || PageTitle == null) return;
        SyncUiLanguageCombo(appliedUiLanguage);
        UiLocalizer.Apply(Content as DependencyObject);
        RefreshAppearanceLanguage();
        RefreshPlaybackLanguage();
        PageTitle.Text = L.Z(PageNames[(int)currentPage]);
        if (panel is { } state)
        {
            SyncIdleScheduleUi();
            optionsKey = null;
            if (currentPage == AppPage.Logs) historyRevision = -1;
            ShowRecent(state);
            Render(state);
        }
        if (currentPage == AppPage.Mixer) _ = LoadStudio();
    }

    void GeneralOptionChanged(object sender, RoutedEventArgs e)
    {
        if (rendering || panel == null) return;
        QueueGeneralOptionsSave();
    }

    void GeneralOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || panel == null) return;
        QueueGeneralOptionsSave();
    }

    void AutomationOptionChanged(object sender, RoutedEventArgs e)
    {
        if (rendering || panel == null) return;
        QueueAutomationSave();
    }

    void IdleOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (rendering) return;
        SyncIdleScheduleUi();
        if (panel != null) QueueAutomationSave();
    }

    void IdleTimeChanged(object sender, TimePickerValueChangedEventArgs e)
    {
        if (rendering) return;
        SyncIdleScheduleUi();
        if (panel != null) QueueAutomationSave();
    }

    void IdleMinutesChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (rendering || panel == null || !double.IsFinite(args.NewValue)) return;
        automationSaves.Stage(BuildAutomationCommand());
        idleMinutesTimer.Stop();
        idleMinutesTimer.Start();
    }

    void SyncIdleScheduleUi()
    {
        IdleDetailPanel.Visibility = IdleDisconnect.IsOn ? Visibility.Visible : Visibility.Collapsed;
        IdleRangePanel.Visibility = IdleScheduleOnly.IsOn ? Visibility.Visible : Visibility.Collapsed;
        var s = IdleStartTime.Time;
        var e = IdleEndTime.Time;
        IdleRangeHint.Text = !IdleScheduleOnly.IsOn
            ? L.Z("全天候生效：连续静音超时即自动断开。")
            : s == e
                ? L.Z("开始与结束时间相同，相当于全天 24 小时生效。")
                : s > e
                    ? L.Z("跨午夜生效：每天 {0} 至次日 {1}。", s.ToString("hh\\:mm"), e.ToString("hh\\:mm"))
                    : L.Z("每日 {0} 至 {1} 生效。", s.ToString("hh\\:mm"), e.ToString("hh\\:mm"));
    }

    Command BuildGeneralOptionsCommand()
    {
        int flags = 256
            | (Reconnect.IsOn ? 1 : 0)
            | (Standby.IsOn ? 2 : 0)
            | (HotkeyToast.IsOn ? 4 : 0)
            | (AvoidBusy.IsOn ? 8 : 0)
            | (AutoGameLatency.IsOn ? 16 : 0);
        string rate = Rate.SelectedIndex == 1 ? "48000" : "44100";
        return new Command("options", Value: flags, Text: rate);
    }

    Command BuildAutomationCommand()
    {
        int minutes = double.IsFinite(IdleMinutes.Value)
            ? Math.Clamp((int)Math.Round(IdleMinutes.Value), 1, 240)
            : 15;
        var payload = new AutomationPayload(
            StartAtLogin.IsOn,
            AutoConnect.IsOn,
            IdleDisconnect.IsOn,
            minutes,
            IdleScheduleOnly.IsOn,
            $"{IdleStartTime.Time:hh\\:mm}",
            $"{IdleEndTime.Time:hh\\:mm}");
        return new Command("automation", Text: JsonSerializer.Serialize(payload));
    }

    void QueueGeneralOptionsSave()
    {
        _ = generalSaves.Enqueue(BuildGeneralOptionsCommand());
    }

    void QueueAutomationSave()
    {
        idleMinutesTimer.Stop();
        _ = automationSaves.Enqueue(BuildAutomationCommand());
    }

    async Task SendSaveCommandAsync(Command cmd)
    {
        try
        {
            var reply = await Wire.Send(cmd).ConfigureAwait(false);
            if (reply.Error != null && !closed)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!closed) ShowError(reply.Error);
                });
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException)
        {
            if (!closed)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!closed) ShowError(L.Z("托盘未能及时确认操作，请刷新查看当前设置。"));
                });
            }
        }
        catch (Exception e)
        {
            if (!closed)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!closed) ShowExceptionError("SendSaveCommandAsync", e, L.Z("设置保存未完成，请稍后重试。"));
                });
            }
        }
    }

    void OnSavesIdle()
    {
        if (closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && !generalSaves.IsBusy && !automationSaves.IsBusy)
            {
                optionsKey = null;
                _ = Refresh();
            }
        });
    }

    async void CreateStereoPair(object sender, RoutedEventArgs e)
    {
        var standalone = panel?.Devices.Where(d => !d.IsStereo).ToArray() ?? [];
        if (standalone.Length < 2)
        {
            ShowError(L.Z("当前局域网内不足两台独立音箱，请先确认两台音箱均在线或手动添加。"));
            return;
        }
        var name = new TextBox { Header = L.Z("立体声对名称"), PlaceholderText = L.Z("如：书桌立体声"), Text = $"{standalone[0].Name} + {standalone[1].Name}" };
        var primary = new ComboBox { Header = L.Z("主音箱（负责音量同步）"), ItemsSource = standalone, DisplayMemberPath = "Name", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        var secondary = new ComboBox { Header = L.Z("副音箱"), ItemsSource = standalone, DisplayMemberPath = "Name", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 1 };
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(name);
        stack.Children.Add(primary);
        stack.Children.Add(secondary);

        var dialog = new ContentDialog
        {
            Title = L.Z("组合多台 HomePod 立体声对"),
            Content = stack,
            PrimaryButtonText = L.Z("创建"),
            CloseButtonText = L.Z("取消"),
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (primary.SelectedItem is not Device left || secondary.SelectedItem is not Device right || left.Id == right.Id)
            {
                ShowError(L.Z("请选择两台不同的独立音箱来组成立体声对。"));
                return;
            }
            var payload = new StereoPairPayload(name.Text.Trim(), left.Id, right.Id);
            await Act(new Command("stereo-add", Text: JsonSerializer.Serialize(payload)));
        }
    }

    async void OpenCalibratorClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (panel is { CanCalibrateNow: false })
            {
                ShowError(L.Z("音画校准需在 Stable 稳定播放状态下进行，请等待当前过渡完成后再试。"));
                return;
            }
            int targetMs = panel?.Latency ?? 240;
            int initialMs = panel?.CalibratedOffsetMs ?? targetMs;
            var outcome = await SyncCalibratorDialog.ShowAsync(
                Root.XamlRoot,
                Root.RequestedTheme,
                initialMs,
                panel?.CalibratedOffsetMs,
                targetMs,
                panel?.Active == true);
            if (outcome.Clear)
            {
                await Act(new Command("calibration", Value: -1));
            }
            else if (outcome.Save)
            {
                await Act(new Command("calibration", Value: outcome.OffsetMs));
            }
        }
        catch (Exception ex)
        {
            ShowExceptionError("OpenCalibratorClick", ex, L.Z("音画校准窗口未能正常完成，请重试。"));
        }
    }

    void OpenExtensionFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            var published = Path.Combine(parent, "BrowserExtension");
            var source = Path.GetFullPath(Path.Combine(parent, "..", "..", "..", "BrowserExtension"));
            var repoFallback = Path.GetFullPath(Path.Combine(parent, "..", "BrowserExtension"));
            var target = Directory.Exists(published) ? published
                : Directory.Exists(repoFallback) ? repoFallback
                : Directory.Exists(source) ? source
                : null;
            if (target == null)
            {
                ShowError(L.Z("未找到 BrowserExtension 扩展目录，请重新构建完整发布包。"));
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowExceptionError("OpenExtensionFolderClick", ex, L.Z("无法打开浏览器扩展目录。"));
        }
    }

    async void CheckUpdateClick(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = L.Z("正在检查最新版本…");
        try
        {
            var result = await UpdateChecker.CheckLatestAsync(UpdateChecker.CurrentAppVersion());
            if (closed) return;
            UpdateStatusText.Text = result.Message;

            if (result.Status == UpdateStatus.UpdateAvailable)
            {
                var dialog = new ContentDialog
                {
                    Title = L.Z("发现新版本 v{0}", result.LatestVersion),
                    Content = L.Z("当前版本：v{0}\n最新版本：v{1}\n\n国内网络若打不开 GitHub，可启用代理后再下载。\n首次运行安装包或新版本时，若出现 Windows SmartScreen 提示「Windows 已保护你的电脑」，请点击「更多信息」→「仍要运行」。", result.CurrentVersion, result.LatestVersion),
                    PrimaryButtonText = L.Z("打开下载页"),
                    CloseButtonText = L.Z("暂不更新"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Root.XamlRoot,
                    RequestedTheme = Root.RequestedTheme
                };
                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    OpenExternalUrl(result.ReleaseUrl);
                }
            }
        }
        finally
        {
            if (!closed) CheckUpdateButton.IsEnabled = true;
        }
    }

    void OpenReleasesClick(object sender, RoutedEventArgs e) => OpenExternalUrl(UpdateChecker.LatestReleaseUrl);

    void OpenVbCableClick(object sender, RoutedEventArgs e) => OpenExternalUrl(UpdateChecker.VbCablePageUrl);

    void OpenExternalUrl(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                ShowError(L.Z("仅允许打开安全的 HTTPS 链接。"));
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowExceptionError("OpenExternalUrl", ex, L.Z("无法打开外部链接。"));
        }
    }

    async void AddSpeaker(object sender, RoutedEventArgs e)
    {
        var name = new TextBox { Header = L.Z("显示名称"), PlaceholderText = "HomePod mini" };
        var ip = new TextBox { Header = L.Z("音箱的局域网 IPv4 地址") };
        var port = new NumberBox { Header = L.Z("端口"), Minimum = 1, Maximum = 65535, Value = 7000 };
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(name);
        stack.Children.Add(ip);
        stack.Children.Add(port);

        var dialog = new ContentDialog
        {
            Title = L.Z("手动添加音箱"),
            Content = stack,
            PrimaryButtonText = L.Z("添加"),
            CloseButtonText = L.Z("取消"),
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await Act(new Command("manual", name.Text, (int)port.Value, ip.Text.Trim()));
        }
    }

    async Task ShowPin(string device)
    {
        pinDialog = true;
        try
        {
            var pin = new TextBox { Header = L.Z("输入音箱提供的配对码"), MaxLength = 16 };
            var dialog = new ContentDialog
            {
                Title = L.Z("与 {0} 配对", device),
                Content = pin,
                PrimaryButtonText = L.Z("确认"),
                CloseButtonText = L.Z("取消"),
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.RequestedTheme
            };
            var result = await dialog.ShowAsync();
            await Act(new Command("pin", Text: result == ContentDialogResult.Primary ? pin.Text : null), false);
        }
        catch (Exception e)
        {
            ShowExceptionError("ShowPin", e, L.Z("配对窗口未能正常完成，请重试。"));
        }
        finally
        {
            pinDialog = false;
        }
    }

    async Task ShowBusyPrompt(string id, string name)
    {
        busyDialog = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = L.Z("音箱正在被其他设备使用"),
                Content = L.Z("{0} 当前正在播放其他设备的音频，AirToss 已自动避让。是否接管播放？", name),
                PrimaryButtonText = L.Z("接管播放"),
                CloseButtonText = L.Z("保持避让"),
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.RequestedTheme
            };
            var result = await dialog.ShowAsync();
            await Act(new Command("dismiss-busy"), false);
            if (result == ContentDialogResult.Primary)
            {
                await Act(new Command("connect", id, Value: 1));
            }
            else
            {
                await Refresh();
            }
        }
        catch (Exception e)
        {
            ShowExceptionError("ShowBusyPrompt", e, L.Z("音箱占用提示窗口未能正常完成，请重试。"));
        }
        finally
        {
            busyDialog = false;
        }
    }

    void SelectPage(AppPage page, SettingsTab? settingsTab = null)
    {
        if (SettingsPage == null) return;
        navigating = true;
        try
        {
            Navigation.SelectedIndex = page == AppPage.Settings ? -1 : page switch { AppPage.LiveDelay => 3, AppPage.Hub => 4, _ => (int)page };
            SettingsNavigation.SelectedIndex = page == AppPage.Settings ? 0 : -1;
        }
        finally
        {
            navigating = false;
        }
        _ = SwitchPageAsync(page, settingsTab);
    }

    async void Navigate(object sender, SelectionChangedEventArgs args)
    {
        if (navigating || SettingsPage == null || Navigation.SelectedIndex is < 0 or > 4) return;
        navigating = true;
        try
        {
            SettingsNavigation.SelectedIndex = -1;
        }
        finally
        {
            navigating = false;
        }
        await SwitchPageAsync(Navigation.SelectedIndex switch { 3 => AppPage.LiveDelay, 4 => AppPage.Hub, _ => (AppPage)Navigation.SelectedIndex });
    }

    async void NavigateSettings(object sender, SelectionChangedEventArgs args)
    {
        if (navigating || SettingsPage == null || SettingsNavigation.SelectedIndex != 0) return;
        navigating = true;
        try
        {
            Navigation.SelectedIndex = -1;
        }
        finally
        {
            navigating = false;
        }
        await SwitchPageAsync(AppPage.Settings);
    }

    void SettingsTabClick(object sender, RoutedEventArgs e)
    {
        var tab = (sender as FrameworkElement)?.Tag switch
        {
            "audio" => SettingsTab.Audio,
            "automation" => SettingsTab.Automation,
            "appearance" => SettingsTab.Appearance,
            _ => SettingsTab.General
        };
        _ = ApplySettingsTabAsync(tab);
    }

    void OpenAudioSettingsClick(object sender, RoutedEventArgs e) => SelectPage(AppPage.Settings, SettingsTab.Audio);
    void OpenSceneSettingsClick(object sender, RoutedEventArgs e) => SelectPage(AppPage.Settings, SettingsTab.Automation);

    async Task ApplySettingsTabAsync(SettingsTab tab)
    {
        var previousTab = currentSettingsTab;
        settingsTabTransition?.Stop();
        currentSettingsTab = tab;
        SettingsGeneralPanel.Visibility = tab == SettingsTab.General ? Visibility.Visible : Visibility.Collapsed;
        SettingsAudioPanel.Visibility = tab == SettingsTab.Audio ? Visibility.Visible : Visibility.Collapsed;
        SettingsAutomationPanel.Visibility = tab == SettingsTab.Automation ? Visibility.Visible : Visibility.Collapsed;
        AppearancePage.Visibility = tab == SettingsTab.Appearance ? Visibility.Visible : Visibility.Collapsed;
        TabGeneral.IsChecked = tab == SettingsTab.General;
        TabAudio.IsChecked = tab == SettingsTab.Audio;
        TabAutomation.IsChecked = tab == SettingsTab.Automation;
        TabAppearance.IsChecked = tab == SettingsTab.Appearance;
        if (previousTab != tab && Root.IsLoaded && uiSettings.AnimationsEnabled)
        {
            var target = tab switch
            {
                SettingsTab.Audio => SettingsAudioPanel,
                SettingsTab.Automation => SettingsAutomationPanel,
                SettingsTab.Appearance => AppearancePage,
                _ => SettingsGeneralPanel
            };
            var fade = new DoubleAnimation { From = 0.35, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(220)) };
            Storyboard.SetTarget(fade, target);
            Storyboard.SetTargetProperty(fade, "Opacity");
            settingsTabTransition = new Storyboard { FillBehavior = FillBehavior.Stop };
            settingsTabTransition.Children.Add(fade);
            settingsTabTransition.Begin();
        }
        DetailScroll.ChangeView(null, 0, null, true);
        if (tab == SettingsTab.Audio)
        {
            await LoadStudio();
        }
    }

    async Task SwitchPageAsync(AppPage page, SettingsTab? settingsTab = null)
    {
        var previous = currentPage;
        currentPage = page;
        QueueNavIndicator(previous != page);
        var pages = new FrameworkElement[] { PlaybackPage, RoutingPage, LogPage, SettingsPage, LiveDelayPage, HubPage };
        int index = (int)page;

        PageEntrance.Stop();
        DelayChartEntrance.Stop();
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        }
        PlaybackToolbar.Visibility = page == AppPage.Playback ? Visibility.Visible : Visibility.Collapsed;
        MixerToolbar.Visibility = page == AppPage.Mixer ? Visibility.Visible : Visibility.Collapsed;
        LogsToolbar.Visibility = page == AppPage.Logs ? Visibility.Visible : Visibility.Collapsed;
        RoutingBar.Visibility = page == AppPage.Mixer ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = L.Z(PageNames[index]);
        CrumbParent.Visibility = CrumbChevron.Visibility = page == AppPage.Playback ? Visibility.Collapsed : Visibility.Visible;
        DetailScroll.ChangeView(null, 0, null, true);

        if (Root.IsLoaded && previous != page && uiSettings.AnimationsEnabled)
        {
            PageEntrance.Begin();
            if (page == AppPage.LiveDelay) DelayChartEntrance.Begin();
        }
        if (page == AppPage.Hub)
        {
            await Refresh();
        }
        else if (page == AppPage.Settings)
        {
            await ApplySettingsTabAsync(settingsTab ?? currentSettingsTab);
        }
        else
        {
            if (page == AppPage.Playback && panel != null)
            {
                ShowRecent(panel);
                await Refresh();
            }
            else if (page == AppPage.Mixer)
            {
                await LoadStudio();
            }
            else if (page == AppPage.Logs && panel != null)
            {
                historyRevision = -1;
                await Refresh();
            }
        }

        RefreshLanguageUi();
    }

    void WindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (NavSettings == null)
        {
            return;
        }
        double width = e.NewSize.Width;
        bool compact = width < 820;
        bool maximized = IsMaximized;
        SetPlaybackScale(maximized && width >= 820 && e.NewSize.Height >= 540);
        if (panel != null && currentPage == AppPage.Playback)
        {
            ShowRecent(panel);
        }

        double nav = compact ? 64 : maximized ? Math.Clamp(width * 0.19, 220, 268) : Math.Clamp(width * 0.18, 192, 224);
        if (Math.Abs(NavWidth.Width.Value - nav) >= 0.5)
        {
            NavWidth.Width = new GridLength(nav);
        }
        if (compactLayout == compact)
        {
            return;
        }
        compactLayout = compact;
        foreach (var label in new[] { BrandName, Status, NavPlay, NavMixer, NavLogs, NavLiveDelay, NavHub, NavSettings })
        {
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        }
        NavPane.Padding = compact ? new Thickness(8, 4, 8, 12) : new Thickness(12, 4, 12, 12);
        BrandRow.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        BrandRow.Margin = compact ? new Thickness(0, 4, 0, 4) : new Thickness(8, 4, 4, 4);
        BrandRow.Spacing = compact ? 0 : 12;
        foreach (var item in new[] { NavItemPlay, NavItemMixer, NavItemLogs, NavItemLiveDelay, NavItemHub, NavItemSettings })
        {
            item.Width = compact ? 44 : double.NaN;
            item.Height = 38;
            item.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            item.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            item.Padding = compact ? new Thickness(0) : new Thickness(12, 0, 12, 0);
        }
        foreach (var row in new[] { NavRowPlay, NavRowMixer, NavRowLogs, NavRowLiveDelay, NavRowHub, NavRowSettings })
        {
            row.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            row.Spacing = compact ? 0 : 12;
        }
        NavDivider.Width = compact ? 28 : double.NaN;
        NavDivider.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        NavDivider.Margin = compact ? new Thickness(0, 2, 0, 2) : new Thickness(8, 2, 8, 2);
        StatusCard.Width = compact ? 44 : double.NaN;
        StatusCard.Height = compact ? 36 : double.NaN;
        StatusCard.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        StatusCard.Padding = compact ? new Thickness(0) : new Thickness(12, 8, 12, 8);
        if (StatusCard.Child is StackPanel statusStack)
        {
            statusStack.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            statusStack.VerticalAlignment = VerticalAlignment.Center;
            statusStack.Spacing = compact ? 0 : 8;
        }
        FitContent(DetailScroll.ActualWidth);
    }

    void ViewportChanged(object sender, SizeChangedEventArgs e) => FitContent(e.NewSize.Width);

    void FitContent(double width)
    {
        if (Layout == null || width <= 0)
        {
            return;
        }
        bool narrow = compactLayout == true;
        double side = Math.Max(narrow ? 16 : 24, (width - 1120) / 2);
        Layout.Margin = new Thickness(side, 12, side, 24);
    }

    void HeaderGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MixerToolbar == null || e.NewSize.Width < 1)
        {
            return;
        }
        bool narrow = e.NewSize.Width < 700;
        Grid.SetRow(MixerToolbar, narrow ? 1 : 0);
        Grid.SetColumn(MixerToolbar, narrow ? 0 : 1);
        Grid.SetColumnSpan(MixerToolbar, narrow ? 2 : 1);
        MixerToolbar.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    void LogKpiSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (KpiCard1 == null || KpiCard2 == null || KpiCard3 == null || e.NewSize.Width < 1)
        {
            return;
        }
        bool compact = e.NewSize.Width < 560;
        var pad = compact ? new Thickness(12, 10, 12, 10) : new Thickness(18, 14, 18, 14);
        double valueSize = compact ? 20 : 24;
        double titleSize = compact ? 11.5 : 13;
        foreach (var card in new[] { KpiCard1, KpiCard2, KpiCard3 })
        {
            card.Padding = pad;
        }
        foreach (var val in new[] { StatLocalValue, StatNetworkValue, StatDropValue })
        {
            val.FontSize = valueSize;
        }
        foreach (var title in new[] { StatLocalTitle, StatNetworkTitle, StatDropTitle })
        {
            title.FontSize = titleSize;
        }
    }

    bool updatingChartOptions;
    bool? compactChartOptions;

    void InitializeChartOptions()
    {
        updatingChartOptions = true;
        try
        {
            SelectComboTag(ChartKpiMode, preferences.ChartKpi, "p95");
            SelectComboTag(ChartScaleMode, preferences.ChartScale, "smart");
            SelectComboTag(ChartWindowMode, preferences.ChartWindowMinutes.ToString(), "5");
            SelectComboTag(ChartSeriesMode, preferences.ChartSeries, "both");
        }
        finally
        {
            updatingChartOptions = false;
        }
    }

    static void SelectComboTag(ComboBox combo, string? value, string fallback)
    {
        if (combo == null) return;
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), fallback, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    static string SelectedTag(ComboBox combo, string fallback) =>
        (combo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    void ChartOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingChartOptions || ChartKpiMode == null || ChartScaleMode == null || ChartWindowMode == null || ChartSeriesMode == null)
        {
            return;
        }
        string kpi = SelectedTag(ChartKpiMode, "p95");
        string scale = SelectedTag(ChartScaleMode, "smart");
        int window = int.TryParse(SelectedTag(ChartWindowMode, "5"), out int m) && m is 1 or 3 or 5 ? m : 5;
        string series = SelectedTag(ChartSeriesMode, "both");
        CommitAppearance(preferences with
        {
            ChartKpi = kpi,
            ChartScale = scale,
            ChartWindowMinutes = window,
            ChartSeries = series
        });
        DrawChart();
    }

    void ChartOptionsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ChartOptionsGrid == null || e.NewSize.Width < 1) return;
        bool twoByTwo = e.NewSize.Width < 560;
        if (compactChartOptions == twoByTwo) return;
        compactChartOptions = twoByTwo;
        ChartOptionsGrid.ColumnDefinitions.Clear();
        int cols = twoByTwo ? 2 : 4;
        for (int i = 0; i < cols; i++)
        {
            ChartOptionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        Grid.SetRow(ChartKpiMode, 0);
        Grid.SetColumn(ChartKpiMode, 0);
        Grid.SetRow(ChartScaleMode, 0);
        Grid.SetColumn(ChartScaleMode, 1);
        Grid.SetRow(ChartWindowMode, twoByTwo ? 1 : 0);
        Grid.SetColumn(ChartWindowMode, twoByTwo ? 0 : 2);
        Grid.SetRow(ChartSeriesMode, twoByTwo ? 1 : 0);
        Grid.SetColumn(ChartSeriesMode, twoByTwo ? 1 : 3);
    }

    bool chartDrawQueued;
    void ChartThemeChanged(FrameworkElement sender, object args)
    {
        if (chartDrawQueued)
        {
            return;
        }
        chartDrawQueued = DispatcherQueue.TryEnqueue(() =>
        {
            chartDrawQueued = false;
            if (!closed && Chart.IsLoaded && currentPage == AppPage.Logs)
            {
                DrawChart();
            }
        });
    }

    void ChartSizeChanged(object sender, SizeChangedEventArgs args) => DrawChart();

    void DrawChart()
    {
        if (Chart == null || currentPage != AppPage.Logs || panel == null)
        {
            return;
        }
        UpdateDiagnosis(panel);
        Chart.Children.Clear();
        bool dark = Chart.ActualTheme == ElementTheme.Dark;
        double width = Math.Max(20, Chart.ActualWidth - 4);
        double height = Math.Max(60, Chart.Height - 8);
        var guideBrush = new SolidColorBrush(Color.FromArgb(dark ? (byte)26 : (byte)22, dark ? (byte)255 : (byte)0, dark ? (byte)255 : (byte)0, dark ? (byte)255 : (byte)0));
        var axisInk = new SolidColorBrush(dark ? Color.FromArgb(140, 180, 180, 188) : Color.FromArgb(140, 80, 80, 90));
        double midY = 4.0 + (height - 4.0) * 0.5;
        foreach (double y in new[] { 4.0, midY, height })
        {
            Chart.Children.Add(new Line
            {
                X1 = 2,
                X2 = width + 2,
                Y1 = y,
                Y2 = y,
                Stroke = guideBrush,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 4 }
            });
        }

        int windowMinutes = preferences.ChartWindowMinutes is 1 or 3 or 5 ? preferences.ChartWindowMinutes : 5;
        string kpiMode = preferences.ChartKpi is "p95" or "latest" or "avg" or "jitter" ? preferences.ChartKpi : "p95";
        string scaleMode = preferences.ChartScale is "smart" or "log" or "linear" ? preferences.ChartScale : "smart";
        string seriesMode = preferences.ChartSeries is "both" or "local" or "network" ? preferences.ChartSeries : "both";
        bool showLocal = seriesMode != "network";
        bool showNetwork = seriesMode != "local";
        LocalLegendItem.Opacity = showLocal ? 1.0 : 0.35;
        NetworkLegendItem.Opacity = showNetwork ? 1.0 : 0.35;

        string kpiLabel = kpiMode switch
        {
            "latest" => L.Z("实时"),
            "avg" => L.Z("均值"),
            "jitter" => L.Z("抖动"),
            _ => "p95"
        };
        StatLocalTitle.Text = L.Z("采集到发送 {0}", kpiLabel);
        StatNetworkTitle.Text = L.Z("网络反馈 {0}", kpiLabel);

        var cutoff = DateTime.Now.AddMinutes(-windowMinutes);
        var samples = panel.Samples.Where(x => x.Time > cutoff).ToArray();
        nextChartExpiry = samples.Length > 0 ? samples[0].Time.AddMinutes(windowMinutes) : null;
        long? windowUnderruns = null, windowExpired = null;
        foreach (var sample in samples)
        {
            if (sample.NewUnderruns is long missed) windowUnderruns = (windowUnderruns ?? 0) + missed;
            if (sample.NewExpired is long expired) windowExpired = (windowExpired ?? 0) + expired;
        }
        static string PacketCount(long? count) => count?.ToString() ?? "—";
        StatDropValue.Text = $"{PacketCount(windowUnderruns)} / {PacketCount(windowExpired)}";
        StatDropMeta.Text = L.Z("近 {0} 分钟采样增量", windowMinutes);
        var counts = panel.ConnectionPacketCounts;
        StatDropTotal.Text = L.Z("本次连接累计 {0} / {1}", PacketCount(counts?.Underruns), PacketCount(counts?.Expired));
        if (samples.Length == 0)
        {
            StatLocalValue.Text = StatNetworkValue.Text = "—";
            StatLocalMeta.Text = L.Z("本地音频调度耗时");
            StatNetworkMeta.Text = L.Z("AirPlay 2 往返反馈");
            Legend.Text = L.Z("播放后显示最近 {0} 分钟采集与网络反馈趋势。", windowMinutes);
            var emptyText = new TextBlock
            {
                Text = L.Z("等待播放后绘制实时传输趋势"),
                FontSize = 12,
                Foreground = axisInk
            };
            emptyText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(emptyText, Math.Max(4, (Chart.ActualWidth - emptyText.DesiredSize.Width) / 2));
            Canvas.SetTop(emptyText, Math.Max(4, (Chart.Height - emptyText.DesiredSize.Height) / 2));
            Chart.Children.Add(emptyText);
            return;
        }

        Color localColor = dark ? Color.FromArgb(255, 48, 209, 88) : Color.FromArgb(255, 36, 138, 61);
        Color netColor = dark ? Color.FromArgb(255, 10, 132, 255) : Color.FromArgb(255, 0, 113, 236);
        Color markColor = dark ? Color.FromArgb(200, 255, 159, 10) : Color.FromArgb(200, 201, 112, 0);

        var localStats = TelemetryStats.Summarize(samples.Where(s => s.LocalMs.HasValue).Select(s => s.LocalMs!.Value).ToList());
        var netStats = TelemetryStats.Summarize(samples.Where(s => s.NetworkMs.HasValue).Select(s => s.NetworkMs!.Value).ToList());
        var (axisMax, activePeak) = TelemetryStats.ComputeAxisMax(localStats, netStats, scaleMode, seriesMode);
        var start = samples[0].Time;
        double range = Math.Max(1, (samples[^1].Time - start).TotalSeconds);
        double X(DateTime t) => 2 + width * (t - start).TotalSeconds / range;

        void AxisLabel(string text, double y, Color? color = null)
        {
            var lbl = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = color is { } c ? new SolidColorBrush(c) : axisInk
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
            lbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(lbl, Math.Max(4, width - lbl.DesiredSize.Width - 2));
            Canvas.SetTop(lbl, Math.Clamp(y, 0, Math.Max(0, height - 15)));
            Chart.Children.Add(lbl);
        }
        double midValue = TelemetryStats.MidAxisValue(axisMax, scaleMode);
        AxisLabel($"{axisMax:F0} ms", 2);
        AxisLabel($"{midValue:F0} ms", midY - 8);
        AxisLabel("0 ms", height - 15);

        var primaryStats = showNetwork ? (netStats ?? localStats) : localStats;
        if (primaryStats != null)
        {
            var (p95Y, _) = TelemetryStats.MapY(primaryStats.P95, axisMax, height, scaleMode);
            Chart.Children.Add(new Line
            {
                X1 = 2,
                X2 = width + 2,
                Y1 = p95Y,
                Y2 = p95Y,
                Stroke = new SolidColorBrush(Color.FromArgb(dark ? (byte)150 : (byte)165, markColor.R, markColor.G, markColor.B)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 5, 3 }
            });
            AxisLabel($"P95 {primaryStats.P95:F0} ms", p95Y - 14, markColor);
        }

        foreach (var marker in panel.Events.Where(e => e.Kind == "标记" && e.Time >= start && e.Time <= samples[^1].Time))
        {
            Chart.Children.Add(new Line
            {
                X1 = X(marker.Time),
                X2 = X(marker.Time),
                Y1 = 4,
                Y2 = height,
                Stroke = new SolidColorBrush(markColor),
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 3, 3 }
            });
        }

        int clippedCount = 0;
        void Series(Func<Sample, double?> value, Color color)
        {
            var strokeBrush = new SolidColorBrush(color);
            var fillBrush = new SolidColorBrush(Color.FromArgb(dark ? (byte)24 : (byte)20, color.R, color.G, color.B));
            var segments = new List<List<Point>>();
            var clippedPoints = new List<Point>();
            List<Point>? current = null;
            DateTime? previous = null;
            foreach (var s in samples)
            {
                if (value(s) is not { } ms)
                {
                    current = null;
                    continue;
                }
                if (current == null || (s.Time - previous)?.TotalSeconds > 4)
                {
                    current = [];
                    segments.Add(current);
                }
                var (y, clipped) = TelemetryStats.MapY(ms, axisMax, height, scaleMode);
                var pt = new Point(X(s.Time), y);
                current.Add(pt);
                if (clipped) clippedPoints.Add(pt);
                previous = s.Time;
            }
            clippedCount += clippedPoints.Count;
            foreach (var pts in segments)
            {
                if (pts.Count == 1)
                {
                    var dot = new Ellipse { Width = 5, Height = 5, Fill = strokeBrush };
                    Canvas.SetLeft(dot, pts[0].X - 2.5);
                    Canvas.SetTop(dot, pts[0].Y - 2.5);
                    Chart.Children.Add(dot);
                    continue;
                }
                var fillFigure = new PathFigure { StartPoint = new Point(pts[0].X, height), IsClosed = true };
                foreach (var pt in pts) fillFigure.Segments.Add(new LineSegment { Point = pt });
                fillFigure.Segments.Add(new LineSegment { Point = new Point(pts[^1].X, height) });
                var fillGeometry = new PathGeometry();
                fillGeometry.Figures.Add(fillFigure);
                Chart.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = fillGeometry, Fill = fillBrush });

                var line = new Polyline { Stroke = strokeBrush, StrokeThickness = 2 };
                foreach (var pt in pts) line.Points.Add(pt);
                Chart.Children.Add(line);
            }
            foreach (var pt in clippedPoints)
            {
                var cap = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(markColor), Stroke = strokeBrush, StrokeThickness = 1 };
                Canvas.SetLeft(cap, pt.X - 3);
                Canvas.SetTop(cap, Math.Max(0, pt.Y - 3));
                Chart.Children.Add(cap);
            }
        }

        if (showLocal) Series(s => s.LocalMs, localColor);
        if (showNetwork) Series(s => s.NetworkMs, netColor);

        var latest = samples[^1];
        string F(double? v) => v is { } ms ? $"{ms:F1} ms" : "—";
        StatLocalValue.Text = localStats != null ? F(TelemetryStats.SelectHeadline(localStats, kpiMode)) : "—";
        StatLocalMeta.Text = localStats != null
            ? L.Z("低 {0:F0} · 均 {1:F0} · 峰 {2:F0} · 抖 {3:F1}", localStats.Min, localStats.Avg, localStats.Max, localStats.Jitter)
            : L.Z("本地音频调度耗时");
        StatNetworkValue.Text = netStats != null ? F(TelemetryStats.SelectHeadline(netStats, kpiMode)) : "—";
        StatNetworkMeta.Text = netStats != null
            ? L.Z("低 {0:F0} · 均 {1:F0} · 峰 {2:F0} · 抖 {3:F1}", netStats.Min, netStats.Avg, netStats.Max, netStats.Jitter)
            : L.Z("AirPlay 2 往返反馈");

        string scaleLabel = scaleMode switch
        {
            "log" => L.Z("对数"),
            "linear" => L.Z("线性"),
            _ => L.Z("智能")
        };
        string clippedNote = clippedCount > 0 ? L.Z(" · 含 {0} 个尖峰（最高 {1:F0} ms）", clippedCount, activePeak) : "";
        Legend.Text = L.Z("{0:HH:mm:ss}–{1:HH:mm:ss} · {2} 0–{3:F0} ms · {4} 点{5}", start, latest.Time, scaleLabel, axisMax, samples.Length, clippedNote);
    }

    async void ExportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var reply = await Wire.Send(new Command("state", Value: 1));
            if (reply.State is not { } data)
            {
                return;
            }
            var picker = new FileSavePicker { SuggestedFileName = "AirToss-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") };
            picker.FileTypeChoices.Add(L.Z("文本日志"), new List<string> { ".txt" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            if (await picker.PickSaveFileAsync() is not { } file)
            {
                return;
            }

            var lines = new List<string>
            {
                L.Z("AirToss 运行记录"),
                L.Z("目标延迟 {0} ms · 采样率 {1} Hz", data.Latency, data.Rate)
            };
            lines.AddRange(data.Events.Reverse().Select(x => string.IsNullOrWhiteSpace(x.Details)
                ? $"{x.Time:HH:mm:ss}  {L.Z(x.Kind)}  {x.Summary}"
                : $"{x.Time:HH:mm:ss}  {L.Z(x.Kind)}  {x.Summary}  |  {x.Details}"));
            lines.Add(L.Z("时间 / 本地采集至发送 p95(ms) / 网络反馈(ms) / 采集欠载累计 / 补发过期累计"));
            lines.AddRange(data.Samples.Select(x => $"{x.Time:HH:mm:ss}  {x.LocalMs:F1}  {x.NetworkMs:F1}  {x.Underruns}  {x.Expired}"));
            await File.WriteAllLinesAsync(file.Path, lines, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            ShowExceptionError("ExportClick", ex, L.Z("导出运行记录失败。"));
        }
    }
}

public sealed record LogLine(string Heading, string Details);
