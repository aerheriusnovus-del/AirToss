# Migrating to AirToss 2.0

This guide covers upgrades from the public Windows v1.0.0 release and from AirToss Android test builds. It also describes the browser-extension update and the certificate/network changes required by the Web Hub.

## Version map

| Component | Previous version | 2.0-era version | Notes |
| --- | --- | --- | --- |
| Windows desktop | v1.0.0 or local v1.0.1 builds | **v2.0.0** | Settings migrate to schema v3 |
| Android | No public v1.0.0 counterpart; local 2.0.0/2.0.1 test builds | **v2.1.0**, versionCode 210 | One package and one APK |
| Browser extension | v1.4.0 | **v1.5.0** | Reload the unpacked extension and video tabs |
| Web Hub | Not available in public v1.0.0 | Included with Windows v2.0.0 | API remains `/api/v1`; disabled by default |
| LAN peer protocol | Not available in public v1.0.0 | Protocol v1 | Disabled by default; trusted LAN only |

Windows and Android use independent version numbers. A Windows v2.0.0 and Android v2.1.0 combination is expected.

## Before upgrading

1. Close active AirToss playback and exit the Windows tray application.
2. Record any non-default receiver, routing, mixer, and capture settings that you may need to reconstruct.
3. If you maintain a particularly important configuration, make an additional copy of the AirToss configuration directory before starting the new version.
4. Download release assets only from the project repository and verify them with `SHA256SUMS.txt`.
5. Do not copy old pairing tokens, DPAPI-protected values, Android Keystore entries, or HomePod credentials into a different user profile or device as a migration shortcut. These protections are intentionally bound to their original environment.

## Windows

### Upgrade from v1.0.0

1. Install or extract Windows **v2.0.0** over the existing installation using the intended installer/portable upgrade path.
2. Start AirToss and allow the configuration migration to complete.
3. Confirm the selected capture endpoint, output route, receiver, volume synchronization, and latency settings before resuming normal playback.
4. Review the new Hub settings. LAN peer control and Web Hub services remain off until you enable them.

The first migration from schema v1/v2 to v3 creates a `.pre-migration.bak` backup. Existing `auto_connect`, capture-mode, and latency/buffer values are migrated or clamped according to the new configuration rules.

New first-run defaults do not need to overwrite an existing migrated configuration. If you see unexpected output or mute behavior after upgrading, stop playback and review the audio and recovery settings before reconnecting.

### Newer or damaged configuration files

AirToss v2.0.0 does not silently overwrite a configuration produced by a newer schema. When prompted, choose among the provided options to open the download page, back up the incompatible file and exit, or preserve the original file and exit.

A damaged or unreadable configuration is backed up before AirToss uses defaults. Keep the backup until you have confirmed that the new installation works.

### Rollback to v1.0.0

Schema v3 is not a safe downgrade target for v1.0.0.

1. Exit AirToss v2.0.0 completely.
2. Install the old version only if you have a specific reason to roll back.
3. Restore the appropriate `.pre-migration.bak` using the documented configuration location, rather than allowing v1.0.0 to interpret the v3 file.
4. Do not run v1.0.0 and v2.0.0 against the same active configuration or audio session.

A rollback can also restore older behavior that lacked the 2.0 routing, security, and recovery fixes. Prefer reporting a reproducible 2.0 issue before permanently downgrading.

## Android

### Current package

AirToss Android **v2.1.0** has:

- package name `com.airtoss.android`;
- versionCode `210`;
- one ARM64 APK for Android 10 and later;
- both system capture and Shizuku capability in the same application.

The old descriptions of separate `com.airtoss.android.standard` and Shizuku packages apply only to earlier test builds.

### Upgrade from a local 2.0.1 test build

A direct upgrade from the 2.0.1 `com.airtoss.android` test package is possible **only when Android confirms that the signing certificate is identical** and the installed versionCode permits an update.

The repository records indicate that the 2.0.1 Shizuku package and 2.1.0 test package used the same debug signing identity. Verify your actual APK before relying on this; do not treat a certificate-prefix note in a changelog as a substitute for package-manager verification.

If Android rejects the update because of a signature or downgrade conflict, stop and decide whether you can discard the application's local pairing state before uninstalling.

### Migrate from 2.0.0 or the old standard package

Direct upgrade may not be available when:

- the old standard package used `com.airtoss.android.standard`;
- the old build used a different debug certificate;
- the installed build has a higher versionCode than the package you are trying to install.

If no compatible in-place path exists:

1. Record the receiver addresses and non-secret settings you need.
2. Expect HomePod pairings, peer pairings, device identifiers, tokens, and other application-local state to be removed by uninstallation.
3. Uninstall the incompatible old package.
4. Install `AirToss-Android-2.1.0-arm64.apk` and verify its hash.
5. Re-authorize system capture or Shizuku, then pair HomePod and LAN peers again.

Do not attempt to bypass Android signature checks with modified packages or by disabling platform security features.

### Debug and future release signatures

The current 2.1.0 APK is a debug-signed test artifact, not a store-signed production release. A future production signing key will be a different upgrade identity unless the project deliberately migrates using the same key.

For maintainers:

- choose and protect the long-term release key before presenting an APK as a production upgrade;
- keep an offline backup of the release key and never commit it to the repository;
- do not print private-key material, keystore passwords, or CI signing secrets in logs;
- announce any unavoidable signature change as a migration requiring uninstall/reinstall and re-pairing.

For users: if a future APK has a different signature, Android can require uninstalling the old app first. That removes local application data, so follow the migration notes supplied with that release.

### Capture permissions after upgrading

Recheck both capture paths after an upgrade:

