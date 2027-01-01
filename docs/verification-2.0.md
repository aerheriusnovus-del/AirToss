# AirToss 2.0 Verification Status

Last updated: 2027-01-01

This document separates automated coverage, recorded manual validation, and remaining verification gaps for the AirToss 2.0 release line. It summarizes repository tests, build records, and existing device-validation notes; it is not a new independent certification of every feature.

A feature appearing in this document does not mean it has been validated on every HomePod model, phone, router, browser, or Windows audio device.

## Status terminology

- **Automated coverage:** unit, integration, protocol, frontend, or native tests exercise the stated behavior.
- **Recorded manual validation:** an existing record describes a manual build, handshake, device, or end-to-end check.
- **Incomplete coverage:** the stated scenario has not been fully exercised or has not been repeated on the final component version.
- **Not acoustically certified:** software latency and signal metrics have not been converted into a verified end-to-end acoustic claim.

## Summary

| Area | Automated coverage | Recorded manual validation | Important remaining gaps |
| --- | --- | --- | --- |
| Windows latency and engine | Latency transitions, capability negotiation, fallback, idempotency, revisions, pre-buffering, progress/terminal states, reconnect ownership, game hysteresis, Rust signal/PTP/retransmit/IPC tests | Build and selected runtime checks are recorded in the repository | No acoustic measurement; router, stereo-pair, and long wireless-soak coverage remains limited |
| Windows mixer, EQ, routing, and recovery | Route resolution, rollback, EQ retry, native DSP/lifecycle, settings migration, and recovery tests | Not every hardware/output combination is recorded | Disk-full injection, third-party application combinations, and physical endpoint diversity are not exhaustive |
| Android 2.0.1 test line | Android unit/protocol tests | Pixel 8 Pro / Android 17 records cover pairing, discovery under FlClash, capture, handoff ordering, remote commands, and UI screenshots | These records do not automatically certify the merged 2.1.0 build |
| Android 2.1.0 merged APK | JUnit compilation/execution and release assembly are recorded; APK, hash, version, and package information were produced | Package-install information exists; earlier manual records provide partial coverage | A complete 2.1.0 real-device regression has not been separately archived |
| Windows ↔ Android LAN | Protocol, discovery, pairing, command, and security tests | Pixel + Windows records cover manual/reverse pairing, FlClash discovery, remote volume/latency, two-way handoff, and firewall-rule checks | Router/AP-isolation diversity, address changes, and cross-platform stereo-group edge cases remain |
| Web Hub | Domain, real TCP/HTTP/HTTPS, SSE, security, and frontend tests | PFX + DPAPI HTTPS handshake was manually checked | Full real HomePod + Android + cross-machine-browser E2E, certificate-store handshake automation, and NLM profile combinations remain incomplete |
| Browser extension | Timeline, fallback, smoothing, polling, origin, WebGL lifecycle, disabled hosts, messages, and memory-budget tests | Host-bridge behavior is covered by tests | Real Chrome/Edge high-latency/high-refresh WebGL performance and memory measurements remain |
| Release engineering | Workflow definitions include version checks, notices, native/Rust/.NET/extension tests, SBOM, hashes, and provenance generation | Individual release-run evidence must be checked for the final tag | Presence of a workflow is not proof that the final v2.0.0 commit passed every release job |

## Windows latency and audio engine

### Covered behavior

Repository .NET tests cover the principal control behavior for:

- smooth local-buffer latency transitions;
- engine capability negotiation and old-engine compatibility;
- non-seamless controlled reconfiguration when smooth adjustment is unavailable;
- request-id idempotency and payload-mismatch rejection;
- state-revision conflicts;
- prefill, progress, completion, cancellation, supersession, failure, and terminal-state handling;
- automatic reconnect without forced takeover;
- fullscreen-game entry/exit dwell, cooldown, and manual override.

Rust tests and related integration coverage exercise:

- latency-transition simulation and PCM signal continuity;
- pre-buffer and queue behavior;
- PTP request/response and Follow_Up structures;
- retransmission bounds and related transport behavior;
- IPC lifecycle reliability and coalescible telemetry;
- shared audio-source processing used by Windows and Android.

### What this does not prove

No end-to-end acoustic measurement has established that the displayed estimated effective latency equals the actual sound-output delay. The following still require physical measurement or device-specific validation:

- latency trajectory measured with a reference signal and microphone during an entire transition;
- final acoustic error after settling on different HomePod models and firmware versions;
- audible WSOLA artifacts, pitch changes during resampling fallback, clicks, and transition noise across varied content;
- long transitions under sustained Wi-Fi jitter, packet loss, clock drift, and CPU pressure;
- simultaneous stereo-pair convergence and recovery when only one member fails;
- repeated transitions across different routers and long wireless soak runs.

