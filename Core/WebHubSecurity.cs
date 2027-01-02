using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirToss.Core;

public static class WebHubRoles
{
    // 兼容旧记录中的角色字符串；运行时不再区分权限，统一视为管理员。
    public const string Viewer = "viewer";
    public const string Controller = "controller";
    public const string Admin = "admin";

    public static bool IsValid(string role) => true;
    public static bool CanControl(string role) => true;
    public static bool CanTakeover(string role) => true;
    public static string Normalize(string? role) => Admin;
}

public sealed record WebHubDeviceRecord(
    string DeviceId,
    string Name,
    string Role,
    string TokenHashHex,
    string CsrfToken,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastActivityAt,
    bool Revoked = false,
    string? Platform = null);

public interface IWebHubDeviceStore
{
    IReadOnlyList<WebHubDeviceRecord> Load();
    void Save(IReadOnlyList<WebHubDeviceRecord> devices);
}

public sealed class InMemoryWebHubDeviceStore : IWebHubDeviceStore
{
    private readonly object _sync = new();
    private List<WebHubDeviceRecord> _items = [];

    public IReadOnlyList<WebHubDeviceRecord> Load()
    {
        lock (_sync) return _items.ToList();
    }

    public void Save(IReadOnlyList<WebHubDeviceRecord> devices)
    {
        lock (_sync) _items = devices.ToList();
    }
}

public sealed class JsonWebHubDeviceStore(string path) : IWebHubDeviceStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public IReadOnlyList<WebHubDeviceRecord> Load()
    {
        try
        {
            if (!File.Exists(path)) return [];
            return JsonSerializer.Deserialize<List<WebHubDeviceRecord>>(File.ReadAllText(path), Options) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Save(IReadOnlyList<WebHubDeviceRecord> devices)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(devices, Options));
    }
}

public sealed class WebHubRateLimiter(int maxPermits, TimeSpan window, Func<DateTimeOffset>? clock = null)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _max = Math.Max(1, maxPermits);
    private readonly TimeSpan _window = window > TimeSpan.Zero ? window : TimeSpan.FromSeconds(60);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private int _sweeps;

    public bool TryAcquire(string key)
    {
        key = string.IsNullOrWhiteSpace(key) ? "unknown" : key.Trim().ToLowerInvariant();
        var now = _clock();
        lock (_sync)
        {
            if (++_sweeps % 64 == 0 || _hits.Count > 512)
            {
                foreach (var pair in _hits.ToArray())
                {
                    PruneQueue(pair.Value, now);
                    if (pair.Value.Count == 0) _hits.Remove(pair.Key);
                }
            }
            if (!_hits.TryGetValue(key, out var queue)) _hits[key] = queue = new Queue<DateTimeOffset>();
            PruneQueue(queue, now);
            if (queue.Count >= _max) return false;
            queue.Enqueue(now);
            return true;
        }
    }

    private void PruneQueue(Queue<DateTimeOffset> queue, DateTimeOffset now)
    {
        while (queue.Count > 0 && now - queue.Peek() >= _window) queue.Dequeue();
    }
}

public sealed class WebHubAuditLog(int capacity = 512, string? filePath = null)
{
    private readonly object _sync = new();
    private readonly int _capacity = Math.Max(32, capacity);
    private readonly LinkedList<WebHubAuditView> _items = new();
    private readonly string? _filePath = filePath;

    public void Write(string deviceId, string role, string action, string target, string requestId, string result, string? errorCode = null)
    {
        var entry = new WebHubAuditView(
            DateTimeOffset.UtcNow,
            Clean(deviceId, 128),
            Clean(role, 32),
            Clean(action, 64),
            Clean(target, 256),
            Clean(requestId, 128),
            Clean(result, 64),
            string.IsNullOrWhiteSpace(errorCode) ? null : Clean(errorCode, 64));
        string? line = null;
        lock (_sync)
        {
            _items.AddLast(entry);
            while (_items.Count > _capacity) _items.RemoveFirst();
            line = JsonSerializer.Serialize(entry) + "\n";
        }
        if (_filePath is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_filePath))!);
                lock (_sync) File.AppendAllText(_filePath, line, Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public WebHubAuditView[] Read(int max = 100)
    {
        lock (_sync) return _items.Reverse().Take(Math.Clamp(max, 1, _capacity)).ToArray();
    }

    private static string Clean(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var chars = value.Where(c => !char.IsControl(c)).Take(max).ToArray();
        return new string(chars);
    }
}

