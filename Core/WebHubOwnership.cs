namespace AirToss.Core;

public sealed class WebHubOwnershipManager(TimeSpan? leaseTtl = null, Func<DateTimeOffset>? clock = null)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, OwnershipLease> _leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _ttl = leaseTtl is { } t && t > TimeSpan.FromSeconds(1) ? t : TimeSpan.FromSeconds(90);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public static string GroupKeyOf(ReceiverView receiver) =>
        string.IsNullOrWhiteSpace(receiver.StereoGroupId) ? receiver.ReceiverKey : "stereo:" + receiver.StereoGroupId;

    public static string GroupKeyOfKey(string receiverKey, string? stereoGroupId) =>
        string.IsNullOrWhiteSpace(stereoGroupId) ? receiverKey : "stereo:" + stereoGroupId;

    public OwnershipLease? GetCurrentLease(string groupKey)
    {
        lock (_sync) return CurrentLocked(groupKey, _clock());
    }

    public OwnershipLease[] Snapshot()
    {
        var now = _clock();
        lock (_sync)
        {
            foreach (var key in _leases.Keys.ToArray()) CurrentLocked(key, now);
            return _leases.Values.ToArray();
        }
    }

    public OwnershipLease ObserveConfirmed(string groupKey, IEnumerable<string> memberKeys, string senderId)
    {
        var now = _clock();
        lock (_sync)
        {
            var current = CurrentLocked(groupKey, now);
            var members = MergeMembers(current, memberKeys);
            long token = current.FencingToken;
            string? owner = current.OwnerSenderId;
            string? leaseId = current.LeaseId;
            if (string.IsNullOrEmpty(owner))
            {
                token = NextTokenLocked(groupKey, token);
                owner = senderId;
                leaseId = Guid.NewGuid().ToString("N");
            }
            var lease = new OwnershipLease(groupKey, owner, leaseId, token, now + _ttl, "conservative-hub-lease", members);
            _leases[groupKey] = lease;
            return lease;
        }
    }

    public OwnershipLease? ClearOwnerIfMatches(string groupKey, string senderId)
    {
        var now = _clock();
        lock (_sync)
        {
            var current = CurrentLocked(groupKey, now);
            if (!string.Equals(current.OwnerSenderId, senderId, StringComparison.Ordinal)) return current;
            var cleared = current with { OwnerSenderId = null, LeaseId = null, ExpiresAt = null };
            _leases[groupKey] = cleared;
            return cleared;
        }
    }

    public OwnershipLease ClaimForConnect(string groupKey, IEnumerable<string> memberKeys, string senderId)
    {
        var now = _clock();
        lock (_sync)
        {
            var current = CurrentLocked(groupKey, now);
            if (current.OwnerSenderId is { } owner && !string.Equals(owner, senderId, StringComparison.Ordinal))
                throw new WebHubException(409, "OccupiedConflict", L.Z("该接收端或立体声组已由其他发送端占用，请刷新、重试或申请接管。"), false,
                    new { groupKey, ownerSenderId = owner, fencingToken = current.FencingToken });

            bool ownerChanged = !string.Equals(current.OwnerSenderId, senderId, StringComparison.Ordinal);
            long token = ownerChanged ? NextTokenLocked(groupKey, current.FencingToken) : current.FencingToken;
            string leaseId = ownerChanged || string.IsNullOrEmpty(current.LeaseId) ? Guid.NewGuid().ToString("N") : current.LeaseId;
            var lease = new OwnershipLease(groupKey, senderId, leaseId, token, now + _ttl, "conservative-hub-lease", MergeMembers(current, memberKeys));
            _leases[groupKey] = lease;
            return lease;
        }
    }

    public OwnershipLease BeginTakeover(string groupKey, IEnumerable<string> memberKeys, string newOwnerSenderId)
    {
        var now = _clock();
        lock (_sync)
        {
            var current = CurrentLocked(groupKey, now);
            long token = NextTokenLocked(groupKey, current.FencingToken);
            var lease = new OwnershipLease(groupKey, newOwnerSenderId, Guid.NewGuid().ToString("N"), token, now + _ttl, "explicit-force-takeover", MergeMembers(current, memberKeys));
            _leases[groupKey] = lease;
            return lease;
        }
    }

    public void RollbackFailedTakeover(OwnershipLease failedLease, string? previousOwner)
    {
        var now = _clock();
        lock (_sync)
        {
            var current = CurrentLocked(failedLease.GroupKey, now);
            if (current.LeaseId != failedLease.LeaseId) return;
            _leases[failedLease.GroupKey] = current with
            {
                OwnerSenderId = previousOwner,
                LeaseId = previousOwner is null ? null : current.LeaseId,
                ExpiresAt = previousOwner is null ? null : now + _ttl
            };
        }
    }

    public void RenewForSender(string senderId, IEnumerable<(string GroupKey, string[] MemberKeys)> groups)
    {
        var now = _clock();
        lock (_sync)
        {
            foreach (var (groupKey, members) in groups)
            {
                var current = CurrentLocked(groupKey, now);
                if (string.Equals(current.OwnerSenderId, senderId, StringComparison.Ordinal))
                {
                    _leases[groupKey] = current with { ExpiresAt = now + _ttl, MemberReceiverKeys = MergeMembers(current, members) };
                }
            }
        }
    }

    public void ValidateFencing(string groupKey, long? expectedFencingToken)
    {
        if (expectedFencingToken is null) return;
        lock (_sync)
        {
            var current = CurrentLocked(groupKey, _clock());
            if (current.FencingToken != expectedFencingToken.Value)
                throw new WebHubException(409, "stale_fencing_token", L.Z("控制租约已变更（fencingToken 不匹配），旧所有者命令已失效，请刷新后重试。"), false,
                    new { groupKey, expected = expectedFencingToken.Value, current = current.FencingToken, fencingToken = current.FencingToken });
        }
    }

    public long CurrentToken(string groupKey)
    {
        lock (_sync) return CurrentLocked(groupKey, _clock()).FencingToken;
    }

    private OwnershipLease CurrentLocked(string groupKey, DateTimeOffset now)
    {
        if (_leases.TryGetValue(groupKey, out var lease))
        {
            if (lease.OwnerSenderId is not null && lease.ExpiresAt is { } exp && exp <= now)
            {
                lease = lease with { OwnerSenderId = null, LeaseId = null, ExpiresAt = null };
                _leases[groupKey] = lease;
            }
            return lease;
        }
        return new OwnershipLease(groupKey, null, null, 0, null, "conservative-hub-lease", []);
    }

    private static long NextTokenLocked(string groupKey, long currentToken) => Math.Max(currentToken, 0) + 1;

    private static string[] MergeMembers(OwnershipLease current, IEnumerable<string> keys) =>
        current.MemberReceiverKeys.Concat(keys).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
