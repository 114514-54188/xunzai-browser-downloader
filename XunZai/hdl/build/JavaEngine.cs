using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace XunZai;

/// <summary>
/// 与 Java 高速下载后端 (xunzai-downloader.jar) 的桥接层。
/// 进程内单例：第一次下载时拉起 Java 服务，之后复用同一个 127.0.0.1 端口。
/// </summary>
internal static class JavaEngine
{
    private static readonly object Gate = new object();

    private static Process process;
    private static string baseUrl;
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        ServicePointManager.DefaultConnectionLimit = 64;
        ServicePointManager.Expect100Continue = false;
        HttpClient client = new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(20);
        return client;
    }

    public static string BaseUrl
    {
        get
        {
            EnsureStarted();
            return baseUrl;
        }
    }

    public static void EnsureStarted()
    {
        if (!string.IsNullOrEmpty(baseUrl) && process != null && !process.HasExited && Probe(baseUrl))
        {
            return;
        }
        lock (Gate)
        {
            if (!string.IsNullOrEmpty(baseUrl) && process != null && !process.HasExited && Probe(baseUrl))
            {
                return;
            }
            baseUrl = null;
            string runtime = FindJava();
            string jar = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "xunzai-downloader.jar");
            if (runtime == null)
            {
                throw new IOException("没有找到 Java 运行时（应有 jre\\bin\\java.exe，或系统 PATH 中的 java）");
            }
            if (!File.Exists(jar))
            {
                throw new IOException("缺少下载引擎 xunzai-downloader.jar：" + jar);
            }
            Exception last = null;
            int[] ports = new int[] { 47821, 47822, 47823, 47824, 47831 };
            foreach (int port in ports)
            {
                try
                {
                    ProcessStartInfo startInfo = new ProcessStartInfo(runtime)
                    {
                        Arguments = "-Dfile.encoding=UTF-8 -jar \"" + jar + "\" --port " + port
                            + " --parent " + Process.GetCurrentProcess().Id,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                    };
                    Process started = Process.Start(startInfo);
                    string candidate = "http://127.0.0.1:" + port;
                    if (WaitReady(candidate, 12000))
                    {
                        process = started;
                        baseUrl = candidate;
                        Log.Line("java engine up at " + candidate + " (pid " + started.Id + ")");
                        started.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) Log.Line("[java] " + e.Data); };
                        started.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) Log.Line("[java:err] " + e.Data); };
                        started.BeginOutputReadLine();
                        started.BeginErrorReadLine();
                        return;
                    }
                    try
                    {
                        started.Kill();
                    }
                    catch
                    {
                    }
                    last = new IOException("Java 引擎在端口 " + port + " 上没有就绪");
                }
                catch (Exception ex)
                {
                    last = ex;
                }
            }
            throw last ?? new IOException("无法启动 Java 下载引擎");
        }
    }

    private static bool Probe(string url)
    {
        try
        {
            using (HttpResponseMessage response = Http.GetAsync(url + "/health").GetAwaiter().GetResult())
            {
                return response.IsSuccessStatusCode;
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitReady(string url, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Probe(url))
            {
                return true;
            }
            Thread.Sleep(150);
        }
        return false;
    }

    private static string FindJava()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates = new string[]
        {
            Path.Combine(baseDir, "jre", "bin", "java.exe"),
            Path.Combine(baseDir, "jre", "bin", "javaw.exe"),
            Path.Combine(baseDir, "runtime", "bin", "java.exe")
        };
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        string javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrEmpty(javaHome))
        {
            string candidate = Path.Combine(javaHome, "bin", "java.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string piece in path.Split(';'))
        {
            if (piece.Trim().Length == 0)
            {
                continue;
            }
            try
            {
                string candidate = Path.Combine(piece.Trim(), "java.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }
        return null;
    }

    /* ---------------- HTTP ---------------- */

    public static Dictionary<string, object> Post(string path, object payload)
    {
        string json = payload == null ? "{}" : new JavaScriptSerializer().Serialize(payload);
        return Send(HttpMethod.Post, path, json);
    }

    public static Dictionary<string, object> Get(string path)
    {
        return Send(HttpMethod.Get, path, null);
    }

    private static Dictionary<string, object> Send(HttpMethod method, string path, string json)
    {
        EnsureStarted();
        using (HttpRequestMessage request = new HttpRequestMessage(method, baseUrl + path))
        {
            if (json != null)
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            using (HttpResponseMessage response = Http.SendAsync(request).GetAwaiter().GetResult())
            {
                string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (string.IsNullOrEmpty(text))
                {
                    return new Dictionary<string, object>();
                }
                Dictionary<string, object> parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
                return parsed ?? new Dictionary<string, object>();
            }
        }
    }

    public static string Str(Dictionary<string, object> map, string key)
    {
        object value;
        if (map == null || !map.TryGetValue(key, out value) || value == null)
        {
            return null;
        }
        return Convert.ToString(value);
    }

    public static long Long(Dictionary<string, object> map, string key)
    {
        object value;
        if (map == null || !map.TryGetValue(key, out value) || value == null)
        {
            return 0L;
        }
        try
        {
            return Convert.ToInt64(value);
        }
        catch
        {
            return 0L;
        }
    }

    public static double Double(Dictionary<string, object> map, string key)
    {
        object value;
        if (map == null || !map.TryGetValue(key, out value) || value == null)
        {
            return 0.0;
        }
        try
        {
            return Convert.ToDouble(value);
        }
        catch
        {
            return 0.0;
        }
    }

    public static bool Bool(Dictionary<string, object> map, string key)
    {
        object value;
        if (map == null || !map.TryGetValue(key, out value) || value == null)
        {
            return false;
        }
        try
        {
            return Convert.ToBoolean(value);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 下载任务：对外保持原有 API（State/Received/Speed/Prepare/Start/Pause/Cancel），
/// 实际的多线程分段下载全部交给 Java 引擎（PCL 同款算法）。
/// </summary>
internal sealed class DownloadTask
{
    private readonly string url;
    private readonly string directory;
    private readonly RequestContext context;
    private readonly object gate = new object();

    private string jobId;
    private string savePath = "";
    private string fileName = "";
    private int threads;
    private long total;
    private long received;
    private double speed;
    private bool supportsRange;
    private string error;
    private TaskState state = TaskState.Idle;
    private bool finished;
    private long startTicks;

    private Thread poller;
    private volatile bool stopPolling;
    private int pollMisses;
    private int recoveries;

    public DownloadTask(string url, string savePath, int threads)
        : this(url, savePath, threads, null)
    {
    }

    public DownloadTask(string url, string savePath, int threads, RequestContext context)
    {
        this.url = url;
        this.context = context;
        this.threads = Math.Max(1, Math.Min(64, threads));
        string explicitName;
        this.directory = ResolveDirectory(savePath, out explicitName);
        this.fileName = string.IsNullOrEmpty(explicitName) ? GuessFileName(url) : explicitName;
        if (!string.IsNullOrEmpty(this.fileName))
        {
            this.savePath = Path.Combine(this.directory, this.fileName);
        }
    }

    /// <summary>
    /// 把宿主传进来的"保存位置"归一化：目录则沿用目录，完整文件路径则保留文件名。
    /// </summary>
    private static string ResolveDirectory(string savePath, out string explicitFileName)
    {
        explicitFileName = null;
        try
        {
            if (string.IsNullOrWhiteSpace(savePath))
            {
                return KnownFolders.Downloads();
            }
            savePath = savePath.Trim().Trim('"');
            if (Directory.Exists(savePath))
            {
                return savePath;
            }
            if (savePath.EndsWith("\\") || savePath.EndsWith("/"))
            {
                return savePath.TrimEnd('\\', '/');
            }
            string name = Path.GetFileName(savePath);
            string parent = Path.GetDirectoryName(savePath);
            if (!string.IsNullOrEmpty(name) && name.Contains(".") && !string.IsNullOrEmpty(parent))
            {
                explicitFileName = name;
                return parent;
            }
            return string.IsNullOrEmpty(parent) ? savePath : parent;
        }
        catch
        {
            return KnownFolders.Downloads();
        }
    }

    private static string GuessFileName(string url)
    {
        try
        {
            Uri uri = new Uri(url);
            string name = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch
        {
            return null;
        }
    }

    public string Url
    {
        get { return url; }
    }

    public string SavePath
    {
        get { lock (gate) { return savePath; } }
    }

    public string FileName
    {
        get { lock (gate) { return fileName; } }
    }

    public int Threads
    {
        get { lock (gate) { return threads; } }
    }

    public long Total
    {
        get { lock (gate) { return total; } }
    }

    public bool SupportsRange
    {
        get { lock (gate) { return supportsRange; } }
    }

    public string Error
    {
        get { lock (gate) { return error; } }
    }

    public TaskState State
    {
        get { lock (gate) { return state; } }
    }

    public bool IsFinished
    {
        get
        {
            TaskState current = State;
            return current == TaskState.Completed || current == TaskState.Failed || current == TaskState.Canceled;
        }
    }

    public long Received
    {
        get { lock (gate) { return received; } }
    }

    public double Speed
    {
        get { lock (gate) { return speed; } }
    }

    public long ElapsedMs
    {
        get
        {
            lock (gate)
            {
                if (startTicks == 0L)
                {
                    return 0L;
                }
                return (Stopwatch.GetTimestamp() - startTicks) * 1000L / Stopwatch.Frequency;
            }
        }
    }

    /// <summary>创建 Java 侧任务并等它把文件名/大小探测出来。</summary>
    public void Prepare()
    {
        lock (gate)
        {
            state = TaskState.Probing;
        }
        Dictionary<string, object> payload = BuildPayload();
        Dictionary<string, object> response = JavaEngine.Post("/download", payload);
        if (!JavaEngine.Bool(response, "ok"))
        {
            string message = JavaEngine.Str(response, "error") ?? "下载引擎拒绝了任务";
            Fail(message);
            throw new IOException(message);
        }
        jobId = JavaEngine.Str(response, "id");
        if (string.IsNullOrEmpty(jobId))
        {
            Fail("下载引擎没有返回任务 id");
            throw new IOException("下载引擎没有返回任务 id");
        }
        Log.Line("java job " + jobId + " url=" + url);

        // 等探测结束，拿到最终文件名与总大小
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 60000)
        {
            Apply(Query());
            string current = CurrentState();
            if (current == "failed")
            {
                string message = Error ?? "探测失败";
                throw new IOException(message);
            }
            if (total > 0 || current == "completed")
            {
                lock (gate)
                {
                    state = TaskState.Idle;
                }
                return;
            }
            Thread.Sleep(120);
        }
        lock (gate)
        {
            state = TaskState.Idle;
        }
    }

    public void Start()
    {
        lock (gate)
        {
            if (state == TaskState.Running || IsFinished)
            {
                return;
            }
            if (startTicks == 0L)
            {
                startTicks = Stopwatch.GetTimestamp();
            }
            state = TaskState.Running;
        }
        EnsurePoller();
    }

    public void Pause()
    {
        lock (gate)
        {
            if (state != TaskState.Running)
            {
                return;
            }
            state = TaskState.Paused;
        }
        TryJava("/job/" + jobId + "/pause");
        Log.Line("paused " + jobId + " at " + Received + "/" + Total);
    }

    public void Resume()
    {
        lock (gate)
        {
            if (state != TaskState.Paused)
            {
                return;
            }
            state = TaskState.Running;
        }
        TryJava("/job/" + jobId + "/resume");
        EnsurePoller();
        Log.Line("resumed " + jobId + " at " + Received + "/" + Total);
    }

    public void Cancel()
    {
        lock (gate)
        {
            if (IsFinished)
            {
                return;
            }
            state = TaskState.Canceled;
            finished = true;
        }
        stopPolling = true;
        TryJava("/job/" + jobId + "/cancel");
        Log.Line("canceled " + jobId + " at " + Received + "/" + Total);
    }

    /// <summary>提交给 Java 引擎的任务描述。</summary>
    private Dictionary<string, object> BuildPayload()
    {
        return new Dictionary<string, object>
        {
            ["url"] = url,
            ["dir"] = directory,
            ["threads"] = threads,
            ["fileName"] = string.IsNullOrEmpty(fileName) ? null : fileName,
            ["cookie"] = context == null ? null : context.Cookie,
            ["referer"] = context == null ? null : context.Referer,
            ["userAgent"] = context == null ? null : context.UserAgent
        };
    }

    /// <summary>
    /// 引擎进程被关掉/崩掉后，job id 就失效了。这里自动重新提交一次任务（从头下），
    /// 而不是让界面一直卡在"下载中"。
    /// </summary>
    private void RecoverEngine()
    {
        if (recoveries >= 1 || finished || State == TaskState.Canceled)
        {
            Fail("下载引擎意外退出，任务已中断，请重新下载");
            return;
        }
        recoveries++;
        try
        {
            Log.Line("java engine lost, re-submitting job for " + url);
            Dictionary<string, object> response = JavaEngine.Post("/download", BuildPayload());
            if (!JavaEngine.Bool(response, "ok"))
            {
                Fail("下载引擎异常：" + (JavaEngine.Str(response, "error") ?? "未知错误"));
                return;
            }
            jobId = JavaEngine.Str(response, "id");
            pollMisses = 0;
            lock (gate)
            {
                received = 0L;
                speed = 0.0;
                error = null;
            }
            Log.Line("recovered as java job " + jobId);
        }
        catch (Exception ex)
        {
            Fail("下载引擎异常：" + ex.Message);
        }
    }

    private void TryJava(string path)
    {
        try
        {
            JavaEngine.Post(path, new Dictionary<string, object>());
        }
        catch (Exception ex)
        {
            Log.Line("java call failed " + path + ": " + ex.Message);
        }
    }

    private Dictionary<string, object> Query()
    {
        try
        {
            Dictionary<string, object> response = JavaEngine.Get("/job/" + jobId);
            object job;
            if (response.TryGetValue("job", out job))
            {
                return job as Dictionary<string, object>;
            }
            return response;
        }
        catch (Exception ex)
        {
            Log.Line("poll failed " + jobId + ": " + ex.Message);
            return null;
        }
    }

    private string CurrentState()
    {
        lock (gate)
        {
            return StateText(state);
        }
    }

    private void Apply(Dictionary<string, object> info)
    {
        if (info == null || !info.ContainsKey("state"))
        {
            // 引擎重启后 job 不存在了（404），连续几次都查不到就自动恢复
            pollMisses++;
            if (pollMisses >= 6 && !finished && State != TaskState.Canceled)
            {
                RecoverEngine();
            }
            return;
        }
        if (pollMisses != 0)
        {
            pollMisses = 0;
        }
        lock (gate)
        {
            if (finished)
            {
                return;
            }
            string remote = JavaEngine.Str(info, "state");
            long remoteTotal = JavaEngine.Long(info, "total");
            if (remoteTotal > 0)
            {
                total = remoteTotal;
            }
            received = JavaEngine.Long(info, "received");
            speed = JavaEngine.Double(info, "speed");
            supportsRange = JavaEngine.Bool(info, "supportsRange");
            int remoteThreads = (int)JavaEngine.Long(info, "threads");
            if (remoteThreads > 0)
            {
                threads = remoteThreads;
            }
            string remoteName = JavaEngine.Str(info, "fileName");
            if (!string.IsNullOrEmpty(remoteName))
            {
                fileName = remoteName;
            }
            string remotePath = JavaEngine.Str(info, "savePath");
            if (!string.IsNullOrEmpty(remotePath))
            {
                savePath = remotePath;
            }
            string remoteError = JavaEngine.Str(info, "error");
            if (!string.IsNullOrEmpty(remoteError))
            {
                error = remoteError;
            }
            switch (remote)
            {
                case "probing":
                    if (state != TaskState.Paused)
                    {
                        state = TaskState.Probing;
                    }
                    break;
                case "running":
                    if (state != TaskState.Paused)
                    {
                        state = TaskState.Running;
                    }
                    break;
                case "completed":
                    state = TaskState.Completed;
                    finished = true;
                    stopPolling = true;
                    break;
                case "failed":
                    state = TaskState.Failed;
                    finished = true;
                    stopPolling = true;
                    if (string.IsNullOrEmpty(error))
                    {
                        error = "下载失败";
                    }
                    break;
                case "canceled":
                    state = TaskState.Canceled;
                    finished = true;
                    stopPolling = true;
                    break;
                case "paused":
                    if (state != TaskState.Canceled)
                    {
                        state = TaskState.Paused;
                    }
                    break;
            }
        }
    }

    private void EnsurePoller()
    {
        if (poller != null && poller.IsAlive)
        {
            return;
        }
        stopPolling = false;
        poller = new Thread(PollLoop);
        poller.IsBackground = true;
        poller.Name = "xunzai-java-poll";
        poller.Start();
    }

    private void PollLoop()
    {
        while (!stopPolling && !string.IsNullOrEmpty(jobId))
        {
            Apply(Query());
            if (IsFinished)
            {
                return;
            }
            Thread.Sleep(150);
        }
    }

    private void Fail(string message)
    {
        lock (gate)
        {
            error = message;
            state = TaskState.Failed;
            finished = true;
        }
    }

    public Dictionary<string, object> Snapshot()
    {
        lock (gate)
        {
            Dictionary<string, object> dictionary = new Dictionary<string, object>();
            dictionary["state"] = StateText(state);
            dictionary["total"] = total;
            dictionary["received"] = received;
            dictionary["speed"] = Math.Round(speed);
            dictionary["fileName"] = fileName;
            dictionary["savePath"] = savePath;
            dictionary["elapsedMs"] = ElapsedMs;
            dictionary["error"] = error;
            dictionary["supportsRange"] = supportsRange;
            dictionary["threads"] = threads;
            long left = total - received;
            dictionary["eta"] = speed > 1024.0 && left > 0 ? (long)((double)left / speed) : -1L;
            dictionary["segments"] = new List<object>();
            dictionary["engine"] = "java-pcl";
            return dictionary;
        }
    }

    private static string StateText(TaskState value)
    {
        switch (value)
        {
            case TaskState.Probing: return "probing";
            case TaskState.Running: return "running";
            case TaskState.Paused: return "paused";
            case TaskState.Completed: return "completed";
            case TaskState.Failed: return "failed";
            case TaskState.Canceled: return "canceled";
            default: return "idle";
        }
    }
}
