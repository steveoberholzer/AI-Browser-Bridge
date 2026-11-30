# Packaging and deployment (Windows)

## What gets shipped

`scripts\publish.ps1` produces a **self-contained, x64 folder build** in `artifacts\publish\AiBrowserBridge`
(about 165 MB). It holds `AiBrowserBridge.exe` (the desktop app), `bridge.exe` (the agent CLI), the docs and the
samples. Add `-Zip` for `artifacts\AiBrowserBridge-win-x64.zip`. No .NET installation is needed on the target machine.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Zip
```

Tested: the publish completes and both executables are produced. The published CLI runs (`bridge help`). A full
installer, MSIX package and code signing are **not** produced by this repository (see below).

## Portable edition

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Portable -Zip
```

This produces `artifacts\AiBrowserBridge-portable-win-x64-<version>.zip` (about 97 MB). Unzip it anywhere and run
`AiBrowserBridge.exe`. No install, no admin rights and no .NET are needed.

- **Two single-file executables:** `AiBrowserBridge.exe` and `bridge.exe`. Their native libraries are extracted to
  `%TEMP%\.net` on first start.
- **`AiBrowserBridge.portable` marker.** With it, all data (profiles, browser sessions, knowledge, audit log, CLI
  tokens, settings) lives in `.\data` beside the executables instead of `%LOCALAPPDATA%`. Delete the marker to go back.
  `AIBB_DATA_DIR` still overrides both.
- **Finding the right app.** The app and the CLI share one resolver (`src/Shared/DataRootResolver.cs`), so the
  `bridge.exe` in the portable folder talks to the portable app, even when an installed copy is running too. Each
  copy picks its own free port.
- **`Bridge Shell.cmd`** opens PowerShell with that folder's `bridge` on PATH.
- **`README-PORTABLE.md`** covers usage, moving the folder and security.
- **Optional `-WebView2Runtime <folder>`:** copies an extracted Fixed Version WebView2 runtime into `.\webview2`. The
  app then uses it instead of the installed Evergreen runtime. The script doesn't download it; get it from Microsoft.
  It adds about 150 to 200 MB. This option is untested.

Caveats:
- Saved sign-ins (WebView2 cookies) and CLI tokens are DPAPI-protected for the Windows user and machine, so they
  don't carry over to another PC or user. Profiles, knowledge and the audit log do.
- On FAT/exFAT drives the user-only permissions can't be applied; the app carries on without them.
- In portable mode `data\settings\org-restrictions.json` is under the user's control. It is guidance, not
  enforcement.

Tested:
- Unzipped to a fresh folder and started while the regular build was also running: separate ports (9876 and 9877).
- `data\` was created beside the executables.
- The portable `bridge.exe` paired with the portable app, and its token was stored in `data\secrets`, not
  `%LOCALAPPDATA%`.
- The status bar shows "portable".

## Target machine requirements

- Windows 10 1809+ or Windows 11, x64.
- **Microsoft Edge WebView2 Runtime (Evergreen).** Included with Windows 11 and most managed Windows 10 machines. If
  it's missing, the app says so at start-up and exits. Install it from Microsoft (requires admin, so it's not done
  by this app) or deploy it with your software distribution tool.
- No admin rights are needed to run. Data goes to `%LOCALAPPDATA%\AiBrowserBridge`.

## Installing for a user

1. Copy or unzip the folder to, for example, `%LOCALAPPDATA%\Programs\AiBrowserBridge`.
2. Optional: add that folder to the user `PATH` so agents can run `bridge`.
3. Optional: create a Start-menu shortcut to `AiBrowserBridge.exe`.
4. Optional (IT): deploy `org-restrictions.json` to `%LOCALAPPDATA%\AiBrowserBridge\settings\`, read-only for the
   user (see docs/security.md).

To uninstall, delete the program folder. To remove all data too, including browser sessions, the knowledge base and
the audit log, delete `%LOCALAPPDATA%\AiBrowserBridge`. Export the audit log first if you need it.

## Options not implemented here

| Option | Notes |
|---|---|
| Code signing | Sign both executables (`signtool sign /fd SHA256 /tr <timestamp-url> /td SHA256 ...`) with your organisation's certificate. Unsigned builds may trigger SmartScreen. |
| MSIX | Possible with a Windows Application Packaging Project or `makeappx`. MSIX redirects `%LOCALAPPDATA%` writes into the package container; this is untested with WebView2 user-data folders. |
| MSI / Intune | Wrap the folder with your usual tooling (WiX, Intune Win32 app). Install per user, because data is per user. |
| Framework-dependent build | `dotnet publish -c Release -r win-x64 --self-contained false` gives a much smaller output but needs the .NET 10 Desktop Runtime installed. |
| ARM64 | `scripts\publish.ps1 -Runtime win-arm64`. Not tested. |

## Versioning

The version is set in `Directory.Build.props` (`<Version>`). `Directory.Build.targets` stamps the desktop app and the
CLI with a **build number**: the git commit count by default, or `-p:BuildNumber=<n>` from CI. The file version becomes
`<Version>.<BuildNumber>`, the SDK appends the commit hash to the informational version, and builds containing
uncommitted changes to tracked files are marked "+ local changes".

The version, build number and commit are shown on the start-up splash screen and in the status bar, listed under
Diagnostics, returned by `/status` (`bridge.version`, `bridge.build`, `bridge.commit`), and written to the log on start.

## App icon

`src/Bridge.Desktop/Assets/app.ico` (16 to 256 px) and `logo-256.png` are generated by `scripts/make-icon.ps1`, which
renders the vector logo with WPF. Re-run it after changing the design; the outputs are committed.
