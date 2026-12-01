## Software Centre — first release of the rebuild

A full rebuild of Software Centre as a single, self-contained Windows executable, with a standalone mode and a new client/server management mode.

> **Set up the server first.** Run `SoftwareCentre.exe` on your management machine and choose **Settings → Enable server role**. Then connect clients from the app (**Settings → Connect this PC to a server**), push agents from **Detection & deploy**, or use the agent MSI.

### Downloads
- **SoftwareCentre.exe**: everything in one file (UI, server, agent, tray). No installer needed.
- **SoftwareCentre-Agent.msi**: the agent only, for single-machine or third-party deployment:
  `msiexec /i SoftwareCentre-Agent.msi SERVERURL=https://SERVER:8531 THUMBPRINT=<fingerprint> /qn`
- **SoftwareCentre-x.y.z-win-x64.zip**: both files, plus a sample branding file and the README.
- **SHA256SUMS.txt**: checksums.

### Highlights
- winget (primary) + Chocolatey (secondary). Missing package managers are detected and installed.
- Install for the current user or machine-wide as administrator. Software Centre keeps what it installs up to date.
- Live audit log (persisted, CSV export).
- Management server as a Windows service with HTTPS and a pinned certificate.
- Agent as a Windows service with a tray icon. Agents register and wait for approval. Unreachable agents are flagged.
- Software lists assigned by hostname / MAC / domain rules, directly to a client, or pre-staged.
- Self-service requests from clients go to a **Review** queue, then deploy to the chosen systems.
- Network / Active Directory detection, with credentialed remote agent deployment.
- White-label branding (name, colours, logo) that the server pushes to its clients.

### Known limitations in this release
- Server deployments install software machine-wide (as SYSTEM). Per-user assignments are not yet supported.
- winget truncates very long package Ids in its text output. Software Centre resolves these through `winget export` where possible.
