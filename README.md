# Reclaimer

Take your disk space back. Reclaimer is a small, portable Windows disk cleaner: it finds what is filling your drives, cleans junk automatically, and lets you undo any cleanup.

*(Called "Cleanup Utility" up to version 0.2. On first start, the new version moves its data folder over and removes the old scheduled task, and existing snapshots keep working.)*

**Runs 100% offline.** No accounts, no telemetry, no network access. Every build is checked automatically to prove it; see [PRIVACY.md](PRIVACY.md).

## What it does

### See what is using space
- **Every drive:** internal drives and plugged-in USB sticks or SD cards, one at a time or **All drives** together, which are scanned in parallel. Network drives are left out because they can be shared with other people. Windows installation USBs are detected, and their installer files are protected.
- **Space Explorer:** every folder, sorted by size, with a squarified **treemap**. Colors show file kind; double-click to zoom; right-click to open or remove. Skips junctions so nothing is counted twice. Counts OneDrive online-only files as 0 bytes, since they use no disk space.
- **Largest Files:** the biggest files on the drive, searchable, with last-used dates.
- **Open file location:** the folder button on each row of Largest Files and Recommendations (or right-click) opens File Explorer with the item selected, so you can look for yourself. Right-click also offers **Copy path**, and Junk rows can open their cache folder.
- **File Types:** every file grouped by extension, with size, share and count.
- **Export CSV** of every folder and large file.

### Clean junk, hands-free
- **Junk rules** cover temp folders, app caches (VS Code, Discord, Slack, Teams), iPhone and iPad update files left by iTunes, Mac leftovers on USB drives, GPU shader caches, crash dumps, Windows Update downloads, Delivery Optimization, developer package caches and the Recycle Bin. Files changed recently are always left alone, and files in use are skipped. **Web browsers are never touched**: no rule reaches into a browser's folders or its updater, and browser folders are never listed as leftovers.
- **Clean junk now** is one click on the Overview. It covers the drive you scanned (or all drives), and so does the Junk page.
- **Auto Clean** runs through Windows Task Scheduler. It runs daily or weekly, plus 10 minutes after you sign in whenever free space is low. It runs at background priority and never on battery, and missed runs catch up when the PC is back on. A notification shows what was freed, with a link to undo. Optionally, it also moves high-scoring, low-risk recommendations to the vault.
- **You choose the drives** Auto Clean may clean, on the Overview card or in Settings. Internal drives start ticked and USB drives don't. Drives are remembered by their volume ID, not their letter, so a different USB stick that gets the same letter is never cleaned.
### Recommendations, with your approval
Larger files and folders are scored 0–100 from:
- size
- last use: creation, change and access times, plus Explorer's Recent Items
- kind: installers, archives already extracted next to themselves, disk images, logs and dumps
- location: Downloads raises the score; personal and cloud-synced folders lower it and raise the risk
- exact duplicates, by size, then a quick hash, then a full SHA-256. Reading files for this never changes their last-used date.
- stale build folders: `node_modules`, Rust `target`, .NET `bin`/`obj`, Gradle, Unity `Library`, Godot `.godot`, Python venvs
- folders left by uninstalled programs: top-level folders in AppData\Roaming and AppData\Local whose name matches nothing installed (the Uninstall list, Program Files, ProgramData, Start menu, Store apps and running programs). They must also be unchanged for 6 months, be at least 50 MB and hold no program files. They are always medium risk, so Auto Clean never takes them, and every condition is checked again at the moment of removal.

**Ticking rows:** **Tick all low-risk**, **Tick all high-risk** and **Tick all** tick only the rows the filters show. Shift-click a row to tick or untick it, or hold Shift and drag over several; dragging back toward where you started puts rows back as they were. You can also highlight rows and right-click **Tick selected** or **Untick selected**. Shift-click, Shift-drag and the right-click options work on the Junk page too.

**Never recommended:** Windows, Program Files, ProgramData, AppData (apart from leftover folders as above), Recovery, system files, anything inside an installed app or game folder, virtual disks, mail stores, databases, password vaults and keys.

