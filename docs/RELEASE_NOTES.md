## Software Centre 1.0.9.1

Troubleshooting and automatic repair, Recheck and Retry, agent run modes, and a fix for folders under policies.

### Fixed: folders under a policy
- Dragging a folder under a policy, then computers into the folder, cut those computers off from the policy. The policy showed them as unassigned, and Linux computers lost their policy.
  - **Cause:** the folder had been created at the top level, where there was nothing to inherit, so it wasn't set to inherit.
- **Folders below a policy now only sort computers**, at any depth: their computers keep the policy above.
  - This applies when you move a folder, when the server applies changes, and when policies are imported.
  - Existing trees are **repaired automatically** when the server starts, and the repair is noted in the Activity log.
  - "Don't inherit" can still be chosen for a folder that has its own policy inside.
- A policy's **Computers in this policy** list now includes computers in folders below it, showing which folder each one is in.

### Why did it fail? (troubleshooting)
- **Every failed deployment is explained** with a cause, why it happened and what to do. Examples: Visual C++ runtime missing (`0xC0000135`), winget missing or broken, package not found, no applicable installer, hash mismatch, another installation running (1618), restart needed, no network, disk full, access denied, cancelled, blocked by policy, timed out.
  - Older agents' results are explained too: the server works the cause out from the exit code and message.
- **Where you see it:**
  - **Notifications** has a *Why* column; selecting a notification shows the details with **Fix it**, **Retry** and **Troubleshoot computer…**.
  - **Computers** has *Problems* and *Run mode* columns, plus **Actions → Troubleshoot…**, which lists each problem with what's already been tried.
  - The Dashboard lists computers where deployments can't work.
- **Automatic repair (1.0.9.1 agents):**
  - Every hour, the agent checks that winget runs as SYSTEM.
  - If the **Visual C++ runtime** is missing, it downloads Microsoft's redistributable, checks it's signed by Microsoft, installs it and **retries the job**.
  - It can also repair App Installer or reset the winget source.
  - Each fix is tried at most once every 6 hours, so a failing fix can't loop.
  - What was done is reported back ("Already tried: …").
- **Fix it** from the console runs the suggested fix on the computer. Older agents can't run fixes, so Fix it updates the agent first; once updated, it fixes the problem itself.

### Recheck and Retry
- **Recheck now**: right-click a policy or folder, or use **Computers → Actions → Recheck now**. Every computer in it, at any depth, re-applies its policy straight away:
  - failed installs are retried and newly added apps installed, so there's no need to re-add an app to kick it;
  - Linux computers are checked and their policy packages installed;
  - progress shows in the Tasks bar.
  - Recheck is an administrator's request, so it counts as a manual deployment: Audit Only doesn't hold it, emergency suspensions do.
- **Retry** on a failed notification queues the same job again for that computer.

### Agent run modes
- Each Windows computer has a run mode for how the agent runs winget:
  - **System** (default): as the agent service.
  - **Hybrid**: as SYSTEM, then retried in the signed-in user's session if SYSTEM can't work.
  - **User session**: always as the signed-in user.
- **Where it's set:**
  - on the server: **Computers → Actions → Agent run mode…**, or **Fix it**;
  - on the computer: by an administrator, in its Software Centre window (*Run mode → Change…*, with a UAC prompt).
- **Precedence:** the newer choice applies. The server can **lock** the mode, and the Computers page shows the mode in effect and where it was set.
- **Trade-offs:**
  - User session needs someone signed in (otherwise jobs wait and retry).
  - Administrators' installs run with their full rights.
  - Standard users get the package's default scope, so some apps install for that user only.
  - User session mode doesn't use the update cache or the server repository.

### Other
- **Repository renamed:** the GitHub repository is now **jacksontechworks-uk/softwarecentre**. Update checks, links and the installer point to the new name, and existing settings that use the old name are mapped automatically.
- **Tests:** 36 new automated tests (122 in total) cover folders under policies, failure diagnosis, Recheck, Retry and Fix it on old and new agents, run mode precedence and locking, and making sure new job types never reach agents that can't read them.

