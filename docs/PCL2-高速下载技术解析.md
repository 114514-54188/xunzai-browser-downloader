# PCL2 高速下载引擎逆向解析

分析对象：`C:\Users\Administrator\Desktop\Plain Craft Launcher 2.exe`
（6 013 952 字节，SHA-256 `0DB34E19…C114397`，PE32 / .NET Framework，VB.NET + WPF，单文件发布，无附带 DLL）

## 0. 怎么拿到代码

| 步骤 | 做法 |
| --- | --- |
| 确认托管程序集 | 解析 PE → CLR 头存在、`DataDirectory[14]` 有值、`AssemblyRef` 里有 `mscorlib`/`PresentationFramework` |
| 读元数据 | 用 `dnfile` 解析 `#~` 流：665 个 TypeDef、6 341 个 MethodDef、3 200 个 MemberRef |
| 读全部字符串 | 手工解析 `#US` 堆，得到 6 336 条字面量（下载相关的报错文案全在这里） |
| 反编译 | 自建 CLI：Roslyn/`csc` 编译 → 加载 `ICSharpCode.Decompiler 9.1`（.NET Framework 4.8 跑 netstandard2.0 + bindingRedirect），`DecompileTypeAsString` 逐类型输出 |
| 结果 | 166 个顶层类型全部成功，约 310 万字符 C#，零失败 |

反编译时 `Logger.Error` 的第三个参数直接暴露了原始路径：

```
E:\Projects\PCL\本体代码\Plain Craft Launcher 2\Modules\Base\ModNet.vb
```

下载相关的类型全部在 `ModNet.vb`（4 800 行左右），另外还有 `ModDownload.vb`（下载源清单）、`ModDownloadLib`（资源/整合包）。

## 1. 类结构

```
PCL.ModNet                    静态门面：NetRequestByClient / NetDownloadByClient / SendRequest
 ├─ NetManagerClass           全局调度：任务表、线程配额、限速令牌桶、速度统计、缓存锁
 │   ├─ AllFiles              所有在跑的 NetFile
 │   ├─ Tasks                 所有在跑的 NetThread
 │   ├─ NetTaskThreadCount    当前线程数（全局）
 │   └─ NetTaskSpeedLimitHigh / Left   令牌桶
 ├─ NetFile                   一个文件的下载任务（分段链表 + 状态机 + 失败策略）
 │   ├─ Threads : NetThread   分段链表头
 │   ├─ Sources / SourcesOnce 下载源（官方 / BMCLAPI 镜像）
 │   └─ State : NetState      Connecting→Reading→Merging→Done
 └─ NetThread                 一个分段线程：起点 / 已下 / 终点 / 源 / 失败计数
```

配套的 `PCL.ValidateHttp`、`CacheCow.*`（HTTP 缓存）、`ThrottleDebounce`（进度事件合并）负责另外两块。

## 2. HTTP 层

- `NetRequestByClient` / `NetDownloadByClient` 统一走 `HttpClient`，UA 固定为：

  ```
  PCL2/{0}.{1} Mozilla/5.0 AppleWebKit/537.36 Chrome/63.0.3239.132 Safari/537.36
  ```

- 启动时打开 `Tls12 | Tls13`，`DefaultConnectionLimit = 64`，`Expect100Continue = false`。
- 有代理/自定义 DNS 的逻辑（`NetPreDownloadBehaviour`），UWP 图片缓存之类走 `CacheCow.Client.FileStore` 落盘缓存。
- 下载源是"可失败"实体（`NetSource`），带 `FailCount`、`IsDisabled`、`DisabledReason`。

## 3. 分段模型：链表 + "谁的终点就是下个起点 - 1"

`NetThread` 只记录 `DownloadStart` 和 `DownloadDone`，终点是**算出来的**：

```csharp
public long DownloadEnd {
    get {
        lock (Task.LockChain) {
            if (NextThread == null)
                return Task.IsUnknownSize ? 1000000000000L : Task.FileSize - 1;
            return NextThread.DownloadStart - 1;
        }
    }
}
public long DownloadUndone => DownloadEnd - (DownloadStart + DownloadDone) + 1;
```

