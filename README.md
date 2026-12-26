## 💡 The purpose

As you and your agents code, compile and run, your **source folders** inevitably start to **accumulate artifacts that take up space**. Of course, you can use `git clean` per repository, or let your agent clean up after itself through its UI or instructions. Or...

👉 Use this simple CLI tool to **bulk-clean build artifacts** and other git-ignored files across **multiple repos at once**.

<img width="862" height="358" alt="buildup" src="https://github.com/user-attachments/assets/cf749050-5ad1-4094-8df6-4cc75f7e6ee9" />

## 📦 Installation & usage

1. [Download](https://github.com/okisioli/buildup/releases) the latest release for your platform
2. Add the executable to your PATH
3. From a folder containing your source code, type `buildup`
4. The app **scans the current and child folders for repositories** and counts the amount of space you can save
5. Follow the on-screen instructions to mark and clean folders of your choice

### ➕ Bonus tip

Don't forget about any **worktrees** and separate checkouts you might have. Especially if you're working with agents, they might be leaving a lot of stale binaries and artifacts in their private folders (such as `.codex`). As any Git checkout, those are safe to clean too.
