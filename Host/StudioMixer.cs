using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using AirToss.Core;

namespace AirToss;

// The host serializes mixer work on MTA workers. The dry EQ bus must be a
// different render endpoint from the HomePod loopback and the audible output.
internal sealed class StudioMixer
{
    record Live(int Pid, string Key, string Name, string Endpoint, int Volume, bool Active);
    record Defaults(string Virtual, Dictionary<int, string> Previous);
    record Relay(string App, string Destination, ulong Handle);

    readonly string data = Wire.Profile;
    readonly Dictionary<int, Relay> relays = [];
    readonly Dictionary<(int Pid, string App), string> assigned = [];
    readonly Dictionary<(int Pid, string Key, string Endpoint), (int Rule, int Observed)> volumeState = [];
    readonly Dictionary<int, (int Failures, long RetryAfterMs)> eqFailures = [];
    int _needsTrackingCache;
    public uint StreamSampleRate { get; set; } = 48000;
    public string? LastConnectNotice { get; private set; }
    public string? LastRouteWarning { get; private set; }

    public volatile string? CaptureOutput;
    public bool DirectMode { get; private set; }
    public string? LoadWarning { get; private set; }

    StudioSettings settings;
    bool connected;
    bool shuttingDown;

    string Config => Path.Combine(data, "audio-studio.json");
    string Recovery => Path.Combine(data, "output-recovery.json");
    public bool HasPendingOutputRecovery => File.Exists(Recovery) && !connected;

    public string? PreviousLocalOutput { get; private set; }

    public void CheckLocalOutput(string id)
    {
        if (!ClassifyOutputs().Any(d => d.Id == id && !d.IsCable && !d.IsAuxiliary))
            throw new InvalidOperationException(L.Z("这个本地输出设备已不可用，请刷新列表。"));
    }

    public void SwitchLocalOutput(string id)
    {
        CheckLocalOutput(id);
        string console = Default(0), multimedia = Default(1);
        try
        {
            if (console != id) Check(wp_default(id, 0));
            if (multimedia != id) Check(wp_default(id, 1));
        }
        catch
        {
            if (console != id && TryDefault(0) == id) wp_default(console, 0);
            if (multimedia != id && TryDefault(1) == id) wp_default(multimedia, 1);
            throw;
        }
        if (console != id) PreviousLocalOutput = console;
    }
    internal static bool HasEffectiveRule(MixRule rule) =>
        StudioRouting.HasEffectiveRule(rule.Output, rule.Volume, rule.Eq.Enabled, rule.Eq.HasEffect);

    sealed record AutomaticRoute(string Prior, string Applied);
    readonly Dictionary<string, AutomaticRoute> automaticRoutes = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, long> automaticLastActive = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> manualOverrides = new(StringComparer.OrdinalIgnoreCase);
    string AutomaticRecovery => Path.Combine(data, "automatic-output-recovery.json");

    public bool NeedsTracking => Volatile.Read(ref _needsTrackingCache) != 0;

    void RefreshNeedsTrackingUnsafe()
    {
        bool ruleWork = false;
        foreach (var rule in settings.Apps.Values)
        {
            if (HasEffectiveRule(rule)) { ruleWork = true; break; }
        }
        bool needed = relays.Count > 0 || assigned.Count > 0 || ruleWork ||
            settings.ApplicationOutputs.Count > 0 || automaticRoutes.Count > 0;
        Volatile.Write(ref _needsTrackingCache, needed ? 1 : 0);
    }