### Known limitations
- **Automatic updates of managed apps** still list available updates as SYSTEM. In Hybrid and User session modes, an update that fails as SYSTEM is retried in the user's session. But if winget can't run as SYSTEM at all, no updates are found until the Visual C++ runtime is fixed (which 1.0.9.1 agents do automatically).
- **Downloads:** the Visual C++ runtime and App Installer repairs download from Microsoft (aka.ms and GitHub). Computers without internet access need them installed another way.
- **Older agents:** Recheck queues installs for software they're missing, but they don't report health, can't run fixes, and ignore run modes until updated.
- **Restarts:** "Restart needed first" can't be fixed from the console. Restart the computer, then Retry.
- **Testing:** the console and the run modes were compiled and packaged by CI, but not run interactively before release. User session mode in particular needs testing on a real workstation.

## Software Centre 1.0.9

Compliance management: Compliance Policies, deployment rings, simulation and emergency deployment controls. Also a Tasks bar for everything Software Centre is doing.

### Compliance Policies
- **Operating Policies and Compliance Policies are now separate.**
  - Operating Policies are the existing Windows and Linux policies. Compliance Policies are new, reusable rule sets for how quickly updates must be installed and how they're rolled out.
  - On the Policies page, **COMPLIANCE POLICIES** is listed under **OPERATING POLICIES**, with a splitter between them. The sections collapse, and the layout is remembered.
  - Each Operating Policy has **at most one** Compliance Policy; one Compliance Policy can serve many Operating Policies. Folders inherit the nearest assignment above them.
- **10-step wizard**:
  1. Information.
  2. Organisational requirements and deadlines.
  3. Application scope and per-app rules.
  4. Enforcement mode.
  5. Deployment rings (1–4 stage templates).
  6. Maintenance windows.
  7. Failure protection.
  8. Availability and exceptions.
  9. Assignment to Operating Policies.
  10. **Simulation and review**.
- **Simulation is read-only.**
  - It runs the real compliance engine on a copy of the data and creates no policies, assignments, assessments or jobs. Automated tests check this.
  - It shows: estimated compliance compared with now, installs, updates, removals and restarts, a ring schedule with warnings (empty rings, delays longer than deadlines, closed windows), what isn't supported, and which settings would be locked.
- **Locking.**
  - While an enabled Compliance Policy is assigned, it controls the Operating Policy's update mode, schedule and maintenance window, restart and app-closing settings, update holds, approvals and excluded versions, and on Linux the check frequency and update scope.
  - These are greyed out in the editor and **refused by the server**, including through the API and imports.
  - The original settings are kept, and apply again when the Compliance Policy is unassigned or disabled.
  - Assigning and unassigning show their impact first.
- **One deployment authority.** Every automatic install, update, removal, restart and rollout, on Windows (at check-in) and Linux (over SSH), goes through one eligibility check. That check covers emergency suspensions, the enforcement mode and the maintenance windows. Compliance-controlled computers have no second, independent schedule.
- **Enforcement modes.**
  - **Audit Only** (the default) assesses and reports, deploys nothing automatically, and switches off the assigned policies' own automatic updates. Manual deployments still work.
  - **Automatic Enforcement** needs explicit confirmation.
  - **Temporarily Suspended** keeps assessing but holds remediation.
- **Compliance assessment.**
  - Each computer is Compliant, Pending, Non-compliant, Unknown, Not evaluated or Exempt, with a plain-English reason for every requirement.
  - **Offline or stale computers are never reported as compliant**, and an empty policy is never "100%".
  - Deadlines count from when an update was first detected, or from approval. A newer version doesn't reset the clock.
  - Versions are compared the way each package manager does: dpkg rules for apt, rpm rules for dnf, yum and zypper, numeric for winget and Chocolatey.
