param([string]$Path = (Join-Path $PSScriptRoot 'MyMouseShare.ico'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$frameSizes = 16, 20, 24, 32, 48
$frames = foreach ($size in $frameSizes) {
    $bitmap = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.ScaleTransform($size / 32.0, $size / 32.0)

    $outline = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#1D3D4C'))
    $fur = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#EDF9FB'))
    $innerEar = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#F592AA'))
    $nose = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#D14A70'))
    $graphics.FillEllipse($outline, 1, 2, 14, 14)
    $graphics.FillEllipse($outline, 17, 2, 14, 14)
    $graphics.FillEllipse($innerEar, 3, 4, 10, 10)
    $graphics.FillEllipse($innerEar, 19, 4, 10, 10)
    $graphics.FillEllipse($outline, 3, 8, 26, 22)
    $graphics.FillEllipse($fur, 5, 10, 22, 18)
    $graphics.FillEllipse($outline, 9, 15, 4, 5)
    $graphics.FillEllipse($outline, 19, 15, 4, 5)
    $graphics.FillEllipse($nose, 13, 21, 6, 4)
    $graphics.Dispose()
    foreach ($brush in $outline, $fur, $innerEar, $nose) { $brush.Dispose() }

    $memory = [IO.MemoryStream]::new()
    $bitmap.Save($memory, [Drawing.Imaging.ImageFormat]::Png)
    [pscustomobject]@{ Size = $size; Bytes = $memory.ToArray() }
    $memory.Dispose()
    $bitmap.Dispose()
}

$file = [IO.File]::Create($Path)
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    [uint32]$offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $writer.Write([byte]$frame.Size)
        $writer.Write([byte]$frame.Size)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length)
        $writer.Write($offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
} finally { $writer.Dispose() }
