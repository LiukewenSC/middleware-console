param(
    [string]$Dir = "assets\icons",
    [string]$Out = "assets\icons\candidates-sheet.png"
)

Add-Type -AssemblyName System.Drawing

$files = Get-ChildItem -LiteralPath $Dir -File |
    Where-Object { $_.BaseName -match '^candidate-[1-6]$' } |
    Sort-Object { [int]($_.BaseName -replace '^candidate-', '') }

if ($files.Count -eq 0) { throw "No candidate images found in $Dir" }

$captions = @(
    "Emerald flat / white database",
    "Dark neon / green database",
    "Light outline / database + gear",
    "Teal nodes / connected stack",
    "Windows Fluent / 3D database",
    "Bold geometric / lime database"
)

$cellW = 320
$cellH = 360
$cols = 3
$rows = 2
$pad = 24
$sheetW = $pad + $cols * ($cellW + $pad)
$sheetH = $pad + $rows * ($cellH + $pad)
$bmp = New-Object System.Drawing.Bitmap $sheetW, $sheetH
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.Clear([System.Drawing.Color]::FromArgb(244, 246, 249))

$cardBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
$borderPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(226, 230, 236))
$labelBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(30, 150, 80))
$numBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
$captionBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(110, 118, 128))
$numFont = New-Object System.Drawing.Font 'Segoe UI', 14, ([System.Drawing.FontStyle]::Bold)
$capFont = New-Object System.Drawing.Font 'Segoe UI', 9

for ($i = 0; $i -lt 6; $i++) {
    $col = $i % 3
    $row = [math]::Floor($i / 3)
    $x = $pad + $col * ($cellW + $pad)
    $y = $pad + $row * ($cellH + $pad)

    $g.FillRectangle($cardBrush, $x, $y, $cellW, $cellH)
    $g.DrawRectangle($borderPen, $x, $y, $cellW - 1, $cellH - 1)

    $file = $files | Where-Object { $_.BaseName -eq "candidate-$($i + 1)" } | Select-Object -First 1
    if ($file) {
        try {
            $img = [System.Drawing.Image]::FromFile($file.FullName)
            $box = 240
            $scale = [math]::Min($box / $img.Width, $box / $img.Height)
            $w = [int]($img.Width * $scale)
            $h = [int]($img.Height * $scale)
            $ix = $x + [int](($cellW - $w) / 2)
            $iy = $y + 26 + [int](($box - $h) / 2)
            $g.DrawImage($img, $ix, $iy, $w, $h)
            $img.Dispose()
        }
        catch {
            $g.DrawString("preview failed", $capFont, $captionBrush, $x + 30, $y + 120)
        }
    }

    $g.FillEllipse($labelBrush, $x + 14, $y + 14, 34, 34)
    $g.DrawString([string]($i + 1), $numFont, $numBrush, $x + 23, $y + 17)
    $g.DrawString($captions[$i], $capFont, $captionBrush, $x + 24, $y + 300)
}

$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$bmp.Dispose()
$cardBrush.Dispose()
$borderPen.Dispose()
$labelBrush.Dispose()
$numBrush.Dispose()
$captionBrush.Dispose()
$numFont.Dispose()
$capFont.Dispose()
Write-Output $Out
