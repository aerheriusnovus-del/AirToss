namespace AirToss.Core;

public static class VolumeRecoveryPolicy
{
    public static readonly TimeSpan MinWriteInterval = TimeSpan.FromMilliseconds(500);

    public static bool ShouldRestore(float currentScalar, bool currentMuted, float lastScalar, bool lastMuted) =>
        float.IsFinite(currentScalar) && float.IsFinite(lastScalar) &&
        Math.Abs(currentScalar - lastScalar) < .005f && currentMuted == lastMuted;
}

public sealed class VolumeWriteDebouncer
{
    private readonly long _minIntervalMs;
    private long _lastWriteMs = long.MinValue;
    private bool _dirty;
    private bool _urgent;

    public VolumeWriteDebouncer(TimeSpan? minInterval = null) =>
        _minIntervalMs = (long)(minInterval ?? VolumeRecoveryPolicy.MinWriteInterval).TotalMilliseconds;

    public void MarkDirty(long nowMs, bool urgent = false)
    {
        _dirty = true;
        if (urgent) _urgent = true;
    }

    public bool ShouldFlush(long nowMs) =>
        _dirty && (_urgent || _lastWriteMs == long.MinValue || nowMs - _lastWriteMs >= _minIntervalMs);

    public void MarkFlushed(long nowMs)
    {
        _dirty = false;
        _urgent = false;
        _lastWriteMs = nowMs;
    }

    public void Reset() => (_dirty, _urgent) = (false, false);
}