好处：插入/删除线程不用重算所有区间，只要把它接到链表里，两边的区间自动收窄。
"文件大小未知"用 `FileSize == -2` 当哨兵，此时终点给 `1e12`，等于让这一个线程一路读到 EOF。

## 4. 加速策略：在最大剩余段的后 40% 处切一刀

这是 PCL 和"固定 N 等分"最大的区别 —— 分段是**动态**长出来的，`NetFile.TryBeginThread()`：

```csharp
if (NetTaskThreadCount >= NetTaskThreadLimit || !HasAvailableSource()
    || (IsNoSplit && Threads != null && Threads.State != NetState.Canceled))
    return null;                                   // 配额满 / 没可用源 / 不允许分段

// 1) 优先复用被取消线程留下的空洞
foreach (NetThread t in Threads)
    if (t.State == NetState.Canceled && t.DownloadUndone > 0)
        { num = t.DownloadStart + t.DownloadDone; ... }

// 2) 否则挑"剩余最多"的那个线程
NetThread netThread = Threads;
foreach (NetThread t in Threads)
    if (t.DownloadUndone > netThread.DownloadUndone) netThread = t;

// 3) 剩余不足 256KB 就别切了
if (netThread != null && netThread.DownloadUndone >= 262144) {
    num = (long)Math.Round(netThread.DownloadEnd - netThread.DownloadUndone * 0.4);
    ...
}
```

即：**新线程从老线程剩余区间的 40% 处开始**，老线程留 60%，新线程拿 40%。
配合 `DownloadEnd = Next.DownloadStart - 1`，插入后自动变成 `[start … 40%]` 和 `[40% … end]`。

还有一条很现实的规则：**某些源干脆不切**：

```csharp
if (url.Contains("pcl2-server") || url.Contains("meloong.com") || url.Contains("bmclapi")
    || url.Contains("github.com") || url.Contains("optifine.net") || url.Contains("momot.rs"))
    return null;
```

这些站对单 IP 有连接数/速率限制，多开线程只会互相拖慢。

线程配额：

```csharp
public static int NetTaskThreadLimit => Settings.Get<int>("ToolDownloadThread") + 1;   // 全局
```

设置项 `ToolDownloadThread` 的提示文案（取自 `#US` 堆）是：

> 如果设置过多的下载线程，可能会导致下载时出现非常严重的卡顿。
> 一般设置 64 线程即可满足大多数下载需求，除非你知道你在干什么，否则不建议设置更多的线程数！

## 5. 断点续传与 Range 校验

每个 `NetThread` 都是"从 `DownloadStart+DownloadDone` 开始再要一次 Range"的循环，所以天然支持断点续传。
但 PCL 对服务器返回的分段**取严格校验**，这是它比一般下载器稳的地方：

```csharp
if (Th.DownloadStart > 0 && num3 >= FileSize) goto done;
if (FileSize - Th.DownloadStart != num3)
    throw new RangeNotSupportedException(
        $"获取到的分段大小不一致：Range 起始于 {Th.DownloadStart}，预期 ContentLength 为 {FileSize - Th.DownloadStart}，返回 ContentLength 为 {num3}，总文件大小 {FileSize}");
```

探测阶段同样校验（对应文案）：

```
该下载源不支持分段下载：Range 起始于 {0}，预期 ContentLength 为 {1}，返回 ContentLength 为 {2}，总文件大小 {3}
{0}：下载源被禁用（{1}，Range 问题：{2}）：{3}
{0}：文件大小未知，但已从其他下载源获取，不作处理
{0}：已无可用下载源，下载失败
```

一旦判定"这个源不老实"，就把它 `IsDisabled = true` 记到 "已禁用的下载源" 列表里，换下一个源；所有源都废了才失败。

## 6. 失败处理

失败是否"禁用整个源"，条件写得很细（`NetFile.Thread` 的 catch 里）：

