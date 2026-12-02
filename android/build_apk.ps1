# 构建 Android APK（不依赖 Gradle / Android Studio）
param(
    [string]$Version = "1.2.0",
    [int]$VersionCode = 120
)

$ErrorActionPreference = "Stop"

$root    = Split-Path -Parent $MyInvocation.MyCommand.Path
$ws      = Split-Path -Parent $root
$src     = Join-Path $root "src"
$out     = Join-Path $root "out"
$bt      = Join-Path $ws "tools\android\bt\android-14"
$androidJar = Join-Path $ws "tools\android\plat\android-13\android.jar"
$jdk     = Join-Path $ws "tools\jdk21"
$apk     = Join-Path $ws "dist\迅载-$Version.apk"

foreach ($p in @($bt, $androidJar, $jdk)) {
    if (-not (Test-Path $p)) { throw "缺少构建输入: $p" }
}
New-Item -ItemType Directory -Force -Path $out | Out-Null
New-Item -ItemType Directory -Force -Path (Split-Path $apk) | Out-Null
Remove-Item "$out\*" -Recurse -Force -ErrorAction SilentlyContinue

$env:JAVA_HOME = $jdk
$env:PATH = "$jdk\bin;$env:PATH"

# 版本号
python (Join-Path $root "..\hdl\build\sync_version.py") $Version
$manifest = Join-Path $root "AndroidManifest.xml"
(Get-Content $manifest -Raw -Encoding UTF8) `
    -replace 'android:versionCode="\d+"', "android:versionCode=`"$VersionCode`"" `
    -replace 'android:versionName="[^"]+"', "android:versionName=`"$Version`"" |
    Set-Content $manifest -Encoding UTF8 -NoNewline

# 1) 资源编译
Write-Host "[1/5] aapt2 编译资源" -ForegroundColor Cyan
& "$bt\aapt2.exe" compile --dir (Join-Path $root "res") -o "$out\res.zip"
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile 失败" }

Write-Host "[2/5] aapt2 链接（生成 R.java + 资源 APK）" -ForegroundColor Cyan
& "$bt\aapt2.exe" link -o "$out\base.apk" `
    -I $androidJar `
    --manifest $manifest `
    -R "$out\res.zip" `
    -A (Join-Path $root "assets") `
    --java "$out\gen" `
    --min-sdk-version 26 --target-sdk-version 28 `
    --version-code $VersionCode --version-name $Version `
    --auto-add-overlay
if ($LASTEXITCODE -ne 0) { throw "aapt2 link 失败" }

# 2) Java 编译
Write-Host "[3/5] javac 编译" -ForegroundColor Cyan
$sources = @(Get-ChildItem -Recurse $src -Filter *.java | ForEach-Object { $_.FullName })
$sources += @(Get-ChildItem -Recurse "$out\gen" -Filter *.java | ForEach-Object { $_.FullName })
New-Item -ItemType Directory -Force -Path "$out\classes" | Out-Null
& "$jdk\bin\javac.exe" -source 8 -target 8 -Xlint:-options -nowarn `
    -bootclasspath "$androidJar;$bt\core-lambda-stubs.jar" -classpath $androidJar `
    -d "$out\classes" $sources
if ($LASTEXITCODE -ne 0) { throw "javac 失败" }

# 3) dex（先打成 jar，避免命令行过长）
Write-Host "[4/5] d8 生成 classes.dex" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path "$out\dex" | Out-Null
& "$jdk\bin\jar.exe" cf "$out\classes.jar" -C "$out\classes" .
if ($LASTEXITCODE -ne 0) { throw "jar 打包 class 失败" }
$r8Jar = Join-Path $ws "tools\android\r8.jar"
if (Test-Path $r8Jar) {
    # build-tools 34 自带的 d8(R8 8.2.2) 会对匿名内部类抛 NPE，这里用独立的 r8.jar
    & "$jdk\bin\java.exe" -cp $r8Jar com.android.tools.r8.D8 --lib $androidJar --min-api 26 --output "$out\dex" "$out\classes.jar"
} else {
    & "$bt\d8.bat" --lib $androidJar --min-api 26 --output "$out\dex" "$out\classes.jar"
}
if ($LASTEXITCODE -ne 0) { throw "d8 失败" }

# 4) 打包 + 对齐 + 签名
Write-Host "[5/5] 打包 / 对齐 / 签名" -ForegroundColor Cyan
python (Join-Path $root "pack_apk.py") "$out\base.apk" "$out\dex\classes.dex" "$out\unsigned.apk"
if ($LASTEXITCODE -ne 0) { throw "打包失败" }

& "$bt\zipalign.exe" -f -p 4 "$out\unsigned.apk" "$out\aligned.apk"
if ($LASTEXITCODE -ne 0) { throw "zipalign 失败" }

$ks = Join-Path $root "xunzai.keystore"
if (-not (Test-Path $ks)) {
    & "$jdk\bin\keytool.exe" -genkeypair -keystore $ks -alias xunzai `
        -keyalg RSA -keysize 2048 -validity 10000 `
        -storepass xunzai123 -keypass xunzai123 `
        -dname "CN=XunZai, OU=XunZai, O=XunZai, L=CN, C=CN" | Out-Null
    Write-Host "      已生成签名密钥 xunzai.keystore"
}

& "$bt\apksigner.bat" sign --ks $ks --ks-key-alias xunzai `
    --ks-pass pass:xunzai123 --key-pass pass:xunzai123 `
    --v1-signing-enabled true --v2-signing-enabled true `
    --out $apk "$out\aligned.apk"
if ($LASTEXITCODE -ne 0) { throw "apksigner 失败" }

& "$bt\apksigner.bat" verify $apk
if ($LASTEXITCODE -ne 0) { throw "签名校验失败" }

$size = (Get-Item $apk).Length
Write-Host ("APK: {0}  ({1:N2} MB / {2:N0} 字节)" -f $apk, ($size / 1MB), $size) -ForegroundColor Green