- **Deployment rings and rollouts.**
  - Each application and version has its own rollout. Rings start after their delay and when the previous ring meets its success criteria, observation time or manual promotion.
  - Rollouts can be approved, paused, resumed, promoted, retried or cancelled. Newer versions supersede older rollouts.
  - **Failure protection** pauses only the affected rollout, notifies administrators, and waits for an administrator to resume it.
  - Windows rollouts deploy the exact target version. Results are matched to each job and checked against the inventory.
- **Exceptions** (a computer, application, version or folder) need a reason and an expiry, or an explicitly approved "no expiry". They're logged, they expire automatically, and they stay visible in reports.
- **Views and history.**
  - Each Compliance Policy has Overview, Computers, Operating Policies, Rollouts, Exceptions and History tabs.
  - The **four independent states** (compliance status, enforcement mode, rollout status, suspension status) are shown separately.
  - The tree shows lock and pause icons. Folders show a compliance summary, and computers have a Compliance column and **Compliance details…**.
  - The Dashboard has a compliance card and attention items.
  - Policy changes are versioned (revision history with a summary of changes) and audited. CSV exports are available.

### Emergency Stop
- A red **Emergency Stop** button is always in the status bar.
- **Scope**: the whole estate, Windows, Linux, a Compliance Policy, an Operating Policy, a folder, a ring, an application, or a specific version. A **reason is mandatory**, with an optional incident reference and review reminder, and the impact is shown before you confirm.
- **What it holds**: new installs, updates, removals, restarts and rollout progress, **including manual deployments**. Running Linux tasks are allowed to finish safely, and nothing is uninstalled or reversed.
- **Persistence**: a red banner shows on every page until an administrator chooses **Resume**. Suspensions survive restarts, and overlapping suspensions stay in force independently. Resume can limit concurrent rollout deployments for a few hours.
- **Windows agents** (1.0.9) receive the restrictions and **acknowledge** them; acknowledgement is shown per computer. They recheck them before each job. Without contact with the server for over 2 hours, they stop starting automatic changes.
- **Older agents** are restricted on the server side: jobs are held and automatic updates switched off. They're reported as unable to acknowledge.

### Tasks bar
- The Tasks bar now shows **everything Software Centre is doing**, in two sections:
  - **Software Centre**: catalogue and update-cache refreshes, repository syncs, vulnerability scans, compliance assessments.
  - **Computers**: Linux tasks, and Windows agents reporting that they're installing or updating.
- Finished tasks clear themselves after a short while; failures stay until cleared. **Clear finished** appears when nothing is running.
- **Activity log → Tasks (history)** lists finished tasks for the last hour, 24 hours, 7 days or 30 days. Double-click a task for its stages and output, or export the list to CSV.

### Other
- **Discover**: the **Windows** (blue) and **Linux** (orange) buttons are coloured, and so is the search box, so it's obvious which repositories you're searching.
- **Sidebar**: the server panel shows just **online / offline** counts (Windows agents and Linux computers), without listing computer names.
- **Automated tests** (`tests/SoftwareCentre.Tests`) cover the compliance engine, deployment gate, provider version comparison, server-side locking, check-in restrictions, rollouts, failure protection, suspension persistence and simulation immutability. They run in CI before every build.

### Known limitations
- **Severity and publication dates.** winget, Chocolatey, apt, dnf and zypper don't report update **severity** or **publication dates**. The critical-security deadline isn't applied, and "publication date" deadlines fall back to first detection. Windows updates aren't classified as security updates.
- **Windows reporting.** Windows agents don't report **pending restarts** yet. Downloads happen as part of installing, so there's no separate download window. Windows Update isn't managed.
- **Linux rollout versions.** Linux rollouts install the newest available version of a package, which may be newer than the rollout's target.
- **Maintenance windows.** Windows are evaluated on the server, in the policy's time zone (not each computer's local time). There is **no automatic emergency override** for overdue updates; use a manual deployment.
- **Access.** There is a single administrator role, protected by the server's admin key, and no customer or tenant separation.
- **Exports.** Reports export to **CSV** only.
- **Testing.** The console (WPF) isn't covered by automated tests. It was compiled and packaged by CI, but not run interactively before release.
- **Not in this release.** Managed Linux SSH accounts (planned for 1.0.11) and the interface redesign (1.0.10) aren't included.

