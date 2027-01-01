# AirToss

[English](README.md) | [简体中文](README.zh-CN.md)

AirToss is an open-source AirPlay 2 audio sender for Windows and Android, focused on flexible audio capture, mixing, HomePod playback, and trusted-LAN control.

AirToss 2.0 combines a Windows desktop sender, a lightweight Android sender, optional browser-based control, and a companion browser extension for audio/video synchronization.

## Highlights

### Windows desktop

- Stream computer audio to a HomePod, HomePod mini, or a stereo pair over AirPlay 2.
- Capture the default output or specific application process trees, with per-application routing, volume, mute, and EQ controls.
- Adjust latency during playback with local elastic-buffer transitions when the current session supports them. WSOLA and bounded resampling are available; unsupported changes use an explicitly marked, non-seamless controlled reconfiguration.
- Inspect target latency, local queue compensation, estimated effective latency, transition progress, clock drift, underruns, retransmissions, and recent adjustment reports.
- Use adaptive latency policies, network-protection profiles, game-latency hysteresis, output fades, application automation routing, and quick output switching.
- Switch between Simplified Chinese and English without restarting, and use built-in diagnostics for common audio, discovery, and configuration problems.

### Android

- Send phone audio to HomePod through the shared Rust AirPlay engine packaged with JNI.
- Choose system-authorized capture with MediaProjection and AudioPlaybackCapture, or Shizuku-assisted `REMOTE_SUBMIX` capture when supported and authorized.
- Use one APK with system-capture fallback instead of separate standard and Shizuku packages.
- Adjust the entire HomePod audio stream with simple tone controls or a detailed ten-band EQ, preamp, presets, and a frequency-response preview.
- Discover AirPlay receivers, add an IPv4 endpoint manually, control volume, inspect streaming metrics, and share diagnostic records.
- Pair with another AirToss device on the LAN and hand playback off only after the receiving device confirms that capture and streaming have started.

Android is intentionally a lightweight sender. It does not provide Windows per-application routing or live smooth-latency transitions. Its target-latency setting takes effect on the next connection.

### Web Hub

The Web Hub is an optional browser control plane hosted by the Windows application:

- View senders, receivers, playback ownership, jobs, and recent activity.
- Connect or disconnect senders, adjust volume, control the Windows per-application mixer, and explicitly request a takeover.
- Use host-approved browser pairing, revocable device credentials, CSRF protection, idempotent requests, optimistic concurrency, leases, fencing tokens, and SSE event delivery.
- Run locally over Loopback HTTP or on a trusted LAN over HTTPS. Both modes are disabled by default.
- Control audio senders without sending audio through the browser or exposing the Rust engine directly to the browser.

Every paired browser is an administrator. Pair only browsers and devices that you fully trust.

### Browser extension

The optional Chrome/Edge MV3 companion extension follows the host's estimated-effective-latency timeline, smooths video-delay changes, and increases polling frequency during transitions. Its Bilibili WebGL hook is enabled only when synchronization requires it and can be restored when disabled. Hardware-DRM video remains unsupported.

## Platform matrix

| Capability | Windows v2.0.0 | Android v2.1.0 | Web Hub |
| --- | --- | --- | --- |
| AirPlay 2 audio streaming | Yes | Yes | No; control plane only |
| One HomePod or one stereo pair | Yes | Yes | Displays and controls supported senders |
| System audio capture | WASAPI loopback | MediaProjection or Shizuku | No |
| Per-application capture and routing | Yes | No | No |
| Per-application volume and mute | Yes | No | Yes for Windows |
| EQ processing | Yes | Yes; three-band simple controls and ten-band detailed EQ for the whole stream | Android EQ remote control is not currently exposed |
| Live smooth-latency transition | Yes, within session capabilities | No | No latency action currently exposed |
| Target-latency setting | Immediate transition or controlled reconfiguration | Applied on the next connection | Not currently exposed |
| Adaptive/game latency | Yes | No | No |
| LAN peer control and playback handoff | Yes | Yes | Uses existing sender adapters and ownership rules |
| Browser-based administration | Hosts the Web Hub | Can be reachable through a paired Windows peer | Yes |
| Audio/video browser synchronization | Through the optional extension | No | No |

## Requirements

- A HomePod, HomePod mini, or a compatible stereo pair reachable from the sender over the local IPv4 network.
- A Windows desktop for the Windows sender and Web Hub host.
- Android 10 or later and an `arm64-v8a` device for the Android APK.
- A network without AP/client isolation for automatic discovery. Manual IPv4 configuration is available for supported peer and receiver connections.
- Google Chrome or Microsoft Edge if you use the optional unpacked browser extension.

Other AirPlay receivers and multi-room groups containing more than a single stereo pair are not guaranteed to work.

## Installation

### Windows

