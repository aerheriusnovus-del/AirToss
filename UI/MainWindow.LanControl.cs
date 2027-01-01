using System.Text.Json;
using AirToss.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AirToss.UI;

public sealed partial class MainWindow
{
    bool loadingLan;
    bool refreshingLan;
    DateTime nextLanRefresh;
    LanPeerSnapshot[]? lastLanPeers;

    void RenderLanControl(Panel state)
    {
        RenderWebHubCard(state.WebHub);
        var lan = state.LanControl;
        if (lan is null) return;
        loadingLan = true;
        try
        {
            LanControlToggle.IsOn = lan.Enabled;
            LanPinCard.Visibility = lan.Enabled ? Visibility.Visible : Visibility.Collapsed;
            LanPeersCard.Visibility = lan.Enabled ? Visibility.Visible : Visibility.Collapsed;
            if (!lan.Enabled)
            {
                LanEndpointText.Text = L.Z("在可信的家庭局域网内，允许已配对设备控制播放。");
                return;
            }
            var addrs = lan.LocalAddresses.Length > 0 ? string.Join(L.Z("、"), lan.LocalAddresses) : L.Z("未检测到局域网 IPv4");
            LanEndpointText.Text = L.Z("本机地址：{0} · 端口 {1}", addrs, lan.Port);
            LanPinText.Text = L.Z("本机配对码：{0}", lan.Pin);
            LanClientsText.Text = L.Z("已授权控端：{0} 台", lan.PairedClientCount);
            if (!refreshingLan && DateTime.UtcNow >= nextLanRefresh)
                _ = RefreshLanPeersAsync(background: true);

            if (lastLanPeers?.SequenceEqual(lan.Peers) == true) return;
            lastLanPeers = lan.Peers;
            LanPeersList.Children.Clear();
            if (lan.Peers.Length == 0)
            {
                LanPeersList.Children.Add(new TextBlock
                {
                    Text = L.Z("暂未发现其他开启多端互联的 AirToss 设备，可点击「刷新」或「手动配对」。"),
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12
                });
                return;
            }

            foreach (var peer in lan.Peers)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var meta = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                meta.Children.Add(new TextBlock
                {
                    Text = L.Z("{0}（{1}）· {2}:{3}", peer.Name, peer.Platform, peer.Host, peer.Port),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 13
                });
                var detail = peer.Paired
                    ? (peer.Active ? L.Z("正在播放 · {0} · 音量 {1}%", peer.CurrentReceiverName ?? "HomePod", peer.Volume?.ToString() ?? "--") : peer.Status)
                    : L.Z("已发现 · 未配对");
                meta.Children.Add(new TextBlock { Text = detail, Opacity = 0.75, FontSize = 12 });
                row.Children.Add(meta);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                if (!peer.Paired)
                {
                    var pairBtn = new Button { Content = L.Z("配对"), Tag = peer, CornerRadius = new CornerRadius(4) };
                    pairBtn.Click += LanPairDiscoveredClick;
                    actions.Children.Add(pairBtn);
                }
                else
                {
                    var toHere = new Button { IsEnabled = peer.Online && peer.Active, Content = L.Z("切到本机"), Tag = peer.DeviceId, CornerRadius = new CornerRadius(4) };
                    toHere.Click += async (s, _) => await RunLanCommandAsync(new Command("lan-handoff-here", (string)((Button)s).Tag));
                    actions.Children.Add(toHere);

                    var toPeer = new Button { IsEnabled = peer.Online && (peer.CanConnect || peer.CanRequestConnect), Content = peer.CanConnect ? L.Z("切给对方") : L.Z("请求接力"), Tag = peer.DeviceId, CornerRadius = new CornerRadius(4) };
                    toPeer.Click += async (s, _) => await RunLanCommandAsync(new Command("lan-handoff-to-peer", (string)((Button)s).Tag));
                    actions.Children.Add(toPeer);

                    if (peer.Active)
                    {
                        var stopBtn = new Button { Content = L.Z("断开"), Tag = peer.DeviceId, CornerRadius = new CornerRadius(4) };
                        stopBtn.Click += async (s, _) => await RunLanCommandAsync(new Command("lan-peer-disconnect", (string)((Button)s).Tag));
                        actions.Children.Add(stopBtn);
                    }

                    if (peer.Online)
                    {
                        var adjust = new Button { Content = L.Z("音量与延迟"), CornerRadius = new CornerRadius(4) };
                        adjust.Click += async (_, _) => await ShowRemoteAudioAsync(peer);
                        actions.Children.Add(adjust);
                    }

                    var delBtn = new Button { Content = L.Z("移除"), Tag = peer.DeviceId, CornerRadius = new CornerRadius(4) };
                    delBtn.Click += async (s, _) => await RunLanCommandAsync(new Command("lan-remove-peer", (string)((Button)s).Tag));
                    actions.Children.Add(delBtn);
                }
                row.Children.Remove(meta);
                var cardBody = new StackPanel { Spacing = 10 };
                cardBody.Children.Add(meta);
                var buttons = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal };
                foreach (var action in actions.Children.ToArray())
                {
                    actions.Children.Remove(action);
                    ((FrameworkElement)action).Margin = new Thickness(0, 0, 8, 4);
                    buttons.Children.Add(action);
                }
                cardBody.Children.Add(buttons);
                LanPeersList.Children.Add(new Border
                {
                    Style = (Style)Root.Resources["SettingsCard"],
                    Padding = new Thickness(12),
                    Child = cardBody
                });
            }
        }
        finally
        {
            loadingLan = false;
        }
    }

    readonly HashSet<(string Action, string? Target)> pendingLanCommands = new();

    async Task<bool> RunLanCommandAsync(Command cmd, bool refreshOnSuccess = true, bool background = false)
    {
        var key = (cmd.Action, cmd.Id);
        if (!pendingLanCommands.Add(key)) return false;
        string waiting = L.Z("正在等待后台确认局域网操作…");
        bool showedWaiting = false;
        try
        {
            var reply = await Wire.SendLanAsync(cmd, () =>
            {
                if (closed || background) return;
                showedWaiting = true;
                ShowError(waiting, InfoBarSeverity.Informational);
            });
            if (closed) return false;
            if (showedWaiting) ClearWarning(waiting);
            if (reply.LanStatus == LanCommandStatus.Unknown)
            {
                if (!background) ShowError(L.Z("暂未收到局域网操作结果，请先刷新状态确认是否已生效。"));
                return false;
            }
            if (reply.Error != null)
            {
                if (!background) ShowError(reply.Error);
                return false;
            }
            if (refreshOnSuccess) await Refresh();
            if (cmd.Action == "lan-handoff-to-peer")
            {
                var peer = panel?.LanControl?.Peers.FirstOrDefault(p => p.DeviceId == cmd.Id);
                if (peer is { CanConnect: false, CanRequestConnect: true })
                    LanEndpointText.Text = L.Z("已发送请求，请打开 {0} 上的 AirToss 确认。", peer.Name);
            }
            return true;
        }
        catch (Exception e)
        {
            if (!closed && !background)
            {
                if (showedWaiting) ClearWarning(waiting);
                ShowExceptionError($"RunLanCommandAsync/{cmd.Action}", e, L.Z("暂未收到局域网操作结果，请先刷新状态确认是否已生效。"));
            }
            return false;
        }
        finally { pendingLanCommands.Remove(key); }
    }

    async void LanControlToggled(object sender, RoutedEventArgs e)
    {
        if (loadingLan || panel?.LanControl is null) return;
        await RunLanCommandAsync(new Command("lan-toggle", Value: LanControlToggle.IsOn ? 1 : 0));
    }

    async void LanRefreshPinClick(object sender, RoutedEventArgs e) =>
        await RunLanCommandAsync(new Command("lan-refresh-pin"));

    async void LanClearClientsClick(object sender, RoutedEventArgs e) =>
        await RunLanCommandAsync(new Command("lan-clear-clients"));

    async void LanRefreshPeersClick(object sender, RoutedEventArgs e) => await RefreshLanPeersAsync();

    async Task RefreshLanPeersAsync(bool background = false)
    {
        if (refreshingLan) return;
        refreshingLan = true;
        nextLanRefresh = DateTime.UtcNow.AddSeconds(5);
        try { await RunLanCommandAsync(new Command("lan-peer-refresh"), background: background); }
        finally { refreshingLan = false; }
    }

    async void LanAddPeerClick(object sender, RoutedEventArgs e) =>
        await ShowLanPairDialogAsync("", LanControlProtocol.ControlPort);

    async void LanPairDiscoveredClick(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is LanPeerSnapshot peer)
        {
            await ShowLanPairDialogAsync(peer.Host, peer.Port);
        }
    }

    async Task ShowRemoteAudioAsync(LanPeerSnapshot peer)
    {
        var volume = new NumberBox { Header = L.Z("远端音量 (%)"), Minimum = 0, Maximum = 100, Value = peer.Volume ?? double.NaN, IsEnabled = peer.Active };
        var delay = new NumberBox { Header = peer.LiveLatency ? L.Z("目标延迟 (ms)") : L.Z("下次连接的目标延迟 (ms)"),
            Minimum = 0, Maximum = 2000, Value = peer.LatencyMs };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(volume);
        body.Children.Add(delay);
        var dialog = new ContentDialog { Title = peer.Name, Content = body, PrimaryButtonText = L.Z("应用"),
            CloseButtonText = L.Z("取消"), XamlRoot = Content.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (volume.IsEnabled && double.IsFinite(volume.Value) && volume.Value != peer.Volume)
            await RunLanCommandAsync(new Command("lan-peer-volume", peer.DeviceId, (int)volume.Value));
        if (double.IsFinite(delay.Value) && delay.Value != peer.LatencyMs)
            await RunLanCommandAsync(new Command("lan-peer-latency", peer.DeviceId, (int)delay.Value));
    }

    async Task ShowLanPairDialogAsync(string defaultHost, int defaultPort)
    {
        var hostBox = new TextBox { Header = L.Z("对方 IPv4 地址"), PlaceholderText = L.Z("例如 192.168.1.50"), Text = defaultHost };
        var portBox = new TextBox { Header = L.Z("端口"), Text = defaultPort.ToString() };
        var pinBox = new TextBox { Header = L.Z("对方显示的 6 位配对码"), PlaceholderText = "000000", MaxLength = 6 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(hostBox);
        panel.Children.Add(portBox);
        panel.Children.Add(pinBox);

        var dialog = new ContentDialog
        {
            Title = L.Z("配对局域网 AirToss 设备"),
            Content = panel,
            PrimaryButtonText = L.Z("配对"),
            CloseButtonText = L.Z("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!int.TryParse(portBox.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            ShowError(L.Z("请输入有效端口（1–65535）。"));
            return;
        }
        var payload = JsonSerializer.Serialize(new LanPairPeerPayload(hostBox.Text.Trim(), port, pinBox.Text.Trim()));
        await RunLanCommandAsync(new Command("lan-pair-peer", Text: payload));
    }

    string? webHubListSig;
    string? webHubRenderedThumbprint;
    bool webHubRendering;

    void RenderWebHubCard(WebHubPanelInfo? info)
    {
        if (info is null) return;
        webHubRendering = true;
        try
        {
            WebHubToggle.IsOn = info.Enabled;
            WebHubStatusText.Text = info.Running
                ? L.Z("运行中：{0} · {1}", info.LoopbackUrl, info.Status)
                : (info.Enabled ? L.Z("已启用但未运行：{0}", info.Status) : L.Z("默认关闭；开启后仅本机浏览器可访问。"));
            string certText = string.IsNullOrEmpty(info.CertificateThumbprint) ? L.Z("未设置") : info.CertificateThumbprint;
            WebHubLanStatusText.Text = info.LanEnabled
                ? (info.LanRunning
                    ? L.Z("LAN HTTPS 运行中：{0} · {1}", info.LanUrl, info.LanStatus)
                    : L.Z("LAN 已启用但未运行：{0}（证书：{1}）", info.LanStatus, certText))
                : L.Z("LAN 默认关闭（仅 HTTPS + 专用网络）；当前证书：{0}", certText);
            WebHubLanButton.Content = info.LanRunning ? L.Z("关闭 LAN") : L.Z("开启 LAN (HTTPS)");
            if (WebHubCertThumbprintBox.FocusState == FocusState.Unfocused
                && !string.Equals(webHubRenderedThumbprint, info.CertificateThumbprint, StringComparison.Ordinal))
            {
                WebHubCertThumbprintBox.Text = info.CertificateThumbprint;
                webHubRenderedThumbprint = info.CertificateThumbprint;
            }
        }
        finally
        {
            webHubRendering = false;
        }

        string sig = JsonSerializer.Serialize(info.Pending) + "|" + JsonSerializer.Serialize(info.Devices);
        if (webHubListSig == sig) return;
        webHubListSig = sig;

        WebHubPendingList.Children.Clear();
        if (info.Pending.Length == 0)
        {
            WebHubPendingSummary.Text = L.Z("当前没有待确认的浏览器配对请求。");
        }
        else
        {
            int waiting = info.Pending.Count(p => !p.Approved);
            WebHubPendingSummary.Text = waiting > 0
                ? L.Z("有 {0} 个浏览器配对请求等待主机批准（所有已配对浏览器统一为管理员权限）；批准后请在配对码过期前回到浏览器完成配对。", waiting)
                : L.Z("配对请求已批准，等待浏览器完成配对。");
            foreach (var item in info.Pending)
            {
                var body = new StackPanel { Spacing = 6 };
                var title = new TextBlock
                {
                    Text = $"{item.DeviceName}{(string.IsNullOrEmpty(item.RemoteIp) ? "" : L.Z("（{0}）", item.RemoteIp))}",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap
                };
                body.Children.Add(title);
                body.Children.Add(new TextBlock { Text = L.Z("请求编号：{0}", item.PairingId), FontSize = 12, TextWrapping = TextWrapping.Wrap });
                string stateText = item.Approved
                    ? L.Z("已批准，等待浏览器确认 · 有效期至 {0:HH:mm:ss}", item.ExpiresAt.ToLocalTime())
                    : L.Z("未批准 · 有效期至 {0:HH:mm:ss}", item.ExpiresAt.ToLocalTime());
                body.Children.Add(new TextBlock { Text = stateText, Opacity = 0.75, FontSize = 12, TextWrapping = TextWrapping.Wrap });

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                if (!item.Approved)
                {
                    var approveBtn = new Button { Content = L.Z("批准"), CornerRadius = new CornerRadius(4) };
                    approveBtn.Click += async (_, _) =>
                        await RunLanCommandAsync(new Command("web-hub-approve-pairing", item.PairingId, Text: "admin"));
                    actions.Children.Add(approveBtn);
                }
                var rejectBtn = new Button { Content = L.Z("拒绝"), CornerRadius = new CornerRadius(4) };
                rejectBtn.Click += async (_, _) =>
                    await RunLanCommandAsync(new Command("web-hub-reject-pairing", item.PairingId));
                actions.Children.Add(rejectBtn);
                body.Children.Add(actions);

                WebHubPendingList.Children.Add(new Border
                {
                    Style = (Style)Root.Resources["SettingsCard"],
                    Padding = new Thickness(12),
                    Child = body
                });
            }
        }

        WebHubDevicesList.Children.Clear();
        var activeDevices = info.Devices.Where(d => !d.Revoked).ToArray();
        if (activeDevices.Length == 0)
        {
            WebHubDevicesList.Children.Add(new TextBlock
            {
                Text = L.Z("暂无已授权浏览器。"),
                Opacity = 0.72,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }
        foreach (var device in activeDevices)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var meta = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            meta.Children.Add(new TextBlock
            {
                Text = device.Name,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            });
            string last = device.LastActivityAt is { } t ? L.Z("最近活动 {0:yyyy-MM-dd HH:mm}", t.ToLocalTime()) : L.Z("暂无活动记录");
            meta.Children.Add(new TextBlock { Text = L.Z("设备 {0} · {1}", device.DeviceId, last), Opacity = 0.72, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(meta);

            var revokeBtn = new Button { Content = L.Z("吊销"), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
            revokeBtn.Click += async (_, _) => await ConfirmRevokeWebHubDeviceAsync(device);
            Grid.SetColumn(revokeBtn, 1);
            row.Children.Add(revokeBtn);
            WebHubDevicesList.Children.Add(row);
        }
    }

    async Task ConfirmRevokeWebHubDeviceAsync(WebHubDeviceItem device)
    {
        var dialog = new ContentDialog
        {
            Title = L.Z("吊销浏览器设备"),
            Content = new TextBlock
            {
                Text = L.Z("吊销「{0}」后，该浏览器会立即失去访问权限并断开实时连接，需要重新配对才能再次控制。", device.Name),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = L.Z("吊销"),
            CloseButtonText = L.Z("取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await RunLanCommandAsync(new Command("web-hub-revoke-device", device.DeviceId));
    }

    async void WebHubToggled(object sender, RoutedEventArgs e)
    {
        if (loadingLan || webHubRendering || panel?.WebHub is null) return;
        await RunLanCommandAsync(new Command("web-hub-toggle", Value: WebHubToggle.IsOn ? 1 : 0));
    }

    async void WebHubSaveCertClick(object sender, RoutedEventArgs e)
    {
        string text = WebHubCertThumbprintBox.Text.Trim();
        if (await RunLanCommandAsync(new Command("web-hub-save-cert", Text: text)))
            webHubRenderedThumbprint = null;
    }

    async void WebHubLanToggleClick(object sender, RoutedEventArgs e)
    {
        var info = panel?.WebHub;
        if (info is null) return;
        if (info.LanRunning)
        {
            await RunLanCommandAsync(new Command("web-hub-lan-toggle", Value: 0));
            return;
        }
        string typed = WebHubCertThumbprintBox.Text.Trim();
        if (typed.Length > 0 && !string.Equals(typed, info.CertificateThumbprint, StringComparison.OrdinalIgnoreCase))
        {
            if (!await RunLanCommandAsync(new Command("web-hub-save-cert", Text: typed), refreshOnSuccess: false)) return;
            webHubRenderedThumbprint = typed;
        }
        await RunLanCommandAsync(new Command("web-hub-lan-toggle", Value: 1));
    }

    async void WebHubOpenClick(object sender, RoutedEventArgs e) =>
        await RunLanCommandAsync(new Command("web-hub-open"));

    async void WebHubRefreshClick(object sender, RoutedEventArgs e)
    {
        try { await Refresh(); }
        catch (Exception ex) { ShowExceptionError("WebHubRefreshClick", ex, L.Z("刷新网页中枢状态失败。")); }
    }
}
