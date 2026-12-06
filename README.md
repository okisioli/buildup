# Usage

- // TO BE ADDED

# Behavior

- If the current folder is a repo root, Buildup scans that repo. It preserves nested repos. To clean a nested repo, run Buildup from inside it.
- If the current folder is inside a repo, such as `C:\work\app\src`, Buildup walks up to `C:\work\app` and scans the whole repo, including folders alongside src.
- If the current folder has no containing repo, Buildup can check parents all the way to file system root for a `.git` marker. If it finds none, it scans for repos under the original folder and ends discovery along each branch at the first repo. The upward check stops if it reaches a symlink or junction.
- Folder sizes are estimates. Buildup measures ignored-file metadata and publishes accumulated repository totals without building deletion inventories. Link and nested-repository boundaries are protected during estimation. Git can reject an inaccessible or untrusted repository while listing ignored files; that repository is skipped.
- Pressing Delete on a measured branch prepares a checked cleanup plan for that selection only. This is when Buildup validates repository roots and Git metadata, inventories eligible files, and checks which ignored directories can become empty. The checked size may differ from the earlier estimate. Enter is disabled while preparation runs and confirms the checked plan afterwards; preparation never deletes files automatically.
- If you dismiss a completed confirmation with Esc or navigate away, Delete on the same folder reopens the confirmation with its prepared plan for this picker session. Canceled or failed preparations are retried. Cleanup discards prepared plans for the selected folder, its ancestors, and its descendants.
- Confirming permanently deletes eligible ignored files of any age and removes ignored directories only when empty. Buildup rechecks Git rules, limits deletion to the paths captured during cleanup preparation, and preserves tracked files, Git metadata, symlinks, and junctions. Files created after preparation are left for a later cleanup.

- The interactive tree starts with discovered repositories and their ancestor folders, then removes branches with no estimated candidates as counting finishes. Estimates rotate across top-level folders, with one repository per folder active and up to four workers (limited by available processors). Cleanup preparation waits until the selected branch has finished estimating; other repositories need no detailed cleanup plan.
- Repository discovery uses a single progress line. The cleanup tree fits the terminal height and scrolls to follow the selected folder. Use Up/Down, or the mouse wheel in terminals that translate alternate-screen scrolling into arrow keys. Detailed warnings appear after exiting the picker.
