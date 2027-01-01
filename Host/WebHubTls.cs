using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using AirToss.Core;

namespace AirToss;

internal static class WebHubTls
{
    private static readonly Guid NetworkListManagerClsid = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");

    // 与 Ensure-LanFirewall.ps1 / LanPeerManager 保持一致：虚拟、隧道与 VPN 网卡不参与局域网暴露判定。
    private static readonly Regex VirtualAdapterPattern = new(
        "vEthernet|Hyper-V|WSL|VirtualBox|VMware|Loopback|TAP|Tun|Tunnel|WireGuard|Tailscale|ZeroTier|Clash|FlClash|VPN|Bluetooth|Pseudo|Wintun|OpenVPN|Npcap",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 判断承载局域网的物理网卡（Wi-Fi / 以太网）是否全部处于 Windows「专用网络（Private）」。
    /// 只评估拥有私有 IPv4 地址且处于连接状态的物理网卡；FlClash / WSL 等虚拟隧道网卡不算作局域网暴露面。
    /// 没有任何候选网卡、NLM 调用失败或任一物理局域网网卡为 Public / 域网络时都返回 false（失败关闭）。
    /// </summary>
    public static bool IsPrivateNetworkProfile()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(NetworkListManagerClsid, throwOnError: false);
            if (type is null) return false;
            var candidates = LanCandidateAdapters();
            if (candidates.Count == 0) return false;

            var manager = (INetworkListManager)Activator.CreateInstance(type)!;
            if (manager.GetNetworkConnections(out IEnumNetworkConnections? connections) != 0 || connections is null)
                return false;

            bool any = false;
            while (connections.Next(1, out IntPtr ptr, out uint fetched) == 0 && fetched == 1 && ptr != IntPtr.Zero)
            {
                var connection = (INetworkConnection)Marshal.GetObjectForIUnknown(ptr);
                Marshal.Release(ptr);
                try
                {
                    if (connection.GetAdapterId(out Guid adapterId) != 0) continue;
                    if (!candidates.ContainsKey(adapterId)) continue;
                    any = true;
                    if (connection.GetNetwork(out IntPtr networkPtr) != 0 || networkPtr == IntPtr.Zero)
                        return false;
                    var network = (INetwork)Marshal.GetObjectForIUnknown(networkPtr);
                    Marshal.Release(networkPtr);
                    try
                    {
                        // NLM_NETWORK_CATEGORY：0 = Public，1 = Private，2 = DomainAuthenticated。
                        if (network.GetCategory(out int category) != 0 || category != 1)
                            return false;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(network);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(connection);
                }
            }
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<Guid, string> LanCandidateAdapters()
    {
        var result = new Dictionary<Guid, string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp) continue;
            if (nic.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx))
                continue;
            if (VirtualAdapterPattern.IsMatch(nic.Name + " " + nic.Description)) continue;
            if (!Guid.TryParse(nic.Id, out Guid id)) continue;

            bool hasPrivateLanAddress = false;
            try
            {
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] bytes = unicast.Address.GetAddressBytes();
                    if (bytes.Length == 4 && (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) || (bytes[0] == 192 && bytes[1] == 168)))
                    {
                        hasPrivateLanAddress = true;
                        break;
                    }
                }
            }
            catch
            {
                continue;
            }
            if (hasPrivateLanAddress) result[id] = nic.Name + " " + nic.Description;
        }
        return result;
    }

    public static X509Certificate2 LoadConfiguredCertificate(string? thumbprint, string? pfxPath, string? protectedPassword)
    {
        if (!string.IsNullOrWhiteSpace(thumbprint))
        {
            string normalized = thumbprint.Replace(" ", "", StringComparison.Ordinal).Trim();
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, validOnly: false);
            foreach (var cert in found)
            {
                if (cert.HasPrivateKey && cert.NotAfter.ToUniversalTime() > DateTime.UtcNow)
                    return new X509Certificate2(cert);
            }
        }

        if (!string.IsNullOrWhiteSpace(pfxPath) && File.Exists(pfxPath))
        {
            string? password = null;
            if (!string.IsNullOrWhiteSpace(protectedPassword))
                password = UnprotectPassword(protectedPassword);
            // Windows SChannel 无法用 EphemeralKeySet 的私钥完成 TLS 服务端握手，必须使用用户密钥容器。
            var cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            if (!cert.HasPrivateKey)
            {
                cert.Dispose();
                throw new InvalidOperationException(L.Z("证书文件不包含私钥。"));
            }
            if (cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            {
                cert.Dispose();
                throw new InvalidOperationException(L.Z("HTTPS 证书已过期。"));
            }
            return cert;
        }

        throw new InvalidOperationException(L.Z("未配置可用的 HTTPS 证书（证书指纹或 PFX 路径）。"));
    }

    public static string ProtectPassword(string plainPassword) =>
        Convert.ToBase64String(ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(plainPassword), null, DataProtectionScope.CurrentUser));

    private static string UnprotectPassword(string protectedPassword) =>
        System.Text.Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedPassword), null, DataProtectionScope.CurrentUser));

    // ---- Network List Manager COM 互操作（按 netlistmgr.h 的 vtable 顺序声明）----

    [ComImport, Guid("00020400-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDispatchBase
    {
        [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
        [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
        [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
        [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags, IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, out uint puArgErr);
    }

    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager : IDispatchBase
    {
        [PreserveSig] int GetNetworks(int flags, out IntPtr ppEnumNetwork);
        [PreserveSig] int GetNetwork(Guid gdNetworkId, out IntPtr ppNetwork);
        [PreserveSig] int GetNetworkConnections(out IEnumNetworkConnections ppEnum);
    }

    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections : IDispatchBase
    {
        [PreserveSig] int get__NewEnum(out IntPtr ppEnumVar);
        [PreserveSig] int Next(uint celt, out IntPtr rgelt, out uint pceltFetched);
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection : IDispatchBase
    {
        [PreserveSig] int GetNetwork(out IntPtr ppNetwork);
        [PreserveSig] int get_IsConnectedToInternet(out short pbIsConnected);
        [PreserveSig] int get_IsConnected(out short pbIsConnected);
        [PreserveSig] int GetConnectivity(out int pConnectivity);
        [PreserveSig] int GetConnectionId(out Guid pgdConnectionId);
        [PreserveSig] int GetAdapterId(out Guid pgdAdapterId);
        [PreserveSig] int GetDomainType(out int pDomainType);
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork : IDispatchBase
    {
        [PreserveSig] int GetName(out IntPtr pName);
        [PreserveSig] int SetName(IntPtr bstrName);
        [PreserveSig] int GetDescription(out IntPtr pDescription);
        [PreserveSig] int SetDescription(IntPtr bstrDescription);
        [PreserveSig] int GetNetworkId(out Guid pgdNetworkId);
        [PreserveSig] int GetDomainType(out int pDomainType);
        [PreserveSig] int GetNetworkConnections(out IntPtr ppEnum);
        [PreserveSig] int GetTimeCreatedAndConnected(out uint pdwLowDateTimeCreated, out uint pdwHighDateTimeCreated, out uint pdwLowDateTimeConnected, out uint pdwHighDateTimeConnected);
        [PreserveSig] int get_IsConnectedToInternet(out short pbIsConnected);
        [PreserveSig] int get_IsConnected(out short pbIsConnected);
        [PreserveSig] int GetConnectivity(out int pConnectivity);
        [PreserveSig] int GetCategory(out int pCategory);
    }
}
