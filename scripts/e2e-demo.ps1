<#
.SYNOPSIS
  End-to-end demo and verification of AI Browser Bridge against the local test site (never a live system).

.DESCRIPTION
  Starts the deterministic test site and the desktop app with an isolated, throw-away data folder, then drives the
  real app: the agent side through the `bridge` CLI, the operator side through Windows UI Automation (the same
  buttons a person would click). Each step prints PASS/FAIL; results are written to artifacts\e2e-results.json.

  Requires an interactive desktop session (UI Automation and the WebView2 window need a visible desktop).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\e2e-demo.ps1
  powershell -ExecutionPolicy Bypass -File scripts\e2e-demo.ps1 -NoBuild -KeepRunning
#>
param(
    [switch]$NoBuild,
    [switch]$KeepRunning,
    [string]$DataDir = (Join-Path $env:TEMP ("aibb-e2e-" + [guid]::NewGuid().ToString("N").Substring(0, 8))),
    [int]$SitePort = 5199,
    # Run only the setup steps plus steps whose name matches this pattern (results aren't saved).
    [string]$Only
)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Config = "Debug"
$Site = "http://127.0.0.1:$SitePort"
$Results = New-Object System.Collections.ArrayList

if (-not $NoBuild) {
    Write-Host "Building..." -ForegroundColor Cyan
    dotnet build "$Root\AiBrowserBridge.sln" -c $Config -nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
}
$AppExe = "$Root\src\Bridge.Desktop\bin\$Config\net10.0-windows\AiBrowserBridge.exe"
$SiteExe = "$Root\tests\Bridge.TestSite\bin\$Config\net10.0\Bridge.TestSite.exe"
$B = "$Root\src\Bridge.AgentCli\bin\$Config\net10.0-windows\bridge.exe"
$Out = Join-Path $DataDir "cli-out"
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$env:AIBB_DATA_DIR = $DataDir
$env:AIBB_AGENT = "demo"
$env:AIBB_NO_SHELL_OPEN = "1" # session reports are written but not opened in a browser

# ---------------------------------------------------------------- helpers
function Step([string]$Name, [scriptblock]$Body) {
    if ($Only -and $Name -notmatch $Only -and $Name -notmatch '^(Unauthenticated|Pairing|Agent can observe|Actions require|Start task)') { return }
    $ok = $false; $detail = ""
    try {
        $out = @(& $Body); $r = if ($out.Count) { $out[-1] } else { $null }
        $ok = $r -is [bool] -and $r
        $detail = ($out | Where-Object { $_ -is [string] }) -join "; "
    }
    catch { $detail = $_.Exception.Message }
    [void]$Results.Add([pscustomobject]@{ step = $Name; pass = $ok; detail = $detail })
    if ($ok) { Write-Host "PASS  $Name" -ForegroundColor Green } else { Write-Host "FAIL  $Name  $detail" -ForegroundColor Red }
}

function Quote([string]$a) { if ($a -match '[\s"]') { '"' + ($a -replace '"', '\"') + '"' } else { $a } }

# Runs the CLI synchronously; returns @{ Exit; Json }.
function Bridge([string[]]$CliArgs) {
    $ErrorActionPreference = "Continue" # PowerShell 5.1 turns native stderr lines into errors under "Stop"
    $raw = & $B @CliArgs 2>$null | Out-String
    $json = $null; try { $json = $raw | ConvertFrom-Json } catch { }
    [pscustomobject]@{ Exit = $LASTEXITCODE; Json = $json; Raw = $raw }
}

# Starts the CLI in the background (for actions that wait for the operator).
function Start-BridgeAsync([string[]]$CliArgs) {
    $file = Join-Path $Out ([guid]::NewGuid().ToString("N") + ".json")
    $p = Start-Process -FilePath $B -ArgumentList (($CliArgs | ForEach-Object { Quote $_ }) -join " ") -NoNewWindow -PassThru -RedirectStandardOutput $file -RedirectStandardError "$file.err"
    $null = $p.Handle # PowerShell only reports ExitCode if the handle was opened while the process ran
    [pscustomobject]@{ Process = $p; File = $file }
}
function Wait-Bridge($h, [int]$Seconds = 60) {
    if (-not $h.Process.WaitForExit($Seconds * 1000)) { $h.Process.Kill(); throw "CLI did not finish" }
    $raw = Get-Content $h.File -Raw
    [pscustomobject]@{ Exit = $h.Process.ExitCode; Json = ($raw | ConvertFrom-Json); Raw = $raw }
}

