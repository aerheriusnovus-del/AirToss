using NAudio.CoreAudioApi;

namespace AirToss;

internal static class AudioHardware
{
    // DEVPKEY_Device_Service and PKEY_AudioEndpoint_FormFactor, verified against live endpoint property stores.
    static readonly PropertyKey ServiceKey = new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 8);
    static readonly PropertyKey FormFactorKey = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    public static string? DriverService(MMDevice device)
    {
        try { return device.Properties[ServiceKey].Value as string; }
        catch { return null; }
    }

    public static int FormFactor(MMDevice device)
    {
        try { return Convert.ToInt32(device.Properties[FormFactorKey].Value, System.Globalization.CultureInfo.InvariantCulture); }
        catch { return 0; }
    }

    public static bool IsVirtualCable(MMDevice device) =>
        device.DataFlow == DataFlow.Render &&
        Core.StudioRouting.IsVirtualCableHardware(device.FriendlyName, device.DeviceFriendlyName, DriverService(device));
}
