## Software Centre 1.0.2

### Fixed
- **Searches returned "0 results" when winget wasn't working** (for example not installed, not registered for the signed-in account, or with a broken source), with no explanation. Searches now:
  - pick up winget if it was installed after Software Centre started;
  - refresh the winget source and retry automatically if the search fails, and fall back for older winget versions;
  - say exactly why nothing was found, in Discover, in the *Add software* picker and in the Activity log;
  - offer a **Repair winget** button, which registers App Installer, updates or resets the winget source and runs a test search.
- The server repository also picks up winget if it was installed while the server service was running.
