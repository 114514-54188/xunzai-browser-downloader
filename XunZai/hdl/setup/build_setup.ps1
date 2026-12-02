# 打包 Windows 安装程序（自解压 exe，内置 zip 载荷）
param(
    [string]$Version = "1.2.0"
)

$ErrorActionPreference = "Stop"

$here  = Split-Path -Parent $MyInvocation.MyCommand.Path                       # hdl\setup
$root  = Split-Path -Parent (Split-Path -Parent $here)                     # workspace                       # hdl\setup
$install = Join-Path $env:LOCALAPPDATA "Programs\XunZai"
$dist  = Join-Path $root "dist"
$stage = Join-Path $here "stage"
$csc   = Join-Path $root "tools\roslyn\tasks\net472\csc.exe"
$fw    = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$icon  = Join-Path $root "hdl\build\xunzai.ico"

foreach ($p in @($install, $csc, $fw, $icon)) {
    if (-not (Test-Path $p)) { throw "缺少输入: $p" }
}
New-Item -ItemType Directory -Force -Path $dist | Out-Null
Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Write-Host "[1/3] 收集程序文件（不含 data\ 用户数据）" -ForegroundColor Cyan
$payloadDir = Join-Path $stage "payload"
New-Item -ItemType Directory -Force -Path $payloadDir | Out-Null
$exclude = @("data", "uninstall.exe", "uninstall.cmd", "uninstaller.exe")
Get-ChildItem $install | Where-Object { $exclude -notcontains $_.Name } | ForEach-Object {
    if ($_.PSIsContainer) {
        Copy-Item $_.FullName -Destination $payloadDir -Recurse -Force
    } else {
        Copy-Item $_.FullName -Destination $payloadDir -Force
    }
}
$files = @(Get-ChildItem $payloadDir -Recurse -File)
$rawSize = ($files | Measure-Object Length -Sum).Sum
Write-Host ("      {0} 个文件，{1:N2} MB" -f $files.Count, ($rawSize / 1MB))

Write-Host "[2/3] 压缩载荷" -ForegroundColor Cyan
$zipPath = Join-Path $stage "payload.zip"
python (Join-Path $here "make_payload.py") $payloadDir $zipPath
if ($LASTEXITCODE -ne 0) { throw "载荷压缩失败" }
$zipSize = (Get-Item $zipPath).Length
Write-Host ("      payload.zip = {0:N2} MB（压缩率 {1:P0}）" -f ($zipSize / 1MB), ($zipSize / $rawSize))

Write-Host "[3/3] 编译安装程序" -ForegroundColor Cyan
$setup = Join-Path $dist "迅载-$Version-安装包.exe"
$refs = @(
    "$fw\System.dll", "$fw\System.Core.dll", "$fw\System.Windows.Forms.dll", "$fw\System.Drawing.dll",
    "$fw\System.IO.Compression.dll", "$fw\System.IO.Compression.FileSystem.dll", "$fw\System.Management.dll"
)
$cscArgs = @("/nologo", "/target:winexe", "/platform:x64", "/langversion:latest",
             "/out:$setup", "/win32icon:$icon", "/optimize+")
foreach ($r in $refs) { $cscArgs += "/r:$r" }
$cscArgs += "/resource:$zipPath,payload.zip"
$cscArgs += (Join-Path $here "Setup.cs")
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "csc 失败" }

$size = (Get-Item $setup).Length
Write-Host ("安装包: {0}" -f $setup) -ForegroundColor Green
Write-Host ("        大小 {0:N2} MB / {1:N0} 字节" -f ($size / 1MB), $size) -ForegroundColor Green