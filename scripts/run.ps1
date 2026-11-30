<#
Starts the deterministic local test site (http://127.0.0.1:5199) and the desktop app.
  -NoSite        start only the app
  -Isolated      use a throw-away data folder instead of %LOCALAPPDATA%\AiBrowserBridge
#>
param([string]$Configuration = "Debug", [switch]$NoSite, [switch]$Isolated)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
dotnet build "$Root\AiBrowserBridge.sln" -c $Configuration -nologo -v q
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if ($Isolated) {
    $env:AIBB_DATA_DIR = Join-Path $env:TEMP ("aibb-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
    Write-Host "Using throw-away data folder $env:AIBB_DATA_DIR (set the same AIBB_DATA_DIR for the bridge CLI)"
}
if (-not $NoSite) {
    Start-Process -FilePath "$Root\tests\Bridge.TestSite\bin\$Configuration\net10.0\Bridge.TestSite.exe" -ArgumentList "--port=5199" -WindowStyle Minimized
    Write-Host "Test site: http://127.0.0.1:5199"
}
Start-Process -FilePath "$Root\src\Bridge.Desktop\bin\$Configuration\net10.0-windows\AiBrowserBridge.exe"
Write-Host "CLI: $Root\src\Bridge.AgentCli\bin\$Configuration\net10.0-windows\bridge.exe  (try: bridge health)"
