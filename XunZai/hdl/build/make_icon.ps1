$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Add-Type -Path (Join-Path $here "IconWriter.cs") -ReferencedAssemblies System.Drawing

$out = Join-Path $here "xunzai.ico"
[IconWriter]::Write($out, @(16, 24, 32, 48, 64, 128, 256))
Write-Host ("icon written: {0} ({1} bytes)" -f $out, (Get-Item $out).Length)

# 预览图
$ico = New-Object System.Drawing.Icon($out, 256, 256)
$bmp = $ico.ToBitmap()
$preview = Join-Path (Split-Path -Parent (Split-Path -Parent $here)) "docs\assets\xunzai-icon-preview.png"
$bmp.Save($preview, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
$ico.Dispose()
Write-Host "preview: $preview"
