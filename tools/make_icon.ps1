# make_icon.ps1
# Generates WorkLog\Assets\app.ico: rounded-card + checkmark, multi-size (16/32/48/256).
# Uses System.Drawing (built into .NET Framework / Windows PowerShell 5.1).
# ICO container (ICONDIR + ICONDIRENTRY) is written manually; each size is stored as PNG data.
# Run: powershell -ExecutionPolicy Bypass -File tools\make_icon.ps1

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root    = Split-Path -Parent $PSScriptRoot
$outDir  = Join-Path $root 'WorkLog\Assets'
$outFile = Join-Path $outDir 'app.ico'

if (-not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

function New-RoundRectPath {
    param([float]$X, [float]$Y, [float]$W, [float]$H, [float]$Radius)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $Radius * 2
    $path.AddArc($X, $Y, $d, $d, 180, 90)
    $path.AddArc($X + $W - $d, $Y, $d, $d, 270, 90)
    $path.AddArc($X + $W - $d, $Y + $H - $d, $d, $d, 0, 90)
    $path.AddArc($X, $Y + $H - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconPng {
    param([int]$Size)
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    # Rounded card: dark blue-grey gradient + 1px highlight border
    $pad = [Math]::Max(1, [int]($Size * 0.08))
    $cardW = $Size - 2 * $pad
    $radius = [float]($cardW * 0.22)
    $cardRect = New-Object System.Drawing.RectangleF($pad, $pad, $cardW, $cardW)
    $path = New-RoundRectPath $cardRect.X $cardRect.Y $cardRect.Width $cardRect.Height $radius

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $cardRect,
        [System.Drawing.Color]::FromArgb(255, 33, 43, 54),   # top #212B36
        [System.Drawing.Color]::FromArgb(255, 26, 34, 43),   # bottom #1A222B
        90.0)
    $g.FillPath($brush, $path)

    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(90, 255, 255, 255), [float]([Math]::Max(1, $Size * 0.02)))
    $g.DrawPath($pen, $path)

    # Checkmark (accent #4C9EFF)
    $checkPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 76, 158, 255), [float]([Math]::Max(1.5, $Size * 0.09)))
    $checkPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $checkPen.EndCap   = [System.Drawing.Drawing2D.LineCap]::Round
    $checkPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $cx = $Size / 2
    $cy = $Size / 2
    $p1 = New-Object System.Drawing.PointF(($cx - $Size * 0.22), $cy)
    $p2 = New-Object System.Drawing.PointF(($cx - $Size * 0.05), ($cy + $Size * 0.18))
    $p3 = New-Object System.Drawing.PointF(($cx + $Size * 0.25), ($cy - $Size * 0.18))
    $g.DrawLines($checkPen, [System.Drawing.PointF[]]@($p1, $p2, $p3))

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $bytes = $ms.ToArray()
    $ms.Dispose()
    return , $bytes            # unary comma: keep byte[] intact (PS would otherwise unroll it)
}

$sizes = @(16, 32, 48, 256)
$pngs = @{}
foreach ($s in $sizes) { $pngs[$s] = New-IconPng $s }

# Pack ICO: ICONDIR + N * ICONDIRENTRY + PNG blobs
$offset = 6 + 16 * $sizes.Count
$entries = @()
foreach ($s in $sizes) {
    $data = $pngs[$s]
    $entries += , @($s, $data, $offset)
    $offset += $data.Length
}

$fs = New-Object System.IO.FileStream($outFile, [System.IO.FileMode]::Create)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0)                       # reserved
$bw.Write([UInt16]1)                       # type: icon
$bw.Write([UInt16]$sizes.Count)            # count
foreach ($e in $entries) {
    $s = $e[0]
    $data = $e[1]
    $off = $e[2]
    if ($s -ge 256) {
        $dim = [Byte]0                     # 0 means 256
    } else {
        $dim = [Byte]$s
    }
    $bw.Write([Byte]$dim)                  # width
    $bw.Write([Byte]$dim)                  # height
    $bw.Write([Byte]0)                     # color count
    $bw.Write([Byte]0)                     # reserved
    $bw.Write([UInt16]1)                   # planes
    $bw.Write([UInt16]32)                  # bit count
    $bw.Write([UInt32]$data.Length)        # bytes in resource
    $bw.Write([UInt32]$off)                # offset
}
foreach ($e in $entries) { $bw.Write([byte[]]$e[1]) }
$bw.Close()
$fs.Close()

$len = (Get-Item -LiteralPath $outFile).Length
Write-Host "OK: $outFile ($len bytes)"
