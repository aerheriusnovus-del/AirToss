#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Adds or updates the scoped Windows Firewall inbound rules for the AirToss LAN hub and the optional HTTPS Web Hub.

.DESCRIPTION
    Creates/updates these inbound Allow rules, scoped to <scriptRoot>\dist\AirToss.exe and to
    private LAN remote addresses, without disabling Windows Firewall or touching other programs:
      - AirToss Hub TCP 47892 (pairing + /v1 HTTP control)
      - AirToss Hub UDP 47893 (LAN discovery)
      - AirToss Web Hub TCP <WebHubLanPort> (HTTPS browser control plane, default 47911).
        This rule is ALWAYS Private-only, even when -AllowPublic is passed.

    Safe to run repeatedly. -RemoveLegacy also removes the old broad 'AirToss' Query-User rules
    that were created by the first-run prompt for the previous airtoss.exe entry point. Those
    rules did not work on this machine: they were per-user 'Query User' rules for a different
    program name, were Public-only and allowed Any port / Any remote address, so inbound TCP
    47892 from the phone was still dropped.

.PARAMETER AllowPublic
    Also applies the legacy LAN hub rules (TCP 47892 / UDP 47893) to the Windows Public network
    profile. By default only the Private profile is allowed. The Web Hub LAN HTTPS port is never
    added to the Public profile.

.PARAMETER WebHubLanPort
    Local TCP port for the HTTPS browser Web Hub. Defaults to 47911 and must match
    WebHubLanPort in AirToss settings. Allowed range 1-65535, excluding 47892/47893.

.PARAMETER RemoveLegacy
    Removes rules whose DisplayName is exactly 'AirToss' and whose internal name is a
    'TCP/UDP Query User{...}' rule. The scoped 'AirToss Hub ...' / 'AirToss Web Hub ...' rules and
    all other AirToss rules (for example airtoss-engine.exe rules) are left untouched.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Ensure-LanFirewall.ps1
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Ensure-LanFirewall.ps1 -RemoveLegacy
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Ensure-LanFirewall.ps1 -WebHubLanPort 47911
#>
param(
    [switch]$RemoveLegacy,
    [switch]$AllowPublic,
    [ValidateRange(1, 65535)]
    [int]$WebHubLanPort = 47911
)

$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Administrator privileges are required. Open an elevated PowerShell window and re-run this script.'
}

$scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$exePath = Join-Path $scriptRoot 'dist\AirToss.exe'
if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
    throw "AirToss.exe not found at $exePath. Build or deploy the Windows app to dist\AirToss.exe first."
}
$exePath = (Resolve-Path -LiteralPath $exePath).ProviderPath

$remoteAddresses = @('192.168.0.0/16', '10.0.0.0/8', '172.16.0.0/12')
if ($WebHubLanPort -in @(47892, 47893)) {
    throw "WebHubLanPort $WebHubLanPort collides with the native LAN hub ports 47892/47893. Pick another TCP port."
}
$profiles = @('Private')
if ($AllowPublic) { $profiles += 'Public' }
# The Web Hub HTTPS port is strictly Private-only and never follows -AllowPublic.
$webHubProfiles = @('Private')
$rules = @(
    [pscustomobject]@{
        Name = 'AirToss Hub TCP 47892'
        Protocol = 'TCP'
        Port = '47892'
        Profiles = $profiles
        Description = 'AirToss LAN hub pairing and control from local IPv4 subnets'
    },
    [pscustomobject]@{
        Name = 'AirToss Hub UDP 47893'
        Protocol = 'UDP'
        Port = '47893'
        Profiles = $profiles
        Description = 'AirToss LAN hub discovery from local IPv4 subnets'
    },
    [pscustomobject]@{
        Name = 'AirToss Web Hub TCP {0}' -f $WebHubLanPort
        Protocol = 'TCP'
        Port = [string]$WebHubLanPort
        Profiles = $webHubProfiles
        Description = 'AirToss HTTPS Web Hub for browsers on the local private network (never Public)'
    }
)

function Get-HubRule {
    param([string]$DisplayName)
    return @(Get-NetFirewallRule -DisplayName $DisplayName -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq $DisplayName })
}