    public StudioMixer()
    {
        try
        {
            settings = File.Exists(Config)
                ? JsonSerializer.Deserialize<StudioSettings>(File.ReadAllText(Config)) ?? new()
                : new();
            settings.Apps = new Dictionary<string, MixRule>(settings.Apps ?? [], StringComparer.OrdinalIgnoreCase);
            settings.ApplicationOutputs = new Dictionary<string, string>(settings.ApplicationOutputs ?? [], StringComparer.OrdinalIgnoreCase);
            if (File.Exists(AutomaticRecovery))
            {
                var savedRoutes = JsonSerializer.Deserialize<Dictionary<string, AutomaticRoute>>(File.ReadAllText(AutomaticRecovery));
                foreach (var (key, route) in savedRoutes ?? [])
                    if (route != null) automaticRoutes[key] = route;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(Config))
                {
                    File.Copy(Config, Config + ".invalid-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true);
                }
            }
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException)
            {
            }
            settings = new();
            LoadWarning = L.Z("已保留无法读取的混音配置，当前使用默认值。");
        }
    }

    static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AirToss.Core.AtomicFile.WriteAllText(path, JsonSerializer.Serialize(value));
    }

    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    [DllImport("AirToss.Audio", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int wp_default(string id, int role);

    [DllImport("AirToss.Audio", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int wp_route(uint pid, string? id);

    [DllImport("AirToss.Audio", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int wp_eq_start_ex(uint pid, string id, double[] gains, uint sampleRate, out ulong token);

    [DllImport("AirToss.Audio", ExactSpelling = true)]
    static extern void wp_eq_set(ulong token, double[] gains);

    [DllImport("AirToss.Audio", ExactSpelling = true)]
    static extern int wp_eq_status(ulong token);

    [DllImport("AirToss.Audio", ExactSpelling = true)]
    static extern int wp_eq_stop(ulong token);

    [DllImport("AirToss.Audio", ExactSpelling = true)]
    static extern uint wp_eq_exit_code(ulong token);


    [DllImport("AirToss.Audio", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int wp_readroute(uint pid, StringBuilder output, uint length);

    static bool TryPolicy(int pid, out string route)
    {
        var id = new StringBuilder(512);
        int hr = wp_readroute((uint)pid, id, 512);
        route = hr >= 0 ? id.ToString() : "";
        return hr >= 0;
    }

    static string Policy(int pid) => TryPolicy(pid, out var route) && route.Length > 0 ? route : "default";

    static string NormalizeRoute(string? route) =>
        string.IsNullOrEmpty(route) || string.Equals(route, "default", StringComparison.OrdinalIgnoreCase) ? "" : route;

    static ClassifiedOutput[] ClassifyOutputs()
    {
        using var devices = new MMDeviceEnumerator();
        var list = new List<ClassifiedOutput>();
        foreach (var d in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (d)
            {
                list.Add(StudioRouting.Classify(new(d.ID, d.FriendlyName, d.DeviceFriendlyName, AudioHardware.DriverService(d), AudioHardware.FormFactor(d))));
            }
        }
        return list.ToArray();
    }

    static OutputDevice[] ToOutputDevices(ClassifiedOutput[] classified) =>
        classified.Select(d => new OutputDevice(d.Id, d.Name, d.IsCable, d.IsAuxiliary, d.IsSpeaker)).ToArray();

    SelectedEndpoints Endpoints(ClassifiedOutput[] list) =>
        StudioRouting.SelectEndpoints(list, settings.Cable, settings.Speaker);

    static string Default(int role = 0)
    {
        using var e = new MMDeviceEnumerator();
        using var d = e.GetDefaultAudioEndpoint(DataFlow.Render, (Role)role);
        return d.ID;
    }

    static string? TryDefault(int role = 0)
    {
        try
        {
            return Default(role);
        }
        catch (COMException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll")]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true)]
    static extern bool QueryImage(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);

    static string? ImagePath(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid)
        {
            return null;
        }
        var path = new StringBuilder(1024);
        int size = path.Capacity;
        return QueryImage(process, 0, path, ref size) ? path.ToString() : null;
    }

    static List<Live> Sessions(Action<Live, AudioSessionControl>? visit = null)
    {
        using var devices = new MMDeviceEnumerator();
        var rows = new List<Live>();
        var names = new Dictionary<int, (string Key, string Name)>();

        foreach (var d in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (d)
            {
                var sessions = d.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    Live row;
                    try
                    {
                        int pid = (int)s.GetProcessID;
                        if (pid <= 0 || pid == Environment.ProcessId || s.IsSystemSoundsSession ||
                            s.State == AudioSessionState.AudioSessionStateExpired)
                        {
                            continue;
                        }

                        if (!names.TryGetValue(pid, out var app))
                        {
                            var path = ImagePath(pid);
                            if (path == null)
                            {
                                continue;
                            }
                            var name = Path.GetFileNameWithoutExtension(path);
                            if (name.Equals("airtoss-engine", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("AirToss.Window", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("winpod-engine", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("WinPod.Window", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            app = (path, name);
                            names[pid] = app;
                        }

                        row = new Live(
                            pid,
                            app.Key,
                            app.Name,
                            d.ID,
                            (int)Math.Round(s.SimpleAudioVolume.Volume * 100),
                            s.State == AudioSessionState.AudioSessionStateActive);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or COMException)
                    {
                        continue;
                    }

                    rows.Add(row);
                    visit?.Invoke(row, s);
                }
            }
        }
        return rows;
    }

    public StudioView View()
    {
        var classified = ClassifyOutputs();
        var outputs = ToOutputDevices(classified);
        var e = Endpoints(classified);
        var apps = Sessions()
            .GroupBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var a = g.OrderByDescending(r => r.Active).First();
                return new MixerApp(a.Key, a.Name, a.Volume, a.Endpoint, g.Any(r => r.Active), Policy(a.Pid));
            })
            .ToList();

        foreach (var key in settings.Apps.Keys.Union(settings.ApplicationOutputs.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (!apps.Any(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                apps.Add(new MixerApp(key, Path.GetFileNameWithoutExtension(key), settings.Apps.GetValueOrDefault(key)?.Volume ?? 100, "", false));
            }
        }

        var copy = new StudioSettings
        {
            Cable = settings.Cable,
            Speaker = settings.Speaker,
            Apps = new Dictionary<string, MixRule>(settings.Apps),
            ApplicationOutputs = new Dictionary<string, string>(settings.ApplicationOutputs)
        };

        string? effectiveAux = e.Aux ?? StudioRouting.ResolveEqBus(classified, e, e.Speaker, connected, CaptureOutput);
        string cableDisplay = string.Equals(settings.Cable, StudioRouting.DirectCableMode, StringComparison.OrdinalIgnoreCase)
            ? StudioRouting.DirectCableMode
            : e.Cable;

        return new StudioView(
            outputs,
            apps.OrderByDescending(a => a.Active).ThenBy(a => a.Name).ToArray(),
            copy,
            TryDefault() ?? "",
            cableDisplay,
            e.Speaker,
            effectiveAux,
            PreviousLocalOutput,
            RouteWarning: CurrentRouteWarning(e),
            DirectSpeakerConflict: CurrentRouteWarning(e) == "direct-speaker-captured");
    }

    public void Configure(string cable, string speaker)
    {
        var o = ClassifyOutputs();
        bool validCable = string.IsNullOrEmpty(cable) ||
            string.Equals(cable, StudioRouting.DirectCableMode, StringComparison.OrdinalIgnoreCase) ||
            o.Any(d => d.Id == cable && d.IsCable && !d.IsAuxiliary);
        bool validSpeaker = o.Any(d => d.Id == speaker && !d.IsCable);
        if (!validCable || !validSpeaker)
        {
            throw new ArgumentException(L.Z("请选择在线的输出设备（或免虚拟声卡直连）和电脑扬声器。"));
        }
        if (connected)
        {
            throw new InvalidOperationException(L.Z("请先断开 HomePod，再更换自动切换的设备。"));
        }
        settings.Cable = cable;
        settings.Speaker = speaker;
        Write(Config, settings);
    }

    public void Recover()
    {
        if (File.Exists(Recovery))
        {
            RestoreDefault();
        }
    }

    public void Connect(bool trackImmediately = true)
    {
        if (connected)
        {
            return;
        }
        var classified = ClassifyOutputs();
        var e = Endpoints(classified);
        bool requestedDirect = string.Equals(settings.Cable, StudioRouting.DirectCableMode, StringComparison.OrdinalIgnoreCase);
        bool explicitCableOffline = !requestedDirect && settings.Cable.Length > 0 &&
            !classified.Any(d => d.Id == settings.Cable && d.IsCable && !d.IsAuxiliary);
        if (explicitCableOffline)
        {
            throw new InvalidOperationException(L.Z("配置的虚拟声卡当前不可用或已离线，未切换任何输出。请在混音台重新选择虚拟声卡或选择免虚拟声卡直连。"));
        }
        if (e.DirectMode)
        {
            string currentDefault = TryDefault(0) ?? "";
            bool defaultIsPhysical = currentDefault != "" && classified.Any(d => d.Id == currentDefault && !d.IsCable);
            string directId = defaultIsPhysical ? currentDefault : (e.Speaker != "" ? e.Speaker : currentDefault);
            if (string.IsNullOrEmpty(directId))
            {
                throw new InvalidOperationException(L.Z("未检测到可用的电脑扬声器或输出设备。"));
            }
            connected = true;
            DirectMode = true;
            CaptureOutput = directId;
            assigned.Clear();
            eqFailures.Clear();
            if (!requestedDirect)
            {
                LastConnectNotice = L.Z("未检测到可用虚拟声卡，已回退到免虚拟声卡直连采集（本地扬声器静音，停止推流后恢复）。");
            }
            RefreshNeedsTrackingUnsafe();
            RefreshNeedsTrackingUnsafe();
            if (trackImmediately && NeedsTracking)
            {
                Track();
            }
            return;
        }

        var previous = new Dictionary<int, string>
        {
            { 0, Default(0) },
            { 1, Default(1) }
        };

        Write(Recovery, new Defaults(e.Cable, previous.ToDictionary(p => p.Key, p => e.Speaker)));
        try
        {
            foreach (var role in previous.Keys)
            {
                Check(wp_default(e.Cable, role));
            }
            connected = true;
            DirectMode = false;
            CaptureOutput = e.Cable;
            assigned.Clear();
            RefreshNeedsTrackingUnsafe();
            if (trackImmediately && NeedsTracking)
            {
                Track();
            }
        }
        catch
        {
            connected = false;
            DirectMode = false;
            CaptureOutput = null;
            foreach (var (role, id) in previous)
            {
                Check(wp_default(id, role));
            }
            File.Delete(Recovery);
            throw;
        }
    }

    public bool RefreshDirectCapture()
    {
        if (!connected || !DirectMode)
        {
            return false;
        }
        var classified = ClassifyOutputs();
        string currentDefault = TryDefault(0) ?? "";
        if (currentDefault != "" && currentDefault != CaptureOutput && classified.Any(d => d.Id == currentDefault && !d.IsCable))
        {
            CaptureOutput = currentDefault;
            return true;
        }
        return false;
    }

    void RestoreDefault()
    {
        if (!File.Exists(Recovery))
        {
            return;
        }
        Defaults? saved;
        try
        {
            saved = JsonSerializer.Deserialize<Defaults>(File.ReadAllText(Recovery));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            try { File.Copy(Recovery, Recovery + ".invalid-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true); }
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException) { }
            try { File.Delete(Recovery); } catch (IOException) { }
            return;
        }
        if (saved is null || saved.Previous is null)
        {
            try { File.Delete(Recovery); } catch (IOException) { }
            return;
        }

        var classified = ClassifyOutputs();
        string? fallbackSpeaker = classified.FirstOrDefault(d => !d.IsCable && d.IsSpeaker)?.Id
            ?? classified.FirstOrDefault(d => !d.IsCable)?.Id;
        bool stillOnVirtual = false;

        foreach (var (role, id) in saved.Previous)
        {
            if (TryDefault(role) == saved.Virtual)
            {
                int hr = wp_default(id, role);
                if (hr < 0 && fallbackSpeaker != null && fallbackSpeaker != id)
                {
                    hr = wp_default(fallbackSpeaker, role);
                }
                if (hr < 0 && TryDefault(role) == saved.Virtual)
                {
                    stillOnVirtual = true;
                }
            }
        }
        if (!stillOnVirtual || !classified.Any(d => d.Id == saved.Virtual))
        {
            try { File.Delete(Recovery); } catch (IOException) { }
        }
    }

    public void Disconnect()
    {
        connected = false;
        DirectMode = false;
        CaptureOutput = null;
        RestoreDefault();
        assigned.Clear();
        eqFailures.Clear();
        RefreshNeedsTrackingUnsafe();
        if (NeedsTracking)
        {
            Track();
        }
        RefreshNeedsTrackingUnsafe();
    }

    public void Shutdown()
    {
        shuttingDown = true;
        try
        {
            Disconnect();
        }
        finally
        {
            foreach (var r in relays.Values)
            {
                wp_eq_stop(r.Handle);
            }
            relays.Clear();
            eqFailures.Clear();
            RefreshNeedsTrackingUnsafe();
        }
    }

    RouteContext RouteContextFor(SelectedEndpoints e) =>
        new(TryDefault(), CaptureOutput, e.Cable, e.Speaker, connected, DirectMode);

    string Resolve(string output, SelectedEndpoints e) =>
        StudioRouting.ResolveAppRoute(output, RouteContextFor(e)).EffectiveDestinationId;

    string? CurrentRouteWarning(SelectedEndpoints e)
    {
        var ctx = RouteContextFor(e);
        foreach (var rule in settings.Apps.Values)
        {
            var rr = StudioRouting.ResolveAppRoute(rule.Output, ctx);
            if (rr.WarningOrErrorCode != null) return rr.WarningOrErrorCode;
        }
        foreach (var output in settings.ApplicationOutputs.Values)
        {
            var rr = StudioRouting.ResolveAppRoute(output, ctx);
            if (rr.WarningOrErrorCode != null) return rr.WarningOrErrorCode;
        }
        return LastRouteWarning;
    }

    void StopRelay(int pid)
    {
        if (relays.Remove(pid, out var r))
        {
            wp_eq_stop(r.Handle);
        }
    }

    void NoteEqFailure(int pid, int hr)
    {
        eqFailures.TryGetValue(pid, out var prior);
        int failures = prior.Failures + 1;
        long backoffMs = failures switch { <= 1 => 4000, 2 => 10000, _ => 30000 };
        eqFailures[pid] = (failures, Environment.TickCount64 + backoffMs);
        System.Diagnostics.Debug.WriteLine($"EQ start failed: 0x{hr:X8}, backoff {backoffMs} ms");
    }

    public void Track()
    {
        var seen = new HashSet<(int, string, string)>();
        var rows = Sessions((a, session) => CollectVolumeRule(a, session, seen));
        var classified = ClassifyOutputs();
        var e = Endpoints(classified);
        var ctx = RouteContextFor(e);
        var claimed = ApplyApplicationAutomation(rows, classified, e);

        foreach (var key in volumeState.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            volumeState.Remove(key);
        }
        foreach (var pid in relays.Keys.ToArray())
        {
            if (!rows.Any(a => a.Pid == pid && a.Active)) StopRelay(pid);
        }
        foreach (var key in assigned.Keys.ToArray())
        {
            if (!rows.Any(a => a.Pid == key.Pid && a.Key == key.App)) assigned.Remove(key);
        }
        foreach (var pid in eqFailures.Keys.Where(pid => !rows.Any(a => a.Pid == pid)).ToArray())
        {
            eqFailures.Remove(pid);
        }

        Exception? firstError = null;
        foreach (var app in rows.GroupBy(a => (a.Pid, a.Key)))
        {
            if (claimed.Contains(app.Key.Key)) continue;
            if (!settings.Apps.TryGetValue(app.Key.Key, out var rule)) continue;
            var (pid, key) = app.Key;
            try
            {
                ApplyRuleForSessions(rule, app.Key.Key, pid, key, app.ToList(), classified, e, ctx);
            }
            catch (Exception error)
            {
                firstError ??= error;
                LastRouteWarning = "route-update-failed";
                Services.AppPaths.Log("Track rule apply failed: " + error.Message);
            }
        }
        RefreshNeedsTrackingUnsafe();
        if (firstError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
    }

    void CollectVolumeRule(Live a, AudioSessionControl session, HashSet<(int, string, string)> seen)
    {
        var key = (a.Pid, a.Key, a.Endpoint);
        seen.Add(key);
        if (!settings.Apps.TryGetValue(a.Key, out var rule) || rule.Volume is not int v) return;
        try
        {
            if (!volumeState.TryGetValue(key, out var prior) || prior.Rule != v)
            {
                session.SimpleAudioVolume.Volume = v / 100f;
                volumeState[key] = (v, v);
            }
            else if (Math.Abs(a.Volume - prior.Observed) >= 2)
            {
                volumeState[key] = (v, a.Volume);
                if (settings.Apps.TryGetValue(a.Key, out var currentRule))
                    settings.Apps[a.Key] = currentRule with { Volume = a.Volume };
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
        }
    }

    void ApplyRuleForSessions(
        MixRule rule,
        string appKey,
        int pid,
        string appPath,
        List<Live> entries,
        ClassifiedOutput[] classified,
        SelectedEndpoints e,
        RouteContext ctx)
    {
        var key = (pid, appKey);
        var res = StudioRouting.ResolveAppRoute(rule.Output, ctx);
        if (res.WarningOrErrorCode is { } warningCode) LastRouteWarning = warningCode;
        if (!res.ShouldApply)
        {
            assigned.Remove(key);
            return;
        }

        string dest = res.EffectiveDestinationId;
        if (!classified.Any(d => d.Id == dest)) dest = TryDefault() ?? dest;
        if (string.IsNullOrEmpty(dest)) { assigned.Remove(key); return; }

        string? eqBus = StudioRouting.ResolveEqBus(classified, e, dest, connected, CaptureOutput);
        bool nowOnEqBus = eqBus != null && TryPolicy(pid, out var liveRoute) && liveRoute == eqBus;
        bool cooling = eqFailures.TryGetValue(pid, out var failure) && Environment.TickCount64 < failure.RetryAfterMs;
        bool effect = rule.Eq.Enabled && (rule.Eq.HasEffect || nowOnEqBus) &&
            !shuttingDown && eqBus != null && dest != eqBus && !cooling;
        string routeCommand = effect ? eqBus! : NormalizeDirectRoute(rule.Output, dest);

        if (TryPolicy(pid, out var currentPolicy))
        {
            if (NormalizeDirectRouteValue(currentPolicy) != NormalizeDirectRouteValue(routeCommand))
                Check(wp_route((uint)pid, routeCommand));
        }
        else if (!string.IsNullOrEmpty(routeCommand) || effect)
        {
            Check(wp_route((uint)pid, routeCommand));
        }

        if (effect) assigned[key] = eqBus!;
        else assigned.Remove(key);

        if (relays.TryGetValue(pid, out var running))
        {
            bool dead = wp_eq_status(running.Handle) < 0;
            if (!effect || running.App != appPath || running.Destination != dest || dead)
            {
                if (dead)
                {
                    uint exitCode = wp_eq_exit_code(running.Handle);
                    Services.AppPaths.Log($"EQ relay exited (code={exitCode}, pid={pid}); routing back to destination.");
                    NoteEqFailure(pid, unchecked((int)exitCode));
                }
                StopRelay(pid);
                if (effect && dead && eqBus != null && TryPolicy(pid, out var afterDead) && SameRouteValue(eqBus, afterDead))
                {
                    string fallback = NormalizeDirectRoute(rule.Output, dest);
                    Check(wp_route((uint)pid, fallback));
                    assigned.Remove(key);
                }
                return;
            }
        }

        if (effect && !relays.ContainsKey(pid) && entries.Any(a => a.Active))
        {
            var gains = new[] { rule.Eq.Preamp }.Concat(rule.Eq.Bands).ToArray();
            int hr = wp_eq_start_ex((uint)pid, dest, gains, StreamSampleRate, out ulong token);
            if (hr < 0)
            {
                eqFailures[pid] = (0, 0);
                NoteEqFailure(pid, hr);
                string fallback = NormalizeDirectRoute(rule.Output, dest);
                try { Check(wp_route((uint)pid, fallback)); } catch (Exception routeError) { Services.AppPaths.Log("EQ fallback route failed: " + routeError.Message); }
                assigned.Remove(key);
                Marshal.ThrowExceptionForHR(hr);
            }
            eqFailures.Remove(pid);
            relays[pid] = new Relay(appPath, dest, token);
        }
    }

    static string NormalizeDirectRoute(string output, string dest) =>
        string.Equals(output, "default", StringComparison.OrdinalIgnoreCase) ? "" : dest;

    static string NormalizeDirectRouteValue(string route) =>
        string.IsNullOrEmpty(route) || string.Equals(route, "default", StringComparison.OrdinalIgnoreCase) ? "" : route;

    static bool SameRouteValue(string expected, string actual) =>
        string.Equals(NormalizeDirectRouteValue(expected), NormalizeDirectRouteValue(actual), StringComparison.OrdinalIgnoreCase);
    HashSet<string> ApplyApplicationAutomation(List<Live> rows, ClassifiedOutput[] outputs, SelectedEndpoints endpoints)
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings.ApplicationOutputs.Count == 0 && automaticRoutes.Count == 0 && manualOverrides.Count == 0) return claimed;
        long now = Environment.TickCount64;
        var alive = rows.Select(row => row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string missing in automaticLastActive.Keys.Where(key => !alive.Contains(key)).ToArray())
            automaticLastActive.Remove(missing);
        manualOverrides.RemoveWhere(key => !alive.Contains(key));
        foreach (var app in rows.GroupBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
        {
            var key = app.Key;
            if (manualOverrides.Contains(key)) continue;
            if (!settings.ApplicationOutputs.ContainsKey(key) && !automaticRoutes.ContainsKey(key)) continue;
            var row = app.OrderByDescending(candidate => candidate.Active).First();
            string? configured = settings.ApplicationOutputs.GetValueOrDefault(key);
            bool hasManualRule = settings.Apps.TryGetValue(key, out var manual) && HasEffectiveRule(manual);
            string? target = !shuttingDown && configured != null && !hasManualRule ? Resolve(configured, endpoints) : null;
            if (!outputs.Any(output => output.Id == target)) target = null;
            if (automaticRoutes.TryGetValue(key, out var existing))
            {
                if (TryPolicy(row.Pid, out var current) && current != existing.Applied)
                {
                    manualOverrides.Add(key);
                    SaveAutomaticRoute(key, null);
                    automaticLastActive.Remove(key);
                    continue;
                }
                if (target == null || !automaticLastActive.TryGetValue(key, out long lastActive) ||
                    (!row.Active && now - lastActive >= 8000))
                {
                    Check(wp_route((uint)row.Pid, NormalizeRoute(existing.Prior)));
                    SaveAutomaticRoute(key, null);
                    automaticLastActive.Remove(key);
                }
                else if (row.Active)
                {
                    if (target != existing.Applied) SetAutomaticRoute(row, existing.Prior, target);
                    automaticLastActive[key] = now;
                }
            }
            if (!automaticRoutes.ContainsKey(key) && target != null && row.Active)
            {
                if (TryPolicy(row.Pid, out var prior) && prior != target)
                {
                    SetAutomaticRoute(row, prior, target);
                    automaticLastActive[key] = now;
                }
            }
            if (automaticRoutes.ContainsKey(key)) claimed.Add(key);
        }
        return claimed;
    }

    void SaveAutomaticRoute(string key, AutomaticRoute? route)
    {
        var existing = automaticRoutes.GetValueOrDefault(key);
        if (route == null) automaticRoutes.Remove(key);
        else automaticRoutes[key] = route;
        try { Write(AutomaticRecovery, automaticRoutes); }
        catch
        {
            if (existing == null) automaticRoutes.Remove(key);
            else automaticRoutes[key] = existing;
            throw;
        }
    }

    void SetAutomaticRoute(Live row, string prior, string target)
    {
        var existing = automaticRoutes.GetValueOrDefault(row.Key);
        SaveAutomaticRoute(row.Key, new(prior, target));
        try { Check(wp_route((uint)row.Pid, target)); }
        catch
        {
            SaveAutomaticRoute(row.Key, existing);
            throw;
        }
    }

    public void SetApplicationAutomation(string key, string output)
    {
        if (!Path.IsPathFullyQualified(key) || !File.Exists(key))
            throw new ArgumentException(L.Z("应用文件不可用。"));
        if (output is not ("" or "homepod" or "speaker") &&
            !ClassifyOutputs().Any(d => d.Id == output && !d.IsCable && !d.IsAuxiliary))
            throw new ArgumentException(L.Z("所选输出已不可用。"));

        var previous = settings.ApplicationOutputs.GetValueOrDefault(key);
        settings.ApplicationOutputs.Remove(key);
        try
        {
            Track();
            if (output.Length > 0) settings.ApplicationOutputs[key] = output;
            manualOverrides.Remove(key);
            Write(Config, settings);
        }
        catch
        {
            if (previous != null) settings.ApplicationOutputs[key] = previous;
            else settings.ApplicationOutputs.Remove(key);
            throw;
        }
    }

    void ApplyRelayGains(string key, EqProfile eq)
    {
        double[] gains = [eq.Preamp, .. eq.Bands];
        foreach (var r in relays.Values.Where(r => r.App.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            wp_eq_set(r.Handle, gains);
        }
    }

    public void SetRule(string key, MixRule rule)
    {
        rule.Eq.Validate();
        var o = ClassifyOutputs();
        var e = Endpoints(o);

        if (rule.Volume is < 0 or > 100 ||
            (rule.Output is not ("default" or "speaker" or "homepod") && !o.Any(d => d.Id == rule.Output && !d.IsAuxiliary)))
        {
            throw new ArgumentException(L.Z("所选输出已不可用。"));
        }
        string resolvedDest = Resolve(rule.Output, e);
        if (!o.Any(d => d.Id == resolvedDest))
        {
            resolvedDest = TryDefault() ?? resolvedDest;
        }
        string? eqBus = StudioRouting.ResolveEqBus(o, e, resolvedDest, connected, CaptureOutput);
        if (rule.Eq.HasEffect && eqBus == null)
        {
            throw new InvalidOperationException(L.Z("逐程序均衡需要独立的虚拟音频通道（请在 Windows 声音设置中启用 CABLE In 16ch，或安装 VB-CABLE）。"));
        }
        if (!Path.IsPathFullyQualified(key) || !File.Exists(key))
        {
            throw new ArgumentException(L.Z("应用文件不可用。"));
        }

        if (automaticRoutes.TryGetValue(key, out var automatic) &&
            Sessions().FirstOrDefault(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } liveApp)
        {
            if (Policy(liveApp.Pid) == automatic.Applied)
                Check(wp_route((uint)liveApp.Pid, NormalizeRoute(automatic.Prior)));
            SaveAutomaticRoute(key, null);
            automaticLastActive.Remove(key);
            manualOverrides.Add(key);
        }
        var prior = settings.Apps.GetValueOrDefault(key);
        var previous = prior;
        if (previous == null)
        {
            var live = Sessions().FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            previous = live == null ? MixRule.Default : new MixRule(Policy(live.Pid), live.Volume, EqProfile.Flat);
        }

        foreach (var entry in volumeState.Keys.Where(k => k.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            volumeState.Remove(entry);
        }

        StudioRouting.ExecuteRuleUpdate(
            applyState: () => settings.Apps[key] = rule,
            track: Track,
            persist: () => Write(Config, settings),
            applyLiveGains: () => ApplyRelayGains(key, rule.Eq),
            restoreState: () =>
            {
                settings.Apps[key] = previous;
                assigned.Clear();
            },
            restoreLiveGains: () => ApplyRelayGains(key, previous.Eq),
            finalizeRollback: () =>
            {
                if (prior == null)
                {
                    settings.Apps.Remove(key);
                }
            });
    }
}
