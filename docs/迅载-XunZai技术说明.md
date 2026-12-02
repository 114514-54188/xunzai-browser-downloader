# 迅载 XunZai 1.2.0 — Java 高速下载引擎

目标：把 迅载（原名 迅载，WebView2 自制浏览器）自带的下载方式换成 **Java 实现、PCL 同款分段算法** 的高速下载，
并且在浏览器里点下载/打开直链时 **自动抓取直链并直接开始下载，不再询问**。

## 1. 改造前是什么

`XunZai.exe`（.NET WinForms + WebView2 壳，86 KB）里内置了一个 `DownloadTask`：

- 固定等分：`total/线程数`，最多 16 线程（`min(16, 逻辑核*2)`）；
- 每段一个 `Thread`，`HttpWebRequest` + `AddRange`；
- 断点续传靠"从已下位置再要 Range"，但没有动态切分、没有源容错、没有限速。

## 2. 现在的结构

```
XunZai.exe (C# 壳，只负责浏览器和 UI)
   │  JSON/HTTP  127.0.0.1:47821
   ▼
xunzai-downloader.jar (Java 21，全部下载逻辑)
   ├─ PclDownloader   分段引擎（链表区间 + 40% 切分 + Range 校验 + 令牌桶限速）
   └─ XunZaiServer   com.sun.net.httpserver 的本地 API
   ▲
   │ 只依赖 jre/ (jlink 精简运行时，30 MB)
```

- **不再有任何 C# 下载代码**：`DownloadTask` 变成一个 200 行的代理，把 `Prepare/Start/Pause/Resume/Cancel/State/Received/Speed` 转成对 Java 的调用。
- 进程内单例：第一次下载时拉起 `jre\bin\java.exe -jar xunzai-downloader.jar --port 47821 --parent <pid>`，之后复用。
- `--parent` 让 Java 监视宿主进程，`XunZai.exe` 一退出 Java 自己退出，不留孤儿进程（已实测）。

## 3. Java 引擎做了什么（对应 PCL 的每一条）

| PCL2 | 本实现 |
| --- | --- |
| `Range: bytes=0-0` 探测，206 → 从 `Content-Range` 取总长 | `probe()` 完全一致 |
| 链表区间，`终点 = 下个起点-1` | `Seg.end()` 一致，`unknownSize` 时给 `Long.MAX/4` |
| 在剩余最多的段末尾 40% 插入新线程，剩余 < 256KB 不切 | `trySplit()` 一致（`SPLIT_RATIO=0.4`，`MIN_SPLIT_REMAINING=262144`） |
| 校验 `ContentLength` 与预期一致，不符就退化 | 解析 `Content-Range` 校验起点与长度，不符 `degradeToSingle()` |
| 不支持 Range → 单线程 | `noSplit` + 单段读到 EOF |
| 断点续传 | worker 循环里 `from = start + done` 继续要 Range |
| 令牌桶限速，100ms 补 1/10 | `throttle()` 一致 |
| 200ms 滑窗测速 | `sampleSpeed()`（300ms 窗口） |
| 结构性错误换源/失败 | 403/404/429/502 直接判失败，其它 `MAX_ATTEMPTS=6` 重试 |
| 线程优先级 BelowNormal | Java 线程默认优先级，读缓冲 128KB，`FileChannel.write(buf, pos)` 定位写 |

写盘用**共享 `FileChannel` 的定位写**（`channel.write(bb, position)`），多个线程各写各的偏移，不需要锁、不需要各自 open 文件。

## 4. 浏览器点击 → 自动抓链 → 直接下载

迅载原本就有三条嗅探路径，这次保持并确认全部自动：

1. `CoreWebView2.DownloadStarting` → `e.Cancel = true` + 入队（WebView2 自己的"另存为"不会再弹）；
2. `NavigationStarting` 命中扩展名表（38 种：zip/7z/exe/apk/iso…）→ 取消导航 + 入队；
3. 其余导航走 `ProbeNavigation`，看响应头 `Content-Disposition: attachment` 或二进制 `Content-Type` → 判定为文件 → 停止加载 + 入队。

入队即下载，**没有任何确认框**。实测日志：

```
tab 1 navigating to http://127.0.0.1:18080/small.bin
intercepted navigation as download: http://127.0.0.1:18080/small.bin
sniffed http://127.0.0.1:18080/small.bin threads=48 job=1
java engine up at http://127.0.0.1:47821 (pid 5592)
java job 1 url=http://127.0.0.1:18080/small.bin
job 1 completed
```

文件直接出现在下载目录，UI 里显示"已完成 20.0 MB / 20.0 MB"。

顺带把线程上限从 `min(16, 核*2)` 提到 `clamp(核*4, 8, 64)`：
`XunZai.exe` 里 `MaxThreads` 与 `ui/app.js` 里的 `maxThreads` 同步修改（实测 12 线程机器给到 48）。