```csharp
if (IsMergeFailure || flag
    || ex.Message.Contains("(502)") || ex.Message.Contains("(404)")
    || ex.Message.Contains("未能解析") || ex.Message.Contains("无返回数据") || ex.Message.Contains("空间不足")
    || ((ex.Message.Contains("(403)") || ex.Message.Contains("(429)")) && !Th.Source.Url.Contains("bmclapi"))
    || (Th.Source.FailCount >= MathUtils.Clamp(NetTaskThreadLimit, 5, 30) && DownloadDone < 1)
    || Th.Source.FailCount > NetTaskThreadLimit + 2)
{ ... 禁用该源 ... }
```

翻译一下：**结构性错误（404/502/解析失败/空间不足/403/429）立刻换源；偶发网络错误按 `clamp(线程数, 5, 30)` 次重试后再换源**。

## 7. 限速：令牌桶，每 100ms 补 1/10

设置值 `ToolDownloadSpeed` 映射成 `NetTaskSpeedLimitHigh`（字节/秒）：

```csharp
if (num <= 10)      _NetTaskSpeedLimitHigh = (num + 1) * 0.1MB;
else if (num <= 20) _NetTaskSpeedLimitHigh = (num - 11) * 0.5MB;
else if (num <= 30) _NetTaskSpeedLimitHigh = (num - 21) * 1MB;
else                _NetTaskSpeedLimitHigh = -1;   // 不限速
```

消费侧是全局令牌桶，每 100ms 加 `limit/10`：

```csharp
Interlocked.Add(ref NetTaskSpeedLimitLeft, (long)Math.Round(NetTaskSpeedLimitHigh / 10.0));
while (NetTaskSpeedLimitHigh > 0 && NetTaskSpeedLimitLeft <= 0) { /* 等待 */ }
```

## 8. 速度统计

`NetThread.get_Speed` 是**滑动窗口**，窗口不足 200ms 就不更新，避免数字乱跳：

```csharp
if (GetTimeMs() - SpeedLastTime > 200) {
    _Speed = Math.Round((DownloadDone - SpeedLastDone) * 1000.0 / (now - SpeedLastTime));
    SpeedLastDone = DownloadDone; SpeedLastTime += (now - SpeedLastTime);
}
```

## 9. 其它细节

- 磁盘空间预检：剩余空间 > 50MB 才检查，且"缓存盘要 1.1 倍 + 目标盘要 1 倍 + 5MB"，不够直接报"磁盘空间不足"。
- 线程优先级 `ThreadPriority.BelowNormal`，避免满速下载把界面卡死。
- 先写到 `ModBase.PathTemp` 的临时缓存文件，校验（大小/SHA1）通过后再搬到目标位置 —— `NetState.Merging` 就是这一步。
- 进度事件用 `ThrottleDebounce` 合并，避免高频回调刷爆 UI。
- 下载源清单来自 `ModDownload.vb`：Mojang 官方 + `bmclapi2.bangbang93.com` 镜像（`/mc/game/version_manifest.json`、`/libraries`、`/assets`、`/maven`…）。

## 10. 一页总结

| 技术点 | PCL2 的做法 | 效果 |
| --- | --- | --- |
| 分段方式 | 链表区间，`终点 = 下个起点-1` | 插入/删除线程 O(1) |
| 加速策略 | 在最大剩余段的末尾 40% 处插入新线程，剩余 < 256KB 不切 | 请求数按需增长，尾段自动合并 |
| 线程数 | 设置 + 1，全局共享配额 | 不会因为多任务把机器打死 |
| Range 校验 | 校验 `Content-Range` 起点与长度 | 服务器不支持 Range 立刻退化为单线程/换源 |
| 断点续传 | 从 `起点+已下` 再要 Range | 断线重连不重下 |
| 源容错 | 结构性错误立即换源，偶发错误重试 5~30 次 | BMCLAPI/OptiFine 等多源场景稳 |
| 限速 | 全局令牌桶，100ms 补 1/10 | 限速不抖 |
| 速度 | 200ms 滑窗 | 数值平滑 |
| 落盘 | 临时文件 + 校验 + 搬移 | 下载失败不留半截文件 |
