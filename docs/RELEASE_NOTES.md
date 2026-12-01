## Software Centre 1.0.1

### Fixed
- **Policies → Add software** failed with "Cannot set both DisplayMemberPath and ItemTemplate".
- The Policies window kept jumping back to *Unassigned computers* while you worked on another policy. Background refreshes now keep your selection, and the tree is only rebuilt when something actually changed.
- **No icon by the clock.** The agent and server services now start the tray icon in every signed-in user's session (straight after install or update, no sign-out needed). On Windows 11 the icon is moved out of the hidden overflow area. A tray left running from 1.0.0 is replaced.

### New
- **Policy files**: each policy (folders, software and member computers) is saved to `%ProgramData%\SoftwareCentre\Policies`, ready for backup.
- **Export / Import** in the Policies window. A backup can include the **server identity** (certificate and join key) so that after reinstalling the server, existing agents reconnect automatically with their identifiers and policies. A server that starts with no policies restores them from the policy files.
- **Policy verification**: after an import, or with *Verify agents* / *Verify policy*, every agent reports its policy and software. Computers show ✓ or a mismatch.
- **The server is "This computer"**: it has its own section under Computers, is never placed in a policy, and doesn't need the agent.
- **Inventory → Managed**: ticking an installed app as Managed sends a request via the computer's agent to **Review**. On approval, a computer without a policy must be placed in one, or a new policy can be created right there, and the app is added to it.
- **Reinstall agent…** from a computer in Policies, or from Computers → Actions.
- Restored agents (matched by identifier and MAC address) re-join without the join key.
