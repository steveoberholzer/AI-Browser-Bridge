<#
.SYNOPSIS
  Renders the AI Browser Bridge logo (vector, via WPF) into src\Bridge.Desktop\Assets\app.ico (16-256 px, PNG-compressed)
  and src\Bridge.Desktop\Assets\logo-256.png. The same design is used in XAML by Assets\Logo.xaml (splash / about).
  Run from Windows PowerShell (STA): powershell -ExecutionPolicy Bypass -File scripts\make-icon.ps1
#>
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName PresentationCore, WindowsBase
$Root = Split-Path -Parent $PSScriptRoot
$Assets = Join-Path $Root "src\Bridge.Desktop\Assets"
New-Item -ItemType Directory -Force -Path $Assets | Out-Null

function New-Color([string]$hex) { [System.Windows.Media.ColorConverter]::ConvertFromString($hex) }

# Design units: a 256 x 256 box.
function Render-Logo([int]$px) {
    $s = $px / 256.0
    $small = $px -le 24
    $dv = New-Object System.Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()

    $grad = [System.Windows.Media.LinearGradientBrush]::new((New-Color "#FF1A5FD0"), (New-Color "#FF0E9AA7"), ([System.Windows.Point]::new(0, 0)), ([System.Windows.Point]::new(1, 1)))
    [double]$radius = 56 * $s
    if ($small) { $radius = 40 * $s }
    $dc.DrawRoundedRectangle($grad, $null, ([System.Windows.Rect]::new(0, 0, $px, $px)), $radius, $radius)

    $white = [System.Windows.Media.SolidColorBrush]::new((New-Color "#FFFFFFFF"))
    [double]$deckW = 16; [double]$archW = 15
    if ($small) { $deckW = 26; $archW = 24 }
    $deckPen = [System.Windows.Media.Pen]::new($white, ($deckW * $s))
    $deckPen.StartLineCap = "Round"; $deckPen.EndLineCap = "Round"
    $archPen = [System.Windows.Media.Pen]::new($white, ($archW * $s))
    $archPen.StartLineCap = "Round"; $archPen.EndLineCap = "Round"
    $hangerPen = [System.Windows.Media.Pen]::new(([System.Windows.Media.SolidColorBrush]::new((New-Color "#D9FFFFFF"))), (8 * $s))
    $hangerPen.StartLineCap = "Round"; $hangerPen.EndLineCap = "Round"

    $deckY = 172
    # Arch: quadratic Bezier from (60,deck) through control (128,40) to (196,deck); apex at y = (deck + 40)/2 = 106.
    $arch = New-Object System.Windows.Media.StreamGeometry
    $ctx = $arch.Open()
    $ctx.BeginFigure(([System.Windows.Point]::new(60 * $s, $deckY * $s)), $false, $false)
    $ctx.QuadraticBezierTo(([System.Windows.Point]::new(128 * $s, 40 * $s)), ([System.Windows.Point]::new(196 * $s, $deckY * $s)), $true, $true)
    $ctx.Close()

    if (-not $small) {
        foreach ($x in 94, 128, 162) {
            $t = ($x - 60) / 136.0
            $yArch = (1 - $t) * (1 - $t) * $deckY + 2 * (1 - $t) * $t * 40 + $t * $t * $deckY
            $dc.DrawLine($hangerPen, ([System.Windows.Point]::new($x * $s, ($yArch + 10) * $s)), ([System.Windows.Point]::new($x * $s, ($deckY - 6) * $s)))
        }
    }
    $dc.DrawGeometry($null, $archPen, $arch)
    $dc.DrawLine($deckPen, ([System.Windows.Point]::new(36 * $s, $deckY * $s)), ([System.Windows.Point]::new(220 * $s, $deckY * $s)))
    if (-not $small) {
        # Two piers under the deck.
        foreach ($x in 60, 196) { $dc.DrawLine($deckPen, ([System.Windows.Point]::new($x * $s, $deckY * $s)), ([System.Windows.Point]::new($x * $s, 206 * $s))) }
    }
    $dc.Close()

    $bmp = [System.Windows.Media.Imaging.RenderTargetBitmap]::new($px, $px, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($dv)
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object System.IO.MemoryStream
    $enc.Save($ms)
    , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = @{}
foreach ($size in $sizes) { $images[$size] = Render-Logo $size }

# ICO container with PNG-compressed entries (supported since Windows Vista).
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($size in $sizes) {
    $data = $images[$size]
    $dim = $size
    if ($size -ge 256) { $dim = 0 }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$data.Length); $w.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($size in $sizes) { $w.Write($images[$size]) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $Assets "app.ico"), $out.ToArray())
[System.IO.File]::WriteAllBytes((Join-Path $Assets "logo-256.png"), $images[256])
Write-Host "Wrote $Assets\app.ico ($($sizes -join ', ') px) and logo-256.png"