public sealed record WebHubSession(string DeviceId, string Name, string Role, string CsrfToken, string RawToken)
{
    public WebHubPrincipal Principal => new(DeviceId, Name, Role);
}

public sealed record WebHubPairingRequestResult(string PairingId, string Code, DateTimeOffset ExpiresAt);

public sealed record WebHubPairingConfirmResult(string DeviceId, string Role, string CsrfToken, [property: JsonIgnore] string RawToken);

public sealed class WebHubAuthManager : IDisposable
{
    private sealed class PendingPairing
    {
        public required string PairingId;
        public required string CodeHash;
        public required string DeviceName;
        public string? RemoteIp;
        public required DateTimeOffset CreatedAt;
        public required DateTimeOffset ExpiresAt;
        public int Attempts;
        public bool Approved = false;
        public string ApprovedRole = WebHubRoles.Admin;
        public bool Consumed;
    }

    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private readonly object _sync = new();
    private readonly IWebHubDeviceStore _store;
    private readonly List<WebHubDeviceRecord> _devices;
    private readonly Dictionary<string, PendingPairing> _pending = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _pairingTtl;
    private readonly int _maxAttempts;
    private readonly WebHubRateLimiter _pairRequestLimiter;
    private readonly WebHubRateLimiter _pairConfirmLimiter;
    private readonly PinRateLimiter _codeFailures;
    private readonly Dictionary<string, DateTimeOffset> _lastPersistedActivity = new(StringComparer.Ordinal);
    private bool _disposed;

    public WebHubAuditLog Audit { get; }

