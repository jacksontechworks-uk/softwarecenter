## Software Centre 1.0.0

The first official release. From this version, Software Centre keeps itself up to date from this repository's releases.

> **Set up the server first, then join workstations.** Run `SoftwareCentre.exe` on the management machine and choose **Management server**. On each workstation, choose **Managed client** and enter the server's address and the **8-digit join key** shown on its Dashboard. You can also push agents from **Detection & deploy**, or use the MSI with `JOINKEY`.

### New in 1.0.0
- **Join key**: workstations only activate once joined with the server's 8-digit key. The key also authenticates the server's certificate. It can be regenerated and wrong attempts are throttled. MSI property `JOINKEY`.
- **Agent mode window**: clicking the tray icon on a managed workstation shows *"This workstation is managed by SERVER"* with its identifier, policy, status and assigned software, plus *Request software…* if allowed. On the server, the tray icon opens the console.
- **Local software repository**: the server can mirror the winget packages used in your policies, or the entire winget catalogue. The size is measured and checked against free disk space first. It refreshes on a schedule, and agents can install and update from the server instead of the internet (with optional fallback).
- **Vulnerabilities** (server console): scan the network (all managed computers) or this computer. Running scans can be stopped.
- New agent settings: *Require join key* and *Allow self-service requests*.

### Also included (from the betas)
- Policies with folders, inheritance, drag & drop and Apply.
- Agent identifiers, re-install detection by MAC address, and hardware replacement by identifier.
- winget + Chocolatey, user or all-users installs, software kept up to date.
- Server and agent Windows services with a tray icon. The agent updates itself automatically, on a schedule or manually.
- Network / Active Directory detection and credentialed remote deployment.
- Live, exportable activity log; This PC panel with live disk activity; white-label branding.

### Downloads
- **SoftwareCentre.exe**: everything in one file, with no installer.
- **SoftwareCentre-Agent.msi**: `msiexec /i SoftwareCentre-Agent.msi SERVERURL=https://SERVER:8531 THUMBPRINT=<fingerprint> JOINKEY=<8 digits> /qn`
- **SoftwareCentre-1.0.0-win-x64.zip**, **SHA256SUMS.txt**

### Upgrading from the betas
- Beta 2 offers this update automatically. For beta 1, replace `SoftwareCentre.exe` manually.
- Agents joined during the betas stay joined. New computers now need the join key; you can turn this off under Agent settings.
