<p align="center"><img src="assets/logo.png" width="96" alt="Software Centre logo"></p>

<h1 align="center">Software Centre</h1>

<p align="center">
Self-service software installs and updates for Windows using <b>winget</b> and <b>Chocolatey</b>.<br>
Runs standalone on a single PC, or in <b>client/server mode</b> with agents that receive software lists by hostname or MAC address.<br>
One self-contained <code>SoftwareCentre.exe</code>, with no installer and no .NET runtime prerequisite. Fully brandable.
</p>

---

> [!IMPORTANT]
> **Client/server is the default. Set up the server first, then the clients.**
> 1. On your management machine, run `SoftwareCentre.exe`. The first-run screen asks how the computer will be used. Choose **Management server**: the server is installed as the *SoftwareCentreServer* Windows service. Optionally, the agent is installed on the same machine so the server manages itself too.
> 2. Join each workstation using the server's network address and its **8-digit join key** (shown on the server's Dashboard). Do one of the following:
>    * run `SoftwareCentre.exe` and choose **Managed client** (agent-only mode)
>    * push the agent from the server's **Detection & deploy** page (no key needed)
>    * deploy `SoftwareCentre-Agent.msi` with `SERVERURL`, `THUMBPRINT` and `JOINKEY`
>
>    An agent won't activate until it has joined with the correct key. Once joined, it runs as a Windows service with an icon by the clock. Clicking the icon on a workstation shows *"This workstation is managed by SERVER"*.
> 3. Joined computers appear on the server under **Computers** and in **Policies → Unassigned**. Drag them into a policy or folder.
>
> **Standalone** (a single PC with no server) must be chosen explicitly on the first-run screen.

## Download