Until those checks are complete, use “smooth in-session transition within supported limits” rather than “perfectly seamless,” “zero latency,” or “acoustically exact.”

## Windows mixer, routing, EQ, and recovery

### Covered behavior

Automated and native coverage includes:

- direct, virtual-cable, local-output, and disconnected route resolution;
- route-update rollback and explicit partial-failure states;
- application automation precedence and restoration logic;
- observed-versus-rule volume handling;
- EQ relay failure backoff and native DSP/lifecycle behavior;
- actual-stream-rate relay configuration;
- output readback, retry, and rollback;
- atomic configuration and recovery writes;
- schema migration, damaged/newer configuration handling, and volume-recovery validation.

### Remaining gaps

- Exhaustive third-party application routing and process-tree combinations.
- All physical speaker, DAC, virtual-cable, and Windows default-output combinations.
- Forced disk-full, permission-denied, file-lock, and abrupt-power-loss injection for every persisted file.
- Long-running native relay behavior across repeated device removal, sample-rate changes, and Windows audio-service restarts.
- Real-speaker confirmation of every direct-mode warning and recovery path.

## Android

### Android 2.0.1 recorded device checks

Existing records for a Pixel 8 Pro running Android 17 describe checks of:

- manual and reverse LAN pairing;
- automatic discovery while FlClash was present;
- whole-screen MediaProjection behavior;
- Shizuku `REMOTE_SUBMIX` playback;
- handoff release ordering under Shizuku and system capture;
- cancellation, permission denial, stopped sharing, and ordinary-connection cases that must not release the original sender;
- remote volume and next-connection latency commands;
- light/dark interface screenshots.

These are useful compatibility signals, but they belong to the 2.0.1 test line rather than constituting a complete final 2.1.0 regression.

### Android 2.1.0 build and unit evidence

The merged 2.1.0 records indicate:

- a successful Gradle build;
- unit-test compilation and execution;
- an ARM64 APK written with a SHA-256 file;
- versionName `2.1.0` and versionCode `210`;
- package information recorded after installation.

The single APK combines system capture and Shizuku capability and includes later stability and security changes.

### Final 2.1.0 gaps requiring explicit regression

- Repeat the complete pairing, discovery, capture, playback, remote-command, and handoff suite on the final APK.
- Force Shizuku capture failure after authorization and verify both the fallback notice and a working system-capture path.
- Exercise the pairing rate-limit/429 lock on a real phone and verify recovery after the lock expires.
- Compare engine logs or queue state before and after reconnecting to prove that the Android target-latency setting is applied on the next connection.
- Confirm system-capture behavior across different Android versions and applications that allow or disallow playback capture.
- Repeat handoff with screen-off, background/foreground transitions, service death, network changes, and Shizuku restart.
- Verify long-run thermal, memory, battery, underrun, and recovery behavior.
- Confirm the final signing identity and upgrade path from every distributed test package.

Listening notes in existing records should not be represented as objective acoustic or audio-quality certification.

## LAN peer control and playback handoff

### Covered behavior

Protocol and platform tests cover discovery data, pairing diagnostics, paired-client storage, command fields, remote-state restrictions, credential handling, and transport rules.

Recorded Pixel + Windows checks include:

- manual and reverse pairing;
- discovery with FlClash/VPN-related routing present;
- remote volume and next-connection latency operations;
- two-way playback handoff;
- start-before-release behavior and failure/cancellation cases;
- firewall-script idempotency and rule scope.

### Remaining gaps

- Multiple router vendors, guest networks, AP isolation, multicast filtering, and mesh roaming.
- DHCP address changes, port conflicts, sleep/wake, and network reconnection.
- Simultaneous commands from more than two senders and conflicting handoff requests.
- Cross-platform stereo-group matching and single-member failure.
- On-path exposure of the plaintext Bearer control channel in a hostile LAN.

The current peer protocol is suitable only for a trusted home LAN. Private-IPv4 checks and hashed token storage do not make the network channel encrypted.

## Web Hub

### Automated coverage

`WebHubDomainTests`, `WebHubServerTests`, and `WebHubFrontendTests.mjs` cover the principal domain and transport behavior, including:

