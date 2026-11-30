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

The version is set in `Directory.Build.props` (`<Version>`) and reported by `bridge status` and in the audit `app.started` event.