- **System capture:** approve MediaProjection and recording permission again if Android revoked them. On Android 14 and later, select whole-screen sharing when mixed system playback is required; single-app sharing can result in hearing only that application.
- **Shizuku:** confirm that Shizuku is running, AirToss remains authorized, and the selected capture mode is available. If AirToss falls back to system capture, read the visible notice rather than assuming Shizuku is still active.

Neither capture mode guarantees access to DRM-protected, call-related, or application-restricted audio.

## LAN peer pairing and handoff

LAN peer control uses TCP `47892` and UDP `47893`.

1. Enable LAN interconnect only on devices that need it.
2. Ensure the router does not isolate clients and that VPN software does not capture or block local broadcast/multicast traffic.
3. Run `Ensure-LanFirewall.ps1` with administrator privileges when Windows firewall rules are required.
4. Pair with the six-digit code or use manual IPv4 pairing if discovery fails.
5. Revoke old paired clients that you no longer recognize or use.

The peer HTTP channel is plaintext with Bearer authentication. Token hashing at rest does not encrypt traffic on the network. Use this feature only on a trusted home LAN and never forward its ports to the internet.

After upgrading or reinstalling a peer, repeat a non-critical handoff test. Confirm that cancellation and permission denial leave the original sender playing before relying on handoff during normal listening.

## Browser extension v1.5.0

The extension contains behavioral and security changes and uses a fixed public key.

1. Open `chrome://extensions` or `edge://extensions`.
2. Remove or disable the previous unpacked AirToss extension so that two copies do not compete for the same pages.
3. Load the updated `BrowserExtension/` directory.
4. Confirm the extension ID is:

   `dfhohheepehnemlemlpkilmjmihdndem`

5. Reload all already-open video tabs.
6. Confirm that the extension can read the host status and that the desired site is not on its disabled-host list.

The Windows host only allows the exact configured extension origin by default. An older unpacked copy with a different ID can therefore lose access after the host is upgraded.

For a temporary development copy, `AIRTOSS_EXTRA_EXTENSION_ORIGIN` can allow one additional exact extension origin. Set it only for local development, never to a wildcard, and clear it afterward.

The old WebGL localStorage preactivation key is no longer used. If video behavior looks stale after upgrading, reload the extension and the tab before changing other settings.

## Web Hub certificates and network migration

### Loopback mode

The Loopback Web Hub listens on `127.0.0.1:47910` over HTTP and requires no LAN certificate. It is intended only for the browser running on the same Windows host. Do not proxy or expose this plaintext listener to other machines.

### LAN mode

The LAN Web Hub listens on TCP `47911` and refuses plaintext fallback. Before enabling it:

1. Set the physical Wi-Fi/Ethernet network to **Private**. Virtual VPN, TUN, WSL, and Hyper-V adapters are not valid substitutes for the physical-network check.
2. Obtain a valid, unexpired certificate with its private key. Its hostname/IP subject alternative names should match the address browsers will use.
3. Configure the certificate using one of the supported methods:
   - import it into the current user's personal certificate store and save its SHA-1 thumbprint in AirToss; or
   - use the internal `web-hub-save-cert` command with a PFX path and password. The PFX password is protected with CurrentUser DPAPI.
4. Run `Ensure-LanFirewall.ps1 -WebHubLanPort 47911` with administrator privileges if a firewall rule is needed.
5. Start the LAN Web Hub and pair the browser through the host-approval flow.

AirToss does not automatically install a trusted root certificate on client devices. Each browser must trust the issuing certificate authority or make an informed exception for the self-signed certificate. Verify the certificate fingerprint through a trusted channel before installing a CA or accepting an exception. Do not install unrelated root certificates merely to remove a warning.

If the physical network becomes Public, a domain network, undetectable, or otherwise invalid, the LAN Web Hub is designed to stop rather than fall back to HTTP.

### Certificate renewal or address changes

When replacing a certificate or changing the browser-facing hostname/IP:

- update the certificate's SANs and the AirToss certificate configuration together;
- save the new configuration and restart the LAN Web Hub from the Hub page if necessary;
- re-check browser trust on each client;
- remove obsolete certificates and CA trust entries when they are no longer needed.

Do not reuse the HomePod HAP identity or AirToss peer tokens as the Web Hub TLS identity.

### Paired-browser permissions

All successfully paired browsers are administrators. They can control senders, request a takeover, revoke devices, and view audit records. Revoke browsers that are lost, shared, no longer used, or not fully trusted.

Revocation takes effect immediately and disconnects the device's SSE stream. Revoking the current browser also expires its session cookie.

## Troubleshooting an upgrade

| Symptom | Checks |
| --- | --- |
| No receiver is discovered | AP isolation, multicast filtering, VPN/TUN routing, IPv4 reachability, manual receiver configuration |
| Windows LAN features will not start | Private physical network, administrator-created firewall rules, correct executable path and ports |
| Web Hub LAN refuses to start | Valid certificate/private key, correct thumbprint or PFX, unexpired certificate, physical Private network |
| Browser rejects the Web Hub | HTTPS rather than HTTP, certificate SAN and trust, correct port `47911`, Host/Origin same-origin requirements |
| Old extension cannot read status | Updated extension ID, exact origin allowlist, reloaded extension and video tab |
| Android will not install over the old app | Package name, versionCode, signing certificate, ARM64 and Android version |
| Android captures only one app | Whole-screen MediaProjection selection and the target app's capture policy |
| Handoff never releases the original sender | Capture/streaming confirmation, permissions, foreground/service requirements, timeout, target changes, peer logs |
| Old Windows version reads corrupted settings | Stop both versions and restore the pre-migration backup instead of reusing schema v3 |

When sharing diagnostics, redact HomePod PINs, HAP private keys, `controller_secret`, bearer tokens, pairing codes, CSRF tokens, PFX passwords, private keys, and DPAPI-protected data.
