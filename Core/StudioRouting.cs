namespace AirToss.Core;

public sealed record AudioDeviceCandidate(
    string Id,
    string FriendlyName,
    string DriverName,
    string? DriverService = null,
    int FormFactor = 0);

public sealed record ClassifiedOutput(
    string Id,
    string Name,
    bool IsCable,
    bool IsAuxiliary,
    bool IsSpeaker,
    bool Is16Ch,
    string DriverName = "",
    string? DriverService = null,
    int FormFactor = 0);

public sealed record RouteContext(
    string? DefaultEndpointId,
    string? CaptureOutputId,
    string CableId,
    string SpeakerId,
    bool Connected,
    bool DirectMode);

public sealed record RouteResolution(
    string? RouteEndpointCommand,
    string EffectiveDestinationId,
    bool IsAudibleLocally,
    bool IsCapturedToHomePod,
    string? WarningOrErrorCode = null,
    bool ShouldApply = true);

public sealed record SelectedEndpoints(string Cable, string Speaker, string? Aux, bool DirectMode);

public static class StudioRouting
{
    public const string DirectCableMode = "direct";

    public static bool IsVirtualCableDriver(string? driverName) =>
        !string.IsNullOrEmpty(driverName) &&
        driverName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) &&
        driverName.Contains("Cable", StringComparison.OrdinalIgnoreCase);

    public static bool IsVirtualCableService(string? serviceName) =>
        !string.IsNullOrWhiteSpace(serviceName) &&
        (serviceName.StartsWith("VBAudio", StringComparison.OrdinalIgnoreCase) ||
         serviceName.StartsWith("VB-Audio", StringComparison.OrdinalIgnoreCase));

    public static bool IsVirtualCableHardware(string? friendlyName, string? driverDescription, string? serviceName) =>
        IsVirtualCableDriver(driverDescription) || IsVirtualCableDriver(friendlyName) || IsVirtualCableService(serviceName);

    /// <summary>Returns true if two endpoints share the same endpoint ID or the same VB-Audio virtual cable driver wave pin.</summary>
    public static bool Conflicts(ClassifiedOutput? left, ClassifiedOutput? right)
    {
        if (left is null || right is null) return false;
        if (left.Id == right.Id) return true;
        return left.IsCable &&
            right.IsCable &&
            !string.IsNullOrEmpty(left.DriverName) &&
            string.Equals(left.DriverName, right.DriverName, StringComparison.OrdinalIgnoreCase);
    }

    public static ClassifiedOutput Classify(AudioDeviceCandidate device)
    {
        bool isVirtualCable = IsVirtualCableHardware(device.FriendlyName, device.DriverName, device.DriverService);
        string driverIdentity = !string.IsNullOrWhiteSpace(device.DriverService) ? device.DriverService! : device.DriverName;
        bool isHiFi = driverIdentity.Contains("Hi-Fi Cable", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(device.DriverService, "VBAudioHFVAIO", StringComparison.OrdinalIgnoreCase) ||
            device.DriverName.Contains("Hi-Fi Cable", StringComparison.OrdinalIgnoreCase);
        bool is16Ch = isVirtualCable && !isHiFi && device.FriendlyName.Contains("16ch", StringComparison.OrdinalIgnoreCase);
        bool isAuxiliary = is16Ch || isHiFi;
        bool nameLooksSpeaker = device.FriendlyName.Contains("扬声器") ||
            device.FriendlyName.Contains("Speaker", StringComparison.OrdinalIgnoreCase);
        bool isSpeaker = !isVirtualCable && (device.FormFactor == 1 || device.FormFactor == 0 && nameLooksSpeaker);
        return new ClassifiedOutput(device.Id, device.FriendlyName, isVirtualCable, isAuxiliary, isSpeaker, is16Ch, driverIdentity, device.DriverService, device.FormFactor);
    }

    public static SelectedEndpoints SelectEndpoints(
        IReadOnlyList<ClassifiedOutput> outputs,
        string selectedCable,
        string selectedSpeaker)
    {
        string speaker = outputs.FirstOrDefault(d => d.Id == selectedSpeaker && !d.IsCable)?.Id
            ?? outputs.FirstOrDefault(d => d.IsSpeaker)?.Id
            ?? outputs.FirstOrDefault(d => !d.IsCable)?.Id
            ?? "";

        string cable;
        bool directMode;
        if (string.Equals(selectedCable, DirectCableMode, StringComparison.OrdinalIgnoreCase))
        {
            cable = "";
            directMode = true;
        }
        else
        {
            cable = outputs.FirstOrDefault(d => d.Id == selectedCable && d.IsCable && !d.IsAuxiliary)?.Id
                ?? outputs.FirstOrDefault(d => d.IsCable && !d.IsAuxiliary)?.Id
                ?? "";
            directMode = cable.Length == 0;
        }

        var cableDevice = cable.Length > 0 ? outputs.FirstOrDefault(d => d.Id == cable) : null;
        string? aux = outputs.FirstOrDefault(d => d.IsAuxiliary && !d.Is16Ch && d.Id != speaker && !Conflicts(d, cableDevice))?.Id
            ?? outputs.FirstOrDefault(d => d.IsAuxiliary && d.Id != speaker && !Conflicts(d, cableDevice))?.Id
            ?? (cableDevice is not null
                ? outputs.FirstOrDefault(d => d.IsCable && d.Id != speaker && !Conflicts(d, cableDevice))?.Id
                : null);

        return new SelectedEndpoints(cable, speaker, aux, directMode);
    }

    public static bool HasEffectiveRule(string? output, int? volume, bool eqEnabled, bool eqHasEffect) =>
        !string.Equals(output, "default", StringComparison.OrdinalIgnoreCase) ||
        (volume is int v && v != 100) ||
        (eqEnabled && eqHasEffect);

    /// <summary>
    /// Applies a mixer rule update and rolls back both persisted state and live EQ gains on failure.
    /// </summary>
    public static void ExecuteRuleUpdate(
        Action applyState,
        Action track,
        Action persist,
        Action applyLiveGains,
        Action restoreState,
        Action restoreLiveGains,
        Action finalizeRollback)
    {
        try
        {
            applyState();
            track();
            persist();
            applyLiveGains();
        }
        catch
        {
            restoreState();
            try
            {
                track();
                restoreLiveGains();
            }
            finally
            {
                finalizeRollback();
            }
            throw;
        }
    }

    public static string? ResolveEqBus(
        IReadOnlyList<ClassifiedOutput> outputs,
        SelectedEndpoints endpoints,
        string destinationId,
        bool connected,
        string? captureOutput)
    {
        var destDevice = outputs.FirstOrDefault(d => d.Id == destinationId);
        var captureDevice = !string.IsNullOrEmpty(captureOutput)
            ? outputs.FirstOrDefault(d => d.Id == captureOutput)
            : null;

        bool Usable(string? id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            var candidate = outputs.FirstOrDefault(d => d.Id == id && d.IsCable);
            if (candidate is null) return false;
            return !Conflicts(candidate, destDevice) &&
                (!connected || !Conflicts(candidate, captureDevice));
        }

        if (Usable(endpoints.Aux))
        {
            return endpoints.Aux;
        }
        if (Usable(endpoints.Cable))
        {
            return endpoints.Cable;
        }
        return outputs
            .Where(d => d.IsCable && Usable(d.Id))
            .OrderByDescending(d => d.IsAuxiliary && !d.Is16Ch)
            .ThenByDescending(d => d.IsAuxiliary)
            .Select(d => d.Id)
            .FirstOrDefault();
    }

    public static RouteResolution ResolveAppRoute(string requestedTarget, RouteContext context)
    {
        requestedTarget = string.IsNullOrWhiteSpace(requestedTarget) ? "default" : requestedTarget;
        switch (requestedTarget.ToLowerInvariant())
        {
            case "default":
                {
                    string dest = context.DefaultEndpointId ?? context.SpeakerId;
                    bool captured = context.Connected && context.CaptureOutputId is { Length: > 0 } cap && dest == cap;
                    bool local = !(context.CableId.Length > 0 && dest == context.CableId) && !(context.DirectMode && captured);
                    return new RouteResolution("", dest, local, captured, null, true);
                }
            case "speaker":
                {
                    string dest = context.SpeakerId;
                    if (context.DirectMode && dest.Length > 0 && dest == context.CaptureOutputId)
                    {
                        return new RouteResolution(null, dest, IsAudibleLocally: false, IsCapturedToHomePod: true,
                            "direct-speaker-captured", ShouldApply: false);
                    }
                    bool capturedBus = context.CableId.Length > 0 && dest == context.CableId;
                    bool captured = context.Connected && (dest == context.CaptureOutputId || capturedBus);
                    return new RouteResolution(dest, dest, !captured && !capturedBus, captured && context.DirectMode, null, true);
                }
            case "homepod":
                {
                    string dest = !context.Connected
                        ? context.SpeakerId
                        : context.DirectMode
                            ? context.CaptureOutputId ?? context.SpeakerId
                            : context.CableId.Length > 0 ? context.CableId : context.CaptureOutputId ?? context.SpeakerId;
                    return new RouteResolution(dest, dest, IsAudibleLocally: !context.Connected, context.Connected, null, true);
                }
            default:
                {
                    string dest = requestedTarget;
                    bool cableBus = context.CableId.Length > 0 && dest == context.CableId;
                    bool captured = context.Connected && (dest == context.CaptureOutputId || cableBus);
                    bool local = !cableBus && !(context.DirectMode && captured);
                    return new RouteResolution(dest, dest, local, captured, null, true);
                }
        }
    }
}