Get the latest release from **[Releases](https://github.com/jacksontechworks-uk/softwarecentre/releases)**:

| File | Use |
|---|---|
| `SoftwareCentre.exe` | The application. UI, server, agent, tray and services are all in this one exe. |
| `SoftwareCentre-Agent.msi` | Agent only, for single-machine or third-party installs (`SERVERURL`, `THUMBPRINT`, `JOINKEY`, optional `REPLACEID`). |
| `SoftwareCentre-x.y.z-win-x64.zip` | Both of the above plus this README. |

Requires Windows 10 1809+, Windows 11, or Windows Server 2019+ (x64).

## Features

**Policies (server)**
- A tree of **policies** and **folders**, with drag and drop. Policies are **Windows** or **Linux**.
- **Linux computers** managed over SSH (apt, dnf, zypper), with FreeIPA sign-in and import, staged tasks with their output in the Tasks bar, package-name search, and an optional apt package cache. See [Linux computers](#linux-computers).
- **Troubleshooting**: failures explained with a cause and a fix, automatic repairs on 1.0.9.1 agents, **Recheck now** on policies and folders, and per-computer agent run modes. See [Troubleshooting, Recheck and agent run modes](#troubleshooting-recheck-and-agent-run-modes).
- **Compliance Policies**: reusable deadlines, deployment rings, maintenance windows and failure protection, assigned to Operating Policies. They come with a simulation, Audit Only and Automatic Enforcement modes, exceptions, history and an **Emergency Stop**. See [Compliance Policies](#compliance-policies).
- **Notifications** in the app, by email (SMTP) and ntfy. See [Notifications](#notifications). See [How policies and folders work](#how-policies-and-folders-work).
- Approved self-service requests can be added to a policy, or to individual computers.
- **Policy files & backup**: every policy (with its folders, software and member computers) is saved as a file in `%ProgramData%\SoftwareCentre\Policies`. **Export / Import** in the Policies window saves or restores everything, optionally with the **server identity** (certificate and join key). After reinstalling the server, existing agents then reconnect by themselves, keeping their identifiers and policies. If the server starts with no policies but finds policy files, it restores them automatically.
- **Verification**: after an import (or on demand with *Verify agents*), each agent reports the policy and software it has, and the server shows ✓ or a mismatch per computer.
- **The server itself** is detected and shown as *This computer* under Computers. It's never placed in a policy, and the agent on the server is optional.
- **Inventory → Managed**: ticking *Managed* on an installed app in a computer's inventory makes its agent raise a request. On approval under Review, a computer without a policy must be placed in one (or a new one is created there), and the app is added to that policy.

**Local software repository (server)**
- The server can host winget packages locally, either the software used in your policies (recommended) or the **entire winget catalogue** (the latest version of every package).
- Before downloading the full catalogue, the server **measures its size** and **checks the free disk space** on the repository drive, always keeping a reserve. The download only goes ahead if it fits.
- The repository re-checks winget for new versions on a schedule (every 24 h by default). It can be stopped at any time and resumes where it left off.
- **Agents can use the server as their repository**: they install and update winget software from the server instead of the internet, with optional internet fallback. Installers are hash-verified by winget. The agent trusts the server's pinned certificate so winget can download from it.

**Agents & identifiers**
- The agent and server run as Windows services (LocalSystem). The services themselves start the **tray icon** by the clock in every signed-in user's session (no sign-out needed), and on Windows 11 the icon is promoted out of the overflow area. On a workstation, clicking it opens a limited window: *This workstation is managed by SERVER*, with the identifier, policy, status, assigned software and (if allowed) *Request software…*. On the server, it opens the console.
- Computers join with the server's **8-digit join key**. The key also proves the server's identity, so its certificate is pinned without comparing fingerprints. Keys can be regenerated, and repeated wrong attempts are throttled.
- Every agent gets its own **identifier** (e.g. `SC-7F3K-92QD`), shown on the server, in the client app and in the tray.
- Agents report their **hostname and MAC addresses**. When Windows is **re-installed**, the agent is recognised by MAC, keeps its identifier and approval, and its policy's software is installed again automatically.
- **Replacement hardware**: if the old MAC is no longer on the network, enter the old computer's identifier, either when connecting the new PC (or with the MSI's `REPLACEID`) or on the server via **Computers → Actions → This computer replaces an old one**. The new PC takes over the old one's policy and software.
- **Computers → Add computer → Add Windows computer…** installs the agent remotely by name or IP address, shows the command to install it yourself, or pre-stages the computer. You choose an existing Windows policy, a folder or a new Windows policy. The administrator account comes from the policy's **agent install account**, which is set on the Windows policy and stored encrypted, or is entered for that computer.
- **Pre-stage** computers by hostname/MAC before their agent is installed.
- Agents that stop checking in are flagged as *Unreachable*.

**Software**
- Search **winget** (primary) and **Chocolatey** (secondary). Install **for the current user** or **for all users as administrator**. Missing package managers are installed automatically.
- Software installed by Software Centre is **kept up to date by Software Centre**: by the agent on managed PCs, or by scheduled tasks in standalone mode.
- **Self-service + Review**: users request software from the tray app, and the server reviews it before it's deployed (or a policy setting lets it install immediately and be reviewed afterwards).

**Vulnerabilities (CVE detection)**
- Installed software versions are matched against the **NIST National Vulnerability Database**. From the server console, scan the **network** (every managed computer's inventory, also run daily) or **this computer**. A running scan can be **stopped**.
- Results show CVSS severity, CVE details, and whether a CVE is **actively exploited** (CISA KEV catalogue). You can queue updates for the affected computers in one click.
- Matching is best-effort: common software uses a curated product map, and anything else is derived from the winget Id (flagged as such). An optional free NVD API key speeds up scanning.

**Interface**
- A **This PC** panel shows the OS, hostname, IP, MAC, agent status/identifier, a live **disk activity** graph and system-drive usage.
- A **live audit log** records every action. It's persisted for 60 days, includes the server, agent and update logs, and is exportable to CSV.
- **Branding**: the product name, company name (shown under the product name, top left), accent colour and logo all apply immediately. The server pushes them to every managed computer.

**Updates**
- **Application**: on start, Software Centre checks this repository's GitHub releases. When an update is available it downloads it, verifies its SHA-256, stops the Software Centre services, replaces the program, restarts the services and relaunches.
- **Agents** update to the server's version **automatically**, **on a schedule** (a chosen hour) or **manually** (Computers → Actions → Update agent now), set under **Agent settings**.

## How policies and folders work

The **Policies** page (also expandable in the sidebar) is a tree with two building blocks:

| | Item | What it does |
|---|---|---|
| 🛡 | **Policy** | Holds software. Every computer that receives the policy gets that software installed and kept up to date. Software is only ever added, removed or pinned in a policy. |
| 📁 | **Folder** | Organises. A folder has no software of its own. Click it to see the policies inside it. |

**Example layout**

```
Art Department                 ← top-level folder (organisation only)
└─ Art Room 1                  ← policy: Adobe CC, GIMP, Krita
   ├─ Student Computers        ← sub-folder, inherits Art Room 1
   └─ Teacher Computer         ← sub-folder, inherits Art Room 1
      └─ Teacher Extras        ← policy inside the sub-folder: Zoom, OBS
Office                         ← top-level policy: Microsoft 365, 7-Zip
```

**Rules**

- **Top level**: create either a **policy** or a **folder** (*New policy* / *New folder*).
- **New folders start empty**: no policy and no software. Add policies inside them, or drag existing ones in.
- **Sub-folders** (inside a policy or folder) inherit the software of the policy above them by default. A sub-folder that inherits shows a different folder icon. Turn inheritance off, or add a policy inside the sub-folder, to give it its own software.
- **Top-level folders** can optionally inherit one top-level policy (for example a *Baseline* policy). Most folders don't need this. Their software comes from the policies inside them.
- **Policies inside other policies or sub-folders** can also inherit the policy above them, so *Teacher Extras* computers get Art Room 1's software plus Zoom and OBS.
- **Drag and drop**: drag computers, policies and folders anywhere. A policy stays a policy and a folder stays a folder wherever you drop it. Drop on empty space to move something to the top level.
- **Right-click** a folder or policy for *New policy here*, *New sub-folder here*, *Rename*, *Move to top level* and *Delete*. Deleting moves its computers to *Unassigned*. Installed software is never removed.
- **Apply changes**: edits are staged until you click *Apply changes*. A green confirmation appears next to the button, and agents pick up their new software at their next check-in.
- **Unique names and IDs**: every policy and folder gets its own identifier (e.g. `POL-7K3M9Q`, `FLD-2H8D4X`). Policy names must be unique, and folders in the same place can't share a name.
- **The sidebar** mirrors the tree, including changes you haven't applied yet. Click any folder or policy there to open it.

### Updates and patching

Policies handle installs **and** updates for their software. Open a policy to see its **Software**, its **Updates** and its **Update settings**.

**Finding updates**
- Agents report the versions they have and the updates available.
- The server can also **scan on a schedule** (Settings → *Update cache and scanning*), checking the latest version of every app in your policies (winget and Chocolatey). New versions are written to the activity log and shown on the Dashboard and the Policies page.

**Approving updates** (*Updates for software in this policy*)
- **Approve and deploy** installs the selected updates on the policy's computers now. **Deploy all** does every approved one.
- **Exclude version** means that version is never installed (e.g. a known-bad release); later versions are offered as usual. **Allow excluded** clears the list.
- **Auto-approve** (per app) installs that app's updates automatically even in a *Manual* policy.
- **Hold** (per app) means the app isn't updated at all.
- **Roll back…** puts an app back to an earlier version on every computer in the policy and pins it there, using the update cache when it has that version.
- **Disable** a policy (tick box in the policy, or right-click) to stop it deploying anything (handy for pre-stage, dev and test policies). Nothing is uninstalled, and you can enable it again later.

**Update settings** (per policy)
- *Automatic* updates install **as soon as found**, during a **maintenance window** (days + hours, can run past midnight), or **on set days at a set time** (runs later that day if the computer was off). *Manual* updates install only when you approve them.
- **Open apps**: *ask the user* to close the app (e.g. ask 2 times every 2 hours, then a final 5-minute warning before it's closed), *close it automatically*, or *never close it* (update once it's closed). Prompts come from the agent's icon by the clock.
- **Restart**: never / only if an update needs it / always. Then *after a warning*, *at a set time* (e.g. 03:00), or *ask the user* (postpone N times, then a final warning).
- Removing an app from a policy uninstalls it from the computers that got it from that policy, unless they also get it from another policy or individually.
- Every approval, deployment, exclusion, roll-back, prompt, restart and uninstall is recorded in the server's activity log and in each computer's history.

**Update cache** (optional, Settings → *Update cache and scanning*)
- Keeps updates in `%ProgramData%\SoftwareCentre\Updates` on the server. Agents install them from there instead of each going to the internet. This also avoids Chocolatey's download limits. winget installers are checked by winget against the SHA-256 in the manifest; Chocolatey packages are checked by the agent.
- Keeps the newest *N* versions of each app (default 3), so you can roll back to them. It removes versions older than *X* days and enforces a size limit (default 5 GB, oldest first). You can clean up or empty it at any time; these options only apply while the cache is on.
- The sidebar card shows how much space the update cache and the local repository use.

Policies from earlier versions are converted automatically: top-level policies stay policies, folders with software become policies that inherit, and empty folders stay folders.

## Linux computers

Linux computers are managed by the server **over SSH, with no agent installed**. Windows and Linux are kept apart: when you create a policy you choose **Windows** or **Linux** (this can't be changed), and each kind of computer only goes in policies of its own platform. Folders can contain both.

**Adding computers**: **Computers → Add computer → Add Linux computer…**, or **+ Linux computer…** on the Policies page.
1. Enter the address and choose where it goes: an existing Linux policy, a folder, or a **new Linux policy**.
2. Choose the sign-in: the policy's sign-in, an existing one, or a **new sign-in** (SSH key, password or FreeIPA) for this computer or for the whole policy. The SSH account needs root through sudo. Commands run as `sudo sh -c …`, so in practice it needs full sudo rights (`NOPASSWD` recommended, or sudo with its password), or sign in as root.
3. The server connects and shows the **SSH host key** for you to confirm (compare it with `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` on the computer), and checks sudo. From then on it refuses to connect if the key changes.

With FreeIPA, **Import from FreeIPA…** on the Policies page adds hosts from IPA, verifying their host keys against IPA's record.

Sign-ins are managed on each **Linux policy** (Connection → Sign-in → New… / Edit…) and on each computer (**Sign-in…**). A Linux policy also sets how often to check (1–24 h), all updates or security only, packages to install, and the usual update mode, schedule and restart settings.

**Watching tasks**: the **Tasks** bar at the bottom of the console shows what's running now, in two sections:
- **Software Centre**: the server's own work, such as catalogue and update-cache refreshes, repository syncs, vulnerability scans and compliance assessments.
- **Computers**: Linux tasks, and Windows agents that report they're installing or updating.

Finished tasks clear themselves after a short while (failures stay until you click **Clear finished**). The **Activity log → Tasks (history)** view shows finished tasks for the last hour, day, week or 30 days. Each task shows:
- its **stages** (connection, sign-in, permissions, refresh, identify, download, install, verify, report);
- the connection status, elapsed time, last activity and exit code;
- the commands' **stdout / stderr**, which you can copy or export.

Running tasks have **Stop**. There are no percentages, because package managers don't report reliable progress. Success is judged by exit codes and by checking the installed versions afterwards, not by the output text. When updates need a restart, a banner offers **Restart now**.

**Editing a computer**: select it on the Computers page or in Policies to change its display name. For a Linux computer you can also change its address and SSH port, for example after its IP changes; it reconnects straight away and its pinned host key must still match. Windows agents report their own IP addresses and check in as soon as their network changes.

**Packages**: when you add a package, its name is checked against the repositories of your managed computers (or public indexes: Debian sources, Fedora, Arch). **Discover → Linux** searches in the same way. On a computer, **Install now** installs a policy package straight away, and **Install another package…** installs one on that computer only. Either way, packages are kept up to date by the policy's updates.

**Automatic updates** don't use cron or anything on the computers. The server runs them over SSH in the policy's maintenance window (or as soon as a check finds updates), so the server has to be running. Use **Test automatic updates now** on the policy to try it.

**Supported**: apt (Debian, Ubuntu), dnf / yum (Rocky, Alma, RHEL, Fedora) and zypper (openSUSE, SLES). Security-only updates use each package manager's security metadata. Held apps are kept at their version with apt-mark hold, dnf `--exclude` or zypper locks. Before updates and restarts, signed-in users are warned with `wall`.

**Package cache**: optionally, the server acts as an **apt caching proxy** on a plain-HTTP port (default 8532, opened in the Windows Firewall). Only Linux computers you've added may use it. Packages are still verified by apt's signatures. Policies with *Use the package cache* ticked get `/etc/apt/apt.conf.d/90softwarecentre-proxy` pointing at the server. HTTPS sources still download directly, and dnf / zypper aren't cached yet.

## Troubleshooting, Recheck and agent run modes

**Why did it fail?** Every failed deployment gets a cause in plain English: why it happened and what to do. You'll see it in **Notifications** (the *Why* column; select one for details), under **Computers → Actions → Troubleshoot…**, and in the Dashboard's *Needs attention*. Causes include:
- the Visual C++ runtime missing (winget `0xC0000135` when run as SYSTEM);
- winget missing or broken, or a winget source problem;
- package not found, or no installer for the computer;
- a hash mismatch;
- another installation running, or a restart needed first;
- no network, disk full, access denied, cancelled, or blocked by policy.

**Fixing it**:
- **Agents 1.0.9.1+ fix problems themselves:**
  - Every hour they check that winget can run as SYSTEM.
  - If the Visual C++ runtime is missing, they download Microsoft's redistributable, check that it's signed by Microsoft, install it, and retry the job.
  - They can also repair App Installer or reset the winget source.
  - Each automatic fix is tried at most once every 6 hours.
- **From the console:** **Fix it** runs the suggested fix, and **Retry** queues the failed job again.
- **Older agents** can't run fixes, so Fix it updates the agent first.

**Recheck now**: right-click a policy or folder in Policies (or **Computers → Actions → Recheck now**). Every computer in it, at any depth, re-applies its policy straight away: failed installs are retried and newly added apps are installed. Linux computers are checked and their policy packages installed. Recheck counts as a manual deployment: Audit Only doesn't hold it, but emergency suspensions do.

**Agent run mode** (per Windows computer), which controls how the agent runs winget:
- **System** (default): as the agent service. Works with nobody signed in.
- **Hybrid**: as SYSTEM first. If that can't work (winget can't start, the installer needs a desktop…), the job is retried in the signed-in user's session.
- **User session**: always in the signed-in user's session.
  - It needs someone signed in; otherwise it waits and retries.
  - For administrators it uses their full rights (no UAC prompt).
  - For standard users the package's default scope is used, so some apps install for that user only. Installs from the update cache and the server repository aren't used in this mode.

Where the run mode is set:
- **On the server:** **Computers → Actions → Agent run mode…**, or **Fix it**.
- **On the computer:** by an administrator, in its Software Centre window (*Run mode → Change…*, which asks for elevation).
- **Precedence:** the newer choice applies. The server can **lock** it so it can't be changed on the computer. The Computers page shows the mode in effect and where it was set.

## Compliance Policies

**Operating Policies** (the Windows and Linux policies in the tree) say what software computers get. **Compliance Policies** are separate, reusable rule sets that say how quickly updates must be installed and how they're rolled out. They're listed below the tree on the Policies page, under **COMPLIANCE POLICIES**. Drag the splitter to resize the two sections, or click a heading to collapse it.

- **One active Compliance Policy per Operating Policy**, and one Compliance Policy can serve many Operating Policies (Windows, Linux, or both if it includes both). Folders and sub-folders inherit the nearest assignment above them.
- **Create one** with **+ New**, or from an Operating Policy's **Compliance** section. The wizard covers:
  1. Information.
  2. Your organisation's deadlines (security, standard, major upgrades, OS packages), counted from first detection or approval.
  3. Scope and per-app rules (keep updated, install if missing, minimum or fixed version, require approval, audit only, prohibited, excluded, excluded versions).
  4. Enforcement mode.
  5. Deployment rings.
  6. Maintenance windows.
  7. Failure protection.
  8. Availability rules.
  9. Assignment.
  10. A **simulation** before saving.
- **Locking.** While an enabled Compliance Policy is assigned, it controls the Operating Policy's update mode, schedule and maintenance window, restart settings, app-closing prompts, update holds, approvals and excluded versions, and on Linux the check frequency and update scope.
  - These settings are greyed out in the editor and refused by the server, including through the API and imports.
  - The Operating Policy's own values are kept, and apply again as soon as the Compliance Policy is unassigned or disabled.
  - Assignments change only through the assign and unassign workflow, which previews the impact first.
- **Enforcement modes** (Audit Only is the default for new policies):
  - **Audit Only** assesses and reports, deploys nothing automatically, and switches off the assigned policies' own automatic updates, installs and restarts. Manual deployments still work.
  - **Automatic Enforcement** deploys through the rings, inside the maintenance windows, with failure protection. It needs explicit confirmation.
  - **Temporarily Suspended** keeps assessing but holds remediation.
- **Compliance status.** Each computer is Compliant, Pending (within deadline), Non-compliant (past a deadline, or a prohibited or wrong version), Unknown (offline or stale information, never counted as compliant), Not evaluated, or Exempt.
  - Every requirement has a plain-English explanation.
  - The percentage is compliant ÷ computers in scope (exempt ones excluded).
  - Assessment runs every 10 minutes and after changes. **Assess now** runs it straight away; it shows in the Tasks bar.
- **Rings and rollouts.** Each application and version gets its own rollout.
  - Rings start after their delay, once the previous ring meets its success criteria (and after any observation time or manual promotion).
  - You can approve, pause, resume, promote, retry or cancel a rollout.
  - A newer version supersedes an older rollout without resetting deadlines.
  - Failure protection pauses only the affected rollout.
- **Exceptions** (a computer, application, version or folder) need a reason and an expiry, or an explicitly approved "no expiry". Exempt requirements stay visible in reports.
- **Views and exports.**
  - Each Compliance Policy has Overview, Computers, Operating Policies, Rollouts, Exceptions and History tabs.
  - Each Operating Policy shows its Compliance section with a lock banner; folders show a summary of their computers.
  - Computers have a Compliance column and **Compliance details…**.
  - The Dashboard has a compliance card.
  - Lists export to CSV.
- **Four independent states.** Compliance status, enforcement mode, rollout status and suspension status are tracked and shown separately. For example, a policy can be non-compliant, in Automatic Enforcement, waiting for a ring, and suspended, all at once.

**Emergency Stop**: the red button in the status bar suspends deployments immediately.
- **Scope**: the whole estate, Windows, Linux, a Compliance Policy, an Operating Policy, a folder, a ring, an application, or an application version.
- **A reason is mandatory**, with an optional incident reference and review reminder.
- **What it holds**: new installs, updates, removals, restarts and rollout progress, including manual deployments. Running Linux tasks are allowed to finish safely.
- **Persistence**: a red banner shows on every page until an administrator chooses **Resume**. Resume can limit concurrent rollout deployments for a few hours. Suspensions survive restarts.
- **Windows agents** (1.0.9 and later) receive the restrictions, confirm them (acknowledgements are shown), and recheck them before each job. If they lose contact with the server for over 2 hours, they stop starting automatic changes. Older agents are restricted on the server side: jobs are held and automatic updates switched off. They're reported as unable to acknowledge.

**Known limitations (1.0.9)**:
- **Severity and publication dates.** winget, Chocolatey, apt, dnf and zypper don't report update severity or publication dates. So the critical-security deadline can't be applied, and "publication date" deadlines fall back to first detection.
- **Windows security updates.** winget and Chocolatey don't classify updates as security updates, so Windows updates use the standard or major deadline.
- **Windows reporting.** Windows agents don't report pending restarts. Downloads happen as part of the install, so there's no separate download window.
- **Windows Update.** OS updates on Windows (Windows Update) aren't managed.
- **Rollout versions.** Linux rollouts install the newest available version, which may be newer than the rollout's target. Windows rollouts install the exact target version.
- **Maintenance windows.** Windows are evaluated on the server, in the policy's time zone (not each computer's local time). There is no automatic emergency override for overdue updates: use a manual deployment.
- **Access.** There is a single administrator role, protected by the server's admin key, and no customer or tenant separation.
- **Exports.** Reports export to CSV; there is no PDF export.

## Notifications

Everything appears on the **Notifications** page (with an unread count in the sidebar). Under **Settings → Notifications** you can also send events by **email** (SMTP with STARTTLS, usually port 587; port 465 isn't supported) and to **ntfy** (ntfy.sh or self-hosted; on public ntfy.sh use a hard-to-guess topic or an access token). Choose per event:
- the daily summary of computers needing updates;
- new versions;
- failures;
- restarts;
- offline computers;
- Linux security updates, restarts needed and unreachable computers.

Messages are grouped (15 minutes by default) and failures are sent within a minute. Passwords and tokens are stored encrypted on the server.

## Command line

```text
SoftwareCentre.exe                         UI (mode detected: standalone / server console / managed client)
SoftwareCentre.exe --client                UI in managed-client mode (what the tray opens)
SoftwareCentre.exe --install-agent --server https://SRV:8531 --thumbprint <SHA256> --joinkey 12345678 [--replace SC-XXXX-XXXX]
SoftwareCentre.exe --managed               the agent-mode window ("This workstation is managed by …")
SoftwareCentre.exe --uninstall-agent
SoftwareCentre.exe --update-managed [--machine]     update everything Software Centre installed
SoftwareCentre.exe --agent-console         run the agent in a console window for troubleshooting
```

Agent MSI (silent):

```text
msiexec /i SoftwareCentre-Agent.msi SERVERURL=https://MGMT-SRV01:8531 THUMBPRINT=<SHA256> JOINKEY=12345678 /qn
```

The server's URL and fingerprint, and ready-to-copy commands, are on the server under **Settings → This computer's role** and on the **Dashboard**.

## Server network settings and moving agents

Under **Settings → This computer's role** on the server you can choose the **network interface** the server listens on (or all of them) and change the **port**. Saving updates the Windows Firewall rule and restarts the server service.

- **The server's identity doesn't change.** It is the server's own certificate (with its private key) plus its join key. Changing the port or interface keeps both, so agents keep trusting it.
- **Agents follow automatically.** At every check-in agents learn the server's current addresses. After a port change they switch to the new port, but only after checking that it presents the same certificate. The old port stays open for 14 days so agents that are offline can move over too.
- **Nothing else can pretend to be the server.** Agents pin the certificate fingerprint, so a different machine (or a re-installed server with a new certificate) is refused and the agent stays disconnected with a clear message.
- **Copy connection details** puts the address, fingerprint and join key on the clipboard.
- **On an agent**, *Server details* (in the agent window) shows the server, address, fingerprint and connection state. *Change server…* points the agent at another server, or at the same one after it was moved or re-installed. It fills itself in from copied connection details and verifies the server before changing anything: the server must prove it has the join key for the certificate it presents, and the fingerprint must match if you entered one.
- **Policies follow the computer.** Agents remember their policy ID (`POL-…`). When one joins a new or re-installed server that already has that policy, it goes straight back into it. If the policy hasn't been imported yet and *Wait for policies when a computer joins from another server* is on (Agents settings, on by default), the computer waits, unchanged, and is placed automatically when you import your policies.
- **Agents' firewalls** need no change: agents only make outbound HTTPS connections to the server.
- **Web page:** browsing to `https://SERVER:PORT` shows a short Software Centre page (logo, icons, server name, port and fingerprint), so you can check the server is reachable on that port from any machine. Browsers warn about the certificate because it's the server's own, not one from a public authority.

## Network & security notes

| | |
|---|---|
| Server port | TCP **8531** by default; port and interface can be changed in Settings. A firewall rule is added for domain/private profiles. |
| Agent → server | HTTPS. Agents only trust the pinned certificate fingerprint. Each agent gets its own token, which the server stores as a SHA-256 hash. |
| Console → server | Local HTTPS with an admin key in `%ProgramData%\SoftwareCentre\Server` (SYSTEM + Administrators only). |
| UI ↔ agent | Local named pipe, accessible to authenticated local users and denied over the network. |
| Updates | App updates are downloaded from GitHub releases and checked against `SHA256SUMS.txt`. Agents download the server's own binary over the pinned HTTPS connection and check its SHA-256. |
| Repository | Installers are served from `https://SERVER:8531/repo/files/…`. Manifests (with SHA-256) reach agents over the authenticated, pinned API, and winget verifies every installer's hash. |
| Join key | 8 digits, compared server-side. Throttled after 10 failures per address per 15 minutes. |
| CVE lookups | The server (or a standalone PC) queries `services.nvd.nist.gov` and the CISA KEV feed. Results are cached for 24 h. |
| Remote deploy | Needs `ADMIN$` (File & Printer Sharing) and remote Service Control Manager access. For local accounts on workgroup PCs, UAC remote restrictions apply (use the built-in Administrator or `LocalAccountTokenFilterPolicy`). |

Data locations: `%ProgramData%\SoftwareCentre` (machine: server state, agent config, logs, managed list) and `%LocalAppData%\SoftwareCentre` (per-user settings, audit log, managed list). Services run from `%ProgramFiles%\SoftwareCentre\SoftwareCentre.exe`, which the app copies there itself.

## Appearance

Choose **Light** or **Dark** under *Settings → Preferences → Appearance*, or use the quick switch at the bottom of the sidebar card. The Windows title bar follows the theme.

## Logo and icon

Branding is limited to the **logo** and the **app icon**, under **Settings → Logo and icon**. The name *Software Centre*, its version and its colours stay fixed, so the app keeps its identity.

- Pick any image (PNG, JPG, ICO…). It is converted to a square PNG. The panel previews the sidebar, title bar, taskbar and tray.
- **Try a sample**: six built-in sample icons to see where the icon and logo appear.
- **Where it shows**: sidebar and agent window (logo); window title bars, taskbar, Alt+Tab and the icon by the clock (icon); the server's web page (both). The icon of the `.exe` file in File Explorer can't change.
- **Agents** download the server's logo and icon at their next check-in. They check each image's SHA-256 against the value the server sent over the pinned connection. Reset on the server, and agents go back to the built-in images. Open windows and tray icons update within seconds.
- **Survives updates**: the images live in `%ProgramData%\SoftwareCentre` (`logo.png`, `icon.png`), separate from the program, which app updates replace. If an image is missing or unreadable, the built-in one is used.

## Building

```text
dotnet publish src/SoftwareCentre/SoftwareCentre.csproj -c Release -o out/app
dotnet tool install --global wix --version 5.0.2
wix build installer/Agent.wxs -arch x64 -d Version=1.0.0 -d ExePath=out/app/SoftwareCentre.exe -d IconPath=assets/app.ico -o out/SoftwareCentre-Agent.msi
```

Automated tests for the compliance engine, deployment gate, version comparison, locking, rollouts and simulation: `dotnet run --project tests/SoftwareCentre.Tests` (exit code 0 = all passed). They also run in CI before the build.

Every push to `main` builds on GitHub Actions (windows-latest). To publish a release, bump the `VERSION` file: when `main` contains a version that has no release yet, the workflow tags it and publishes the exe, MSI and zip. Pushing a `v*` tag also works. Dependencies are limited to the .NET 10 shared frameworks (Windows Desktop + ASP.NET Core/Kestrel) and Microsoft's `System.ServiceProcess.ServiceController` package.

```text
src/SoftwareCentre.Core   winget/Chocolatey providers, audit log, server (Kestrel), agent, detection & remote deploy
src/SoftwareCentre        WPF UI, Windows service hosts, tray icon, elevated helpers
installer/Agent.wxs       Agent MSI
tests/SoftwareCentre.Tests  Automated tests (console runner, no extra packages)
```

## Licence

Software Centre is released under the [MIT License](LICENSE). You are free to use, copy, modify, fork and distribute it, for commercial or non-commercial purposes, as long as the copyright and licence notice are kept with it. It is provided as is, without warranty.
