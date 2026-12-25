# Usage

- // TO BE ADDED

## Publishing a release

Set `<Version>` in `SRC/Buildup.Cli/Buildup.Cli.csproj` and merge the version
bump into `main`. On GitHub, open **Actions → Release → Run workflow** and
select `main`. The workflow uses the version from the selected commit and
publishes six Native AOT archives after their smoke checks pass. It tags that
commit as `v<Version>`. A successful run publishes a release.

# Behavior

- If the current folder is a repo root, Buildup scans that repo. It preserves nested repos. To clean a nested repo, run Buildup from inside it.
- If the current folder is inside a repo, such as `C:\work\app\src`, Buildup walks up to `C:\work\app` and scans the whole repo, including folders alongside src.
- If the current folder has no containing repo, Buildup can check parents all the way to file system root for a `.git` marker. If it finds none, it scans for repos under the original folder and ends discovery along each branch at the first repo. The upward check stops if it reaches a symlink or junction.
- Folder sizes are estimates. Buildup measures ignored-file metadata and publishes accumulated repository totals without building deletion inventories. Link and nested-repository boundaries are protected during estimation. Git can reject an inaccessible or untrusted repository while listing ignored files; that repository is skipped.
- Press Delete to toggle the focused folder and Esc to clear all marks. Marks persist as you move through the tree. A marked folder initially includes its descendants. Expand it and press Delete on a marked child to exclude that branch. Red names show fully marked branches. A partially marked parent loses its red highlight, and the status strip totals only the included repositories.
- After estimates finish, press Enter to check the marked batch. Buildup validates repository roots and Git metadata, inventories eligible files, and checks which ignored directories can become empty. You can add or remove marks during verification and after the batch becomes ready. Newly marked repositories are checked automatically, and existing checks still count for repositories that stay marked. When the strip shows the checked size for the current batch, press Enter again to confirm deletion and lock the marks.
- Confirming permanently deletes eligible ignored files of any age and removes ignored directories only when empty. Buildup rechecks Git rules, limits deletion to the paths captured during cleanup preparation, and preserves tracked files, Git metadata, symlinks, and junctions. Files created after preparation are left for a later cleanup. The progress bar counts files processed across the batch. You can browse the tree during cleanup and mark or start another batch once it finishes.

- The interactive tree starts with discovered repositories and their ancestor folders, then removes branches with no estimated candidates as counting finishes. Estimates rotate across top-level folders, with one repository per folder active and up to four workers (limited by available processors). Cleanup preparation covers the marked branches.
- Repository discovery shows the folder count and current folder near the bottom of the terminal. The cleanup picker shows the absolute scan root above the tree when space permits. The tree fits the terminal height and scrolls to follow the selected folder. Use Up/Down, or the mouse wheel in terminals that translate alternate-screen scrolling into arrow keys. Completed rows stay visible and keyboard navigation skips them. Detailed warnings appear after exiting the picker.
