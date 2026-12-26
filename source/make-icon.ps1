# Converts an image (first frame, if animated) into app.ico with every size Windows uses.
param([string]$Source = "$PSScriptRoot\icon-source.gif", [string]$Out = "$PSScriptRoot\app.ico")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$img = [Drawing.Image]::FromFile($Source)
$src = New-Object Drawing.Bitmap $img.Width, $img.Height, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [Drawing.Graphics]::FromImage($src); $g.DrawImage($img, 0, 0, $img.Width, $img.Height); $g.Dispose(); $img.Dispose()

# Trim the empty border so the picture fills the icon
$l = $src.Width; $t = $src.Height; $r = -1; $b = -1
for ($y = 0; $y -lt $src.Height; $y++) { for ($x = 0; $x -lt $src.Width; $x++) {
    if ($src.GetPixel($x, $y).A -gt 0) {
        if ($x -lt $l) { $l = $x }; if ($x -gt $r) { $r = $x }; if ($y -lt $t) { $t = $y }; if ($y -gt $b) { $b = $y } } } }
$cw = $r - $l + 1; $ch = $b - $t + 1

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) {
    $bmp = New-Object Drawing.Bitmap $s, $s, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
    $k = $s / [Math]::Max($cw, $ch); $w = $cw * $k; $h = $ch * $k
    $dst = New-Object Drawing.RectangleF (($s - $w) / 2), (($s - $h) / 2), $w, $h
    $g.DrawImage($src, $dst, (New-Object Drawing.RectangleF $l, $t, $cw, $ch), 'Pixel'); $g.Dispose()
    $ms = New-Object IO.MemoryStream
    if ($s -eq 256) { $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png) }
    else {
        # Classic icon bitmap: header, bottom-up BGRA pixels, then the 1-bit mask
        $w2 = New-Object IO.BinaryWriter $ms
        $w2.Write([int]40); $w2.Write([int]$s); $w2.Write([int]($s * 2)); $w2.Write([int16]1); $w2.Write([int16]32)
        1..6 | ForEach-Object { $w2.Write([int]0) }
        for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $w2.Write([int]$bmp.GetPixel($x, $y).ToArgb()) } }
        $stride = [int][Math]::Ceiling($s / 32) * 4
        for ($y = $s - 1; $y -ge 0; $y--) {
            $row = New-Object byte[] $stride
            for ($x = 0; $x -lt $s; $x++) { if ($bmp.GetPixel($x, $y).A -eq 0) { $i = $x -shr 3; $row[$i] = $row[$i] -bor (128 -shr ($x -band 7)) } }
            $w2.Write($row)
        }
        $w2.Flush()
    }
    , $ms.ToArray()
}
$f = New-Object IO.BinaryWriter ([IO.File]::Create($Out))
$f.Write([uint16]0); $f.Write([uint16]1); $f.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $d = [byte]($sizes[$i] % 256)
    $f.Write($d); $f.Write($d); $f.Write([uint16]0); $f.Write([uint16]1); $f.Write([uint16]32)
    $f.Write([uint32]$images[$i].Length); $f.Write([uint32]$offset); $offset += $images[$i].Length
}
foreach ($i in $images) { $f.Write([byte[]]$i) }
$f.Close()
Get-Item $Out | Select-Object FullName, Length
