# Changelog

All notable user-facing changes to AirToss are documented in this file.

## [2.0.1] - 2027-01-02

Maintenance release focused on smooth-latency reliability, selectable transition strategies, and localization.

### Windows desktop

- Added selectable latency transition strategies: **Instant disconnect switch**, **Seamless long transition** (about 1.2% buffer change per second), **Fast smooth** (10%), **Balanced** (5%), **Quality first** (2.5%), and **Resample fallback** (changes pitch).
- Instant mode reconnects cleanly on the next latency change without time-stretching; selecting it without changing the target does not reconnect.
- Added a gentle long-transition profile to the Rust engine and advertised it through engine capabilities.
- Reduced the minimum smooth latency: WSOLA analysis window is now 12 ms with a proportional output cushion, and targets below 170 ms use a 100 ms speaker base buffer (with one-time non-seamless reconfiguration when crossing from the 120 ms base).
- Smooth transitions that cannot reach a target below the measured fixed pipeline floor now report an explicit failure reason instead of falsely settling, and expose the live `smooth_min_ms` floor.
- Kept speaker base buffer at or above the tested safe floor and preserved smooth transitions for 180 ms targets.
- Completed English localization for dynamic controls, flyout menus, records, diagnostics, update checks, LAN/WebHub status, and engine failure reasons.
- Language switching now refreshes immediately after host acknowledgement, rebuilds code-generated controls, and clears old-language event text to avoid mixed Chinese/English UI.
- Optimized the audio path: WSOLA alignment search no longer allocates temporary vectors per hop, removed an unused per-chunk error calculation and compiler warning, and precompiled the engine failure-reason regular expression.

## [2.0.0] - 2027-01-01

AirToss 2.0 expands the original Windows sender into a cross-device audio and control suite. This release includes Windows v2.0.0, the new Android v2.1.0 application, the Web Hub hosted by Windows, and browser extension v1.5.0.

### Highlights

- Adjust Windows playback latency without automatically rebuilding the audio session when the current connection supports an in-session transition.
- Use the new Android app to capture and send phone audio to HomePod.
- Pair Windows and Android devices on a trusted LAN, inspect each other's state, and hand off playback with start-before-release protection.
- Control supported senders from a browser through the new, opt-in Web Hub.
- Follow latency transitions more closely in the optional browser synchronization extension.
- Migrate existing Windows settings to schema v3 with an automatic pre-migration backup.

### Windows desktop

#### Smooth and adaptive latency

- Added local elastic-buffer latency transitions using WSOLA or bounded resampling.
- Added explicit states for prefill, transition, stable playback, recovery, controlled reconfiguration, and failure.
- Added capability negotiation with the audio engine. Older engines and unsupported changes retain a compatibility path.
- Changes outside the current smooth range now use a controlled reconfiguration marked **non-seamless** rather than being presented as uninterrupted playback.
- Added a live latency page with target, local queue compensation, estimated effective latency, queue depth, transition progress, algorithm, rate, clock drift, error, and remaining-time information.
- Added approximately 60 seconds of latency and queue history plus a copyable report for the most recent adjustment.
- Separated receiver-side network protection from local latency compensation. Network-protection profile changes can still reconnect the speaker.
- Added adaptive latency policies that react to capture underruns, retransmissions, expired packets, and RTT jitter with per-policy hold, step, and cooldown behavior.
- Improved fullscreen-game latency switching with entry/exit dwell time, cooldown, and manual-override handling.
- Added configurable connection/disconnection fades and pre-buffering to reduce boundary clicks and startup underruns.

#### Mixer, routing, and output

- Unified output-route resolution across direct, virtual-cable, and disconnected states.
- Added an explicit warning when the selected computer speaker is also the endpoint being captured in direct mode.
- Added application automation routing: a matching application can switch to a chosen output when it starts producing audio and restore its previous route after sustained silence.
- Manual mixer rules take precedence over automation rules.
- Mixer rules now distinguish desired values from values observed in Windows, reducing stale-rule overwrites after external volume changes.
- Native EQ relays now use the actual streaming sample rate and include safer lifecycle management, failure rollback, and retry backoff.
- Default-output changes now include readback verification, retry, and failure rollback.
- Added output switching to the playback page and tray quick panel, including return to the previous local output.
- Volume-recovery writes are atomic and coalesced; recovery also checks whether the user changed volume after AirToss wrote it.

#### Interface and configuration

- Added real-time Simplified Chinese/English localization across the main window, tray, dialogs, records, and calibration UI.
- Added dedicated Live Latency and Hub pages.
- Added diagnostics for host communication, receiver discovery, global shortcuts, engine state, stream sample rate, virtual cable availability, default output, and recovery records.
- Removed bundled HomePod product photography and replaced it with UI-based device identification.
- Migrated settings to schema v3 with `.pre-migration.bak` backup, validation, atomic writes, and safer handling of damaged or newer-version configuration files.
- Added more detailed streaming, latency, retransmission, capture, and recovery events to the run records.

### Android v2.1.0

- Added a native Jetpack Compose and Material 3 application for Android 10+ ARM64 devices.
- Added AirPlay 2 streaming through the shared Rust engine packaged as `libairtoss_engine.so`.
- Added HomePod discovery, manual IPv4 receiver configuration, PIN pairing, volume control, streaming metrics, and log sharing.
- Added two capture paths in one APK:
  - MediaProjection with AudioPlaybackCapture and system authorization;
  - Shizuku-assisted `REMOTE_SUBMIX` capture with system-capture fallback.
