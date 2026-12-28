# Teleport Network & Release QA Checklist

Use this matrix before cutting a public release to verify real-world connectivity, Windows shell behavior, and packaging quality.

## 1. Connectivity Matrix

| Scenario | Setup | Expected Path Pill | Pass Criteria |
| :--- | :--- | :--- | :--- |
| **Same LAN** | Two PCs on same Ethernet or Wi-Fi subnet | `LAN • <1–5>ms` | Auto-appears under *Nearby on LAN / Mesh*; >80 MB/s on gigabit Ethernet |
| **Tailscale / WireGuard** | Two PCs across networks on same Tailscale tailnet | `LAN • <rtt>ms` | Direct P2P over `100.64.x.x` mesh IP without touching public relay |
| **Home WAN ↔ Home WAN** | Two standard NAT routers on separate ISPs | `Direct • <rtt>ms` | Invite link pairs immediately; upgrades from relay to direct UDP via hole punching |
| **Symmetric NAT / Hotspot** | PC on corporate Wi-Fi ↔ PC on mobile hotspot (CGNAT) | `Relay • <rtt>ms` | Falls back automatically to encrypted relay; transfers complete with verified BLAKE3 |
| **Mid-Transfer Disconnect** | Pull Ethernet / toggle Wi-Fi during a >200 MB transfer | `Offline` → reconnect | `.part` file preserved inside `.teleport-tmp/`; resumes from offset on retry |

## 2. Bidirectional Drag & Windows Shell QA

- [ ] Clicking the system tray icon toggles the portal in the configured screen corner without stealing taskbar clutter.
- [ ] Portal **stays open** when clicking into File Explorer, Desktop, or a browser.
- [ ] Clicking `×` hides to tray (process remains alive, hotkey `Ctrl+Shift+T` summons it back).
- [ ] Toggling **Split View (`◫`)** expands **inward** from the screen corner (never clips off-screen).
- [ ] **Drag In**: Dropping single file, multiple files, and a nested folder from File Explorer pushes straight into the peer's Share Folder.
- [ ] **Drag Out**: Dragging a remote file from Teleport onto the Windows Desktop and into an Explorer folder streams cleanly via OLE `IStream`.
- [ ] **Live Sync**: Creating, modifying, or deleting a file inside the remote peer's Share Folder updates the portal view automatically within ~1 second.
- [ ] **Stealth Mode**: Toggling Stealth turns the tray dot amber and blocks incoming `ListDir`/`Push`/`Pull` with a clear message.
- [ ] **Permissions**: `Drop-Only` allows push while denying list/pull; `Read-Only` allows list/pull while denying push.
- [ ] **Diagnostics Export**: *Settings → Network → Export Diagnostics Bundle* creates a JSON file with **no** private keys, invite secrets, or filenames.

## 3. Release Packaging & Code Signing Checklist

- [ ] `.\scripts\dev.ps1 -Test` passes with 0 errors and 0 warnings.
- [ ] `.\scripts\publish-release.ps1 -Version "<semver>"` produces `dist\win-x64\Teleport\`, portable `.zip`, `SHA256SUMS.txt`, and Inno Setup `.exe`.
- [ ] Authenticode-sign `Teleport.App.exe`, `teleport_core.dll`, and the setup `.exe` (Azure Trusted Signing or OV/EV cert) to avoid Windows SmartScreen warnings.
- [ ] Verify clean install, `teleport://pair/...` browser/Run link launch, and clean uninstall.
