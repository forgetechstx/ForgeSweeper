[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Generate the ForgeSweeper icon on Windows; the renderer uses System.Drawing.'
}
Add-Type -AssemblyName System.Drawing

$projectRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$assetFolder = Join-Path $projectRoot 'src\OSCleaner.App\Assets'
$previewFolder = Join-Path $projectRoot 'artifacts\icon-preview'
[IO.Directory]::CreateDirectory($assetFolder) | Out-Null
[IO.Directory]::CreateDirectory($previewFolder) | Out-Null
$iconPath = Join-Path $assetFolder 'ForgeSweeper.ico'

function New-RoundedTilePath {
    param([single]$X, [single]$Y, [single]$Width, [single]$Height, [single]$Radius)
    $path = [Drawing.Drawing2D.GraphicsPath]::new()
    $diameter = $Radius * 2
    $path.AddArc($X, $Y, $diameter, $diameter, 180, 90)
    $path.AddArc($X + $Width - $diameter, $Y, $diameter, $diameter, 270, 90)
    $path.AddArc($X + $Width - $diameter, $Y + $Height - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($X, $Y + $Height - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconBitmap {
    param([int]$Size)
    $renderSize = [Math]::Max(256, $Size * 4)
    $canvas = [Drawing.Bitmap]::new($renderSize, $renderSize, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($canvas)
    $forest = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#122C29'))
    $mint = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#6DE0B3'))
    $edge = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#2D5B4D'), 3)
    $tile = New-RoundedTilePath 4 4 248 248 46
    $letters = [Drawing.Drawing2D.GraphicsPath]::new()
    $family = [Drawing.FontFamily]::new('Segoe UI')
    $transform = [Drawing.Drawing2D.Matrix]::new()
    try {
        $graphics.Clear([Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.ScaleTransform($renderSize / 256.0, $renderSize / 256.0)
        $graphics.FillPath($forest, $tile)
        $graphics.DrawPath($edge, $tile)

        if ($Size -le 20) {
            # At small shell sizes, deliberately hinted three-by-five glyphs
            # preserve both letters instead of shrinking fine font detail.
            $patterns = @('111100110100100', '111100111001111')
            $unit = 256.0 / $Size
            $left = [Math]::Floor(($Size - 7) / 2.0) * $unit
            $top = [Math]::Floor(($Size - 5) / 2.0) * $unit
            $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::None
            for ($letter = 0; $letter -lt 2; $letter++) {
                for ($row = 0; $row -lt 5; $row++) {
                    for ($column = 0; $column -lt 3; $column++) {
                        if ($patterns[$letter][$row * 3 + $column] -eq '1') {
                            $graphics.FillRectangle($mint, [single]($left + ($letter * 4 + $column) * $unit),
                                [single]($top + $row * $unit), [single]$unit, [single]$unit)
                        }
                    }
                }
            }
        }
        else {
            $letters.AddString('FS', $family, [int][Drawing.FontStyle]::Bold, 100,
                [Drawing.PointF]::new(0, 0), [Drawing.StringFormat]::GenericTypographic)
            $bounds = $letters.GetBounds()
            $scale = [Math]::Min(196.0 / $bounds.Width, 84.0 / $bounds.Height)
            $transform.Translate(-$bounds.X, -$bounds.Y, [Drawing.Drawing2D.MatrixOrder]::Append)
            $transform.Scale($scale, $scale, [Drawing.Drawing2D.MatrixOrder]::Append)
            $transform.Translate((256 - $bounds.Width * $scale) / 2.0,
                (256 - $bounds.Height * $scale) / 2.0 + 5, [Drawing.Drawing2D.MatrixOrder]::Append)
            $letters.Transform($transform)
            $graphics.FillPath($mint, $letters)
            # A small cleaning sparkle gives the otherwise simple wordmark a
            # distinct silhouette while staying clear of the letters.
            $sparkle = [Drawing.PointF[]]@(
                [Drawing.PointF]::new(206, 35), [Drawing.PointF]::new(210, 47),
                [Drawing.PointF]::new(222, 51), [Drawing.PointF]::new(210, 55),
                [Drawing.PointF]::new(206, 67), [Drawing.PointF]::new(202, 55),
                [Drawing.PointF]::new(190, 51), [Drawing.PointF]::new(202, 47)
            )
            $graphics.FillPolygon($mint, $sparkle)
        }

        $result = [Drawing.Bitmap]::new($Size, $Size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $resampler = [Drawing.Graphics]::FromImage($result)
        try {
            $resampler.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
            $resampler.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $resampler.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $resampler.DrawImage($canvas, [Drawing.Rectangle]::new(0, 0, $Size, $Size),
                0, 0, $renderSize, $renderSize, [Drawing.GraphicsUnit]::Pixel)
        }
        finally { $resampler.Dispose() }
        return $result
    }
    finally {
        $transform.Dispose(); $family.Dispose(); $letters.Dispose(); $tile.Dispose()
        $edge.Dispose(); $mint.Dispose(); $forest.Dispose(); $graphics.Dispose(); $canvas.Dispose()
    }
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
$frames = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $bitmap = New-IconBitmap $size
    $memory = [IO.MemoryStream]::new()
    try {
        $bitmap.Save($memory, [Drawing.Imaging.ImageFormat]::Png)
        $frames.Add($memory.ToArray())
        $bitmap.Save((Join-Path $previewFolder "ForgeSweeper-$size.png"), [Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $memory.Dispose(); $bitmap.Dispose() }
}

# Windows 10/11 support PNG-backed ICO frames. Each size has its own raster,
# including separately hinted small glyphs rather than a single resized icon.
$output = [IO.File]::Open($iconPath, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
$writer = [IO.BinaryWriter]::new($output)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($index = 0; $index -lt $sizes.Count; $index++) {
        $dimension = if ($sizes[$index] -eq 256) { 0 } else { $sizes[$index] }
        $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$frames[$index].Length); $writer.Write([uint32]$offset)
        $offset += $frames[$index].Length
    }
    foreach ($frame in $frames) { $writer.Write($frame) }
}
finally { $writer.Dispose(); $output.Dispose() }

$preview = New-IconBitmap 512
try { $preview.Save((Join-Path $previewFolder 'ForgeSweeper-preview.png'), [Drawing.Imaging.ImageFormat]::Png) }
finally { $preview.Dispose() }
Write-Host "Application icon: $iconPath"
Write-Host "Preview: $(Join-Path $previewFolder 'ForgeSweeper-preview.png')"