## Software Centre 1.0.8.1

Revision of 1.0.8: bug fixes and clearer deployment status.

### Deployment status in stages
- Linux tasks now show their **stages** instead of just "Installing". For example: establishing SSH connection → authenticating → checking administrative permissions → refreshing package repositories → identifying available updates → downloading packages → installing packages → verifying installed versions → reporting results to server.
  - The current stage has a spinner, finished stages a ✓, failed ones a ✗, and unneeded ones a –. Each shows how long it took.
  - The stages are real steps. The SSH port is tested before signing in, so a network problem and a sign-in problem show up separately.
- **No made-up percentages.** Package managers don't report reliable progress, so each task shows the elapsed time and **last activity** instead. A warning appears when there has been no output for a while, so a slow download can be told apart from a stalled session.
- **Success is never judged from output alone.**
  - Every command's **exit code** is recorded.
  - After installing, the **installed versions are checked** against what was expected, for example "12 of 12 updates verified".
  - Packages that the package manager keeps back are reported as such.
- The **connection status** is shown: connecting, connected, disconnected or failed.

### Output in the Tasks bar (instead of a terminal)
- The terminal panel is gone. Each task's **stdout and stderr** appear in the **Tasks bar** at the bottom of the window, with timestamps; stderr is shown in red. Choose a task to see its computer, OS, connection, stages, timing, exit code and output. **Show output** hides or shows the output; **Follow** keeps the newest line in view.
- **Copy** and **Export…** save the whole task (stages, result and output) as a log.
- **History is kept.** Finished tasks are saved on the server for 30 days, so you can reopen them after a restart.
- **Tasks keep running when you leave.** They run on the server, so you can go to another page or close the console and come back to them from the Tasks bar.
- **Details and output** on a Linux computer opens its latest task. Filter the bar by running or failed tasks.

### Editing computers
- On the **Computers** page and in **Policies**, selecting a computer now lets you edit its details in place.
  - **Linux:** display name, **address** (host name or IP) and **SSH port**. Saving a new address reconnects straight away; you no longer need to remove and re-add the computer. The pinned SSH host key must still match, so a different machine at the new address is refused.
  - **Windows:** **display name**. It's shown on the Computers page, in the policy tree, on the Dashboard and in notifications; the real host name is kept and shown too.
- **Windows IP changes**: agents already report their IP addresses at every check-in. They now also check in straight away when their network changes (and drop old connections), so the console shows a new IP within seconds. Agents always connect to the server, so nothing has to be re-established from the server's side.

### Other
- The agent MSI now upgrades between revisions with the same first three numbers (for example 1.0.8 → 1.0.8.1).

## Software Centre 1.0.8

Tidy-up of 1.0.7 after testing.

### Computers
- **Add computer** on the Computers page, with **Add Windows computer…** and **Add Linux computer…**.
  - **Windows**: install the agent remotely by name or IP address, install it yourself (shows the MSI command), or pre-stage it. The administrator account comes from the policy (its *agent install account*), another saved account, or one entered just for this computer.
  - **Linux**: connect over SSH using the policy's sign-in, or one for this computer only (an existing one or a new one).
  - In both cases you can put the computer in an existing policy **of the same operating system**, in a folder, or in a **new policy** created for that operating system.
- The Computers list now shows **Windows and Linux computers together**, with an **OS** column, **Sort by** status, operating system, name or policy, and filters for Windows, Linux and *Needs attention*. Select a Linux computer to check it, install updates, restart it or open it in Policies.

### Sign-ins belong to policies
- Linux sign-ins (SSH key, password, FreeIPA) are no longer in Settings. They're created and edited **on the Linux policy** (Connection → Sign-in → New… / Edit…) or **on a computer** (Sign-in…). A sign-in can still be shared by several policies.
- Windows policies have an **Agent install account**, used when you add computers to them by name or IP. Passwords stay encrypted on the server.