## 5. 实测数据

本机（6 核 / 12 线程，Windows 10 20H2）：

**① 服务端限速 4 MB/s/连接，200 MB 文件**

| 线程 | 耗时 | 平均速度 | 结果 |
| --- | --- | --- | --- |
| 1 | 51.0 s | 3.92 MB/s | sha256 一致 |
| 32 | 3.9 s | 51.4 MB/s | sha256 一致（**13.1 倍**） |

**② 本机无瓶颈，200 MB 文件**

7 个线程动态长出，0.77 s 完成，峰值 387 MB/s，md5 与源文件一致。

**③ 不支持 Range 的服务器**

自动退化单线程，文件完整，`supportsRange=false`。

**④ 暂停 / 继续 / 取消**

暂停期间字节数不增长；继续后跑完且 md5 一致；取消后残留文件被删除。

## 5.1 稳定性加固（第二轮）

### 下载侧（Java 引擎）

| 问题 | 处理 |
| --- | --- |
| 连接卡住不返回数据 | 读超时 20s；另有 12s 主动看门狗，超时就 `disconnect()`，worker 从**断点**重新要 Range |
| 服务器断流 / RST | 保留已写字节，从 `起点+已下` 继续，不丢进度 |
| 5xx / 429 / 408 | 判为可重试，指数退避 + 随机抖动（多线程不会同时重连）；尊重 `Retry-After`（最多 30s） |
| 401/403/404/405/410/451 | 直接判死并给出明确错误，不做无意义重试 |
| 单段反复失败 | 失败 3 次后停止继续切分（`noSplit`），单段最多重试 8 次 |
| 整个任务卡死 | 180s 无任何字节进账 → 判失败，绝不无限挂着 |
| 暂停/取消要等读超时 | 记录所有活跃连接，暂停/取消时直接 disconnect，**立即生效** |
| 半截文件被当成成功 | 完成前校验落盘大小，不符则报"文件不完整" |
| 探测阶段偶发超时 | 探测重试 3 次（4xx 不重试） |

### 浏览器侧（C# 宿主）

| 问题 | 处理 |
| --- | --- |
| 页面打不开（断网/DNS/超时） | 自动重试 1 次，仍失败则显示深色错误页（含原网址和"重新加载"按钮），不再是一片白 |
| 渲染进程崩溃 | `ProcessFailed` → 自动重建 WebView2 core 并重新导航回原页面 |
| **整个浏览器进程退出** | 重建 shell（新建 `CoreWebView2Environment` + 新 WebView2 控件），按 URL 恢复所有标签页，并重新推送标签/下载/书签状态给前端 |
| 恢复后多出空白标签 | 前端启动时先等宿主推标签，只有确实没有标签才新建 |
| 恢复后重复下载 | 被拦截成下载的地址不再记进标签 URL，恢复时跳过下载地址与本地错误页 |
| Java 引擎进程被杀 | 宿主连续 6 次查不到任务就自动重新提交该下载（最多一次），而不是一直卡在"下载中" |

### 第二轮实测

| 场景 | 结果 |
| --- | --- |
| 25% 概率断流 + 8% 概率卡死 25s + 8% 503 + 4% 429，50MB / 16 线程 | 完成，md5 一致；加看门狗后 62.3s → **33.4s** |
| 下载到一半直接 `kill` 掉 Java 进程 | 自动重新提交，100MB 完成，md5 一致 |
| 把所有 `msedgewebview2.exe` 全部杀掉 | 界面与标签页自动重建（日志 `browser recreated, restoring 1 tabs`），无重复下载、无多余标签 |
| 打开一个拒绝连接的地址 | 自动重试一次 → 显示错误页（`navigation failed permanently`） |
| 回归：Range / 无 Range / 暂停继续取消 | 全部通过，md5/sha256 与源文件一致 |

## 6. 文件清单

| 路径 | 说明 |
| --- | --- |
| `xunzai-java/src/xunzai/PclDownloader.java` | 分段引擎（PCL 算法） |
| `xunzai-java/src/xunzai/XunZaiServer.java` | 本地 HTTP API + 主函数 |
| `xunzai-java/xunzai-downloader.jar` | 编译产物（26 KB） |
| `xunzai-java/jre-min/` | jlink 精简运行时（43.8 MB，仅 `java.base` + `jdk.httpserver`） |
| `hdl/build/JavaEngine.cs` | C# 桥接层（`JavaEngine` + 新 `DownloadTask`） |
| `hdl/build/XunZai.cs` | 反编译后改造的宿主源码（程序集版本 1.2.0.0） |
| `hdl/build/xunzai.ico` + `make_icon.ps1` + `IconWriter.cs` | 应用图标及其生成器 |
| `ui/` | 前端源码（index.html / app.js / style.css），构建时部署到安装目录 |
| `hdl/build/patch*.py`、`rename.py`、`sync_version.py` | 自动化改造脚本（删旧引擎、改名、版本同步） |
| `build.ps1` | 一键重新构建 + 部署 + 建桌面快捷方式 |

