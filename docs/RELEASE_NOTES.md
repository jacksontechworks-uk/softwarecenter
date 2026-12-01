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
