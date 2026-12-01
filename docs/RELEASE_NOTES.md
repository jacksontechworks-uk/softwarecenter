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
