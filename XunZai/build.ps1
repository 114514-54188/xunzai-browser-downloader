# 迅载 / XunZai 一键构建 + 部署
# 用法: .\build.ps1                 (构建并部署)
#       .\build.ps1 -NoDeploy       (只构建)
#       .\build.ps1 -Version 1.2.1  (换版本号)
param(
    [switch]$NoDeploy,
    [string]$Version = "1.2.0"
)

$ErrorActionPreference = "Stop"

$APP    = "XunZai"
$APP_CN = "迅载"

$root    = Split-Path -Parent $MyInvocation.MyCommand.Path
$javaSrc = Join-Path $root "xunzai-java\src"
$javaOut = Join-Path $root "xunzai-java\out"
$jarPath = Join-Path $root "xunzai-java\xunzai-downloader.jar"
$jreOut  = Join-Path $root "xunzai-java\jre-min"
$hdlDir  = Join-Path $root "hdl\build"
$uiDir   = Join-Path $root "ui"
$exePath = Join-Path $hdlDir "$APP.exe"
$install = Join-Path $env:LOCALAPPDATA "Programs\$APP"

$jdk = Join-Path $root "tools\jdk21"
$csc = Join-Path $root "tools\roslyn\tasks\net472\csc.exe"
$fw  = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"

foreach ($p in @($jdk, $csc, $fw, $uiDir)) {
    if (-not (Test-Path $p)) { throw "缺少构建输入: $p" }
}

# ---------- 0) 版本号 ----------
Write-Host "[0/5] 同步版本号 $Version" -ForegroundColor Cyan
python (Join-Path $hdlDir "sync_version.py") $Version
if ($LASTEXITCODE -ne 0) { throw "版本同步失败" }

# ---------- 1) Java ----------
Write-Host "[1/5] 编译 Java 下载引擎" -ForegroundColor Cyan
Remove-Item -Recurse -Force $javaOut -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $javaOut | Out-Null
$files = Get-ChildItem -Recurse $javaSrc -Filter *.java | ForEach-Object { $_.FullName }
& "$jdk\bin\javac.exe" -encoding UTF-8 -d $javaOut @files
if ($LASTEXITCODE -ne 0) { throw "javac 失败" }
& "$jdk\bin\jar.exe" --create --file $jarPath --main-class xunzai.XunZaiServer -C $javaOut .
if ($LASTEXITCODE -ne 0) { throw "jar 失败" }
Write-Host ("      jar = {0:N0} 字节" -f (Get-Item $jarPath).Length)

# ---------- 2) jlink 运行时 ----------
Write-Host "[2/5] 生成精简 Java 运行时" -ForegroundColor Cyan
Remove-Item -Recurse -Force $jreOut -ErrorAction SilentlyContinue
& "$jdk\bin\jlink.exe" --add-modules java.base,jdk.httpserver,jdk.crypto.ec --output $jreOut --strip-debug --no-header-files --no-man-pages 2>$null
if (-not (Test-Path "$jreOut\bin\java.exe")) { throw "jlink 失败" }
$jreSize = (Get-ChildItem -Recurse $jreOut | Measure-Object -Property Length -Sum).Sum
Write-Host ("      runtime = {0:N1} MB" -f ($jreSize / 1MB))

# ---------- 3) C# 外壳 ----------
Write-Host "[3/5] 编译 $APP.exe (x64)" -ForegroundColor Cyan
Push-Location $hdlDir
try {
    $refs = @(
        "$install\Microsoft.Web.WebView2.Core.dll",
        "$install\Microsoft.Web.WebView2.WinForms.dll",
        "$fw\System.dll", "$fw\System.Core.dll", "$fw\System.Windows.Forms.dll",
        "$fw\System.Drawing.dll", "$fw\System.Web.Extensions.dll",
        "$fw\System.Net.Http.dll", "$fw\System.Management.dll", "$fw\System.Web.dll"
    )
    $cscArgs = @("/nologo", "/target:winexe", "/platform:x64", "/langversion:latest",
                 "/out:$APP.exe", "/win32icon:xunzai.ico")
    foreach ($r in $refs) { $cscArgs += "/r:$r" }
    $cscArgs += "$APP.cs"
    $cscArgs += "JavaEngine.cs"
    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0) { throw "csc 失败" }
    $vi = (Get-Item $exePath).VersionInfo
    Write-Host ("      exe = {0:N0} 字节, 版本 {1}" -f (Get-Item $exePath).Length, $vi.FileVersion)
}
finally {
    Pop-Location
}

if ($NoDeploy) {
    Write-Host "构建完成（未部署）" -ForegroundColor Green
    return
}

# ---------- 4) 部署 ----------
Write-Host "[4/5] 部署到 $install" -ForegroundColor Cyan
if (-not (Test-Path $install)) {
    New-Item -ItemType Directory -Force -Path $install | Out-Null
}
# 旧版（HomeDL 时代）目录里的 WebView2 配置要不要复用由调用方决定，这里只补基础文件
Get-Process -Name $APP -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400
Copy-Item $exePath "$install\$APP.exe" -Force
Copy-Item $jarPath "$install\xunzai-downloader.jar" -Force
Remove-Item -Recurse -Force "$install\jre" -ErrorAction SilentlyContinue
Copy-Item -Recurse $jreOut "$install\jre"
# 前端资源以仓库为准
New-Item -ItemType Directory -Force -Path "$install\ui" | Out-Null
Copy-Item "$uiDir\index.html","$uiDir\app.js","$uiDir\style.css" "$install\ui\" -Force
Write-Host ("      已部署 $APP.exe / xunzai-downloader.jar / jre\ / ui\")

# ---------- 5) 桌面快捷方式 ----------
Write-Host "[5/5] 桌面快捷方式" -ForegroundColor Cyan
try {
    $desktop = [Environment]::GetFolderPath("Desktop")
    $lnk = Join-Path $desktop "$APP_CN.lnk"
    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($lnk)
    $sc.TargetPath = "$install\$APP.exe"
    $sc.WorkingDirectory = $install
    $sc.IconLocation = "$install\$APP.exe,0"
    $sc.Description = "$APP_CN $Version"
    $sc.Save()
    Write-Host "      $lnk"
}
catch {
    Write-Host "      快捷方式创建失败: $($_.Exception.Message)" -ForegroundColor Yellow
}

Write-Host "部署完成：$APP_CN $Version" -ForegroundColor Green