### Everything is undoable
- **Snapshots:** every cleanup is recorded. **Undo** appears right after each cleanup, and restore works from the Snapshots page.
- **Vault:** cleaned items are *moved*, not deleted, into a vault on the same drive. Moving is an instant rename, never a copy. The vault is shrunk with NTFS compression, and items are deleted for good after their keep period. The defaults are 2 days for junk and 14 days for removed files; both are adjustable.
- If a drive gets nearly full, the oldest vault items are emptied early.
- **Safety checks at the moment of removal:** drives, main user folders, Windows and program folders, links, system files, the vault and the app itself can never be removed, whatever the scan said.
- Emptying the Recycle Bin is the one permanent action. It is never pre-selected, it asks first, and Auto Clean skips it by default.

### Tools
- **Move to a new PC:** copies your Desktop, Documents, Pictures, Music, Videos, Downloads and any folders you add to a USB stick or external drive, with a checksum for every file. It also writes a checklist of the programs installed, since programs have to be reinstalled. On the new PC, **Load files onto this PC** puts each folder back in its place. Every file is checked against its checksum, files already there are skipped, and nothing is ever overwritten: a different file with the same name is kept beside the original, marked "(from OLD-PC)". OneDrive online-only files are left out instead of being downloaded.
- **Format a drive** and **Make a bootable USB from an ISO** erase a drive, so they never offer the drive Windows runs from, the drive Reclaimer runs from, or internal drives. You must type the drive letter to confirm, and Windows asks for administrator approval. The drive is checked again just before it is touched. Linux-style ISOs are written as is and read back to check them. Windows ISOs get a FAT32 stick that starts on both new and older PCs, and an install.wim over 4 GB is split. Everything uses tools built into Windows (diskpart, DISM, bootsect), with no downloads.

### Looks
- A welcome screen at every launch; the first scan runs behind it.
- Light and dark themes, switched with the sun/moon button beside the app name (always visible). **Settings** also offers **Match Windows**, which follows your Windows setting live. Dropdowns, text boxes and scroll bars follow the theme.
- No Windows title bar: the app runs edge to edge with its own minimize, maximize and close buttons. Drag the window by its top strip (double-click it to maximize) and resize it from any edge as usual.
- Slim scroll bars that stay faint until you point at a list, and widen when you grab them.

## Build

Requires the .NET 8 SDK.

```
dotnet build -c Release
dotnet publish src/CleanupUtility.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o publish
```

`Reclaimer.exe` is a single portable file (about 600 KB). It needs the .NET 8 Desktop Runtime; Windows offers to install it on first run if it is missing.

### Checks

```
reclaimer-cli --verify-offline src/CleanupUtility.App/bin/Release/net8.0-windows   # proves no network access
set CLEANUP_UTILITY_DATA=%TEMP%\cu-test
reclaimer-cli --self-test %USERPROFILE%\cu-selftest                               # vault, transfer and ISO-writer checks on throwaway files (erases no drive)
reclaimer-cli C:\                                                                  # text report, deletes nothing
```

The source projects keep their original `CleanupUtility.*` names; only the app, the CLI and what you see were renamed.

The icon is drawn by `src/CleanupUtility.App/Assets/make-icon.ps1`:

```
powershell -File make-icon.ps1 -OutIco app.ico -PreviewPng logo.png
```

## Roadmap
- Direct NTFS file-table (MFT) reading when run as administrator, for WizTree-class scan speed
- Real size on disk (compression, sparse files, hard links)
- Saved scans that load instantly, refreshed in the background from the NTFS change journal
- More junk rules: Steam, Epic, Adobe, Office, Teams (new), Windows Store app caches

## Contributing
This project doesn't accept code contributions, but bug reports and suggestions are welcome in [Issues](https://github.com/gavenjp/cleanup-utility/issues).

## License
Copyright (C) 2026 Gaven Padgett

Reclaimer is free software under the [GNU General Public License v3.0](LICENSE). You may use, study, change and share it. If you share a changed version, it must also be under the GPL with its source code available. It comes with no warranty; see the license for details.