安装目录 `%LOCALAPPDATA%\Programs\XunZai\`：

```
XunZai.exe                  ← 主程序（x64，带图标，版本 1.2.0.0）
xunzai-downloader.jar       ← Java 下载引擎
jre\                         ← 精简 Java 运行时
ui\                          ← 前端资源
data\                        ← WebView2 配置 + library.json（书签/历史/下载记录）
uninstall.cmd               ← 卸载
```

原版宿主 exe 留档在仓库 `hdl/baseline/HyperDL.exe.original`，前端原版在 `ui/app.js.original`。

## 7. 本地 API

```
POST /download      {url, dir, fileName?, threads, cookie?, referer?, userAgent?, speedLimit?}
                    -> {ok, id, fileName, state}
GET  /jobs          -> {ok, jobs:[{id,url,state,total,received,speed,fileName,savePath,threads,
                                   supportsRange,elapsedMs,error}]}
GET  /job/{id}      -> {ok, job:{...}}
POST /job/{id}/pause | /resume | /cancel
GET  /health
```

## 8. 重新构建

```powershell
# 需要 JDK 21（仓库内 tools\jdk21）与 Roslyn csc（tools\roslyn\tasks\net472\csc.exe）
.\build.ps1            # 编译 jar + jlink 运行时 + 编译 exe + 部署到安装目录
```

单独跑引擎（不经浏览器）：

```powershell
java -jar xunzai-downloader.jar --port 47821
# 或者用宿主自带的端到端测试
XunZai.exe --selftest <url> --out <file> --threads 32 --report report.json
```

## 8.1 命名与版本

- 应用名：**迅载**（英文/文件名 **XunZai**），版本 **1.2.0**。
- 可执行文件 `XunZai.exe`（x64，带图标，文件版本 1.2.0.0），安装目录 `%LOCALAPPDATA%\Programs\XunZai`，
  桌面快捷方式 `迅载.lnk`。
- 版本号只在 `build.ps1` 的 `-Version` 参数里出现一次，构建时由 `hdl/build/sync_version.py`
  同时写进程序集属性、Java `VERSION` 常量与前端页面；运行时窗口标题和首页都显示 `1.2.0`。
- 图标 `hdl/build/xunzai.ico` 由 `hdl/build/make_icon.ps1` 生成（深蓝→紫渐变圆角方块 + 白色闪电，
  16/24/32/48/64/128/256 七个尺寸，经典 BMP 帧，兼容 Explorer 与 csc 的 `/win32icon`）。

## 9. 打包发布（安装包 + APK）

### 9.1 Windows 安装包

`hdl/setup/` 是一个用 C# 手写的自解压安装器（不依赖 Inno/NSIS）：

- 单文件 `迅载-1.2.0-安装包.exe`，内置 deflate 压缩的程序载荷（原始 45.24 MB → 14.99 MB）；
- 界面：图标 + 版本 + 安装位置 + "创建桌面快捷方式 / 添加到开始菜单" + 进度条；
- 安装到 `%LOCALAPPDATA%\Programs\XunZai`（不需要管理员权限）；
- 装完把自己复制成 `uninstall.exe`，并在 `HKCU\...\Uninstall\XunZai` 写卸载项（写不进去时只记日志，不影响安装）；
- 卸载会杀掉进程、删快捷方式、删目录（下载的文件和浏览器数据在 `data\`，会一起删掉，页面里有提示）；
- 支持自动化：`--silent`、`--dir=<路径>`、`--uninstall --silent`；
- 安装前会清理"父进程已退出"的 `msedgewebview2` 孤儿进程，避免 WebView2 的 dll 被占用；
- 大小相同的已存在文件直接跳过，升级时不会被占用的 dll 卡住。

构建：

```powershell
.\hdl\setup\build_setup.ps1        # 收集安装目录文件 -> 压缩 -> 编译安装包
```

### 9.2 Android APK

`android/` 是同一产品的安卓版：WebView 浏览器 + **同一份 PCL 分段下载引擎**
（`PclDownloader.java` 原样复制，只换包名）。

- 包名 `com.xunzai.browser`，应用名「迅载」，minSdk 26（Android 8.0），targetSdk 28；
- **首页页面打进 APK**：`assets/ui/home.html`（深色首页、搜索框、快捷入口、版本号）由 WebView 渲染，
  断网也能显示，样式和桌面端一套视觉；
- 点网页里的下载链接 / 打开文件地址 / 从别的应用"用浏览器打开"→ 自动抓直链，
  直接 8~64 线程下载，不弹询问（已加 http/https 的 VIEW intent）；
- 下载落在 `Download/迅载/`，顶栏"下载"按钮里看进度、速度、线程数；
- **WebView 兜底**：启动时检查 `WebView.getCurrentWebViewPackage()`，设备没有 WebView 时
  显示说明页 + "去安装/更新"按钮，而不是白屏；
- 构建不依赖 Gradle / Android Studio：aapt2（含 `-A assets`）→ javac → d8(R8) → zipalign → apksigner。

#### 关于"把 WebView 打进 APK"

Android 的 WebView 是**系统组件**（Chromium），应用无法把它的引擎打包进自己的 APK 当作渲染器用
（WebView provider 必须是系统签名/预装）。所以这里做的是：

1. 把**页面/UI**打进 APK（assets），不再依赖任何在线页面；
2. 运行时检测 WebView 是否存在，缺失时给出安装指引；
3. 真要"自带引擎"，只能换 **GeckoView**（Firefox 引擎，AAR 约 90 MB，需要把浏览器层从
   WebView API 重写成 GeckoSession API），属于另一个量级的改动。

#### 已知限制：模拟器自带的 WebView 版本偏旧

MuMu（Android 15）里的 WebView 是 `com.android.webview 110.0.5481.154.1`（Chromium 110，2023-02）。
实测：

| 站点 | 结果 |
| --- | --- |
| 百度 / MDN | 正常渲染 |
| GitHub | 会落到它自己的 `Looks like something went wrong!` 错误页 |

应用侧日志显示**没有**任何 `load-error` / `http-error` / `ssl-error`，控制台只有一条
`Found a 'popover' attribute ... you must enable Experimental Web Platform Features`——
GitHub 现在的前端用到了 Popover API（Chrome 114+ 才有），Chromium 110 上不稳定，是引擎版本的问题，
不是迅载抓错链接或代码报错。真机（WebView 13x）不会有这个问题。

要彻底摆脱系统 WebView 的版本依赖，只有换引擎（GeckoView，见上）。

#### MuMu 模拟器实测（Android 15 / x86_64）

| 项目 | 结果 |
| --- | --- |
| 安装 | `adb install` 成功，包名 `com.xunzai.browser` |
| 系统 WebView | `com.android.webview 110.0.5481.154.1`（已安装、已启用） |
| 首页 | 内置 `home.html` 正常渲染（迅载 / v1.2.0 / 快捷入口） |
| 抓链下载 | `am start -a VIEW -d http://10.0.2.2:18080/emu.bin` → 自动入队 |
| 下载结果 | `Download/迅载/emu.bin`，24.0 MB，**61.0 MB/s**，100% 完成 |
| 搜索框 | 输入 `bilibili.com` 回车 → 跳到 `https://m.bilibili.com/` |
| 用户实操 | 之前下载的 1.79 GB Minecraft 安装包也完整落在同一目录 |