    public WebHubAuthManager(
        IWebHubDeviceStore? store = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? pairingTtl = null,
        int maxPairingAttempts = 5,
        WebHubAuditLog? audit = null)
    {
        _store = store ?? new InMemoryWebHubDeviceStore();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _pairingTtl = pairingTtl is { } ttl && ttl > TimeSpan.FromSeconds(5) ? ttl : TimeSpan.FromMinutes(2);
        _maxAttempts = Math.Clamp(maxPairingAttempts, 1, 10);
        _pairRequestLimiter = new WebHubRateLimiter(8, TimeSpan.FromMinutes(5), _clock);
        _pairConfirmLimiter = new WebHubRateLimiter(30, TimeSpan.FromMinutes(5), _clock);
        _codeFailures = new PinRateLimiter(_maxAttempts, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), () => _clock().UtcDateTime);
        Audit = audit ?? new WebHubAuditLog();
        var loaded = _store.Load().Where(d => d is not null).ToList();
        bool normalized = false;
        for (int i = 0; i < loaded.Count; i++)
        {
            if (string.Equals(loaded[i].Role, WebHubRoles.Admin, StringComparison.Ordinal)) continue;
            loaded[i] = loaded[i] with { Role = WebHubRoles.Admin };
            normalized = true;
        }
        _devices = loaded;
        if (normalized)
        {
            try { PersistLocked(); }
            catch (WebHubException) { }
        }
    }

    public WebHubPairingRequestResult RequestPairing(string? deviceName, string? remoteIp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string ip = string.IsNullOrWhiteSpace(remoteIp) ? "unknown" : remoteIp;
        if (!_pairRequestLimiter.TryAcquire(ip))
            throw new WebHubException(429, "rate_limited", L.Z("配对请求过于频繁，请稍后再试。"), true);

        string name = string.IsNullOrWhiteSpace(deviceName) ? L.Z("浏览器") : deviceName.Trim();
        if (name.Length > 80) name = name[..80];
        var now = _clock();
        var result = new WebHubPairingRequestResult(
            Guid.NewGuid().ToString("N"),
            GenerateCode(8),
            now + _pairingTtl);
        lock (_sync)
        {
            SweepPendingLocked(now);
            foreach (var existing in _pending.Values.Where(p => p.DeviceName == name && p.RemoteIp == ip && !p.Consumed).ToList())
                _pending.Remove(existing.PairingId);
            _pending[result.PairingId] = new PendingPairing
            {
                PairingId = result.PairingId,
                CodeHash = HashToken(result.Code),
                DeviceName = name,
                RemoteIp = ip,
                CreatedAt = now,
                ExpiresAt = result.ExpiresAt
            };
        }
        Audit.Write("anonymous", "none", "pairing.request", name, result.PairingId, "pending_host_confirmation");
        return result;
    }

    public WebHubPendingPairingView[] GetPendingPairings()
    {
        lock (_sync)
        {
            SweepPendingLocked(_clock());
            return _pending.Values.OrderBy(p => p.CreatedAt).Select(p => new WebHubPendingPairingView(
                p.PairingId, p.DeviceName, p.RemoteIp, p.CreatedAt, p.ExpiresAt, p.Approved,
                Math.Max(0, _maxAttempts - p.Attempts))).ToArray();
        }
    }

    public void ApprovePairingByHost(string pairingId, string role = WebHubRoles.Admin)
    {
        // 不再区分角色：无论传入何种旧角色名，批准后的设备一律是管理员。
        lock (_sync)
        {
            SweepPendingLocked(_clock());
            if (!_pending.TryGetValue(pairingId ?? "", out var pending) || pending.Consumed)
                throw new WebHubException(404, "pairing_not_found", L.Z("配对请求不存在或已处理。"));
            pending.Approved = true;
            pending.ApprovedRole = WebHubRoles.Admin;
        }
        Audit.Write("host-local", WebHubRoles.Admin, "pairing.approve", pairingId ?? "", pairingId ?? "", "approved");
    }

    public void RejectPairingByHost(string pairingId)
    {
        bool removed;
        lock (_sync) removed = _pending.Remove(pairingId ?? "");
        if (removed) Audit.Write("host-local", WebHubRoles.Admin, "pairing.reject", pairingId ?? "", pairingId ?? "", "rejected");
    }

    public WebHubPairingConfirmResult ConfirmPairing(string? pairingId, string? code, string? remoteIp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string ip = string.IsNullOrWhiteSpace(remoteIp) ? "unknown" : remoteIp;
        if (!_pairConfirmLimiter.TryAcquire(ip))
            throw new WebHubException(429, "rate_limited", L.Z("配对确认过于频繁，请稍后再试。"), true);
        if (_codeFailures.IsLockedOut(ip))
            throw new WebHubException(429, "pairing_attempts_exceeded", L.Z("配对码错误次数过多，请一分钟后重新发起配对。"), true);

        string codeHash = HashToken((code ?? "").Trim().ToUpperInvariant());
        lock (_sync)
        {
            SweepPendingLocked(_clock());
            if (!_pending.TryGetValue(pairingId ?? "", out var pending) || pending.Consumed)
            {
                Audit.Write("anonymous", "none", "pairing.confirm", pairingId ?? "", pairingId ?? "", "failed", "pairing_not_found");
                throw new WebHubException(400, "pairing_not_found", L.Z("配对请求不存在或已被使用。"));
            }
            if (!FixedHashEquals(codeHash, pending.CodeHash))
            {
                pending.Attempts++;
                _codeFailures.RecordFailure(ip);
                bool exhausted = pending.Attempts >= _maxAttempts;
                if (exhausted) _pending.Remove(pending.PairingId);
                Audit.Write("anonymous", "none", "pairing.confirm", pending.DeviceName, pending.PairingId, "failed", "pairing_code_invalid");
                if (exhausted)
                    throw new WebHubException(429, "pairing_attempts_exceeded", L.Z("配对码错误次数已达上限，本次配对已失效。"), false);
                throw new WebHubException(403, "pairing_code_invalid", L.Z("配对码不正确。"), false,
                    new { attemptsRemaining = Math.Max(0, _maxAttempts - pending.Attempts) });
            }

            if (!pending.Approved)
            {
                Audit.Write("anonymous", "none", "pairing.confirm", pending.DeviceName, pending.PairingId, "pending", "pairing_pending_confirmation");
                throw new WebHubException(409, "pairing_pending_confirmation", L.Z("配对码已验证，请在 Windows 主机的 AirToss 网页中枢面板中确认授权。"), true,
                    new { status = "pending_host_confirmation", pairingId = pending.PairingId });
            }

            pending.Consumed = true;
            _pending.Remove(pending.PairingId);
            _codeFailures.RecordSuccess(ip);
            string rawToken = LanControlAuth.GenerateToken();
            string csrf = GenerateTokenBytes(24);
            var now = _clock();
            var device = new WebHubDeviceRecord(
                Guid.NewGuid().ToString("N"),
                pending.DeviceName,
                pending.ApprovedRole,
                HashToken(rawToken),
                csrf,
                now,
                now,
                false);
            _devices.RemoveAll(d => string.Equals(d.DeviceId, device.DeviceId, StringComparison.Ordinal));
            _devices.Add(device);
            _lastPersistedActivity[device.DeviceId] = now;
            PersistLocked();
            Audit.Write(device.DeviceId, device.Role, "pairing.confirm", device.Name, pending.PairingId, "succeeded");
            return new WebHubPairingConfirmResult(device.DeviceId, device.Role, device.CsrfToken, rawToken);
        }
    }

    public (WebHubSession? Session, string? ErrorCode) Authenticate(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return (null, "unauthenticated");
        string hash = HashToken(rawToken.Trim());
        lock (_sync)
        {
            WebHubDeviceRecord? matched = null;
            foreach (var d in _devices)
            {
                if (FixedHashEquals(hash, d.TokenHashHex)) matched = d;
            }
            if (matched is null) return (null, "unauthenticated");
            if (matched.Revoked) return (null, "device_revoked");
            var now = _clock();
            bool persist = !_lastPersistedActivity.TryGetValue(matched.DeviceId, out var lastPersist) || now - lastPersist >= TimeSpan.FromMinutes(1);
            if (persist)
            {
                matched = matched with { LastActivityAt = now };
                int index = _devices.FindIndex(d => d.DeviceId == matched.DeviceId);
                if (index >= 0) _devices[index] = matched;
                _lastPersistedActivity[matched.DeviceId] = now;
                PersistLocked();
            }
            return (new WebHubSession(matched.DeviceId, matched.Name, matched.Role, matched.CsrfToken, rawToken.Trim()), null);
        }
    }

    public bool IsDeviceActive(string deviceId)
    {
        lock (_sync) return _devices.Any(d => d.DeviceId == deviceId && !d.Revoked);
    }

    public void VerifyCsrf(WebHubSession session, string? csrfToken)
    {
        if (string.IsNullOrEmpty(csrfToken) ||
            !FixedTextEquals(csrfToken, session.CsrfToken))
            throw new WebHubException(403, "csrf_invalid", L.Z("CSRF 校验失败，请刷新页面后重试。"));
    }

    public WebHubDeviceView[] ListDevices(HubCaller caller)
    {
        lock (_sync)
        {
            return _devices
                .Where(d => caller.IsAdmin || d.DeviceId == caller.DeviceId)
                .OrderByDescending(d => d.LastActivityAt)
                .Select(ToView)
                .ToArray();
        }
    }

    public void RevokeDevice(HubCaller caller, string targetDeviceId, bool confirmed, string? requestId = null)
    {
        if (!confirmed)
            throw new WebHubException(400, "confirmation_required", L.Z("吊销设备凭据需要明确确认。"));
        lock (_sync)
        {
            int index = _devices.FindIndex(d => string.Equals(d.DeviceId, targetDeviceId, StringComparison.Ordinal));
            if (index < 0)
                throw new WebHubException(404, "device_not_found", L.Z("未找到要吊销的设备。"));
            if (!_devices[index].Revoked)
            {
                _devices[index] = _devices[index] with { Revoked = true, LastActivityAt = _clock() };
                PersistLocked();
            }
        }
        Audit.Write(caller.DeviceId, caller.Role, "device.revoke", targetDeviceId, requestId ?? "", "succeeded");
    }

    public WebHubPrincipal PrincipalOf(WebHubSession session) => session.Principal;

    private static WebHubDeviceView ToView(WebHubDeviceRecord d) =>
        new(d.DeviceId, d.Name, d.Role, d.Revoked, d.CreatedAt, d.LastActivityAt, d.Platform);

    private void SweepPendingLocked(DateTimeOffset now)
    {
        foreach (var pair in _pending.ToArray())
            if (pair.Value.Consumed || pair.Value.ExpiresAt <= now) _pending.Remove(pair.Key);
    }

    private void PersistLocked()
    {
        try { _store.Save(_devices); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new WebHubException(503, "credential_store_failed", L.Z("凭据保存失败，操作未生效。"), true);
        }
    }

    private static string HashToken(string value) => LanControlAuth.HashToken(value);

    private static bool FixedHashEquals(string a, string b) => LanControlAuth.FixedEquals(a, b);

    private static bool FixedTextEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string GenerateCode(int length)
    {
        char[] chars = new char[length];
        byte[] bytes = RandomNumberGenerator.GetBytes(length);
        for (int i = 0; i < length; i++) chars[i] = CodeAlphabet[bytes[i] % CodeAlphabet.Length];
        return new string(chars);
    }

    private static string GenerateTokenBytes(int byteCount) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _disposed = true;
}