- request idempotency, concurrent duplicate submission, and payload mismatch;
- revision conflicts and latest-state responses;
- six-state jobs, cancellation, supersession, timeout, and stale callbacks;
- leases, fencing tokens, takeover, and immediate ownership release;
- Android capability mapping and unsupported operations;
- pairing approval, one-time codes, rate limits, cookies, CSRF, and device revocation;
- SSE resume, epoch checks, gaps, slow consumers, and resynchronization;
- HTTPS handshake, Secure cookies, and rejection of plaintext access to the TLS port;
- malformed requests, request limits, same-origin enforcement, and security headers;
- frontend state, capability-driven controls, and task/conflict presentation.

### Recorded manual coverage

The PFX + DPAPI configuration path received a manual HTTPS-handshake check.

### Remaining gaps

- Full end-to-end operation from a browser on a separate physical machine through a real HomePod and a real Android sender.
- Automated `SslStream` handshake coverage for the current-user certificate-store thumbprint path.
- Real Windows NLM transitions across Private, Public, domain, VPN, Wi-Fi, Ethernet, and adapter-arrival/removal combinations.
- Browser compatibility, mobile layout, accessibility, and long-lived SSE behavior across supported Chrome/Edge versions and other browsers users may try.
- Certificate renewal, SAN mismatch, revoked/expired certificates, and client CA-trust deployment.
- Multi-admin social/operational testing: every paired browser has full control, including takeover and revocation.

Do not claim that unit-level HTTPS tests alone establish secure deployment on an arbitrary LAN.

## Browser extension v1.5.0

### Automated coverage

Extension and host-bridge tests cover:

- estimated-effective-latency timeline selection and stale/unknown fallback;
- bounded video-delay smoothing and transition polling;
- exact extension-origin allowlisting;
- WebGL activation, generation changes, restoration, and third-party wrapper protection;
- disabled-host handling, message validation, and runtime errors;
- frame-cache byte budgets and quality/downsampling behavior.

### Remaining gaps

- Real Chrome and Edge measurements on Bilibili at high latency, high refresh rate, high resolution, and multiple simultaneous players.
- Actual GPU/process memory while frame caches grow and shrink.
- Behavior around browser updates, site player updates, background tabs, sleep/wake, and extension reloads.
- Confirmation that the fixed extension ID is deployed consistently in every documented installation path.

Hardware-DRM services such as Netflix and Disney+ remain outside the supported synchronization path.

## Security and privacy review boundaries

The implementation includes multiple defense-in-depth measures, but the following claims must remain precise:

- Web Hub LAN uses HTTPS; Windows/Android peer HTTP remains plaintext.
- Token hashing protects stored verifier material, not a token traveling over plaintext HTTP.
- Android Keystore and CurrentUser DPAPI protect supported local secrets within their respective user/device boundaries.
- A manually accepted self-signed certificate is not equivalent to a managed, verified CA deployment.
- Debug-signed Android artifacts are test artifacts, not proof of a production signing and update chain.
- No automated test should be described as guaranteeing protection against every malicious LAN participant, compromised browser, or compromised Windows user account.

## Recommended release evidence checklist

Update this section with links or run identifiers when the final release candidate is available.

- [ ] Windows v2.0.0 version consistency check passes on the exact release commit.
- [ ] Windows installer and portable assets have matching published SHA-256 hashes.
- [ ] Final Windows CI and release workflows pass on the tagged commit.
- [ ] Rust, .NET, native, extension, Web Hub, and Android tests pass in their intended environments.
- [ ] Android v2.1.0 final APK receives a documented real-device regression.
- [ ] Single-speaker and stereo-pair behavior is checked on real HomePod hardware.
- [ ] Smooth-latency fallback is visibly identified as non-seamless in the UI and records.
- [ ] At least one cross-machine Web Hub browser session completes pairing, control, SSE recovery, revocation, and takeover-conflict tests.
- [ ] LAN firewall rules are verified as Private-only and scoped to the intended executable, ports, and private ranges.
- [ ] Android signing identity and upgrade/reinstall consequences are documented for the distributed APK.
- [ ] Release notes distinguish automated tests, manual validation, and remaining gaps.
- [ ] Diagnostics and release assets contain no HomePod credentials, pairing codes, bearer tokens, private keys, or signing secrets.

## Reporting additional validation

When adding a result, record:

- component version and commit;
- Windows/Android OS and device model;
- HomePod model, stereo configuration, and firmware if available;
- router, AP isolation, VPN, and network-profile details;
- capture method and relevant application;
- exact steps, expected result, observed result, and reproducibility;
- whether the evidence is automated, manual, acoustic, or anecdotal;
- redacted logs with all credentials and tokens removed.

A failed or incomplete check should remain visible until it is rerun. Replacing an older failure with an unqualified “tested” statement makes the release evidence less useful, not more complete.