1. Download the AirToss **v2.0.0** Windows package from [GitHub Releases](https://github.com/aerheriusnovus-del/AirToss/releases).
2. Verify the downloaded file against the published `SHA256SUMS.txt` before installation.
3. Run the installer or use the provided portable package, then start AirToss.
4. Allow private-network access only when you intend to use LAN features.
5. Select a discovered HomePod or add the appropriate receiver information, complete PIN pairing if requested, choose an audio source, and connect.

The Windows package is not commercially code-signed. SmartScreen or an unknown-publisher warning can be expected; do not disable system security features globally. Verify the release hash and download only from the project repository.

Upgrading from v1.0.0 migrates the configuration to schema v3 and creates a pre-migration backup. See [Migrating to AirToss 2.0](docs/migration-2.0.md).

### Android

1. Download `AirToss-Android-2.1.0-arm64.apk` from the release assets and verify its SHA-256 hash.
2. Install it on an Android 10+ ARM64 device. Android may display an unknown-source or debug-signature warning.
3. Choose a capture method:
   - **System capture:** approve screen sharing and microphone/recording permission when requested. Capture availability depends on Android and each target application's playback-capture policy.
   - **Shizuku capture:** keep Shizuku running and authorize AirToss. If Shizuku is unavailable or capture fails, AirToss can fall back to system capture with a visible notice.
4. Select a discovered HomePod or add its IPv4 address and port manually, complete PIN pairing if needed, and start playback.

The current APK is intended for sideloading and testing and uses a debug signing identity. Package-name and signing-certificate differences can prevent direct upgrades from older test builds. Review the [Android migration notes](docs/migration-2.0.md#android) before uninstalling anything.

### Web Hub (optional)

The Web Hub is disabled by default.

- **Loopback:** serves HTTP on `127.0.0.1:47910` and is reachable only from the Windows host.
- **LAN:** serves HTTPS on TCP `47911`, requires a valid certificate with a private key, a physical network marked **Private**, and an appropriately scoped firewall rule. Plaintext fallback is not allowed.

After enabling the hub, request pairing from the browser and approve the request on the Windows host. All paired browsers have full administrative control. Do not expose the service to public networks or configure port forwarding.

### Browser extension (optional)

1. Open `chrome://extensions` or `edge://extensions`.
2. Enable developer mode and load the project's `BrowserExtension/` directory as an unpacked extension.
3. Reload already-open video tabs after installing or updating the extension.
4. Confirm that the extension ID matches the host allowlist documented in the migration guide.

The extension is not required for AirPlay audio streaming.

## LAN and security boundaries

- Keep LAN features disabled unless you need them.
- Windows/Android peer control uses TCP `47892` and UDP `47893`. Its HTTP control channel is **plaintext with Bearer authentication** and is intended only for a trusted home LAN.
- Web Hub LAN access is separate and requires HTTPS on TCP `47911`.
- Do not forward any AirToss port to the internet or enable automatic public-network access.
- Android credentials are protected with Android Keystore; Web Hub PFX passwords can be protected with CurrentUser DPAPI; server-side device tokens are stored as hashes where documented.
- Never include HomePod PINs, HAP private keys, `controller_secret`, bearer tokens, pairing codes, PFX passwords, or DPAPI-protected data in issues or diagnostic attachments.

## Known boundaries

- Estimated effective latency is a software estimate, not an acoustic measurement.
- Smooth latency is available only within the current Windows session's supported range. Endpoint, sample-rate, engine-capability, or receiver-buffer changes can require a non-seamless controlled reconfiguration.
- Changing the receiver-side network-protection buffer can briefly reconnect the speaker. Local latency compensation is not a substitute for receiver jitter protection.
- Android system capture cannot capture every application or protected stream. Shizuku does not remove DRM or application security restrictions.
- Android EQ applies to the entire HomePod stream, not individual applications.
- The Web Hub currently exposes no latency-control action and does not expose Android EQ remote control.
- Automatic discovery can fail on isolated, filtered, VPN-routed, or otherwise restricted networks.
- The browser extension cannot synchronize hardware-DRM video, and high-latency/high-refresh-rate WebGL behavior still requires real-browser validation.
- Windows packages and Android test APKs do not currently use commercial production signing identities.

See [Verification status](docs/verification-2.0.md) for the difference between automated coverage, manual checks, and incomplete real-device validation.

## Documentation

- [Simplified Chinese README](README.zh-CN.md)
- [AirToss 2.0 changelog](CHANGELOG.md)
- [Migration and upgrade guide](docs/migration-2.0.md)
- [Verification and known gaps](docs/verification-2.0.md)
- [Android and LAN Hub details](docs/android-and-hub.md)
- [Web Hub details](docs/web-hub.md)
- [Contributing](CONTRIBUTING.md)
- [Security policy](SECURITY.md)
- [Upstream relationship](docs/UPSTREAM.md)

## Building and contributing

AirToss uses a Rust audio engine, .NET Windows components, native C++ audio components, an Android/JNI application, and browser-extension tests. Platform build scripts and CI workflows are included in the repository. Read [CONTRIBUTING.md](CONTRIBUTING.md) before submitting changes, and do not commit local credentials, signing keys, device pairings, or generated secrets.

Please include the application version, commit, OS/device, capture mode, receiver model, network topology, and a redacted reproduction sequence when reporting a problem.

## License and upstream

AirToss is distributed under **GPL-3.0-or-later**. It is derived from AirFlash and uses the GPL option of the upstream dual license. AirToss does not issue, sell, or sublicense AirFlash commercial licenses; only the upstream copyright holder can do so.

See [Licenses/LICENSE](Licenses/LICENSE), the third-party notices, and [docs/UPSTREAM.md](docs/UPSTREAM.md) for details.