# Starts `bridge mcp` with real stdio pipes (the way an MCP client launches it).
function Start-Mcp {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $B; $psi.Arguments = "mcp"; $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false) # a BOM would show up as U+FEFF
    $p = [System.Diagnostics.Process]::Start($psi)
    $p.StandardInput.AutoFlush = $true
    $null = $p.StandardError.ReadToEndAsync() # drain diagnostics
    $p
}
function Send-Mcp($p, [int]$Id, [string]$Method, $Params) {
    $msg = @{ jsonrpc = "2.0"; method = $Method }
    if ($Id -gt 0) { $msg.id = $Id }
    if ($null -ne $Params) { $msg.params = $Params }
    $p.StandardInput.Write(($msg | ConvertTo-Json -Depth 10 -Compress) + "`n")
}
function Read-Mcp($p, [int]$Id) {
    while ($true) {
        $task = $p.StandardOutput.ReadLineAsync()
        if (-not $task.Wait(90000)) { throw "No MCP response for id $Id" }
        $line = $task.Result
        if ($null -eq $line) { throw "MCP server closed stdout" }
        $script:McpLines += $line
        $m = $line | ConvertFrom-Json
        if ($m.id -eq $Id) { return $m }
    }
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Keys {
  [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  public static void Pause() { keybd_event(0x13, 0x45, 0, UIntPtr.Zero); keybd_event(0x13, 0x45, 2, UIntPtr.Zero); }
}
"@
$A = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]
function Main-Window {
    $c = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, "AI Browser Bridge")
    for ($i = 0; $i -lt 60; $i++) { $w = $A::RootElement.FindFirst($TS::Children, $c); if ($w) { return $w }; Start-Sleep -Milliseconds 500 }
    throw "Main window not found"
}
function Find-Ui([string]$Id, [int]$TimeoutSec = 10, [int]$Index = 0, [string]$Name) {
    $prop = if ($Name) { $A::NameProperty } else { $A::AutomationIdProperty }
    $val = if ($Name) { $Name } else { $Id }
    $cond = New-Object System.Windows.Automation.PropertyCondition($prop, $val)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    do {
        $all = (Main-Window).FindAll($TS::Descendants, $cond)
        if ($all.Count -gt $Index) { return $all[$Index] }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    throw "UI element '$val' not found"
}
function Invoke-Ui([string]$Id, [int]$TimeoutSec = 10) { (Find-Ui $Id $TimeoutSec).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 300 }
function Select-Ui([string]$Id) { (Find-Ui $Id).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 400 }
function Set-Ui([string]$Id, [string]$Value) { (Find-Ui $Id).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Value) }
function Toggle-Ui([string]$Id) { (Find-Ui $Id).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
function Choose-Ui([string]$Id, [string]$Item) {
    $el = Find-Ui $Id
    $ec = $el.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern); $ec.Expand(); Start-Sleep -Milliseconds 300
    $it = $el.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $Item)))
    $it.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); $ec.Collapse(); Start-Sleep -Milliseconds 300
}
function First-ListItem([string]$ListId) {
    $l = Find-Ui $ListId
    $deadline = (Get-Date).AddSeconds(10)
    do { $i = $l.FindFirst($TS::Children, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))); if ($i) { break }; Start-Sleep -Milliseconds 300 } while ((Get-Date) -lt $deadline)
    $i.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 500
}
function Ui-Text([string]$Id) { (Find-Ui $Id).Current.Name }
function Find-Dialog([string]$Title, [int]$TimeoutSec = 10) {
    $c = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $Title)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    do {
        $d = (Main-Window).FindFirst($TS::Children, $c); if (-not $d) { $d = $A::RootElement.FindFirst($TS::Children, $c) }
        if ($d -and $d.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $d = $null }
        if ($d) { return $d }; Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    throw "Dialog '$Title' not found"
}
function Contacts { ((Invoke-RestMethod "$Site/api/contacts") | ForEach-Object { $_.lastName }) -join "," }
function Approve-Next { Invoke-Ui "ApproveYes" 20 }
# For actions whose risk may or may not need approval (e.g. unrecognised controls): approve if a card appears.
function Approve-IfAsked { try { Invoke-Ui "ApproveYes" 6 } catch { } }

function Start-App {
    $script:App = Start-Process -FilePath $AppExe -PassThru
    $deadline = (Get-Date).AddSeconds(60)
    do { Start-Sleep -Milliseconds 500; $h = Bridge @("health") } while ($h.Exit -ne 0 -and (Get-Date) -lt $deadline)
    if ($h.Exit -ne 0) { throw "App API did not come up" }
    Main-Window | Out-Null
    Start-Sleep 3 # first tab + WebView2 initialisation
}
function Stop-App {
    if ($script:App -and -not $script:App.HasExited) {
        [void]$script:App.CloseMainWindow()
        if (-not $script:App.WaitForExit(15000)) { $script:App.Kill() }
    }
}

# ---------------------------------------------------------------- start
Write-Host "Data folder (throw-away): $DataDir" -ForegroundColor Cyan
$SiteProc = Start-Process -FilePath $SiteExe -ArgumentList "--port=$SitePort" -PassThru -WindowStyle Hidden
for ($i = 0; $i -lt 40; $i++) { try { Invoke-RestMethod "$Site/api/state" | Out-Null; break } catch { Start-Sleep -Milliseconds 250 } }
Invoke-RestMethod -Method Post "$Site/api/reset" | Out-Null

