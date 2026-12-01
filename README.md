<p align="center"><img src="assets/logo.png" width="96" alt="Software Centre logo"></p>

<h1 align="center">Software Centre</h1>

<p align="center">
Self-service software installs and updates for Windows using <b>winget</b> and <b>Chocolatey</b>.<br>
Runs standalone on a single PC, or in <b>client/server mode</b> with agents that receive software lists by hostname or MAC address.<br>
One self-contained <code>SoftwareCentre.exe</code>, with no installer and no .NET runtime prerequisite. Fully brandable.
</p>

---

> [!IMPORTANT]
> **Client/server setup order: server first, then clients.**
> 1. On your management machine, run `SoftwareCentre.exe`, then go to **Settings → Enable server role**. The server is installed as the *SoftwareCentreServer* Windows service.
> 2. On each client, do one of the following:
>    * run `SoftwareCentre.exe` and choose **Settings → Connect this PC to a server**. This installs the *SoftwareCentreAgent* service from the app.
>    * push the agent from the server's **Detection & deploy** page. You'll be asked for admin credentials.
>    * deploy `SoftwareCentre-Agent.msi` with your own tooling (GPO, Intune, RMM).
> 3. The agent reports in to the server and waits on the server's **Clients** page for approval. Once you approve it, the PC is managed.

## Download

Get the latest release from **[Releases](https://github.com/jacksontechworks-uk/softwarecenter/releases)**:

| File | Use |
|---|---|
| `SoftwareCentre.exe` | The application. Standalone UI, server console, client UI, agent, tray and services are all in this one exe. |
| `SoftwareCentre-Agent.msi` | Agent only, for single-machine or third-party installs (`SERVERURL`, `THUMBPRINT` properties). |
| `SoftwareCentre-x.y.z-win-x64.zip` | Both of the above plus `branding.sample.json` and this README. |

Requires Windows 10 1809+, Windows 11, or Windows Server 2019+ (x64).

## Features

**Standalone**
- Search **winget** (primary) and **Chocolatey** (secondary) together. Install **for the current user** or **for all users as a system administrator** (UAC, one prompt per batch).
- If winget or Chocolatey is missing, Software Centre detects it and installs it.
- Software installed by Software Centre is tracked and **kept up to date by Software Centre**, either on demand or with daily scheduled tasks (user and/or SYSTEM). You can also adopt existing software ("Keep up to date").
- **Live audit log** of every search, install, update, elevation and role change. It's persisted for 60 days and exportable to CSV. Installer output streams in as it happens.

**Client / server**
- **Server role** runs as a Windows service with an HTTPS API and an auto-generated certificate. Agents pin its SHA-256 fingerprint, so no PKI is needed.
- **Agent** runs as a Windows service (LocalSystem) and adds a **system-tray icon** for each logged-in user.
- New agents **register and wait for approval**, then become managed clients.
- **Software lists** are assigned by **rules** matching **hostname** (wildcards), **MAC address**, **domain** or all clients, or assigned directly to a client. You can **pre-stage** clients by hostname/MAC before the agent is installed.
- Agents check in on an interval, install anything assigned that's missing, keep managed software updated and report results and inventory.
- **Reachability**: agents that stop checking in are flagged as *Unreachable* on the dashboard, in a banner and on the Clients page.
- **Self-service + Review**: users open Software Centre from the tray and request software, and requests appear on the server's **Review** page. Approve one to deploy it to that PC, to other PCs, or to a software list. A policy setting decides whether installs wait for approval (default) or go ahead immediately and are reviewed afterwards.
- **Detection & deploy**: scan subnets/ranges (ping + SMB + ARP for MAC) or query **Active Directory**, then push the agent with administrator credentials (domain or local). Credentials are used once and never stored. You can optionally auto-approve with a one-day enrolment token.
- **Branding** (name, company, accent colour, logo) is set in Settings or shipped as `branding.json` + `logo.png` next to the exe. A server pushes its branding to every managed client.

## Command line

```text
SoftwareCentre.exe                         UI (mode detected: standalone / server console / managed client)
SoftwareCentre.exe --client                UI in managed-client mode (what the tray opens)
SoftwareCentre.exe --install-agent --server https://SRV:8531 --thumbprint <SHA256> [--token <enrolment token>]
SoftwareCentre.exe --uninstall-agent
SoftwareCentre.exe --update-managed [--machine]     update everything Software Centre installed
SoftwareCentre.exe --agent-console         run the agent in a console window for troubleshooting
```

Agent MSI (silent):

```text
msiexec /i SoftwareCentre-Agent.msi SERVERURL=https://MGMT-SRV01:8531 THUMBPRINT=<SHA256> /qn
```

The server's URL and fingerprint, and ready-to-copy commands, are on the server under **Settings → This computer's role** and on the **Dashboard**.

## Network & security notes

| | |
|---|---|
| Server port | TCP **8531** (configurable). A firewall rule is added for domain/private profiles. |
| Agent → server | HTTPS. Agents only trust the pinned certificate fingerprint. Each agent gets its own token, which the server stores as a SHA-256 hash. |
| Console → server | Local HTTPS with an admin key in `%ProgramData%\SoftwareCentre\Server` (SYSTEM + Administrators only). |
| UI ↔ agent | Local named pipe, accessible to authenticated local users and denied over the network. |
| Remote deploy | Needs `ADMIN$` (File & Printer Sharing) and remote Service Control Manager access. For local accounts on workgroup PCs, UAC remote restrictions apply (use the built-in Administrator or `LocalAccountTokenFilterPolicy`). |

Data locations: `%ProgramData%\SoftwareCentre` (machine: server state, agent config, logs, managed list) and `%LocalAppData%\SoftwareCentre` (per-user settings, audit log, managed list). Services run from `%ProgramFiles%\SoftwareCentre\SoftwareCentre.exe`, which the app copies there itself.

## Branding

Copy `branding.sample.json` to `branding.json` next to `SoftwareCentre.exe`, add a square `logo.png`, and edit the values. You can also use **Settings → Branding** (saved machine-wide). On a server, branding is pushed to clients at their next check-in.

## Building

```text
dotnet publish src/SoftwareCentre/SoftwareCentre.csproj -c Release -o out/app
dotnet tool install --global wix --version 5.0.2
wix build installer/Agent.wxs -arch x64 -d Version=1.0.0 -d ExePath=out/app/SoftwareCentre.exe -d IconPath=assets/app.ico -o out/SoftwareCentre-Agent.msi
```

Every push to `main` builds on GitHub Actions (windows-latest). To publish a release, bump the `VERSION` file: when `main` contains a version that has no release yet, the workflow tags it and publishes the exe, MSI and zip. Pushing a `v*` tag also works. Dependencies are limited to the .NET 10 shared frameworks (Windows Desktop + ASP.NET Core/Kestrel) and Microsoft's `System.ServiceProcess.ServiceController` package.

```text
src/SoftwareCentre.Core   winget/Chocolatey providers, audit log, server (Kestrel), agent, detection & remote deploy
src/SoftwareCentre        WPF UI, Windows service hosts, tray icon, elevated helpers
installer/Agent.wxs       Agent MSI
```