### Linux computers: seeing what's happening
- **Live terminal**: on a Linux computer in Policies, tick **Show terminal** to see the commands and their output to the right as they run (check, updates, installs, restarts). It opens by itself when you start something.
- **Task bar** at the bottom of the console. Pull it up to see what's running on every Linux computer (with a spinner), recent results, and the terminal (which you can show or hide). Each running task has a **Stop** button. Stopping ends the command and everything it started; apt/dpkg work that was cut short is finished before the next install.
- **Status that updates by itself.** The computer's status box shows the current step with a spinner while a task runs, then the result, for example "Installed 12 update(s). Up to date. A restart is needed." It refreshes automatically when a task finishes, and there is a **Refresh** button too. (In 1.0.7 the status could stay on "Installing updates".)
- **Restart alerts**: when updates need a restart, a banner appears with **Restart now** and a notification is raised.

### Linux packages
- **Install now** next to each policy package on a computer (or **Update now** when an update is waiting). It installs straight away; the policy still keeps the package installed and up to date. **Install another package…** installs one on that computer only.
- **Package names are checked as you type** when adding a package to a policy. Software Centre searches the repositories of your managed Linux computers (exactly what they can install), or public package indexes for families you don't manage: Debian sources, Fedora and Arch. Tick Debian/Ubuntu, Red Hat, openSUSE or Arch. Choosing a result fills in the package name, the RPM name and the display name. Double-click a package in a policy to check it again.
- **Discover → Linux** searches Linux repositories in the same way, so you can add the results to a Linux policy or install them on computers.

### Automatic updates
- **Test automatic updates now** on a Linux policy runs exactly what the schedule runs, straight away.
- The policy explains how automatic updates work. Nothing is installed on the computers and no cron job is created: the server runs updates over SSH in the maintenance window (or as soon as a check finds them), so the server needs to be running.

### Dashboard and Activity log
- The Dashboard shows Linux tasks that are running, Linux failures and Linux computers needing a restart or updates. Its deployment list includes Linux results.
- The Activity log has a **Linux computers** source showing just the server's Linux activity: checks, installs, updates, restarts and stops.

## Software Centre 1.0.7

### Linux computers (new)
- **Windows and Linux policies.** When you create a policy you choose Windows or Linux; it can't be changed later. Windows computers only go in Windows policies and Linux computers in Linux policies. Folders can hold both.
- **Managed over SSH, no agent.** Add a computer with **+ Linux computer…**: the server connects, shows the SSH host key for you to confirm, checks it can get root through sudo, and then manages it. If the host key ever changes, it stops connecting and tells you.
- **Supported**: Debian and Ubuntu (apt), Rocky, Alma, RHEL and Fedora (dnf / yum), and openSUSE / SLES (zypper).
- **Updates**: each Linux policy checks its computers every 1–24 hours. It installs all updates or **security updates only**, automatically on the policy's schedule or **manually** when you approve them. You can also install selected updates on one computer. Hold an app to keep it at its version (apt-mark hold, dnf exclude, zypper locks).
- **Packages**: list packages in a policy (with a different name for RPM systems if needed). They're installed on every computer in it, and removed when you take them out.
- **Restarts**: the policy's restart setting applies (after a warning, or at a set time). Signed-in users are warned in their terminal (wall) before updates and restarts.
- **Sign-ins** (Settings → Linux computers): SSH key, password, or **FreeIPA**. A policy can use one sign-in for all its computers ("global" sign-in), or each computer uses its own.
- **FreeIPA**: **Import from FreeIPA…** lists the hosts (optionally from one host group) and adds them. SSH host keys are checked against IPA's record, so no fingerprints to confirm. The IPA server's certificate is pinned on first use.
- **Package cache**: the server can act as an apt caching proxy (plain HTTP port, default 8532). Only computers you've added can use it, and apt still checks package signatures. Each package is downloaded from the internet once. HTTPS sources still go direct, and dnf / zypper aren't cached in this version.

