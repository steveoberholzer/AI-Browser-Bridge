<#
.SYNOPSIS
  Publishes AI Browser Bridge (desktop app + bridge CLI) as a self-contained build. No installer, no system-wide changes.

.DESCRIPTION
  Default: a folder build in artifacts\publish\AiBrowserBridge that keeps its data in %LOCALAPPDATA%\AiBrowserBridge.

  -Portable: a portable build in artifacts\publish\AiBrowserBridge-portable:
    - AiBrowserBridge.exe and bridge.exe as single-file executables (no .NET install needed).
    - AiBrowserBridge.portable marker: all data (profiles, cookies, knowledge, audit, CLI tokens) goes to .\data
      beside the executables instead of %LOCALAPPDATA%.
    - "Bridge Shell.cmd": opens PowerShell with bridge.exe on PATH (for you or an agent).
    - Optional -WebView2Runtime <folder>: copies an extracted Fixed Version WebView2 runtime into .\webview2 so the
      build also runs on machines without the Evergreen runtime. Not downloaded by this script.

  The Microsoft Edge WebView2 Runtime must otherwise be present on the target machine (it ships with Windows 11).
  Code signing is not done here; see docs\packaging.md.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Portable -Zip
#>
param(
    [string]$Runtime = "win-x64",
    [switch]$Zip,
    [switch]$Portable,
    [string]$WebView2Runtime
)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Name = if ($Portable) { "AiBrowserBridge-portable" } else { "AiBrowserBridge" }
$Out = "$Root\artifacts\publish\$Name"
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }

$extra = @("-p:DebugType=none")
if ($Portable) {
    # Single-file executables keep the portable folder tidy; native libraries (WPF, WebView2 loader, SQLite) are
    # extracted on first start to %TEMP%\.net, as the .NET single-file host does.
    $extra += "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true"
}
foreach ($p in "src\Bridge.Desktop\Bridge.Desktop.csproj", "src\Bridge.AgentCli\Bridge.AgentCli.csproj") {
    dotnet publish "$Root\$p" -c Release -r $Runtime --self-contained true -o $Out -nologo @extra
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
Get-ChildItem $Out -Filter "*.xml" | Remove-Item   # package API docs, not needed at run time
Copy-Item "$Root\README.md", "$Root\AGENTS.md", "$Root\CLAUDE.md" -Destination $Out -Force
Copy-Item "$Root\docs", "$Root\samples" -Destination $Out -Recurse -Force

# Version for file names: from the published app (version + build number stamped by Directory.Build.targets).
$fileVersion = (Get-Item "$Out\AiBrowserBridge.exe").VersionInfo.FileVersion
$label = if ($fileVersion) { "-$fileVersion" } else { "" }

if ($Portable) {
    Set-Content -Path "$Out\AiBrowserBridge.portable" -Encoding UTF8 -Value @(
        "This file switches AI Browser Bridge to portable mode: all data is kept in the 'data' folder next to it.",
        "Delete this file to use %LOCALAPPDATA%\AiBrowserBridge instead.")

    Set-Content -Path "$Out\Bridge Shell.cmd" -Encoding ASCII -Value @'
@echo off
rem Opens PowerShell with this folder's bridge.exe on PATH. Set AIBB_AGENT per agent (e.g. claude, codex).
start "AI Browser Bridge shell" powershell -NoExit -NoLogo -Command "$env:Path = '%~dp0' + ';' + $env:Path; Write-Host 'bridge.exe from %~dp0 is on PATH for this window.'; Write-Host 'Pair an agent:  $env:AIBB_AGENT = \"codex\"; bridge pair --name \"Codex\"'; Write-Host 'Check:          bridge health'"
'@

    Set-Content -Path "$Out\README-PORTABLE.md" -Encoding UTF8 -Value @"
# AI Browser Bridge, portable edition ($fileVersion)

No installation and no admin rights needed. Unzip anywhere you can write to, for example a folder in your profile
or a USB drive, and run **AiBrowserBridge.exe**.

## What's where

| Item | Purpose |
|---|---|
| ``AiBrowserBridge.exe`` | The desktop app (operator browser) |
| ``bridge.exe`` | The agent CLI. It finds the app through the ``data`` folder next to it. |
| ``Bridge Shell.cmd`` | Opens PowerShell with ``bridge`` on PATH |
| ``AiBrowserBridge.portable`` | Turns on portable mode. Delete it to use ``%LOCALAPPDATA%\AiBrowserBridge``. |
| ``data\`` | Created on first start: profiles, browser sessions, knowledge, audit log, CLI tokens, settings |
| ``webview2\`` | Optional. A Fixed Version WebView2 runtime for machines without the Evergreen runtime. |

## Requirements

- Windows 10 1809+ or Windows 11, x64.
- Microsoft Edge WebView2 Runtime (built into Windows 11), unless a ``webview2`` folder is included.

## Connecting an agent (Claude Code, Codex)

Put this folder on the agent's PATH (or use ``Bridge Shell.cmd``), then in the agent's shell:

``````powershell
`$env:AIBB_AGENT = "codex"        # one token slot per agent
bridge health
bridge pair --name "Codex"        # approve the 6-digit code in the app: Diagnostics > Agents
``````

## Moving the folder

- **To another folder on the same PC:** everything keeps working. Close the app first.
- **To another PC or Windows user:** profiles, knowledge and the audit log come along, but saved sign-ins and CLI
  tokens don't. They are protected with Windows DPAPI for the original user and machine. Sign in again and re-pair
  agents (``bridge pair``).

## Security notes

- The ``data`` folder holds browser sessions (cookies) for customer systems and the audit log. Treat the whole folder
  like a credential store. Don't leave it on a shared or unencrypted drive (use BitLocker To Go on USB drives).
- On NTFS the ``data`` folder is restricted to your Windows account. FAT/exFAT drives can't hold permissions, so
  anyone with the drive can read it.
- ``data\settings\org-restrictions.json`` works as in the installed build, but in portable mode the user controls the
  folder, so treat it as guidance rather than enforcement.

Full documentation: ``README.md`` and ``docs\``.
"@

    if ($WebView2Runtime) {
        if (-not (Test-Path "$WebView2Runtime\msedgewebview2.exe")) { throw "No msedgewebview2.exe in $WebView2Runtime (expected an extracted Fixed Version runtime folder)." }
        Copy-Item $WebView2Runtime -Destination "$Out\webview2" -Recurse -Force
        Write-Host "Bundled WebView2 runtime from $WebView2Runtime"
    }
}

if ($Zip) {
    $zipPath = "$Root\artifacts\$Name-$Runtime$label.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath }
    Compress-Archive -Path "$Out\*" -DestinationPath $zipPath
    Write-Host ("Wrote $zipPath ({0:N0} MB)" -f ((Get-Item $zipPath).Length / 1MB))
}
Write-Host "Published to $Out"
