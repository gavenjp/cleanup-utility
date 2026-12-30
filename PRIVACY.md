# Privacy

**Reclaimer runs entirely on your PC. It cannot send anything anywhere.**

- No accounts, sign-ins or licence keys
- No telemetry, analytics or crash reporting
- No ads
- No update checks or downloads
- No network connections of any kind

## How you can verify this

This is checked on every build, not just promised.

`reclaimer-cli --verify-offline <build folder>` reads the compiled app and fails if it finds any of these:

- a reference to a .NET networking library: HTTP, sockets, web requests, WebSockets, mail, DNS, ping and others
- a call into a Windows networking DLL: `wininet`, `winhttp`, `ws2_32`, `urlmon` and others
- a web address anywhere in the app's strings. XML namespace names such as `http://schemas.microsoft.com/...` are the only exception; they are identifiers and are never fetched.

The GitHub Actions workflow in `.github/workflows/ci.yml` runs this check on every push, along with the vault safety self-test. You can also run it yourself on any copy of the app.

The only other programs the app starts are on your PC:

- `explorer.exe`, to show a file you asked to see
- `notepad.exe`, to open the activity log
- `schtasks.exe`, to turn Auto Clean on or off

## What it stores, all on your PC

Everything is in `%LOCALAPPDATA%\Reclaimer` (versions before the rename used `%LOCALAPPDATA%\CleanupUtility`; it is renamed automatically):

| File | What it is |
|---|---|
| `settings.json` | Your settings |
| `snapshots\*.json` | A list of what each cleanup removed, so it can be undone |
| `activity.log` | A plain-text log of every cleanup, restore and purge |
| `vault\` | Cleaned items waiting out their keep period, compressed |

If you clean files on another drive, that drive gets a hidden `.cleanup-vault` folder at its root, so moving files never means copying them across drives.

**Settings and privacy > Remove everything this app stored** deletes all of the above and the scheduled task. The app itself is a single file; delete it whenever you like.