### Notifications (new)
- A **Notifications** page with an unread count in the sidebar.
- **Email (SMTP)** with STARTTLS and **ntfy** (ntfy.sh or your own server, optional access token). Choose which events go to each.
- **Events**: daily summary of computers needing updates, new versions found, failed installs/updates, restarts, computers offline, and, for Linux, security updates waiting, restart needed, and can't connect.
- Messages are **grouped** (every 15 minutes by default) so you get one email rather than one per computer. Failures are sent within a minute. **Test** buttons for email and ntfy.
- The **Dashboard** shows Linux computers that can't be reached, have security updates waiting or need a restart.

### Notes
- The sign-in account needs root through sudo. Commands run as `sudo sh -c …`, so in practice it needs full sudo rights (passwordless recommended, or sudo with its password).
- Secrets (passwords, keys, tokens) are encrypted on the server (AES-GCM, key in `ProgramData\SoftwareCentre\ServerData`) and are never sent back to the console.
- SMTP on port 465 (implicit TLS) isn't supported; use 587 with STARTTLS.

## Software Centre 1.0.6

### Patch management
- **Updates for software in this policy**: each policy lists the updates found for its apps (installed and available versions, cached or not, computers affected, status). From there you can **approve and deploy**, **exclude a version** or **allow excluded** versions.
- **Auto-approve** per app (updates install automatically even in Manual policies) and **Hold** per app.
- **Roll back…** an app to an earlier version on every computer in the policy, pinned until you clear it. Cached versions are offered first.
- **Scheduling**: updates as soon as found, in a maintenance window, or **on set days at a set time**. Manual mode is unchanged.
- **Open apps**: ask the user to close the app (a set number of times at an interval, then a final countdown), close it automatically, or never close it. Prompts appear from the tray icon.
- **Restarts**: after a warning, **at a set time**, or **ask the user** with a limited number of postpones and a final warning.
- **Enable / disable policies**: a disabled policy deploys nothing until enabled again (useful for test/pre-stage policies). Disabled policies are dimmed in the tree and sidebar.

### Update cache and scanning (server)
- **Scheduled scan** of the latest versions of policy software (winget and Chocolatey). New versions are logged and shown in the console.
- **Optional update cache** in `ProgramData\SoftwareCentre\Updates`: agents install cached updates from the server. Cleanup rules are configurable (versions to keep, maximum age, size limit), with manual clean-up and empty.
- The sidebar server card shows how much space the update cache and the repository use.

### Console
- **Policies overview**: a summary at the top of the Policies page (policies enabled/disabled, folders, computers, apps managed, updates waiting, update cache).
- Fixed drop-down lists showing internal text (e.g. “NodeLine { Id = … }”) instead of their labels.

## Software Centre 1.0.5