- Added simple bass/vocal/treble controls and a detailed ten-band EQ with preamp, presets, and frequency-response preview for the entire HomePod stream.
- Added target-latency configuration for the next connection. Android does not support live smooth-latency transitions or Windows per-application routing.
- Added retry limits, readable error categories, capture-failure handling, and explicit streaming-state restrictions for remote commands.
- Added Android Keystore protection for supported pairing and credential storage.

### LAN peer control and playback handoff

- Added UDP discovery, manual pairing, six-digit pairing codes, revocable paired clients, and per-feature remote-control permissions.
- Added remote status, volume, latency-setting, disconnect, and handoff operations between Windows and Android.
- Added start-before-release handoff sequencing: the original sender is released only after the receiving device confirms active capture and streaming.
- Cancellation, permission denial, startup failure, timeout, or target changes leave the original sender playing.
- Ordinary connections never release another sender.
- Automatic reconnect no longer escalates to a forced takeover when a receiver is occupied.

**Security boundary:** the peer-control HTTP channel on TCP `47892` is plaintext with Bearer authentication. Use it only on a trusted home LAN and never expose it to the internet.

### Web Hub

- Added an optional browser control plane hosted by the Windows TrayHost.
- Added Loopback HTTP on `127.0.0.1:47910` and LAN HTTPS on TCP `47911`; both are disabled by default.
- Added host-approved browser pairing, one-time pairing codes, revocable device credentials, HttpOnly cookies, CSRF tokens, request limits, and audit records.
- Every paired browser is an administrator and can perform all available control actions.
- Added sender and receiver overviews, Windows per-application mixer controls, job history, conflict handling, device revocation, and audit viewing.
- Added `sender.connect`, `sender.disconnect`, `sender.set_volume`, `mixer.set_gain`, `mixer.set_muted`, and `receiver.takeover` actions.
- Added idempotent requests, optimistic revision checks, six-state jobs, per-sender serialization, conservative leases, fencing tokens, and immediate ownership release on disconnect.
- Added SSE snapshots/events with resume cursors, epochs, bounded queues, heartbeat, and explicit resynchronization.
- Added strict same-origin checks, CSP, security headers, bounded request sizes, and HTTPS-only LAN operation on Private physical networks.

The Web Hub transports no audio, exposes no latency-control action, and does not currently expose Android EQ remote control.

### Browser extension v1.5.0

- Updated video-delay synchronization to follow the estimated-effective-latency timeline with stale/unknown fallback behavior.
- Added bounded video-delay ramping and faster polling while the host is transitioning.
- Added a fixed extension public key and an exact extension-origin allowlist on the host bridge.
- Tightened extension message, hostname, and runtime-error handling.
- Changed the Bilibili WebGL hook to opt-in activation based on actual synchronization state, with generation tracking and restoration when no longer needed.
- Removed localStorage preactivation and added cleanup for the previous activation key.
- Retained bounded frame-cache memory behavior and automatic skipping of hardware-DRM video.

Reload the unpacked extension and refresh open video tabs after upgrading.

### Engine and transport reliability

- Extracted shared PCM source processing for Windows and Android, including resampling, drift control, EQ, limiting, dithering, and underrun/recovery fades.
- Improved pre-buffer trimming, queue-overflow accounting, scheduling-stall recovery, and preservation of intentional additional latency.
- Bounded and deduplicated pending retransmissions and prevented retransmission work from delaying imminent new audio packets.
- Improved PTP clock-quality fields, Delay_Req/Pdelay_Req responses, Follow_Up handling, interface selection, and stereo-member pairing.
- Separated reliable engine lifecycle/command events from coalescible progress telemetry so IPC backpressure does not block the real-time media thread.
- Improved staged connection errors, resource cleanup, sensitive-field redaction, UDP connection-reset handling, and device-volume confirmation.

### Project, packaging, and licensing

- Added Android and release workflows, version-consistency checks, Rust notice generation/checks, SBOM generation, and build-provenance assets.
- Added or expanded tests for latency, settings, localization, Web Hub, LAN protocols, routing, Android, native lifecycle, and the browser extension.
- Standardized AirToss distribution on GPL-3.0-or-later. AirToss does not provide or sublicense AirFlash commercial licenses.
- Removed bundled HomePod product images and their associated license entry.
- Added or updated contribution, security, upstream, issue, and pull-request documentation.

### Upgrade notes

- Windows v1.0.0 settings migrate automatically to schema v3 with a pre-migration backup.
- LAN peer control and both Web Hub modes remain disabled until explicitly enabled.
- Android v2.1.0 uses one package and one APK; older package-name or signing-certificate differences can require uninstallation and re-pairing.
- The current Android APK is debug-signed and intended for sideloading/testing.
- Browser extension users must load the updated extension and refresh existing video tabs.
- Web Hub LAN requires a certificate with a private key, a Private physical network, and an appropriate firewall rule.

See [the migration guide](docs/migration-2.0.md) before upgrading test installations.

### Known limitations

- Latency shown by the application is an estimate, not an acoustic measurement.
- Not every latency change can be seamless; unsupported changes use a marked controlled reconfiguration.
- Android capture remains subject to OS, application, DRM, and permission restrictions.
- Android latency applies on the next connection, and Android EQ applies to the whole stream rather than individual apps.
- LAN peer control is plaintext and intended only for trusted networks.
- Web Hub LAN certificate trust must be handled on each client; AirToss does not install a trusted root automatically.
- Real-device and cross-machine coverage is not uniform across all 2.0 components. See [verification status](docs/verification-2.0.md).

## [1.0.0] - 2026-12-26

- Initial public Windows desktop release.