function Test-ProfileMatches {
    param($Rule, [string[]]$ExpectedProfiles)
    $actual = @(([string]$Rule.Profile) -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Sort-Object -Unique)
    $expected = @($ExpectedProfiles | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Sort-Object -Unique)
    if ($actual.Count -ne $expected.Count) { return $false }
    for ($i = 0; $i -lt $expected.Count; $i++) {
        if ($actual[$i] -ne $expected[$i]) { return $false }
    }
    return $true
}

function Remove-LegacyRules {
    $legacy = @(Get-NetFirewallRule -DisplayName 'AirToss' -ErrorAction SilentlyContinue | Where-Object {
        $_.DisplayName -eq 'AirToss' -and $_.Name -match 'Query User'
    })
    if ($legacy.Count -eq 0) {
        Write-Output "Legacy 'AirToss' Query-User rules: none found."
        return
    }
    foreach ($rule in $legacy) {
        $app = $rule | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue
        $port = $rule | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue
        Write-Output ("Removing legacy rule: {0} (program={1}, protocol={2}, localport={3})" -f `
            $rule.DisplayName, $app.Program, $port.Protocol, ($port.LocalPort -join ','))
        Remove-NetFirewallRule -Name $rule.Name
    }
}

function Set-HubRule {
    param($Rule)
    $existing = @(Get-HubRule -DisplayName $Rule.Name)
    if ($existing.Count -gt 1) {
        foreach ($duplicate in ($existing | Select-Object -Skip 1)) {
            Remove-NetFirewallRule -Name $duplicate.Name
        }
        $existing = @($existing[0])
    }
    if ($existing.Count -eq 0) {
        New-NetFirewallRule -DisplayName $Rule.Name -Description $Rule.Description `
            -Direction Inbound -Action Allow -Enabled True -Profile $Rule.Profiles `
            -Protocol $Rule.Protocol -LocalPort $Rule.Port `
            -RemoteAddress $remoteAddresses -Program $exePath | Out-Null
        Write-Output ("Created rule: {0}" -f $Rule.Name)
        return
    }
    $name = $existing[0].Name
    Set-NetFirewallRule -Name $name -Description $Rule.Description `
        -Direction Inbound -Action Allow -Enabled True -Profile $Rule.Profiles `
        -Program $exePath -Protocol $Rule.Protocol -LocalPort $Rule.Port `
        -RemoteAddress $remoteAddresses
    Write-Output ("Updated rule: {0}" -f $Rule.Name)
}

function Get-LanIPv4 {
    # Wi-Fi/Ethernet IPv4 candidates only: skip loopback, APIPA, the 198.18.0.0/15 VPN range and
    # virtual/VPN adapters (vEthernet/Hyper-V/WSL/TAP/TUN/WireGuard/Tailscale/Clash/Bluetooth).
    $excludedAdapterPattern = 'vEthernet|Hyper-V|WSL|VirtualBox|VMware|Loopback|TAP|Tun|WireGuard|Tailscale|ZeroTier|Clash|FlClash|VPN|Bluetooth|Pseudo'
    $result = @()
    $addresses = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue)
    foreach ($addr in $addresses) {
        $ip = [string]$addr.IPAddress
        if ($ip -match '^(127\.|0\.|169\.254\.|198\.1[89]\.|224\.|239\.|255\.)') { continue }
        if ($ip -notmatch '^(192\.168\.|10\.|172\.(1[6-9]|2[0-9]|3[01])\.)') { continue }
        if ($addr.AddressState -and $addr.AddressState -ne 'Preferred') { continue }
        $adapter = Get-NetAdapter -InterfaceIndex $addr.InterfaceIndex -ErrorAction SilentlyContinue
        if ($null -eq $adapter -or $adapter.Status -ne 'Up') { continue }
        $label = "$($adapter.Name) $($adapter.InterfaceDescription)"
        if ($label -match $excludedAdapterPattern) { continue }
        if (-not ($result | Where-Object { $_.IP -eq $ip })) {
            $result += [pscustomobject]@{ IP = $ip; Adapter = $adapter.Name }
        }
    }
    return $result
}

Write-Output "AirToss executable: $exePath"
Write-Output "Scoped remote addresses: $($remoteAddresses -join ', ')"
Write-Output "Legacy LAN hub profiles: $($profiles -join ', ')"
Write-Output "Web Hub HTTPS rule: TCP $WebHubLanPort, profiles: $($webHubProfiles -join ', ') (never Public)"
Write-Output ''

if ($RemoveLegacy) {
    Remove-LegacyRules
    Write-Output ''
}

foreach ($rule in $rules) {
    Set-HubRule -Rule $rule
}

Write-Output ''
Write-Output '=== Resulting AirToss hub firewall rules ==='
$table = @()
foreach ($rule in $rules) {
    foreach ($found in @(Get-HubRule -DisplayName $rule.Name)) {
        $app = $found | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue
        $port = $found | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue
        $addr = $found | Get-NetFirewallAddressFilter -ErrorAction SilentlyContinue
        $table += [pscustomobject]@{
            DisplayName = $found.DisplayName
            Enabled = [string]$found.Enabled
            Direction = [string]$found.Direction
            Action = [string]$found.Action
            Profile = [string]$found.Profile
            Program = $app.Program
            Protocol = $port.Protocol
            LocalPort = ($port.LocalPort -join ',')
            RemoteAddress = ($addr.RemoteAddress -join ',')
        }
    }
}
$table | Format-Table -AutoSize | Out-String -Width 300 | Write-Output

foreach ($rule in $rules) {
    $found = @(Get-HubRule -DisplayName $rule.Name)
    if ($found.Count -ne 1) {
        throw "Expected exactly one firewall rule named '$($rule.Name)', found $($found.Count)."
    }
    $app = $found[0] | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue
    if ($app.Program -ne $exePath) {
        throw "Rule '$($rule.Name)' is scoped to '$($app.Program)' instead of '$exePath'."
    }
    if ([string]$found[0].Enabled -ne 'True' -or [string]$found[0].Direction -ne 'Inbound' -or [string]$found[0].Action -ne 'Allow') {
        throw "Rule '$($rule.Name)' is not an enabled inbound Allow rule."
    }
    if (-not (Test-ProfileMatches -Rule $found[0] -ExpectedProfiles $rule.Profiles)) {
        throw "Rule '$($rule.Name)' has unexpected profile '$($found[0].Profile)' (expected '$($rule.Profiles -join ',')')."
    }
}
Write-Output 'Rule check: OK (one enabled inbound Allow rule per port, scoped to this executable; Web Hub port is Private-only).'
Write-Output 'Windows Firewall was not disabled and no other program rules were changed.'
Write-Output ''
Write-Output ("Web Hub LAN HTTPS (TCP {0}) is opt-in in AirToss: configure a trusted certificate in the app's hub settings and turn LAN on while the network profile is Private. No plaintext fallback exists." -f $WebHubLanPort)
Write-Output ''

$lanIps = @(Get-LanIPv4)
Write-Output '=== Phone test (phone and PC on the same Wi-Fi) ==='
if ($lanIps.Count -eq 0) {
    Write-Output 'No Wi-Fi/Ethernet LAN IPv4 address was detected automatically.'
    Write-Output 'Run ipconfig, pick the adapter on the same subnet as the phone, and open:'
    Write-Output '  http://<LAN IP>:47892/ping'
} else {
    foreach ($entry in $lanIps) {
        Write-Output ("Phone test URL ({0}): http://{1}:47892/ping" -f $entry.Adapter, $entry.IP)
        Write-Output ("  Windows check: curl.exe http://{0}:47892/ping" -f $entry.IP)
    }
    Write-Output 'Open the test URL in the phone browser while connected to the same Wi-Fi.'
    Write-Output 'A healthy hub replies with JSON containing "app":"AirToss" and "protocol":1.'
}

$listeners = @(Get-NetTCPConnection -LocalPort 47892 -State Listen -ErrorAction SilentlyContinue)
if ($listeners.Count -gt 0) {
    $pids = @($listeners | Select-Object -ExpandProperty OwningProcess -Unique) -join ','
    Write-Output "Hub TCP 47892 listener: listening (PID $pids)."
} else {
    Write-Output 'Hub TCP 47892 listener: not listening. Start AirToss and enable the LAN hub before testing.'
}