### Patching automation
- **Automatic updates can use a maintenance window**: pick days of the week and a time range (computer's local time, can run past midnight). Outside the window, agents hold updates for that policy's apps and install them in the next window.
- **Restart options per policy**: never, only if an update needs it, or always after updates, with a warning to signed-in users (1 minute to 2 hours). Applies to automatic and deployed updates, and is recorded in each computer's history.
- The Updates list shows each policy's schedule.

### Logo and icon
- **Branding is now just the logo and the app icon.** The product name, version and colours are fixed so the app keeps its identity.
- Choose any image (PNG, JPG, ICO…), with a live preview of the sidebar, title bar, taskbar and tray. Six **sample icons** let you try it out.
- The icon is used for window title bars, the taskbar, Alt+Tab and the tray icon. Open windows and tray icons update within seconds.
- **Agents mirror the server's logo and icon** at check-in (SHA-256 checked), including resets. Branding is stored in ProgramData, so updates never undo it, and unreadable images fall back to the built-in ones.

### Server
- **Web page**: browsing to `https://SERVER:PORT` now shows a Software Centre page confirming the server is reachable, with the logo, icons, server name, port and fingerprint.
- **Network settings**: choose the network interface (or all) and the port under Settings → This computer's role. The firewall is updated and the service restarts. The old port stays open for 14 days.
- **Copy connection details**: the address, fingerprint and join key, ready to paste on an agent.

### Agents
- **Server details** in the agent window: the server, address, fingerprint, connection state and policy ID.
- **Change server…**: points the agent at another server (or the same one after a move or re-install), verified by the join key and, optionally, the fingerprint before anything changes. It fills itself in from copied connection details.
- **Agents follow server moves**: after a port or interface change they switch to the new address, but only after confirming it is the same server (same certificate). If the identity can't be verified, the agent stays disconnected and says so.
- **Policies follow computers between servers**: agents remember their policy ID. A new server places them back in that policy, or, with *Wait for policies when a computer joins from another server* (on by default), holds them unchanged until the policies are imported, then places them automatically.

## Software Centre 1.0.4

### Policy updates and patching
- **Updates for policy software**: agents report available updates, and the new **Updates** view on the Policies page lists them per policy with the computers affected. They also appear on the **Dashboard**. Click a policy name to open it.
- **Deploy updates** to one policy, to all policies, or select individual updates. This lets you test in a pilot or dev policy before rolling out to production.
- **Update mode per policy**: *Automatic* (agents update as soon as they find an update) or *Manual* (updates install only when you deploy them).
- **Hold updates**: stop specific apps being updated (for example after a bad update) from the policy's software list or the Updates view.
- **Removing an app from a policy now uninstalls it** from the computers that got it from that policy, unless they still get it from somewhere else.
- Updates, holds and uninstalls are written to the server activity log and to each computer's history.

### Policies
- Every policy and folder has a **unique identifier** (`POL-…` / `FLD-…`), shown in the editor and the Updates list.
- **Duplicate names are blocked**: policy names are unique, and folders in the same place can't share a name. Imports rename clashes automatically.
- **Sidebar policy tree fixed**: it shows folders, sub-folders and policies exactly as on the Policies page (including unapplied changes), and clicking an entry opens it.

### Console
- **Dark mode**: choose it under *Settings → Preferences → Appearance*, or use the quick switch in the sidebar card.
- The server card in the sidebar shows the number of **connected** (green) and **disconnected** (red) agents instead of listing names. Hover for details and click to open Computers.

## Software Centre 1.0.3

### New policy layout
- The policy tree now has two kinds of item: **policies** (hold software) and **folders** (organise). Either can sit at the top level, e.g. *Art Department* (folder) › *Art Room 1* (policy) › *Student Computers* / *Teacher Computer* (sub-folders).
- **New folders start with no policy and no software.** Clicking a folder lists the policies inside it. Software is only added or removed in policies.
- **Sub-folders inherit the policy above** by default (shown with a different folder icon), or can have their own policy inside them.
- **Top-level folders** can optionally inherit a top-level policy.
- **Drag and drop keeps the kind**: dropping a policy into a folder or sub-folder keeps it a policy. Folders, policies and computers can be dragged anywhere, and dropping on empty space moves an item to the top level.
- **Right-click menu** on folders and policies: *New policy here*, *New sub-folder here*, *Rename*, *Move to top level*, *Delete*.
- **Policies in the sidebar**: the Policies item expands to show the tree, and clicking an entry opens it.
- **Apply changes** no longer shows a pop-up. A green confirmation appears next to the button.
- Existing policies are converted automatically. Exported policy files from 1.0.2 and earlier can still be imported.
- Approving a self-service request now adds the software to a policy. If the computer sits in a folder, the policy it inherits from is used.

## Software Centre 1.0.2

### Fixed
- **Searches returned "0 results" when winget wasn't working** (for example not installed, not registered for the signed-in account, or with a broken source), with no explanation. Searches now:
  - pick up winget if it was installed after Software Centre started;
  - refresh the winget source and retry automatically if the search fails, and fall back for older winget versions;
  - say exactly why nothing was found, in Discover, in the *Add software* picker and in the Activity log;
  - offer a **Repair winget** button, which registers App Installer, updates or resets the winget source and runs a test search.
- The server repository also picks up winget if it was installed while the server service was running.
