using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace WinPod.UI;

internal sealed record CalibrationOutcome(bool Save, bool Clear, int OffsetMs);

internal static class SyncCalibratorDialog
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    private static readonly byte[] ClickWav = CreateClickWav();

    public static async Task<CalibrationOutcome> ShowAsync(
        XamlRoot xamlRoot,
        ElementTheme theme,
        int initialOffsetMs,
        int? savedOffsetMs,
        int targetLatencyMs,
        bool isActive)
    {
        int offsetMs = Math.Clamp(initialOffsetMs, 0, 600);
        bool running = true;
        var watch = Stopwatch.StartNew();
        long lastBeat = -1;

        var wavHandle = GCHandle.Alloc(ClickWav, GCHandleType.Pinned);
        var wavPtr = wavHandle.AddrOfPinnedObject();

        var root = new StackPanel { Spacing = 12, MinWidth = 420 };
        if (!isActive)
        {
            root.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Informational,
                Message = "当前未连接 HomePod，可先预演；连接音箱后再试才能测出真实的无线延迟。"
            });
        }

        var canvas = new Canvas { Height = 72 };
        var trackBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6),
            Background = new SolidColorBrush(Color.FromArgb(24, 128, 128, 140)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 128, 128, 140)),
            BorderThickness = new Thickness(1),
            Child = canvas
        };
        var rail = new Rectangle { Height = 3, Fill = new SolidColorBrush(Color.FromArgb(70, 128, 128, 140)), RadiusX = 1.5, RadiusY = 1.5 };
        var centerLine = new Line { X1 = 200, X2 = 200, Y1 = 8, Y2 = 64, StrokeThickness = 2, Stroke = new SolidColorBrush(Color.FromArgb(140, 47, 174, 148)) };
        var flashDot = new Ellipse { Width = 28, Height = 28, Fill = new SolidColorBrush(Color.FromArgb(50, 128, 128, 140)) };
        var marker = new Rectangle { Width = 6, Height = 44, RadiusX = 3, RadiusY = 3, Fill = new SolidColorBrush(Color.FromArgb(255, 57, 142, 230)) };
        canvas.Children.Add(rail);
        canvas.Children.Add(centerLine);
        canvas.Children.Add(flashDot);
        canvas.Children.Add(marker);
        root.Children.Add(trackBorder);

        var readout = new TextBlock { FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var toggleBeat = new Button { Content = "暂停节拍", Padding = new Thickness(10, 4, 10, 4) };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(readout, 0);
        Grid.SetColumn(toggleBeat, 1);
        headerGrid.Children.Add(readout);
        headerGrid.Children.Add(toggleBeat);
        root.Children.Add(headerGrid);

        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 600,
            StepFrequency = 1,
            Value = offsetMs
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, "音画校准偏移毫秒");
        root.Children.Add(slider);

        var stepsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (int delta in new[] { -20, -5, 5, 20 })
        {
            var btn = new Button { Content = delta > 0 ? $"+{delta} ms" : $"{delta} ms", Padding = new Thickness(10, 4, 10, 4) };
            btn.Click += (_, _) => slider.Value = Math.Clamp(offsetMs + delta, 0, 600);
            stepsRow.Children.Add(btn);
        }
        var followTarget = new Button { Content = $"设为目标 {targetLatencyMs} ms", Padding = new Thickness(10, 4, 10, 4) };
        followTarget.Click += (_, _) => slider.Value = Math.Clamp(targetLatencyMs, 0, 600);
        stepsRow.Children.Add(followTarget);
        root.Children.Add(stepsRow);

        root.Children.Add(new TextBlock
        {
            Text = "听到「滴」声比中心闪光晚 → 调大数值；声音比闪光早 → 调小数值。",
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });

        var playerLine = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var copyBtn = new Button { Content = "复制播放器偏移", Padding = new Thickness(10, 4, 10, 4) };
        var exportGrid = new Grid { ColumnSpacing = 8 };
        exportGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        exportGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(playerLine, 0);
        Grid.SetColumn(copyBtn, 1);
        playerLine.VerticalAlignment = VerticalAlignment.Center;
        exportGrid.Children.Add(playerLine);
        exportGrid.Children.Add(copyBtn);
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 140)),
            Child = exportGrid
        });

        void RefreshReadout()
        {
            readout.Text = $"当前测得偏移：{offsetMs} ms";
            playerLine.Text = $"PotPlayer: -{offsetMs} ms  |  mpv: --audio-delay=-{offsetMs / 1000.0:F3}";
        }

        RefreshReadout();
        slider.ValueChanged += (_, args) =>
        {
            offsetMs = Math.Clamp((int)Math.Round(args.NewValue), 0, 600);
            RefreshReadout();
        };
        toggleBeat.Click += (_, _) =>
        {
            running = !running;
            toggleBeat.Content = running ? "暂停节拍" : "继续节拍";
            if (!running)
            {
                PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
            }
            else
            {
                watch.Restart();
                lastBeat = -1;
            }
        };
        copyBtn.Click += (_, _) =>
        {
            var pkg = new DataPackage();
            pkg.SetText($"WinPod 音画校准偏移 {offsetMs} ms | PotPlayer 同步: -{offsetMs} ms | mpv: --audio-delay=-{offsetMs / 1000.0:F3}");
            Clipboard.SetContent(pkg);
            copyBtn.Content = "已复制";
        };

        void OnRendering(object? _, object __)
        {
            double w = canvas.ActualWidth > 40 ? canvas.ActualWidth : 400;
            double h = canvas.ActualHeight > 20 ? canvas.ActualHeight : 72;
            double cx = w / 2.0;
            rail.Width = Math.Max(40, w - 28);
            Canvas.SetLeft(rail, 14);
            Canvas.SetTop(rail, h / 2.0 - 1.5);
            centerLine.X1 = centerLine.X2 = cx;
            Canvas.SetLeft(flashDot, cx - flashDot.Width / 2.0);
            Canvas.SetTop(flashDot, h / 2.0 - flashDot.Height / 2.0);

            if (!running)
            {
                Canvas.SetLeft(marker, cx - marker.Width / 2.0);
                Canvas.SetTop(marker, h / 2.0 - marker.Height / 2.0);
                flashDot.Fill = new SolidColorBrush(Color.FromArgb(40, 128, 128, 140));
                return;
            }

            double elapsed = watch.Elapsed.TotalMilliseconds;
            long beat = (long)Math.Floor(elapsed / 1000.0);
            if (beat > lastBeat)
            {
                lastBeat = beat;
                PlaySound(wavPtr, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
            }

            double visualElapsed = elapsed - offsetMs;
            double phase = ((visualElapsed % 1000.0) + 1000.0) % 1000.0;
            double signedMs = phase <= 500.0 ? phase : phase - 1000.0;
            double x = w * (0.5 + (signedMs / 1000.0) * 0.86);
            Canvas.SetLeft(marker, x - marker.Width / 2.0);
            Canvas.SetTop(marker, h / 2.0 - marker.Height / 2.0);

            bool lit = Math.Abs(signedMs) <= 45.0;
            flashDot.Fill = lit
                ? new SolidColorBrush(Color.FromArgb(245, 47, 200, 160))
                : new SolidColorBrush(Color.FromArgb(38, 128, 128, 140));
        }

        var dialog = new ContentDialog
        {
            Title = "音画同步校准",
            Content = root,
            PrimaryButtonText = "保存校准值",
            SecondaryButtonText = savedOffsetMs.HasValue ? "清除校准" : "",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
            RequestedTheme = theme
        };

        CompositionTarget.Rendering += OnRendering;
        try
        {
            var result = await dialog.ShowAsync();
            return result switch
            {
                ContentDialogResult.Primary => new(true, false, offsetMs),
                ContentDialogResult.Secondary => new(false, true, offsetMs),
                _ => new(false, false, offsetMs)
            };
        }
        finally
        {
            CompositionTarget.Rendering -= OnRendering;
            PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
            if (wavHandle.IsAllocated)
            {
                wavHandle.Free();
            }
        }
    }

    private static byte[] CreateClickWav()
    {
        const int sampleRate = 44100;
        const int samples = sampleRate * 24 / 1000;
        const int dataBytes = samples * 2;
        var wav = new byte[44 + dataBytes];

        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.GetBytes(36 + dataBytes).CopyTo(wav, 4);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes((short)1).CopyTo(wav, 20);
        BitConverter.GetBytes((short)1).CopyTo(wav, 22);
        BitConverter.GetBytes(sampleRate).CopyTo(wav, 24);
        BitConverter.GetBytes(sampleRate * 2).CopyTo(wav, 28);
        BitConverter.GetBytes((short)2).CopyTo(wav, 32);
        BitConverter.GetBytes((short)16).CopyTo(wav, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.GetBytes(dataBytes).CopyTo(wav, 40);

        for (int i = 0; i < samples; i++)
        {
            double t = i / (double)sampleRate;
            double env = Math.Min(1.0, i / 44.0) * Math.Exp(-i / 170.0);
            double wave = Math.Sin(2.0 * Math.PI * 1200.0 * t);
            short sample = (short)Math.Clamp(Math.Round(wave * env * short.MaxValue * 0.55), short.MinValue, short.MaxValue);
            BitConverter.GetBytes(sample).CopyTo(wav, 44 + i * 2);
        }
        return wav;
    }
}
