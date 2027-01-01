# Security Policy

## Supported versions

Only the latest published release on the `main` branch receives security fixes. Older releases and development snapshots are not supported; please update to the newest release before reporting.

## Reporting a vulnerability

Please report security vulnerabilities privately via **GitHub Private Vulnerability Reporting**:

<https://github.com/aerheriusnovus-del/AirToss/security/advisories/new>

Do not open public issues, pull requests, or discussions for suspected vulnerabilities. Include:

- Affected version(s) and component (Rust engine, C++ native audio DLL, Windows UI/host, browser extension, installer/updater).
- Reproduction steps or a minimal proof of concept.
- Impact assessment and any suggested mitigations.

## Response expectations

- We aim to acknowledge reports within **72 hours**.
- We aim to provide an initial triage assessment within **7 days** and coordinate a fix or mitigation timeline after triage.
- Please allow time for a coordinated release before public disclosure.

## Scope examples

In scope:

- Remote or network-adjacent memory corruption / denial of service in HAP, RTSP, mDNS, or audio packet parsing.
- Local privilege or cross-user access issues in named pipes, IPC endpoints, or ACL configuration.
- Localhost browser bridge security (Origin validation, CSRF/DNS-rebinding exposure on `127.0.0.1:47891`).
- Authenticity and integrity of update downloads, checksum/signature verification, and GitHub Release asset verification.
- Insecure credential or token storage (DPAPI usage, entropy/description parameters, permissions on stored secrets).
- Supply-chain integrity of CI workflows and release artifacts.

Out of scope:

- Bugs in third-party tools you installed separately (e.g. VB-CABLE) unless AirToss misuses them.
- Issues requiring an already-compromised Windows administrator account with no additional privilege boundary crossed.