```powershell
.\android\build_apk.ps1              # 输出 dist\迅载-1.2.0.apk
```

签名用的是仓库内 `android/xunzai.keystore`（口令 `xunzai123`，仅供自用，上架请换正式密钥）。

### 9.3 体积

| 产物 / 项目 | 大小 |
| --- | --- |
| `dist\迅载-1.2.0-安装包.exe` | **15.37 MB**（16,117,248 字节） |
| `dist\迅载-1.2.0.apk` | **64.9 KB**（66,406 字节，含内置首页） |
| 安装后程序文件（108 个） | **45.24 MB** |
| ├ `jre\` 精简运行时 | 43.83 MB |
| ├ `XunZai.exe` | 0.46 MB |
| ├ `xunzai-downloader.jar` | 0.02 MB |
| ├ `ui\` 前端 | 0.04 MB |
| └ WebView2 相关 dll | 0.89 MB |
| 安装后含 `uninstall.exe` 总占用 | 60.61 MB |
| 首次运行生成的 `data\`（WebView2 配置） | 约 495 MB（可按需清理） |

> APK 只有 60 KB 是因为它不含任何第三方库：界面用系统 WebView，下载引擎是自己写的纯 Java。

## 10. 已知取舍

- 没有实现 PCL 的多下载源（官方 + BMCLAPI）容错：迅载是通用浏览器，每个链接只有一个真实地址；
  保留了"结构性错误直接失败、偶发错误重试 6 次"的策略。
- 没有做 HTTP 磁盘缓存（PCL 用 CacheCow 是为了 MC 资源文件复用），浏览器场景意义不大。
- 大文件（>100 GB）未做预分配优化，靠 `truncate(total)` 在结束时定长。
