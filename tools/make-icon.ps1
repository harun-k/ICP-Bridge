# Draws the app icon (src\app.ico): a small ICP screen, dark with green dot-matrix letters.
# Run it again only to change the icon; build.ps1 puts src\app.ico into the exe.
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$dark = [Drawing.Color]::FromArgb(255, 10, 20, 10)
$green = [Drawing.Color]::FromArgb(255, 120, 255, 90)
$dim = [Drawing.Color]::FromArgb(255, 44, 92, 40)

function New-Rounded([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

# 5 x 7 dot letters, one byte a column, lowest bit = top dot
$letters = @{ I = 0x00, 0x41, 0x7F, 0x41, 0x00; C = 0x3E, 0x41, 0x41, 0x41, 0x22; P = 0x7F, 0x09, 0x09, 0x09, 0x06 }

function New-Picture([int]$size) {
    $bmp = New-Object Drawing.Bitmap $size, $size, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([Drawing.Color]::Transparent)
    $edge = [Math]::Max(1, $size / 16.0)
    $body = New-Rounded ($edge / 2) ($edge / 2) ($size - $edge) ($size - $edge) ($size * 0.18)
    $g.FillPath((New-Object Drawing.SolidBrush $dark), $body)
    $g.DrawPath((New-Object Drawing.Pen $green, $edge), $body)
    $lit = New-Object Drawing.SolidBrush $green
    if ($size -ge 32) {
        # "ICP" in dots: 17 columns (three letters, a column between them) by 7 rows, with a dim line under it
        $pitch = [Math]::Floor(($size * 0.76) / 17)
        $dot = [Math]::Max(1, $pitch * 0.8)
        $left = ($size - 17 * $pitch) / 2.0 + ($pitch - $dot) / 2.0
        $top = $size * 0.5 - 4.6 * $pitch
        $column = 0
        foreach ($name in 'I', 'C', 'P') {
            foreach ($bits in $letters[$name]) {
                for ($row = 0; $row -lt 7; $row++) {
                    if ($bits -band (1 -shl $row)) {
                        if ($size -ge 64) { $g.FillEllipse($lit, [single]($left + $column * $pitch), [single]($top + $row * $pitch), [single]$dot, [single]$dot) }
                        else { $g.FillRectangle($lit, [single]($left + $column * $pitch), [single]($top + $row * $pitch), [single]$dot, [single]$dot) }
                    }
                }
                $column++
            }
            $column++
        }
        $bar = New-Object Drawing.SolidBrush $dim
        $g.FillRectangle($bar, [single]$left, [single]($top + 8.4 * $pitch), [single](17 * $pitch - ($pitch - $dot)), [single]([Math]::Max(1, $pitch * 0.7)))
    }
    else {
        # too small for letters: three lines of "text", like the screen seen from far away
        $g.SmoothingMode = 'None'
        $unit = $size / 16.0
        $g.FillRectangle($lit, [single](4 * $unit), [single](4 * $unit), [single](8 * $unit), [single](2 * $unit))
        $g.FillRectangle($lit, [single](4 * $unit), [single](7 * $unit), [single](5 * $unit), [single](2 * $unit))
        $g.FillRectangle((New-Object Drawing.SolidBrush $dim), [single](4 * $unit), [single](10 * $unit), [single](8 * $unit), [single](2 * $unit))
    }
    $g.Dispose()
    return $bmp
}

$sizes = 16, 24, 32, 48, 64, 256
$images = @()
foreach ($size in $sizes) {
    $bmp = New-Picture $size
    $stream = New-Object IO.MemoryStream
    if ($size -eq 256) { $bmp.Save($stream, [Drawing.Imaging.ImageFormat]::Png) }
    else {
        # a classic icon picture: header, the dots bottom row first, then an (empty) one-bit mask
        $w = New-Object IO.BinaryWriter $stream
        $w.Write([int]40); $w.Write([int]$size); $w.Write([int]($size * 2)); $w.Write([int16]1); $w.Write([int16]32)
        $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
        for ($y = $size - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $size; $x++) { $c = $bmp.GetPixel($x, $y); $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A) } }
        $maskRow = [int]([Math]::Ceiling($size / 32.0) * 4)
        $w.Write((New-Object byte[] ($maskRow * $size)))
        $w.Flush()
    }
    $images += , $stream.ToArray()
    if ($size -eq 256) { $bmp.Save((Join-Path $root 'src\app-256.png')) }
    $bmp.Dispose()
}
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$s); $w.Write([byte]$s); $w.Write([byte]0); $w.Write([byte]0); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]$images[$i].Length); $w.Write([int]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $w.Write($image) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $root 'src\app.ico'), $out.ToArray())
"Wrote src\app.ico ($($out.Length) bytes)"