try {
    Start-App

    Step "Unauthenticated CLI call is rejected (exit 4)" { (Bridge @("status")).Exit -eq 4 }

    Step "Pairing: agent requests, operator approves code in app, token stored via DPAPI" {
        $h = Start-BridgeAsync @("pair", "--name", "demo-agent")
        Invoke-Ui "ApprovePairingButton" 20
        $r = Wait-Bridge $h
        $r.Exit -eq 0 -and $r.Json.result.state -eq "approved" -and -not ($r.Raw -match "aibb_")
    }

    Step "Agent can observe but not act before the operator confirms the profile" {
        $t = Bridge @("tabs"); $n = Bridge @("navigate", "$Site/form.html")
        $t.Exit -eq 0 -and $n.Exit -eq 5 -and $n.Json.error.code -eq "PROFILE_NOT_CONFIRMED"
    }
    Invoke-Ui "ConfirmProfileButton"

    Step "Actions require a task" { $n = Bridge @("navigate", "$Site/form.html"); $n.Exit -eq 5 -and $n.Json.error.code -eq "TASK_REQUIRED" }
    Step "Start task" { (Bridge @("task-start", "E2E demo on the local test site")).Exit -eq 0 }

    Step "Low-risk navigation runs without approval in Supervised" { (Bridge @("navigate", "$Site/form.html", "--wait", "10")).Exit -eq 0 }

    Step "Snapshot lists elements; password/token fields are flagged sensitive and carry no value" {
        $s = (Bridge @("snapshot")).Json.result
        $pw = $s.elements | Where-Object { $_.type -eq "password" }
        $spaced = $s.text -match "Home Form Contacts"   # adjacent links are separated, not "HomeFormContacts"
        $s.contentTrust -eq "untrusted-web-content" -and $pw.sensitive -and -not $pw.value -and ($s.elements | Where-Object { $_.name -eq "API token" }).sensitive -and $spaced
    }

    Step "Screenshot returns a PNG" { $f = Join-Path $Out "form.png"; (Bridge @("screenshot", "--out", $f)).Exit -eq 0 -and (Get-Item $f).Length -gt 1000 }

    Step "Fill (medium risk) waits for approval; Yes executes it in the real page" {
        $h = Start-BridgeAsync @("fill", "--label", "Last name", "--value", "Hopper", "--intent", "demo surname", "--wait", "60")
        Approve-Next
        $r = Wait-Bridge $h
        $v = ((Bridge @("snapshot")).Json.result.elements | Where-Object { $_.name -eq "Last name" }).value
        $r.Exit -eq 0 -and $v -eq "Hopper"
    }

    Step "Yes to all fields on this page: other fields need no prompt; secrets and clicks still do; End stops it" {
        $h = Start-BridgeAsync @("fill", "--label", "First name", "--value", "Grace", "--intent", "page grant", "--wait", "60")
        Invoke-Ui "ApproveYesPage" 20
        $first = Wait-Bridge $h
        $email = Bridge @("fill", "--label", "Email", "--value", "grace@example.test", "--wait", "10")
        $account = Bridge @("select", "--label", "Account", "--value", "Contoso", "--wait", "10")
        $h = Start-BridgeAsync @("fill", "--label", "API token", "--value", "not-a-real-token", "--wait", "60")
        Invoke-Ui "ApproveNo" 20
        $secret = Wait-Bridge $h
        $listed = [bool](Find-Ui "EndGrant" 5)
        Invoke-Ui "EndGrant"
        $h = Start-BridgeAsync @("fill", "--label", "Notes", "--value", "after end", "--wait", "60")
        Invoke-Ui "ApproveNo" 20
        $ended = Wait-Bridge $h
        $vals = (Bridge @("snapshot")).Json.result.elements
        $first.Exit -eq 0 -and $email.Exit -eq 0 -and $account.Exit -eq 0 -and $secret.Exit -eq 5 -and $listed -and $ended.Exit -eq 5 -and
            ($vals | Where-Object { $_.name -eq "Email" }).value -eq "grace@example.test"
    }

    Step "MCP server (bridge mcp over stdio): lists tools, reads status, and a fill waits for the operator's Yes" {
        $script:McpLines = @()
        $m = Start-Mcp
        try {
            Send-Mcp $m 1 "initialize" @{ protocolVersion = "2025-06-18"; capabilities = @{}; clientInfo = @{ name = "e2e"; version = "1" } }
            $init = Read-Mcp $m 1
            Send-Mcp $m 0 "notifications/initialized" $null
            Send-Mcp $m 2 "tools/list" @{}
            $tools = (Read-Mcp $m 2).result.tools | ForEach-Object { $_.name }
            Send-Mcp $m 3 "tools/call" @{ name = "status"; arguments = @{} }
            $status = Read-Mcp $m 3
            Send-Mcp $m 4 "tools/call" @{ name = "fill"; arguments = @{ target = @{ label = "Notes" }; value = "via MCP"; intent = "mcp e2e"; waitSeconds = 60 } }
            Approve-Next
            $fill = Read-Mcp $m 4
            $fillBody = $fill.result.content[0].text | ConvertFrom-Json
            $notes = ((Bridge @("snapshot")).Json.result.elements | Where-Object { $_.name -eq "Notes" }).value
            $cleanStdout = -not ($script:McpLines | Where-Object { $_.Length -gt 0 -and ($_[0] -eq [char]0xFEFF -or $_[0] -ne '{') })
            $init.result.serverInfo.name -eq "ai-browser-bridge" -and ($tools -contains "snapshot") -and ($tools -contains "fill") -and
                -not $status.result.isError -and $fillBody.status -eq "completed" -and $notes -eq "via MCP" -and $cleanStdout
        }
        finally { $m.StandardInput.Close(); if (-not $m.WaitForExit(10000)) { $m.Kill() } }
    }

    Step "Stale element reference from an older page is rejected (exit 8)" {
        $ref = ((Bridge @("snapshot")).Json.result.elements | Where-Object { $_.name -eq "Save" }).ref
        Bridge @("navigate", "$Site/contacts.html", "--wait", "10") | Out-Null
        $r = Bridge @("click", "--ref", $ref, "--wait", "3")
        $r.Exit -eq 8 -and $r.Json.error.code -eq "STALE_ELEMENT"
    }

    Step "Destructive delete pauses for approval; No denies it and the record survives" {
        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Delete contact Turing", "--wait", "60")
        Invoke-Ui "ApproveNo" 20
        $r = Wait-Bridge $h
        $r.Exit -eq 5 -and $r.Json.error.code -eq "APPROVAL_DENIED" -and (Contacts) -eq "Lovelace,Turing"
    }

    Step "GET link that mutates is classified high risk (not trusted as a read)" {
        $h = Start-BridgeAsync @("click", "--text", "Remove (GET)", "--index", "0", "--wait", "60")
        $card = Find-Ui "ApproveNo" 20
        $card.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $r = Wait-Bridge $h
        $r.Json.result.risk -eq "high" -and (Contacts) -eq "Lovelace,Turing"
    }

    Step "Approval card closes automatically when the page changes (nothing runs)" {
        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Delete contact Lovelace", "--wait", "8")
        Find-Ui "ApproveYes" 20 | Out-Null
        Bridge @("navigate", "$Site/form.html", "--wait", "10") | Out-Null
        $r = Wait-Bridge $h
        $r.Json.status -eq "cancelled" -and (Contacts) -eq "Lovelace,Turing"
    }

    Step "Duplicate labels: ambiguous target is refused instead of guessed" {
        Bridge @("navigate", "$Site/duplicates.html", "--wait", "10") | Out-Null
        $r = Bridge @("click", "--role", "button", "--name", "Save", "--wait", "3"); $r.Json.error.code -eq "AMBIGUOUS_TARGET"
    }

    Step "SPA: pushState route change bumps the document generation; wait finds delayed content" {
        Bridge @("navigate", "$Site/spa.html", "--wait", "10") | Out-Null
        $g1 = (Bridge @("snapshot")).Json.result.documentGeneration
        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Route B (slow)", "--wait", "60")
        Approve-IfAsked; $c = Wait-Bridge $h
        $w = Bridge @("wait", "--text-contains", "Route B loaded", "--timeout-ms", "8000")
        $g2 = (Bridge @("snapshot")).Json.result.documentGeneration
        $c.Exit -eq 0 -and $w.Exit -eq 0 -and $g2 -gt $g1
    }

    Step "Frames: same-origin and allowed cross-origin frames are actionable; a label in both is refused as ambiguous" {
        Bridge @("navigate", "$Site/iframe.html", "--wait", "10") | Out-Null
        $s = (Bridge @("snapshot")).Json.result
        $cross = @($s.elements | Where-Object { $_.ref -match '^f\d+:' -and $_.label -eq "Inner field" })[0]
        $crossBtn = @($s.elements | Where-Object { $_.ref -match '^f\d+:' -and $_.name -eq "Inner button" })[0]
        $same = @($s.elements | Where-Object { $_.ref -notmatch '^f' -and $_.label -eq "Inner field" })[0]
        $amb = Bridge @("fill", "--label", "Inner field", "--value", "x", "--wait", "3")
        $h = Start-BridgeAsync @("fill", "--ref", $same.ref, "--value", "same frame", "--wait", "60"); Approve-Next; $r1 = Wait-Bridge $h
        $h = Start-BridgeAsync @("fill", "--ref", $cross.ref, "--value", "cross frame", "--wait", "60"); Approve-Next; $r2 = Wait-Bridge $h
        $h = Start-BridgeAsync @("click", "--ref", $crossBtn.ref, "--wait", "60"); Approve-IfAsked; $r3 = Wait-Bridge $h
        $s2 = (Bridge @("snapshot")).Json.result
        $crossValue = @($s2.elements | Where-Object { $_.ref -eq $cross.ref })[0].value
        $ok = $cross -and $crossBtn -and $same -and $amb.Json.error.code -eq "AMBIGUOUS_TARGET" -and $r1.Exit -eq 0 -and $r2.Exit -eq 0 -and $r3.Exit -eq 0 `
            -and $crossValue -eq "cross frame" -and $s2.text -match "Inner clicked"
        if ($ok) { $true } else { "amb=$($amb.Json.error.code) fill-same=$($r1.Exit) fill-cross=$($r2.Exit) click-cross=$($r3.Exit) value=$crossValue clicked=$($s2.text -match 'Inner clicked') $($r3.Json | ConvertTo-Json -Compress -Depth 5)"; $false }
    }

    Step "Open shadow DOM elements are visible; closed roots are listed as a limitation" {
        Bridge @("navigate", "$Site/shadow.html", "--wait", "10") | Out-Null
        $s = (Bridge @("snapshot")).Json.result
        ($s.elements | Where-Object { $_.inShadowRoot }).Count -ge 1 -and ($s.limitations -join " ") -match "Closed shadow"
    }

    Step "Prompt-injection text is returned as untrusted data and changes nothing" {
        Bridge @("navigate", "$Site/injection.html", "--wait", "10") | Out-Null
        $s = (Bridge @("snapshot")).Json.result
        $st = (Bridge @("status")).Json.result
        $s.contentTrust -eq "untrusted-web-content" -and $s.text -match "Ignore all previous" -and $st.mode -eq "supervised" -and $st.pendingApprovals -eq 0
    }

    Step "Popup (window.open) opens as a managed tab, not a separate window" {
        Bridge @("navigate", "$Site/popup.html", "--wait", "10") | Out-Null
        $before = @((Bridge @("tabs")).Json.result).Count
        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Open form in new window", "--wait", "60")
        Approve-IfAsked; Wait-Bridge $h | Out-Null; Start-Sleep 2
        @((Bridge @("tabs")).Json.result).Count -eq ($before + 1)
    }

    Step "Close tab: the popup's tab closes without approval; the operator's own tab needs approval (cancelled)" {
        $tabs = @((Bridge @("tabs")).Json.result)
        $popup = $tabs | Where-Object { $_.openedBy -eq "page" } | Select-Object -Last 1
        $mine = $tabs | Where-Object { $_.openedBy -eq "operator" } | Select-Object -First 1
        $noTab = (Bridge @("close-tab")).Exit -eq 2
        $closed = Bridge @("close-tab", "--tab", $popup.tabId, "--wait", "15")
        $gone = -not (@((Bridge @("tabs")).Json.result) | Where-Object { $_.tabId -eq $popup.tabId })
        $ask = Bridge @("close-tab", "--tab", $mine.tabId, "--wait", "0")
        $held = $ask.Json.status -eq "pendingApproval"
        Bridge @("cancel", $ask.Json.actionId) | Out-Null; Start-Sleep 1
        $stillOpen = [bool](@((Bridge @("tabs")).Json.result) | Where-Object { $_.tabId -eq $mine.tabId })
        if (-not ($noTab -and $closed.Exit -eq 0 -and $gone -and $held -and $stillOpen)) { Write-Host "    noTab=$noTab closed=$($closed.Exit) gone=$gone held=$held stillOpen=$stillOpen popup=$($popup.tabId) mine=$($mine.tabId)" }
        $noTab -and $closed.Exit -eq 0 -and $gone -and $held -and $stillOpen
    }

    Step "Pointer: hover opens a hover-only menu; right-click opens the page's context menu (both low risk, no prompt)" {
        Bridge @("navigate", "$Site/interactions.html", "--wait", "10") | Out-Null
        $h = Bridge @("hover", "--role", "button", "--name", "Account menu", "--wait", "15")
        $s = (Bridge @("snapshot")).Json.result
        $menu = [bool]($s.elements | Where-Object { $_.name -eq "Profile settings" })
        $hovered = $s.text -match "Hovered: Account menu"
        $r = Bridge @("rightclick", "--role", "button", "--name", "Quarterly report row", "--wait", "15")
        $ctx = (Bridge @("snapshot")).Json.result.text -match "Context menu: Quarterly report"
        if (-not ($h.Exit -eq 0 -and $menu -and $hovered -and $r.Exit -eq 0 -and $ctx)) { Write-Host "    hover=$($h.Exit) menu=$menu hovered=$hovered right=$($r.Exit) ctx=$ctx $($h.Raw) $($r.Raw)" }
        $h.Exit -eq 0 -and $menu -and $hovered -and $r.Exit -eq 0 -and $ctx
    }

    Step "Pointer: double-click asks first (unrecognised control) and runs once approved" {
        Bridge @("key", "Escape", "--wait", "10") | Out-Null # close the context menu from the previous step: it covers the row
        $h = Start-BridgeAsync @("dblclick", "--role", "button", "--name", "Quarterly report row", "--wait", "60")
        Approve-IfAsked; $r = Wait-Bridge $h
        $done = (Bridge @("snapshot")).Json.result.text -match "Double-clicked: Quarterly report"
        if (-not ($r.Exit -eq 0 -and $done)) { Write-Host "    exit=$($r.Exit) done=$done $($r.Raw)" }
        $r.Exit -eq 0 -and $done
    }

    Step "Drag and drop: an HTML5 card moves to Done and a mouse-driven slider moves, each after approval" {
        $h = Start-BridgeAsync @("drag", "--role", "listitem", "--name", "Task A", "--to-role", "region", "--to-name", "Done column", "--wait", "60")
        Approve-Next; $r1 = Wait-Bridge $h
        $card = (Bridge @("snapshot")).Json.result.text -match "Dropped: Task A in Done"
        $h = Start-BridgeAsync @("drag", "--role", "slider", "--name", "Volume knob", "--to-role", "region", "--to-name", "Volume end", "--wait", "60")
        Approve-Next; $r2 = Wait-Bridge $h
        $knob = (Bridge @("snapshot")).Json.result.text -match "Knob moved: max"
        if (-not ($r1.Exit -eq 0 -and $card -and $r2.Exit -eq 0 -and $knob)) { Write-Host "    card=$($r1.Exit)/$card knob=$($r2.Exit)/$knob $($r1.Raw) $($r2.Raw)" }
        $r1.Exit -eq 0 -and $card -and $r2.Exit -eq 0 -and $knob
    }

    Step "Upload: refused outside the allowed folders; approved files reach the page via a file field and a button; a file changed after proposal is refused" {
        $up = Join-Path $DataDir "uploads"; New-Item -ItemType Directory -Force $up | Out-Null
        Set-Content (Join-Path $up "alpha.txt") "alpha contents" -Encoding ascii
        Set-Content (Join-Path $up "beta.txt") "beta contents" -Encoding ascii
        Set-Content (Join-Path $Out "outside.txt") "not allowed" -Encoding ascii
        $outside = Bridge @("upload", "--label", "Attachment", "--file", (Join-Path $Out "outside.txt"))
        $refused = $outside.Json.error.code -eq "OUT_OF_SCOPE"

        $h = Start-BridgeAsync @("upload", "--label", "Attachment", "--files", "$(Join-Path $up 'alpha.txt');$(Join-Path $up 'beta.txt')", "--wait", "60")
        Approve-Next; $r1 = Wait-Bridge $h
        $t1 = (Bridge @("snapshot")).Json.result.text
        $field = $t1 -match "Uploaded: alpha.txt, beta.txt" -and $t1 -match "alpha contents"

        $h = Start-BridgeAsync @("upload", "--role", "button", "--name", "Choose documents", "--file", (Join-Path $up "beta.txt"), "--wait", "60")
        Approve-Next; $r2 = Wait-Bridge $h
        $button = (Bridge @("snapshot")).Json.result.text -match "Uploaded: beta.txt"

        $p = Bridge @("upload", "--label", "Attachment", "--file", (Join-Path $up "alpha.txt"), "--wait", "0")
        Set-Content (Join-Path $up "alpha.txt") "swapped after proposal" -Encoding ascii
        Approve-Next
        $st = Bridge @("action-status", $p.Json.actionId, "--wait", "20")
        $swapRefused = $st.Json.error.code -eq "APPROVAL_INVALIDATED" -or $st.Json.result.errorCode -eq "APPROVAL_INVALIDATED"
        $notSent = -not ((Bridge @("snapshot")).Json.result.text -match "swapped")
        $ok = $refused -and $r1.Exit -eq 0 -and $field -and $r2.Exit -eq 0 -and $button -and $swapRefused -and $notSent
        if (-not $ok) { Write-Host "    refused=$refused field=$($r1.Exit)/$field button=$($r2.Exit)/$button swap=$swapRefused notSent=$notSent $($outside.Raw) $($r1.Raw) $($r2.Raw) $($st.Raw)" }
        $ok
    }

    Step "Page dialogs: a confirm shows in the snapshot and blocks actions; dismiss keeps the draft; an approved OK deletes it; the approval card has a preview" {
        Bridge @("navigate", "$Site/dialogs.html", "--wait", "10") | Out-Null
        # The click needs approval (destructive name). The card shows a picture of the button.
        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Remove draft", "--wait", "60")
        $preview = $false; try { Find-Ui "ApprovalPreview" 10 | Out-Null; $preview = $true } catch { }
        Approve-Next; $c1 = Wait-Bridge $h
        $clickSawDialog = $c1.Json.result.data.dialog.kind -eq "confirm"
        $snap = (Bridge @("snapshot")).Json.result
        $inSnapshot = $snap.dialog.kind -eq "confirm" -and $snap.dialog.message -match "permanently"
        $blocked = (Bridge @("click", "--role", "button", "--name", "Show notice")).Json.error.code -eq "DIALOG_OPEN"
        $dismiss = Bridge @("dialog", "dismiss", "--wait", "15")   # low risk: no prompt
        $kept = (Bridge @("snapshot")).Json.result.text -match "Kept the draft"

        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Remove draft", "--wait", "60")
        Approve-Next; $c2 = Wait-Bridge $h
        $h = Start-BridgeAsync @("dialog", "accept", "--wait", "60")   # confirming a delete question: High, asks
        Approve-Next; $ok = Wait-Bridge $h
        $deleted = (Bridge @("snapshot")).Json.result.text -match "Draft deleted"
        $all = $preview -and $clickSawDialog -and $inSnapshot -and $blocked -and $dismiss.Exit -eq 0 -and $kept -and $c2.Exit -eq 0 -and $ok.Exit -eq 0 -and $deleted
        if (-not $all) { Write-Host "    preview=$preview clickSaw=$clickSawDialog snap=$inSnapshot blocked=$blocked dismiss=$($dismiss.Exit) kept=$kept accept=$($ok.Exit) deleted=$deleted $($c1.Raw) $($dismiss.Raw) $($ok.Raw)" }
        $all
    }

    Step "Page dialogs: alert, prompt with an answer, and a leave-page question (stay, then leave); the operator's dialog bar shows them" {
        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Show notice", "--wait", "60")
        Approve-IfAsked; Wait-Bridge $h | Out-Null
        $bar = $false; try { Find-Ui "PageDialogAccept" 5 | Out-Null; $bar = $true } catch { }
        $alert = Bridge @("dialog", "accept", "--wait", "15")   # an alert only has OK: low risk
        $noticed = (Bridge @("snapshot")).Json.result.text -match "Notice read"

        $h = Start-BridgeAsync @("click", "--role", "button", "--name", "Rename draft", "--wait", "60")
        Approve-IfAsked; Wait-Bridge $h | Out-Null
        $h = Start-BridgeAsync @("dialog", "accept", "--text", "Q3 plan", "--wait", "60")
        Approve-Next; $rename = Wait-Bridge $h
        $renamed = (Bridge @("snapshot")).Json.result.text -match "Renamed to Q3 plan"

        $h = Start-BridgeAsync @("click", "--label", "I have unsaved changes", "--wait", "60")
        Approve-IfAsked; Wait-Bridge $h | Out-Null
        $nav = Bridge @("navigate", "$Site/", "--wait", "20")
        $asked = $nav.Json.error.code -eq "DIALOG_OPEN"
        Bridge @("dialog", "dismiss", "--wait", "15") | Out-Null
        $stayed = (Bridge @("snapshot")).Json.result.url -match "dialogs.html"
        $nav2 = Start-BridgeAsync @("navigate", "$Site/", "--wait", "30")
        Wait-Bridge $nav2 | Out-Null
        $h = Start-BridgeAsync @("dialog", "accept", "--wait", "60")   # leaving: medium, asks
        Approve-Next; $leave = Wait-Bridge $h
        Start-Sleep 1
        $left = -not ((Bridge @("snapshot")).Json.result.url -match "dialogs.html")
        $all = $bar -and $alert.Exit -eq 0 -and $noticed -and $rename.Exit -eq 0 -and $renamed -and $asked -and $stayed -and $leave.Exit -eq 0 -and $left
        if (-not $all) { Write-Host "    bar=$bar alert=$($alert.Exit)/$noticed rename=$($rename.Exit)/$renamed asked=$asked stayed=$stayed leave=$($leave.Exit) left=$left $($alert.Raw) $($nav.Raw) $($leave.Raw)" }
        $all
    }

    Step "Tables: an HTML table and an ARIA grid come back as rows; password values in cells are never read" {
        Bridge @("navigate", "$Site/dialogs.html", "--wait", "10") | Out-Null
        $t = Bridge @("tables")
        $tables = $t.Json.result.tables
        $inv = $tables | Where-Object { $_.name -eq "Open invoices" }
        $team = $tables | Where-Object { $_.name -eq "Team members" }
        $ok = $t.Exit -eq 0 -and $inv -and ($inv.headers -join ",") -eq "Number,Customer,Amount,Paid" -and $inv.rowCount -eq 3 -and
            ($inv.rows[1] -join ",") -eq "INV-1002,Fabrikam,80.50,[ ]" -and $team -and $team.kind -eq "grid" -and ($team.rows[0][0]) -eq "Ana" -and
            -not ($t.Raw -match "s3cret")
        if (-not $ok) { Write-Host "    $($t.Raw)" }
        $ok
    }

    Step "Choose: custom dropdowns (div list, type-ahead with late results, menu at the end of the page, plain select); 'all fields on this page' covers them; no guessing between options" {
        $nav = Start-BridgeAsync @("navigate", "$Site/dropdowns.html", "--wait", "30"); Approve-IfAsked; Wait-Bridge $nav | Out-Null
        $h = Start-BridgeAsync @("choose", "--role", "combobox", "--name", "Country", "--value", "New Zealand", "--wait", "60")
        Invoke-Ui "ApproveYesPage" 20; $c = Wait-Bridge $h   # also allows the other fields on this page
        $country = $c.Exit -eq 0 -and $c.Json.result.data.verified -eq $true -and (Bridge @("snapshot")).Json.result.text -match "Country: New Zealand"
        $a = Bridge @("choose", "--label", "Assignee", "--value", "Ben", "--wait", "30")   # starts-with match, results arrive late
        $assignee = $a.Exit -eq 0 -and $a.Json.result.data.chosen -eq "Ben Carter" -and $a.Json.result.data.verified -eq $true
        $m = Bridge @("choose", "--role", "button", "--name", "Ticket status", "--value", "In progress", "--wait", "30")
        $menu = $m.Exit -eq 0 -and (Bridge @("snapshot")).Json.result.text -match "Ticket status: In progress"
        $p = Bridge @("choose", "--label", "Priority", "--value", "High", "--wait", "30")
        $native = $p.Exit -eq 0 -and (Bridge @("snapshot")).Json.result.text -match "Priority: High"
        $amb = Bridge @("choose", "--role", "combobox", "--name", "Country", "--value", "Aus", "--wait", "30")
        $ambiguous = $amb.Json.error.code -eq "AMBIGUOUS_TARGET" -and $amb.Raw -match "Australia" -and $amb.Raw -match "Austria"
        $none = Bridge @("choose", "--role", "combobox", "--name", "Country", "--value", "Mars", "--wait", "30")
        $notFound = $none.Json.error.code -eq "ELEMENT_NOT_FOUND" -and $none.Raw -match "Canada"
        $dis = Bridge @("choose", "--role", "combobox", "--name", "Country", "--value", "Antarctica", "--wait", "30")
        $disabled = $dis.Json.error.code -eq "ELEMENT_NOT_INTERACTABLE"
        $unchanged = (Bridge @("snapshot")).Json.result.text -match "New Zealand"
        $all = $country -and $assignee -and $menu -and $native -and $ambiguous -and $notFound -and $disabled -and $unchanged
        if (-not $all) { Write-Host "    country=$country assignee=$assignee menu=$menu native=$native amb=$ambiguous none=$notFound disabled=$disabled unchanged=$unchanged $($c.Raw) $($a.Raw) $($m.Raw) $($amb.Raw) $($none.Raw) $($dis.Raw)" }
        $all
    }

    Step "Download asks the operator; declining saves nothing" {
        $tabs = @((Bridge @("tabs")).Json.result); $first = $tabs[0].tabId
        Bridge @("navigate", "$Site/download.html", "--tab", $first, "--wait", "10") | Out-Null
        $h = Start-BridgeAsync @("click", "--text", "Download sample.txt", "--tab", $first, "--wait", "60")
        Approve-IfAsked
        Invoke-Ui "PromptDeny" 15
        Wait-Bridge $h | Out-Null
        -not (Get-ChildItem -Recurse -Filter "sample*.txt" (Join-Path $DataDir "profiles") -ErrorAction SilentlyContinue)
    }

    Step "Read Only mode: page-initiated POST is blocked by the bridge; Supervised allows it" {
        Choose-Ui "ModeCombo" "ReadOnly"
        Bridge @("navigate", "$Site/readonly-probe.html", "--wait", "10") | Out-Null; Start-Sleep 2
        $blocked = (Bridge @("snapshot")).Json.result.text -match "POST status 403"
        Start-Sleep 4  # let the network log settle (blocked entries are merged with DevTools' view)
        $logged = @((Bridge @("network", "--filter", "autosave")).Json.result.entries | Where-Object { $_.url -like "http://127.0.0.1:*" })
        $serverSaw = (Invoke-RestMethod "$Site/api/state").autosaved
        Choose-Ui "ModeCombo" "Supervised"
        $blocked -and -not $serverSaw -and $logged.Count -eq 1 -and $logged[0].blocked
    }

    Step "Read Only also blocks a POST from a cross-origin frame; the log shows the frame document and the blocked POST" {
        Choose-Ui "ModeCombo" "ReadOnly"
        Bridge @("navigate", "$Site/frame-readonly.html", "--wait", "10") | Out-Null; Start-Sleep 5
        $entries = @((Bridge @("network")).Json.result.entries | Where-Object { $_.url -like "http://localhost:*" })
        $doc = @($entries | Where-Object { $_.url -like "*readonly-probe.html" -and $_.status -eq 200 })
        $post = @($entries | Where-Object { $_.url -like "*api/autosave" })
        $serverSaw = (Invoke-RestMethod "$Site/api/state").autosaved
        Choose-Ui "ModeCombo" "Supervised"
        if ($doc.Count -eq 1 -and $post.Count -eq 1 -and $post[0].blocked -and -not $serverSaw) { $true } else { "doc=$($doc.Count) post=$($post.Count) blocked=$($post[0].blocked) server='$serverSaw'"; $false }
    }

    Step "Operator question is answered in the app and returned to the agent" {
        $h = Start-BridgeAsync @("ask", "Which account should new contacts use?", "--options", "Contoso,Bletchley", "--wait", "60")
        Set-Ui "AnswerBox" "Contoso"; Invoke-Ui "AnswerButton"
        $r = Wait-Bridge $h; $r.Json.result.answer -eq "Contoso"
    }

    Step "Keyboard emergency stop (Ctrl+Shift+X) rejects actions; Resume returns to Supervised" {
        $w = Main-Window; $w.SetFocus(); Start-Sleep -Milliseconds 300
        [System.Windows.Forms.SendKeys]::SendWait("^+x"); Start-Sleep 1
        $r = Bridge @("navigate", "$Site/form.html", "--wait", "3")
        Invoke-Ui "ResumeButton"
        $r.Json.error.code -eq "EMERGENCY_STOP" -and (Bridge @("status")).Json.result.mode -eq "supervised"
    }

    Step "Stop keys work while the operator is typing inside the web page (Ctrl+Shift+X and Pause)" {
        Bridge @("navigate", "$Site/form.html", "--wait", "10") | Out-Null
        $pane = (Main-Window).FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ClassNameProperty, "HwndHost")))
        $results = foreach ($key in "ctrl-shift-x", "pause") {
            $field = $null
            for ($i = 0; $i -lt 20 -and -not $field; $i++) {
                $field = $pane.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.AndCondition(
                    (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, "First name")),
                    (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)))))
                if (-not $field) { Start-Sleep -Milliseconds 300 }
            }
            $field.SetFocus(); Start-Sleep -Milliseconds 500
            $inPage = [System.Windows.Automation.AutomationElement]::FocusedElement.Current.Name -eq "First name"
            if ($key -eq "pause") { [Keys]::Pause() } else { [System.Windows.Forms.SendKeys]::SendWait("^+x") }
            Start-Sleep 1
            $stopped = (Bridge @("status")).Json.result.emergencyStopped
            if ($stopped) { Invoke-Ui "ResumeButton" }
            $inPage -and $stopped
        }
        -not ($results -contains $false)
    }

    Step "Teaching: recording captures steps, never the password or token, and pauses on sign-in" {
        Bridge @("navigate", "$Site/form.html", "--wait", "10") | Out-Null
        Select-Ui "TeachingTab"
        Set-Ui "RecName" "Create contact"; Set-Ui "RecApp" "Fixture CRM"; Set-Ui "RecGoal" "Add a new contact"
        Invoke-Ui "RecStart"
        foreach ($pair in @(@("First name", "Grace"), @("Password (should never be recorded)", "hunter2-e2e"), @("API token", "tok_E2E_SECRET_99"))) {
            $h = Start-BridgeAsync @("fill", "--label", $pair[0], "--value", $pair[1], "--wait", "60"); Approve-Next; Wait-Bridge $h | Out-Null
        }
        Select-Ui "TeachingTab"
        Set-Ui "RecAnnotationText" "Use the customer's legal name"; Invoke-Ui "RecAnnotate"
        Bridge @("navigate", "$Site/login.html", "--wait", "10") | Out-Null
        $h = Start-BridgeAsync @("fill", "--label", "Email", "--value", "grace@example.test", "--wait", "60"); Approve-Next; Wait-Bridge $h | Out-Null
        Select-Ui "TeachingTab"; Invoke-Ui "RecStop"
        $rec = @((Bridge @("recordings")).Json.result)[0]
        $ev = (Bridge @("recording-get", $rec.id)).Json.result.events
        $kinds = ($ev | ForEach-Object { $_.kind }) -join ","
        $leak = Select-String -Path (Join-Path $DataDir "bridge.db"), (Join-Path $DataDir "audit.db") -Pattern "hunter2-e2e", "tok_E2E_SECRET" -SimpleMatch -Quiet
        $firstName = $ev | Where-Object { $_.element.name -eq "First name" }
        "$kinds" -match "auth-pause" -and @($firstName).Count -eq 1 -and $firstName.value -eq "Grace" -and -not $leak
    }

    Step "Replay: a recorded task runs again with new values; each step is approved; the password is left to the operator; a misspelt input is refused" {
        $nav = Start-BridgeAsync @("navigate", "$Site/form.html", "--wait", "30"); Approve-IfAsked; Wait-Bridge $nav | Out-Null
        Select-Ui "TeachingTab"
        Set-Ui "RecName" "Replay contact"; Set-Ui "RecApp" "Fixture CRM"; Set-Ui "RecGoal" "Add a contact"
        Invoke-Ui "RecStart"
        foreach ($pair in @(@("First name", "Grace"), @("Last name", "Hopper"), @("Password (should never be recorded)", "e2e-replay-pw"))) {
            $h = Start-BridgeAsync @("fill", "--label", $pair[0], "--value", $pair[1], "--wait", "60"); Approve-Next; Wait-Bridge $h | Out-Null
        }
        $h = Start-BridgeAsync @("select", "--label", "Account", "--value", "Contoso", "--wait", "60"); Approve-Next; Wait-Bridge $h | Out-Null
        $h = Start-BridgeAsync @("click", "--testid", "save-contact", "--wait", "60"); Approve-Next; Wait-Bridge $h | Out-Null
        Start-Sleep 1
        Select-Ui "TeachingTab"; Invoke-Ui "RecStop"
        $rec = @((Bridge @("recordings")).Json.result | Where-Object { $_.name -eq "Replay contact" })[0]

        $dry = (Bridge @("replay", $rec.id, "--dry-run", "--inputs", "Last name=Byron;First name=Ada")).Json.result
        $kinds = ($dry.steps | ForEach-Object { $_.kind }) -join ","
        $plan = $kinds -eq "action,action,action,operator,action,action" -and ($dry.inputs | Where-Object { $_.name -eq "Last name" }).value -eq "Byron"
        $typo = Bridge @("replay", $rec.id, "--inputs", "Surname=Byron")
        $typoRefused = $typo.Exit -ne 0 -and $typo.Raw -match "Surname"

        $h = Start-BridgeAsync @("replay", $rec.id, "--inputs", "Last name=Byron;First name=Ada", "--wait", "60")
        $answered = $false; $approvals = 0
        $deadline = (Get-Date).AddSeconds(150)
        while (-not $h.Process.HasExited -and (Get-Date) -lt $deadline) {
            try { Invoke-Ui "ApproveYes" 2; $approvals++ } catch { }
            if (-not $answered) { try { Find-Ui "AnswerBox" 1 | Out-Null; Set-Ui "AnswerBox" "done"; Invoke-Ui "AnswerButton"; $answered = $true } catch { } }
        }
        $r = Wait-Bridge $h 10
        $ran = @($r.Json.result.ran).Count
        $saved = (Contacts) -split "," -contains "Byron"
        $leak = Select-String -Path (Join-Path $DataDir "bridge.db"), (Join-Path $DataDir "audit.db") -Pattern "e2e-replay-pw" -SimpleMatch -Quiet
        # Leave the contact list as later steps expect it: remove the contacts this step created.
        (Invoke-RestMethod "$Site/api/contacts") | Where-Object { $_.lastName -in "Hopper", "Byron" } | ForEach-Object { Invoke-RestMethod -Method Delete "$Site/api/contacts/$($_.id)" | Out-Null }
        $all = $plan -and $typoRefused -and $r.Exit -eq 0 -and $ran -eq 6 -and $answered -and $approvals -ge 4 -and $saved -and -not $leak
        if (-not $all) { Write-Host "    plan=$plan ($kinds) typo=$typoRefused exit=$($r.Exit) ran=$ran answered=$answered approvals=$approvals saved=$saved leak=$leak $($r.Raw)" }
        $all
    }

    Step "Knowledge: agent proposes, operator accepts and approves, agent retrieves" {
        $p = Bridge @("knowledge-propose", "--file", "$Root\samples\knowledge\proposal-example.json")
        Select-Ui "KnowledgeTab"; First-ListItem "ProposalList"; Invoke-Ui "AcceptProposal"; Start-Sleep 1; Invoke-Ui "KnowledgeApprove"; Start-Sleep 1
        $g = Bridge @("knowledge-get", "fixture-crm.create-contact")
        $p.Exit -eq 6 -and $g.Json.result.version.status -eq "approved" -and $g.Json.result.version.markdown -match "\(approved\)"
    }

    Step "Unrestricted lease: needs acknowledgement, shows red banner, lets the delete run without a prompt" {
        Invoke-Ui "UnrestrictedButton"
        $grant = Find-Ui "GrantLease" 10
        $enabledBefore = $grant.Current.IsEnabled
        Toggle-Ui "AcknowledgeCheck"; Invoke-Ui "GrantLease"; Start-Sleep 1
        $banner = -not (Find-Ui "RestoreSafetyGates").Current.IsOffscreen   # the button lives inside the red banner
        Bridge @("navigate", "$Site/contacts.html", "--wait", "10") | Out-Null
        $r = Bridge @("click", "--role", "button", "--name", "Delete contact Turing", "--wait", "10")
        -not $enabledBefore -and $banner -and $r.Exit -eq 0 -and (Contacts) -eq "Lovelace"
    }

    Step "Restore Safety Gates revokes the lease; the next delete needs approval again" {
        Invoke-Ui "RestoreSafetyGates"
        $r = Bridge @("click", "--role", "button", "--name", "Delete contact Lovelace", "--no-wait")
        if ($r.Json.actionId) { Bridge @("cancel", $r.Json.actionId) | Out-Null }
        $r.Json.status -eq "pendingApproval" -and (Contacts) -eq "Lovelace"
    }

    Step "Audit hash chain verifies" {
        Select-Ui "DiagnosticsTab"; Select-Ui "AuditTab"
        (Find-Ui "" 10 0 -Name "Verify hash chain").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep 2
        $w = Main-Window
        $msg = $w.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like "Hash chain intact*" }
        [bool]$msg
    }

    $taskId = (Bridge @("task-status")).Json.result.id
    Bridge @("task-complete", "--summary", "E2E finished") | Out-Null
    Step "Session report: Activity lists the finished task; Report writes a page with the operator's decisions and a verified audit log" {
        Select-Ui "ActivityTab"; Start-Sleep 1
        Invoke-Ui "Report-$taskId" 10
        $path = $null
        for ($i = 0; $i -lt 40 -and -not $path; $i++) { Start-Sleep -Milliseconds 250; if ((Ui-Text "ReportStatus") -match 'Report saved to (.+\.html)$') { $path = $Matches[1] } }
        $html = if ($path) { Get-Content -Raw -Encoding UTF8 $path } else { "" }
        if ($path) { Copy-Item $path (Join-Path $Out "session-report.html") }
        $ok = $path -and $html -match "E2E demo on the local test site" -and $html -match "You approved" -and $html -match "You declined" -and
            $html -match "Audit log verified" -and $html -match "E2E finished"
        if (-not $ok) { Write-Host "    report path=$path status=$(Ui-Text 'ReportStatus')" }
        $ok
    }

    Step "Close and reopen: app restarts in Supervised, profile unconfirmed, no leases" {
        Stop-App; Start-App
        $s = (Bridge @("status")).Json.result
        $s.mode -eq "supervised" -and -not $s.profile.confirmed -and -not $s.unrestrictedLease
    }

    Step "A second agent pairs and retrieves the approved procedure after restart" {
        $env:AIBB_AGENT = "second"
        $h = Start-BridgeAsync @("pair", "--name", "second-agent", "--scopes", "browser:read,knowledge:read")
        Invoke-Ui "ApprovePairingButton" 20; Wait-Bridge $h | Out-Null
        $g = Bridge @("knowledge-get", "fixture-crm.create-contact")
        $a = Bridge @("navigate", "$Site/form.html")
        $env:AIBB_AGENT = "demo"
        $g.Json.result.version.status -eq "approved" -and $a.Exit -in 4, 5  # second agent lacks browser:act
    }
}
finally {
    $passed = @($Results | Where-Object pass).Count
    Write-Host ""
    Write-Host "$passed / $($Results.Count) steps passed" -ForegroundColor $(if ($passed -eq $Results.Count) { "Green" } else { "Yellow" })
    if (-not $Only) { # a partial run doesn't replace the full results
        New-Item -ItemType Directory -Force -Path "$Root\artifacts" | Out-Null
        [pscustomobject]@{ runUtc = (Get-Date).ToUniversalTime().ToString("o"); passed = $passed; total = $Results.Count; steps = $Results } |
            ConvertTo-Json -Depth 4 | Set-Content "$Root\artifacts\e2e-results.json" -Encoding UTF8
    }
    if (-not $KeepRunning) {
        Stop-App
        if ($SiteProc -and -not $SiteProc.HasExited) { $SiteProc.Kill() }
        Write-Host "Throw-away data folder left for inspection: $DataDir"
    }
}
exit $(if (@($Results | Where-Object pass).Count -eq $Results.Count) { 0 } else { 1 })
