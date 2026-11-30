<#
Runs unit, integration and UI (view-model / window) tests. Results (TRX) go to artifacts\test-results.
Add -E2E to also run the live end-to-end demo against the local test site (needs an interactive desktop).
#>
param([string]$Configuration = "Debug", [switch]$E2E)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Results = "$Root\artifacts\test-results"
dotnet test "$Root\AiBrowserBridge.sln" -c $Configuration -nologo --logger "trx" --results-directory $Results
$code = $LASTEXITCODE
if ($E2E -and $code -eq 0) {
    & "$PSScriptRoot\e2e-demo.ps1" -NoBuild
    $code = $LASTEXITCODE
}
exit $code
