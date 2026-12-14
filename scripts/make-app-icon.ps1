param(
    [string]$Png = "assets\icons\app-icon.png",
    [string]$Ico = "src\MiddlewareConsole\app.ico",
    [string]$Preview = "assets\icons\app-icon-preview.png"
)

Add-Type -AssemblyName System.Drawing

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-AppIcon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.Clear([System.Drawing.Color]::Transparent)

    $scale = $size / 1024.0
    $tile = New-RoundedPath 0 0 $size $size (220 * $scale)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 0),
        (New-Object System.Drawing.PointF $size, $size),
        [System.Drawing.Color]::FromArgb(42, 181, 110),
        [System.Drawing.Color]::FromArgb(18, 113, 71))
    $g.FillPath($brush, $tile)

    # Subtle top-left gloss, clipped to the rounded tile.
    $state = $g.Save()
    $g.SetClip($tile)
    $gloss = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 0),
        (New-Object System.Drawing.PointF $size, $size),
        [System.Drawing.Color]::FromArgb(58, 255, 255, 255),
        [System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.FillRectangle($gloss, 0, 0, $size, $size)
    $g.Restore($state)

    # White hub glyph (same proportions as the chosen SVG).
    $s = $scale
    $penWidth = [Math]::Max(1.15, 1.7 * 42.6667 * $s)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $penWidth
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)

    $centerX = 12 * 42.6667 * $s
    $centerY = 12 * 42.6667 * $s
    $centerR = 2.9 * 42.6667 * $s
    $satR = 1.5 * 42.6667 * $s
    foreach ($pair in @(@(5, 5), @(19, 5), @(5, 19), @(19, 19))) {
        $sx = $pair[0] * 42.6667 * $s
        $sy = $pair[1] * 42.6667 * $s
        $dx = $sx - $centerX
        $dy = $sy - $centerY
        $len = [Math]::Sqrt($dx * $dx + $dy * $dy)
        $ux = $dx / $len
        $uy = $dy / $len
        $x1 = $centerX + $ux * ($centerR + $penWidth * 0.55)
        $y1 = $centerY + $uy * ($centerR + $penWidth * 0.55)
        $x2 = $sx - $ux * ($satR + $penWidth * 0.55)
        $y2 = $sy - $uy * ($satR + $penWidth * 0.55)
        $g.DrawLine($pen, $x1, $y1, $x2, $y2)
        $g.FillEllipse($white, $sx - $satR, $sy - $satR, $satR * 2, $satR * 2)
    }
    $g.FillEllipse($white, $centerX - $centerR, $centerY - $centerR, $centerR * 2, $centerR * 2)

    $pen.Dispose()
    $white.Dispose()
    $brush.Dispose()
    $gloss.Dispose()
    $tile.Dispose()
    $g.Dispose()
    return $bmp
}

$dir = Split-Path -Parent $Png
if ($dir) { New-Item -ItemType Directory -Force $dir | Out-Null }
$icoDir = Split-Path -Parent $Ico
if ($icoDir) { New-Item -ItemType Directory -Force $icoDir | Out-Null }

# Master PNG
$master = Draw-AppIcon 1024
$master.Save($Png, [System.Drawing.Imaging.ImageFormat]::Png)
$master.Dispose()

# ICO with PNG-compressed frames at common Windows sizes.
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$frames = @()
foreach ($size in $sizes) {
    $bmp = Draw-AppIcon $size
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += [pscustomobject]@{ Size = $size; Bytes = $ms.ToArray() }
    $ms.Dispose()
    $bmp.Dispose()
}

$fs = [System.IO.File]::Create($Ico)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $dim = if ($f.Size -eq 256) { 0 } else { $f.Size }
    $bw.Write([byte]$dim)
    $bw.Write([byte]$dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$f.Bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += $f.Bytes.Length
}
foreach ($f in $frames) { $bw.Write($f.Bytes) }
$bw.Close()
$fs.Close()

# Preview sheet: 256 / 64 / 32 / 16 on a light background.
$sheetW = 720
$sheetH = 330
$sheet = New-Object System.Drawing.Bitmap $sheetW, $sheetH
$sg = [System.Drawing.Graphics]::FromImage($sheet)
$sg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$sg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$sg.Clear([System.Drawing.Color]::FromArgb(244, 246, 249))
$captionFont = New-Object System.Drawing.Font 'Segoe UI', 10
$captionBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(90, 100, 112))
$positions = @(
    @{ Size = 256; X = 24; Y = 34; Label = '256' },
    @{ Size = 64; X = 310; Y = 34; Label = '64' },
    @{ Size = 32; X = 410; Y = 34; Label = '32' },
    @{ Size = 16; X = 474; Y = 34; Label = '16' }
)
foreach ($p in $positions) {
    $bmp = Draw-AppIcon $p.Size
    $sg.DrawImage($bmp, $p.X, $p.Y, $p.Size, $p.Size)
    $sg.DrawString($p.Label, $captionFont, $captionBrush, $p.X, ($p.Y + $p.Size + 8))
    $bmp.Dispose()
}
$sg.DrawString('16px scaled on the right; check the hub silhouette at small sizes.', $captionFont, $captionBrush, 310, 140)
$sheet.Save($Preview, [System.Drawing.Imaging.ImageFormat]::Png)
$sg.Dispose()
$sheet.Dispose()
$captionFont.Dispose()
$captionBrush.Dispose()

Write-Output "PNG: $Png"
Write-Output "ICO: $Ico"
Write-Output "Preview: $Preview"
