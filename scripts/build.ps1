<# Builds the whole solution. Usage: powershell -ExecutionPolicy Bypass -File scripts\build.ps1 [-Configuration Release] #>
param([string]$Configuration = "Debug")
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
dotnet build "$Root\AiBrowserBridge.sln" -c $Configuration -nologo
exit $LASTEXITCODE
