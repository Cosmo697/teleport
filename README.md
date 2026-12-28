# Teleport

**Teleport** is a native Windows system-tray file portal that gives you a persistent, translucent corner window looking directly into another user's Share Folder—enabling instant bidirectional drag-and-drop file transfers across LAN, WAN, Tailscale, VPNs, and CGNAT with zero webview overhead.

## Highlights

* **Zero-Webview Native Architecture**: **C# (.NET 8 + Avalonia UI)** frontend + **Rust (`iroh 1.7`)** QUIC P2P engine (`teleport_core.dll`).
* **Works Everywhere Networking**: mDNS LAN/subnet discovery, UDP hole punching over QUIC, and automatic end-to-end encrypted relay fallback (supports custom self-hosted relays).
* **Translucent Matte Graphite & Gold Portal UI**: Acrylic backdrop with rounded corners, 32px slim custom title bar, thumbnail tile grid, floating no-click hover previews (with animated GIF/WebP playback & media metadata), luminous drag-hover drop overlay, and expandable dual-pane **Split View** (Your Share ↔ Peer Share).
* **Persistent Tray Behavior**: Stays open across focus changes; clicking `×` hides cleanly back to the system tray. Summon anytime with `Ctrl+Shift+T` (configurable), plus native Windows toast notifications and wake-from-sleep auto-reconnect.
* **True Bidirectional Drag-and-Drop**:
  * **Drag In**: Drop files or folders directly into the portal to stream into the peer's Share Folder with BLAKE3 integrity verification, optional on-the-fly deflate compression, parallel batching, and `.part` resume.
  * **Drag Out**: Native Win32 COM OLE virtual-file drag (`CFSTR_FILEDESCRIPTORW` + lazy `CFSTR_FILECONTENTS` `IStream`) streams remote files **and entire folders** straight to Desktop/Explorer on drop without pre-downloading.
* **Server-Side Remote Thumbnails**: Remote peers generate compact JPEG thumbnails (via Windows Shell `IShellItemImageFactory` + `image` fallback), unlocking fast previews for videos, PDFs, Office docs, and 4K photos over WAN/relay.
* **Power Workflows**: Direct Text/Link **Beam** (`⚡` bar & `Ctrl+V`), inline New Folder (`+`) + local/remote search & sort (`Newest` / `Name` / `Size`), interactive incoming transfer confirmation, transfer Retry, Windows Explorer **"Send with Teleport"** context menu, and in-app GitHub Releases auto-updater (`Cosmo697/teleport`).
* **Security by Default**: DPAPI-encrypted Ed25519 identity keys, strict Windows path jailing (blocks `..`, UNC, drive prefixes, NTFS ADS, reserved device names, symlink escapes), per-peer ACLs (`FullPortal`, `DropOnly`, `ReadOnly`, `Blocked`), quota/max-size/blocked-extension guardrails, Stealth Mode, and redacted diagnostics export.
* **Hybrid Zero-Account Identity**: Pair via LAN/mesh discovery, `teleport://pair/...` invite links, Gold-on-Graphite **QR codes**, or an optional self-hosted `@handle` directory ([scripts/directory-server.py](scripts/directory-server.py)).

## Repository Layout

```text
core/                 Rust Cargo workspace (teleport-protocol, teleport-core, teleport-ffi, teleport-cli)
desktop/              .NET 8 solution (Teleport.CoreBridge, Teleport.Native, Teleport.App, Teleport.Tests)
installer/            Inno Setup 6 per-user installer script (Teleport.iss)
scripts/              dev.ps1 and publish-release.ps1
docs/                 Self-hosted relay guide and network QA checklist
.github/workflows/    CI & tagged Windows release workflow
```

## Quick Start

### Prerequisites
* Windows 10/11 (`x64`)
* Rust toolchain (`rustc` + `cargo`, MSVC target)
* .NET 8 SDK

### Build & Run All Tests (Rust + .NET FFI + COM `IStream`)
```powershell
.\scripts\dev.ps1 -Test
```

### Launch Teleport
```powershell
.\scripts\dev.ps1 -Run
```

### Test Two Desktop Instances Side-by-Side on One PC
```powershell
$exe = ".\desktop\Teleport.App\bin\x64\Debug\net8.0-windows\Teleport.App.exe"
Start-Process $exe -ArgumentList "--data-dir", "$env:TEMP\tpA\data", "--share-dir", "$env:TEMP\tpA\share", "--name", "Alice", "--local-only", "--no-dpapi"
Start-Process $exe -ArgumentList "--data-dir", "$env:TEMP\tpB\data", "--share-dir", "$env:TEMP\tpB\share", "--name", "Bob", "--local-only", "--no-dpapi"
```

### Headless CLI Peer (`teleport-cli`)
```powershell
.\core\target\debug\teleport-cli.exe --data-dir .tp-cli --share-dir .tp-share --name "Server" run
```

### Publish Release Bundle (`win-x64` Self-Contained)
```powershell
.\scripts\publish-release.ps1 -Version "0.4.0"
```
Optional Authenticode signing:
```powershell
.\scripts\publish-release.ps1 -Version "0.4.0" -CertThumbprint "<SHA1_THUMBPRINT>"
```
Outputs `dist\win-x64\Teleport\`, `dist\Teleport-0.4.0-win-x64-portable.zip`, `dist\SHA256SUMS.txt`, and (when Inno Setup 6 is installed) `dist\Teleport-0.4.0-win-x64-setup.exe`.

## Documentation
* [Self-Hosted Relay Guide](docs/self-hosted-relay.md)
* [Network & Release QA Checklist](docs/network-qa-checklist.md)
