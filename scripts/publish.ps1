<#
Produces a self-contained, x64 folder build in artifacts\publish\AiBrowserBridge (app + bridge CLI side by side).
No installer, no system-wide changes: copy the folder anywhere and run AiBrowserBridge.exe.
The Microsoft Edge WebView2 Runtime must be present on the target machine (it ships with Windows 11).
Code signing is not done here; see docs\packaging.md.
#>
param([string]$Runtime = "win-x64", [switch]$Zip)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Out = "$Root\artifacts\publish\AiBrowserBridge"
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
foreach ($p in "src\Bridge.Desktop\Bridge.Desktop.csproj", "src\Bridge.AgentCli\Bridge.AgentCli.csproj") {
    dotnet publish "$Root\$p" -c Release -r $Runtime --self-contained true -o $Out -nologo -p:DebugType=none
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
Copy-Item "$Root\README.md", "$Root\docs" -Destination $Out -Recurse -Force
Copy-Item "$Root\samples" -Destination $Out -Recurse -Force
if ($Zip) {
    $zipPath = "$Root\artifacts\AiBrowserBridge-$Runtime.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath }
    Compress-Archive -Path "$Out\*" -DestinationPath $zipPath
    Write-Host "Wrote $zipPath"
}
Write-Host "Published to $Out"
