$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$size = 64
$bitmap = New-Object System.Drawing.Bitmap($size, $size)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.Clear([System.Drawing.Color]::Transparent)
$rect = New-Object System.Drawing.Rectangle(3, 3, 58, 58)
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$radius = 13
$diameter = $radius * 2
$path.AddArc($rect.X, $rect.Y, $diameter, $diameter, 180, 90)
$path.AddArc($rect.Right - $diameter, $rect.Y, $diameter, $diameter, 270, 90)
$path.AddArc($rect.Right - $diameter, $rect.Bottom - $diameter, $diameter, $diameter, 0, 90)
$path.AddArc($rect.X, $rect.Bottom - $diameter, $diameter, $diameter, 90, 90)
$path.CloseFigure()
$brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 232, 121, 0))
$graphics.FillPath($brush, $path)
$font = New-Object System.Drawing.Font("Segoe UI", 31, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$textBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
$format = New-Object System.Drawing.StringFormat
$format.Alignment = [System.Drawing.StringAlignment]::Center
$format.LineAlignment = [System.Drawing.StringAlignment]::Center
$graphics.DrawString("A", $font, $textBrush, (New-Object System.Drawing.RectangleF(2, 2, 60, 60)), $format)
$icon = [System.Drawing.Icon]::FromHandle($bitmap.GetHicon())
$output = Join-Path $PSScriptRoot "app.ico"
$stream = [System.IO.File]::Create($output)
try { $icon.Save($stream) } finally { $stream.Dispose(); $icon.Dispose(); $graphics.Dispose(); $bitmap.Dispose(); $brush.Dispose(); $textBrush.Dispose(); $font.Dispose(); $format.Dispose(); $path.Dispose() }
Write-Host "Generated $output"
