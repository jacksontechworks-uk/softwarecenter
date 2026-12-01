## Software Centre 1.0.0 beta 2

> **Client/server is now the default.** On first run Software Centre asks how the computer will be used. Set up the **management server** first (optionally with the agent on the same machine), then connect clients. **Standalone** has to be chosen explicitly.

### New
- **Policies** with folders, inheritance and drag & drop. They replace software lists and assignment rules. A policy (e.g. *Classroom 4*) holds software for every computer in it. Folders (e.g. *Student PCs*, *Teacher*) add their own software and can inherit the policy's software or not. Drag computers anywhere in the tree, then click **Apply changes** to update the agents.
- **Agent identifiers** (`SC-XXXX-XXXX`). A Windows re-install on the same hardware is recognised by MAC address and gets its policy back automatically. Replacement hardware can take over an old computer's identifier, from the client, the MSI (`REPLACEID`) or the server.
- **Vulnerabilities**: CVE detection against the NIST NVD with CVSS severity and CISA known-exploited flags. It runs daily on the server, and you can queue updates for the affected computers in one click.
- **This PC panel**: OS, hostname, IP, MAC, agent status and identifier, a live disk-activity graph and system-drive usage.
- **Application self-update** from GitHub releases. It stops the services, replaces the program, restarts the services and relaunches.
- **Agent updates**: automatic, scheduled (a chosen hour) or manual.
- Branding applies immediately: the company name under the product name reflects what you enter in Branding.

### Changed
- All company naming removed. Defaults are now plain "Software Centre", with an empty company name.
- "Clients" is now "Computers", and "Agent policy" is now "Agent settings".

### Downloads
- **SoftwareCentre.exe**: everything in one file.
- **SoftwareCentre-Agent.msi**: `msiexec /i SoftwareCentre-Agent.msi SERVERURL=https://SERVER:8531 THUMBPRINT=<fingerprint> [REPLACEID=SC-XXXX-XXXX] /qn`
- **SoftwareCentre-x.y.z-win-x64.zip**, **SHA256SUMS.txt**

### Notes
- Beta 1 installs don't update themselves (they have no updater). Replace `SoftwareCentre.exe` manually once. From this version on, updates are automatic.
- CVE matching is best-effort and depends on NVD product naming. Without an NVD API key, the first scan of many packages takes a while.
- Policy data from beta 1 (software lists and rules) isn't migrated.
