using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace AirToss.Core;

public static class LanControlProtocol
{
    public const int ProtocolVersion = 1;
    public const int ControlPort = 47892;
    public const int BeaconPort = 47893;
    public const string MulticastAddress = "239.255.47.89";

    public static bool IsPrivateV4(System.Net.IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] is 10 or 127 ||
            b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 ||
            b[0] == 169 && b[1] == 254);
    }

    public static string PeerAddress(string host)
    {
        if (!System.Net.IPAddress.TryParse(host, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !IsPrivateV4(ip))
            throw new ArgumentException(L.Z("请输入可信局域网内的 IPv4 地址。"));
        return ip.ToString();
    }
}

public sealed record LanPairedClient(
    string ClientId,
    string Name,
    string Platform,
    string TokenHashHex,
    DateTime PairedUtc);

public sealed record LanSavedPeer(
    string DeviceId,
    string Name,
    string Platform,
    string Host,
    int Port,
    string Token);

public sealed record LanRemoteDevice(
    string Id,
    string Name,
    bool Busy = false,
    bool IsStereo = false);

public sealed record LanRemoteState(
    string DeviceId,
    string DeviceName,
    string Platform,
    bool Active,
    string Status,
    string? CurrentReceiverId,
    string? CurrentReceiverName,
    int? Volume,
    int LatencyMs,
    LanRemoteDevice[] Devices,
    bool CanConnect = true,
    bool LiveLatency = false,
    bool CanRequestConnect = false,
    bool HandoffReleaseOnReady = false,
    bool Streaming = false,
    bool SessionActive = false,
    long PacketsSent = 0,
    int? TargetLatencyMs = null,
    int? AppliedLatencyMs = null,
    long StateRevision = 0,
    string? TransitionId = null,
    int? EstimatedEffectiveMs = null,
    int? LastStableEffectiveMs = null,
    string EstimateQuality = "unknown",
    string LatencyState = "Idle",
    string? JobId = null);

public sealed record LanPeerSnapshot(
    string DeviceId,
    string Name,
    string Platform,
    string Host,
    int Port,
    bool Paired,
    bool Online,
    bool Active,
    string Status,
    string? CurrentReceiverId,
    string? CurrentReceiverName,
    int? Volume,
    int LatencyMs,
    bool CanConnect = true,
    bool LiveLatency = false,
    bool CanRequestConnect = false);

public sealed record LanControlView(
    bool Enabled,
    string DeviceId,
    string DeviceName,
    int Port,
    string[] LocalAddresses,
    string Pin,
    int PairedClientCount,
    LanPeerSnapshot[] Peers);

public static class LanControlAuth
{
    public static string GeneratePin() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static string GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static string HashToken(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool FixedEquals(string left, string right)
    {
        if (left is null || right is null) return false;
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static LanPairedClient? VerifyToken(string? bearerToken, IEnumerable<LanPairedClient>? clients)
    {
        if (string.IsNullOrWhiteSpace(bearerToken) || clients is null) return null;
        string candidateHash = HashToken(bearerToken.Trim());
        LanPairedClient? matched = null;
        foreach (var client in clients)
        {
            if (client is null || string.IsNullOrEmpty(client.TokenHashHex)) continue;
            if (FixedEquals(candidateHash, client.TokenHashHex.ToLowerInvariant()))
            {
                matched = client;
            }
        }
        return matched;
    }
}

public sealed class PinRateLimiter
{
    readonly int maxFailures;
    readonly TimeSpan window;
    readonly TimeSpan lockout;
    readonly Func<DateTime> clock;
    readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);
    int sweepCounter;

    sealed class Entry
    {
        public int Failures;
        public DateTime WindowStart;
        public DateTime LockedUntil;
    }

    public PinRateLimiter(
        int maxFailures = 5,
        TimeSpan? window = null,
        TimeSpan? lockout = null,
        Func<DateTime>? clock = null)
    {
        this.maxFailures = Math.Max(1, maxFailures);
        this.window = window > TimeSpan.Zero ? window.Value : TimeSpan.FromMinutes(1);
        this.lockout = lockout > TimeSpan.Zero ? lockout.Value : TimeSpan.FromMinutes(1);
        this.clock = clock ?? (() => DateTime.UtcNow);
    }

    static string NormalizeKey(string? key) => (key ?? "").Trim().ToLowerInvariant();

    public bool IsLockedOut(string key)
    {
        var now = clock();
        string normalized = NormalizeKey(key);
        bool locked = false;
        if (entries.TryGetValue(normalized, out var entry))
        {
            lock (entry)
            {
                locked = entry.LockedUntil > now;
                if (!locked && (entry.LockedUntil != default || now - entry.WindowStart > window))
                {
                    RemoveEntry(normalized, entry);
                }
            }
        }
        MaybeSweep(now);
        return locked;
    }

    public void RecordFailure(string key)
    {
        var now = clock();
        string normalized = NormalizeKey(key);
        var entry = entries.GetOrAdd(normalized, _ => new Entry { WindowStart = now });
        lock (entry)
        {
            if (now - entry.WindowStart > window || (entry.LockedUntil != default && entry.LockedUntil <= now))
            {
                entry.WindowStart = now;
                entry.Failures = 0;
                entry.LockedUntil = default;
            }
            entry.Failures++;
            if (entry.Failures >= maxFailures)
            {
                entry.LockedUntil = now + lockout;
                entry.Failures = 0;
                entry.WindowStart = now;
            }
        }
        MaybeSweep(now);
    }

    public void RecordSuccess(string key) => entries.TryRemove(NormalizeKey(key), out _);

    void MaybeSweep(DateTime now)
    {
        if (entries.Count < 256 && Interlocked.Increment(ref sweepCounter) % 64 != 0) return;
        foreach (var pair in entries)
        {
            lock (pair.Value)
            {
                if (pair.Value.LockedUntil <= now && now - pair.Value.WindowStart > window)
                {
                    RemoveEntry(pair.Key, pair.Value);
                }
            }
        }
    }

    void RemoveEntry(string key, Entry entry) =>
        ((ICollection<KeyValuePair<string, Entry>>)entries).Remove(new KeyValuePair<string, Entry>(key, entry));
}

public sealed record LanLatencyOutcome(string? Error, bool Conflict, long? CurrentRevision);
