# Cleanup Utility

A small, portable Windows app that finds what is filling your drive and helps you get the space back.

**Status: preview 0.1, read-only.** Scanning, the Space Explorer, junk detection and recommendations work. Cleaning, auto-clean and snapshots are next; the Clean and Remove buttons are disabled until then.

## What it does

- **Space Explorer:** every folder on a drive, sorted by size, with a share-of-parent bar. Skips junctions so nothing is counted twice, and counts OneDrive online-only files as 0 bytes because they use no disk space.
- **Junk:** caches and temp files that apps and Windows rebuild by themselves (temp folders, browser caches, shader caches, crash dumps, Windows Update downloads, developer package caches, Recycle Bin). Files changed in the last day are left alone.
- **Recommendations:** larger files and folders scored 0–100 from:
  - size
  - when it was last used: creation, change and access times, plus Explorer's Recent Items (access times are used only when Windows is recording them)
  - what kind of file it is: installers, archives already extracted next to themselves, disk images, logs and dumps, videos
  - where it lives: Downloads raises the score; personal folders and cloud-synced folders lower it and raise the risk
  - exact duplicates, by size, then a quick hash, then a full SHA-256
  - stale developer build folders: `node_modules`, Rust `target`, .NET `bin`/`obj`, Gradle, Unity `Library`, Godot `.godot`, Python venvs, in projects untouched for 30 days or more
- **Never recommended:** Windows, Program Files, ProgramData, AppData, Recovery, system files, anything inside an installed app or game folder, virtual disks, mail stores, databases, password vaults and keys.

## Planned

- **Auto Clean:** runs the junk rules without asking, on demand, on a schedule or when disk space runs low.
- **Snapshots:** every cleanup is recorded. Junk cleanups keep a list of what was removed. Anything else you remove goes to a compressed vault on the same drive for 14 days, restorable to its original path, then purged.

## Build

Requires the .NET 8 SDK.

```
dotnet build -c Release
dotnet publish src/CleanupUtility.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

The published `CleanupUtility.exe` needs the .NET 8 Desktop Runtime; Windows offers to install it on first run if it is missing.

`cleanup-cli <drive-or-folder>` (in `src/CleanupUtility.Cli`) prints the same report as text, for testing.
