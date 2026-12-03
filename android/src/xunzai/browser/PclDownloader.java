package com.xunzai.browser;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.net.URL;
import java.nio.ByteBuffer;
import java.nio.channels.FileChannel;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.nio.file.StandardOpenOption;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicLong;

/**
 * PCL(Plain Craft Launcher 2) 风格的高速分段下载引擎（Android 版与桌面版共用同一份实现）。
 *
 * 关键算法(取自 PCL2 ModNet/NetFile 的行为):
 *  - 用 Range: bytes=0-0 探测, 206 说明支持分段, 从 Content-Range 取总长;
 *  - 线程之间用链表维护分段: 每个线程的终点 = 下一个线程的起点 - 1;
 *  - 需要加速时, 找到"剩余最多"的线程, 在其区间末尾 40% 处插入新线程(60/40 切分);
 *  - 剩余不足 256KB 不再切分; 服务器不支持 Range 时退化为单线程;
 *  - 每个线程断点续传: 失败后用 Range 从 已下+起点 继续;
 *  - 响应必须校验 Content-Range/Content-Length, 不一致即判定该源不支持分段;
 *  - 全局令牌桶限速, 每 100ms 补充 limit/10。
 *
 * 稳定性补充:
 *  - 每次连接都有读超时(无数据算卡死), 断流后从断点重连, 而不是丢掉整段;
 *  - 5xx/408/429/超时/连接重置都算"可重试", 401/403/404/410 直接判死;
 *  - 429/503 尊重 Retry-After; 退避指数增长并带随机抖动, 避免多线程同步重连;
 *  - 暂停/取消会立刻 disconnect 所有在跑连接, 不再等读超时;
 *  - 全局"长时间无进度"看门狗, 单段反复失败时自动停止继续切分;
 *  - 完成后校验文件长度。
 */
public final class PclDownloader {

    /** 单段最小可切分余量(PCL 的 262144)。 */
    private static final long MIN_SPLIT_REMAINING = 262144L;
    /** 切分比例: 新线程从剩余部分的 40% 处开始, 老线程保留前 60%。 */
    private static final double SPLIT_RATIO = 0.4d;
    /** 读缓冲区, 越大越省 syscall, 128KB 在千兆网下表现稳定。 */
    private static final int BUFFER_SIZE = 128 * 1024;
    /** 单片段的失败重试次数。 */
    private static final int MAX_ATTEMPTS = 8;
    /** 速度采样窗口(PCL 是 200ms 以上)。 */
    private static final long SPEED_WINDOW_MS = 300L;
    /** 单次读取多久没有数据就认为这条连接死了(毫秒), 读超时的兜底值。 */
    private static final int READ_TIMEOUT_MS = 30000;
    /** 建立连接超时。 */
    private static final int CONNECT_TIMEOUT_MS = 12000;
    /** 一条连接多久没有新字节就主动断开重连(比读超时更快自愈)。 */
    private static final long STALL_DISCONNECT_MS = 12000L;
    /** 整个任务多久没有任何字节进账就判失败(毫秒)。 */
    private static final long JOB_STALL_LIMIT_MS = 180000L;
    /** 同一分段两次重连之间的最小间隔(毫秒)。 */
    private static final long RESPAWN_INTERVAL_MS = 200L;
    /** 单段失败多少次后不再切分(服务器明显扛不住时降速保稳)。 */
    private static final int DEGRADE_AFTER_FAILURES = 3;

    private static final String DEFAULT_UA =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
          + "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 XunZai/1.2.0";

    private final Map<String, Job> jobs = new ConcurrentHashMap<>();
    private final AtomicLong seq = new AtomicLong();

    public PclDownloader() {
    }

    public Job get(String id) {
        return jobs.get(id);
    }

    public List<Job> all() {
        return new ArrayList<>(jobs.values());
    }

    public Job create(Options opt) {
        String id = String.valueOf(seq.incrementAndGet());
        Job job = new Job(id, opt);
        jobs.put(id, job);
        return job;
    }

    public static final class Options {
        public String url;
        public String dir;
        public String fileName;
        public String cookie;
        public String referer;
        public String userAgent;
        public int threads = 16;
        public long speedLimit = 0L;
    }

    /** 一个分段; start 固定, done 递增, next 指向下一个分段。 */
    public final class Seg {
        final Job job;
        final long start;
        volatile long done;
        volatile Seg next;
        volatile boolean cancelled;
        volatile boolean eof;
        volatile Thread thread;
        /** 上次被重新拉起的时间, 用于限制重连频率。 */
        volatile long lastStartMs;
        /** 该分段累计失败次数。 */
        volatile int failures;

        Seg(Job job, long start) {
            this.job = job;
            this.start = start;
        }

        long end() {
            Seg n = next;
            if (n != null) {
                return n.start - 1L;
            }
            return job.unknownSize ? Long.MAX_VALUE / 4 : job.total - 1L;
        }

        long remaining() {
            long e = end();
            long from = start + done;
            return e < from ? 0L : (e - from + 1L);
        }

        long absoluteDone() {
            return start + done;
        }
    }

    public final class Job {
        final String id;
        final String url;
        volatile String finalUrl;
        volatile String dirPath;
        volatile String fileName;
        volatile String savePath;
        final String cookie;
        final String referer;
        final String userAgent;
        final int threadLimit;
        final long speedLimit;

        volatile String state = "probing";
        volatile long total = -1L;
        volatile boolean unknownSize;
        volatile boolean noSplit;
        volatile String error;
        volatile String contentType;

        volatile boolean paused;
        volatile boolean canceled;
        volatile boolean finished;

        final Object chainLock = new Object();
        Seg head;
        int segCount;

        FileChannel channel;
        Path target;

        final AtomicLong received = new AtomicLong();
        volatile double speed;
        private long lastSampleMs;
        private long lastSampleBytes;
        private long startMs;
        private long finishedMs;

        private volatile Thread driver;

        /** 当前在跑的连接 -> 最近一次收到字节的时间；暂停/取消/卡死时可以立刻断开。 */
        private final java.util.Map<HttpURLConnection, java.util.concurrent.atomic.AtomicLong> activeConns =
                new java.util.concurrent.ConcurrentHashMap<>();
        /** 最近一次"有字节进账"的时间和字节数, 用于全局卡死检测。 */
        private volatile long lastProgressMs;
        private volatile long lastProgressBytes;
        private final java.util.Random jitter = new java.util.Random();

        // 令牌桶限速
        private final Object throttleLock = new Object();
        private double tokens;
        private long lastRefillMs;

        Job(String id, Options opt) {
            this.id = id;
            this.url = opt.url;
            this.dirPath = opt.dir;
            this.fileName = opt.fileName;
            this.cookie = opt.cookie;
            this.referer = opt.referer;
            this.userAgent = opt.userAgent == null || opt.userAgent.isBlank() ? DEFAULT_UA : opt.userAgent;
            this.threadLimit = Math.max(1, Math.min(128, opt.threads));
            this.speedLimit = Math.max(0L, opt.speedLimit);
        }

        /* ---------------- 对外控制 ---------------- */

        public void start() {
            if (driver != null) {
                return;
            }
            driver = new Thread(this::run, "xunzai-job-" + id);
            driver.setDaemon(true);
            driver.start();
        }

        public void pause() {
            if (finished) {
                return;
            }
            paused = true;
            if (!"completed".equals(state) && !"failed".equals(state)) {
                state = "paused";
            }
            // 立刻踢醒阻塞中的 read, 不用等 20 秒读超时
            closeConnections();
        }

        public void resume() {
            if (finished || !paused) {
                return;
            }
            paused = false;
            state = "running";
            resetSpeedSample();
            Thread d = driver;
            if (d == null || !d.isAlive()) {
                driver = new Thread(this::drive, "xunzai-job-" + id);
                driver.setDaemon(true);
                driver.start();
            }
        }

        public void cancel() {
            canceled = true;
            paused = false;
            state = "canceled";
            finished = true;
            closeChannel();
            closeConnections();
            Thread d = driver;
            if (d != null) {
                d.interrupt();
            }
            for (Seg s : snapshot()) {
                Thread t = s.thread;
                if (t != null) {
                    t.interrupt();
                }
            }
            try {
                if (target != null) {
                    Files.deleteIfExists(target);
                }
            } catch (IOException ignored) {
            }
        }

        /* ---------------- 主流程 ---------------- */

        private void run() {
            startMs = System.currentTimeMillis();
            try {
                probe();
                if (canceled) {
                    return;
                }
                openTarget();
                Seg first = new Seg(this, 0L);
                synchronized (chainLock) {
                    head = first;
                    segCount = 1;
                }
                state = "running";
                drive();
            } catch (IOException e) {
                fail(e.getMessage() == null ? e.toString() : e.getMessage());
            } catch (Exception e) {
                fail(e.getClass().getSimpleName() + ": " + e.getMessage());
            }
        }

        /** 调度主循环: 起线程 + 动态切分 + 统计速度 + 判定完成。 */
        private void drive() {
            state = "running";
            lastProgressMs = System.currentTimeMillis();
            lastProgressBytes = received.get();
            while (!canceled) {
                if (paused) {
                    sleep(120);
                    continue;
                }
                ensureWorkers();
                reapStalledConnections();
                trySplit();
                sampleSpeed();
                if (allDone()) {
                    finish();
                    return;
                }
                checkStall();
                sleep(80);
            }
        }

        /** 全局看门狗: 长时间一个字节都没进账就判定失败, 避免任务永远挂着。 */
        private void checkStall() {
            long now = System.currentTimeMillis();
            long bytes = received.get();
            if (bytes != lastProgressBytes) {
                lastProgressBytes = bytes;
                lastProgressMs = now;
                return;
            }
            if (now - lastProgressMs > JOB_STALL_LIMIT_MS) {
                fail("连续 " + (JOB_STALL_LIMIT_MS / 1000) + " 秒没有收到任何数据，已停止");
            }
        }

        private void ensureWorkers() {
            for (Seg s : snapshot()) {
                if (s.cancelled) {
                    continue;
                }
                if (s.done >= (s.end() - s.start + 1)) {
                    continue;
                }
                Thread t = s.thread;
                if (t != null && t.isAlive()) {
                    continue;
                }
                long now = System.currentTimeMillis();
                if (now - s.lastStartMs < RESPAWN_INTERVAL_MS) {
                    continue;
                }
                s.lastStartMs = now;
                Thread worker = new Thread(() -> worker(s), "xunzai-seg-" + id + "-" + s.start);
                worker.setDaemon(true);
                s.thread = worker;
                worker.start();
            }
        }

        /**
         * PCL 的加速策略: 取剩余最多的分段, 在它区间的最后 40% 处插入新分段。
         */
        private void trySplit() {
            if (noSplit || unknownSize || total <= 0) {
                return;
            }
            Seg best = null;
            long bestRemaining = 0L;
            synchronized (chainLock) {
                if (segCount >= threadLimit) {
                    return;
                }
                for (Seg s = head; s != null; s = s.next) {
                    if (s.cancelled) {
                        continue;
                    }
                    long r = s.remaining();
                    if (r > bestRemaining) {
                        bestRemaining = r;
                        best = s;
                    }
                }
                if (best == null || bestRemaining < MIN_SPLIT_REMAINING) {
                    return;
                }
                long end = best.end();
                long cut = end - Math.round(bestRemaining * SPLIT_RATIO);
                if (cut <= best.absoluteDone() || cut > end) {
                    return;
                }
                Seg created = new Seg(this, cut);
                created.next = best.next;
                best.next = created;
                segCount++;
                Thread worker = new Thread(() -> worker(created), "xunzai-seg-" + id + "-" + cut);
                worker.setDaemon(true);
                created.thread = worker;
                worker.start();
            }
        }

        /* ---------------- 探测 ---------------- */

        private void probe() throws IOException {
            state = "probing";
            IOException last = null;
            // 探测也可能碰上偶发断流/超时, 多试几次再放弃
            for (int attempt = 1; attempt <= 3; attempt++) {
                if (canceled) {
                    throw new IOException("已取消");
                }
                try {
                    probeOnce();
                    return;
                } catch (IOException e) {
                    last = e;
                    String message = e.getMessage() == null ? "" : e.getMessage();
                    boolean fatal = message.startsWith("HTTP 40") || message.startsWith("HTTP 41")
                            || message.startsWith("HTTP 45");
                    if (fatal || attempt == 3) {
                        throw e;
                    }
                    sleep(backoffMs(attempt));
                }
            }
            throw last == null ? new IOException("探测失败") : last;
        }

        private void probeOnce() throws IOException {
            HttpURLConnection conn = openConnection(url, 0L, 0L, true, cookie, referer, userAgent);
            int code = conn.getResponseCode();
            if (code == HttpURLConnection.HTTP_PARTIAL) {
                String cr = conn.getHeaderField("Content-Range");
                long len = parseTotalFromContentRange(cr);
                if (len > 0) {
                    total = len;
                    noSplit = false;
                } else {
                    total = conn.getContentLengthLong();
                    noSplit = true;
                }
            } else if (code == HttpURLConnection.HTTP_OK) {
                total = conn.getContentLengthLong();
                noSplit = true;
            } else if (code == 403 || code == 401) {
                throw new IOException("HTTP " + code + " 需要授权或已被拒绝(可尝试带上 Cookie)");
            } else {
                throw new IOException("HTTP " + code + " " + conn.getResponseMessage());
            }
            finalUrl = conn.getURL().toString();
            contentType = conn.getContentType();
            String cd = conn.getHeaderField("Content-Disposition");
            // 调用方明确给了文件名就尊重它, 否则优先 Content-Disposition, 再退回 URL
            if (fileName == null || fileName.isBlank()) {
                String name = fileNameFromHeader(cd);
                if (name == null || name.isBlank()) {
                    name = fileNameFromUrl(finalUrl);
                }
                if (name != null && !name.isBlank()) {
                    fileName = name;
                }
            }
            if (total <= 0) {
                unknownSize = true;
                noSplit = true;
            }
            conn.disconnect();
            if (Thread.currentThread().isInterrupted() || canceled) {
                throw new IOException("已取消");
            }
        }

        /* ---------------- 分段工作线程 ---------------- */

        private void worker(Seg seg) {
            int attempt = 0;
            while (!canceled && !paused && !seg.cancelled && !seg.eof) {
                long from = seg.absoluteDone();
                long end = seg.end();
                if (from > end) {
                    return;
                }
                HttpURLConnection conn = null;
                try {
                    conn = openConnection(finalUrl != null ? finalUrl : url, from, end, true,
                            cookie, referer, userAgent);
                    java.util.concurrent.atomic.AtomicLong stamp =
                            new java.util.concurrent.atomic.AtomicLong(System.currentTimeMillis());
                    activeConns.put(conn, stamp);
                    int code = conn.getResponseCode();
                    if (code == HttpURLConnection.HTTP_PARTIAL) {
                        String cr = conn.getHeaderField("Content-Range");
                        long[] range = parseRange(cr);
                        if (range != null && range[0] != from) {
                            // 服务器给回来的起点不对, 说明它其实不按 Range 工作
                            degradeToSingle(seg, conn, from, stamp);
                            return;
                        }
                        if (range != null && !unknownSize && total > 0) {
                            long expect = Math.min(end, total - 1L) - from + 1L;
                            long got = range[1] - range[0] + 1L;
                            if (got != expect) {
                                // PCL: 分段大小不一致 -> 该源不可信, 退化为单线程
                                degradeToSingle(seg, conn, from, stamp);
                                return;
                            }
                        }
                        pump(seg, conn.getInputStream(), from, stamp);
                    } else if (code == HttpURLConnection.HTTP_OK) {
                        // 服务器忽略了 Range(或本来就是单线程下载)
                        noSplit = true;
                        if (from > 0) {
                            InputStream in = conn.getInputStream();
                            skip(in, from);
                            pump(seg, in, from, stamp);
                        } else {
                            pump(seg, conn.getInputStream(), 0L, stamp);
                        }
                    } else if (code == 416) {
                        // Range 越界: 要么这段其实已经下完, 要么服务端记录的总长变了
                        if (!unknownSize && total > 0 && from >= total) {
                            seg.done = seg.end() - seg.start + 1L;
                            return;
                        }
                        throw new IOException("HTTP 416 分段越界(" + from + ")");
                    } else if (isFatalStatus(code)) {
                        fail("HTTP " + code + "：服务器拒绝访问（" + conn.getResponseMessage() + "）");
                        return;
                    } else {
                        long wait = retryAfterMs(conn);
                        if (wait > 0) {
                            sleep(wait);
                        }
                        throw new IOException("HTTP " + code + " " + conn.getResponseMessage());
                    }
                    attempt = 0;
                    seg.failures = 0;
                    if (seg.eof || seg.remaining() <= 0) {
                        return;
                    }
                } catch (IOException e) {
                    if (canceled || paused || seg.cancelled) {
                        return;
                    }
                    attempt++;
                    seg.failures++;
                    // 单段反复失败, 多半是服务器吃不下这么多并发: 停止继续切分, 降速保稳
                    if (seg.failures >= DEGRADE_AFTER_FAILURES && !noSplit) {
                        noSplit = true;
                    }
                    if (attempt >= MAX_ATTEMPTS) {
                        fail("分段 " + seg.start + " 重试 " + attempt + " 次仍失败：" + describe(e));
                        return;
                    }
                    sleep(backoffMs(attempt));
                } finally {
                    if (conn != null) {
                        activeConns.remove(conn);
                        conn.disconnect();
                    }
                }
            }
        }

        /** 指数量退避 + 抖动, 避免几十个线程同一时刻一起重连。 */
        private long backoffMs(int attempt) {
            long base = Math.min(15000L, 400L * (1L << Math.min(attempt - 1, 5)));
            return base + jitter.nextInt(300);
        }


        /** 服务器不支持分段: 丢弃所有分段, 从 0 开始单线程重下(复用这次连接)。 */
        private void degradeToSingle(Seg seg, HttpURLConnection conn, long from,
                                     java.util.concurrent.atomic.AtomicLong stamp) throws IOException {
            noSplit = true;
            Seg fresh = new Seg(this, 0L);
            synchronized (chainLock) {
                for (Seg s = head; s != null; s = s.next) {
                    if (s == seg) {
                        continue;
                    }
                    s.cancelled = true;
                    Thread t = s.thread;
                    if (t != null && t != Thread.currentThread()) {
                        t.interrupt();
                    }
                }
                seg.cancelled = true;
                fresh.next = null;
                head = fresh;
                segCount = 1;
            }
            received.set(0);
            // 服务器回的是 200, 响应体本来就从字节 0 开始, 直接接着读
            pump(fresh, conn.getInputStream(), 0L, stamp);
        }

        private void pump(Seg seg, InputStream in, long from,
                          java.util.concurrent.atomic.AtomicLong stamp) throws IOException {
            byte[] buf = new byte[BUFFER_SIZE];
            long pos = from;
            try (InputStream stream = in) {
                while (true) {
                    if (canceled || paused || seg.cancelled) {
                        return;
                    }
                    int n;
                    try {
                        n = stream.read(buf);
                    } catch (java.net.SocketTimeoutException e) {
                        // 连接卡住了: 已经写入的部分保留, 上层会从断点重新要 Range
                        throw new IOException("读取超时（" + (READ_TIMEOUT_MS / 1000) + " 秒无数据）");
                    }
                    if (n < 0) {
                        seg.eof = true;
                        return;
                    }
                    if (n == 0) {
                        continue;
                    }
                    if (stamp != null) {
                        stamp.set(System.currentTimeMillis());
                    }
                    long limit = seg.end();
                    if (pos + n - 1 > limit) {
                        n = (int) (limit - pos + 1);
                    }
                    writeAt(pos, buf, n);
                    pos += n;
                    seg.done = pos - seg.start;
                    received.addAndGet(n);
                    throttle(n);
                    if (pos > limit) {
                        return;
                    }
                }
            }
        }

        private void writeAt(long position, byte[] buf, int len) throws IOException {
            FileChannel ch = channel;
            if (ch == null) {
                throw new IOException("文件尚未打开");
            }
            ByteBuffer bb = ByteBuffer.wrap(buf, 0, len);
            long p = position;
            while (bb.hasRemaining()) {
                p += ch.write(bb, p);
            }
        }

        /* ---------------- 限速 ---------------- */

        private void throttle(int bytes) {
            if (speedLimit <= 0) {
                return;
            }
            synchronized (throttleLock) {
                long now = System.currentTimeMillis();
                if (lastRefillMs == 0L) {
                    lastRefillMs = now;
                    tokens = speedLimit * 0.1d;
                }
                long delta = now - lastRefillMs;
                if (delta > 0) {
                    // 每 100ms 补充 1/10 的额度, 与 PCL 的 NetTaskSpeedLimitLeft 一致
                    tokens = Math.min(speedLimit * 1.5d, tokens + speedLimit / 10.0d * (delta / 100.0d));
                    lastRefillMs = now;
                }
                tokens -= bytes;
                while (tokens < 0) {
                    long wait = (long) Math.ceil(-tokens / Math.max(1.0d, speedLimit / 1000.0d));
                    try {
                        throttleLock.wait(Math.max(1L, Math.min(200L, wait)));
                    } catch (InterruptedException e) {
                        Thread.currentThread().interrupt();
                        return;
                    }
                    long n2 = System.currentTimeMillis();
                    tokens += speedLimit / 10.0d * Math.max(1L, n2 - lastRefillMs) / 100.0d;
                    lastRefillMs = n2;
                }
            }
        }

        /* ---------------- 收尾 ---------------- */

        private boolean allDone() {
            for (Seg s : snapshot()) {
                if (s.cancelled || s.eof) {
                    continue;
                }
                if (s.absoluteDone() <= s.end()) {
                    return false;
                }
            }
            return true;
        }

        private void finish() {
            try {
                FileChannel ch = channel;
                if (ch != null) {
                    if (!unknownSize && total > 0) {
                        ch.truncate(total);
                    }
                    ch.force(true);
                    ch.close();
                }
                channel = null;
            } catch (IOException e) {
                fail("落盘失败: " + e.getMessage());
                return;
            }
            // 落盘后校验大小, 半截文件绝不报"已完成"
            try {
                if (!unknownSize && total > 0 && target != null && Files.size(target) < total) {
                    fail("文件不完整：" + Files.size(target) + "/" + total + " 字节");
                    return;
                }
            } catch (IOException ignored) {
            }
            state = "completed";
            finished = true;
            finishedMs = System.currentTimeMillis();
        }

        private void fail(String message) {
            if (canceled) {
                return;
            }
            state = "failed";
            error = message;
            finished = true;
            finishedMs = System.currentTimeMillis();
            closeChannel();
            closeConnections();
        }

        /** 断开所有在跑连接, 让阻塞在 read 上的线程立刻返回。 */
        private void closeConnections() {
            for (HttpURLConnection conn : activeConns.keySet()) {
                try {
                    conn.disconnect();
                } catch (Exception ignored) {
                }
            }
            activeConns.clear();
        }

        /** 超过 STALL_DISCONNECT_MS 没收到字节的连接直接断掉, 让 worker 立刻重连。 */
        private void reapStalledConnections() {
            if (activeConns.isEmpty()) {
                return;
            }
            long now = System.currentTimeMillis();
            for (java.util.Map.Entry<HttpURLConnection, java.util.concurrent.atomic.AtomicLong> entry
                    : activeConns.entrySet()) {
                if (now - entry.getValue().get() > STALL_DISCONNECT_MS) {
                    try {
                        entry.getKey().disconnect();
                    } catch (Exception ignored) {
                    }
                }
            }
        }

        private void closeChannel() {
            FileChannel ch = channel;
            channel = null;
            if (ch != null) {
                try {
                    ch.close();
                } catch (IOException ignored) {
                }
            }
        }

        /* ---------------- 文件 ---------------- */

        private void openTarget() throws IOException {
            Path dir = Paths.get(dirPath == null || dirPath.isBlank() ? System.getProperty("user.home") : dirPath);
            Files.createDirectories(dir);
            String name = sanitize(fileName == null ? "download.bin" : fileName);
            Path p = dir.resolve(name);
            int n = 1;
            while (Files.exists(p) && Files.size(p) > 0 && total > 0 && Files.size(p) >= total) {
                String base = name.contains(".") ? name.substring(0, name.lastIndexOf('.')) : name;
                String ext = name.contains(".") ? name.substring(name.lastIndexOf('.')) : "";
                p = dir.resolve(base + " (" + (n++) + ")" + ext);
            }
            this.target = p;
            this.savePath = p.toString();
            this.fileName = p.getFileName().toString();
            this.channel = FileChannel.open(p, StandardOpenOption.CREATE, StandardOpenOption.READ,
                    StandardOpenOption.WRITE);
            if (!unknownSize && total > 0) {
                this.channel.truncate(0);
            }
        }

        /* ---------------- 速度 ---------------- */

        private void sampleSpeed() {
            long now = System.currentTimeMillis();
            long recv = received.get();
            if (lastSampleMs == 0L) {
                lastSampleMs = now;
                lastSampleBytes = recv;
                return;
            }
            long dt = now - lastSampleMs;
            if (dt < SPEED_WINDOW_MS) {
                return;
            }
            long delta = recv - lastSampleBytes;
            speed = delta * 1000.0d / dt;
            lastSampleMs = now;
            lastSampleBytes = recv;
        }

        public void resetSpeedSample() {
            lastSampleMs = 0L;
            lastSampleBytes = received.get();
        }

        /* ---------------- 只读访问 ---------------- */

        public String id() { return id; }
        public String url() { return url; }
        public String state() { return state; }
        public long total() { return total; }
        public long received() { return received.get(); }
        public double speed() { return speed; }
        public String fileName() { return fileName; }
        public String savePath() { return savePath; }
        public String error() { return error; }
        public int threads() { return segCount; }
        public boolean supportsRange() { return !noSplit && !unknownSize; }
        public long elapsedMs() {
            long end = finished ? finishedMs : System.currentTimeMillis();
            return startMs == 0L ? 0L : end - startMs;
        }

        List<Seg> snapshot() {
            List<Seg> list = new ArrayList<>();
            synchronized (chainLock) {
                for (Seg s = head; s != null; s = s.next) {
                    list.add(s);
                }
            }
            return list;
        }
    }

    /** 400/401/403/404/405/410/451 这类错误重试也没用, 直接判死。 */
    private static boolean isFatalStatus(int code) {
        return code == 400 || code == 401 || code == 403 || code == 404
                || code == 405 || code == 410 || code == 451;
    }

    private static String describe(IOException e) {
        String message = e.getMessage();
        if (message == null || message.isBlank()) {
            return e.getClass().getSimpleName();
        }
        return message;
    }

    /** 解析 Retry-After(秒数或 HTTP 日期), 最多等 30 秒。 */
    private static long retryAfterMs(HttpURLConnection conn) {
        String value = conn.getHeaderField("Retry-After");
        if (value == null || value.isBlank()) {
            return 0L;
        }
        value = value.trim();
        try {
            long seconds = Long.parseLong(value);
            return Math.max(0L, Math.min(30000L, seconds * 1000L));
        } catch (NumberFormatException ignored) {
        }
        try {
            java.time.ZonedDateTime when = java.time.ZonedDateTime.parse(
                    value, java.time.format.DateTimeFormatter.RFC_1123_DATE_TIME);
            long delta = when.toInstant().toEpochMilli() - System.currentTimeMillis();
            return Math.max(0L, Math.min(30000L, delta));
        } catch (Exception ignored) {
            return 0L;
        }
    }

    /* ================= HTTP ================= */

    private HttpURLConnection openConnection(String url, long from, long to, boolean range) throws IOException {
        return openConnection(url, from, to, range, null, null, DEFAULT_UA);
    }

    private HttpURLConnection openConnection(String url, long from, long to, boolean range,
                                             String cookie, String referer, String ua) throws IOException {
        String current = url;
        for (int hop = 0; hop < 6; hop++) {
            HttpURLConnection conn = (HttpURLConnection) URI.create(current).toURL().openConnection();
            conn.setInstanceFollowRedirects(false);
            conn.setConnectTimeout(CONNECT_TIMEOUT_MS);
            conn.setReadTimeout(READ_TIMEOUT_MS);
            conn.setUseCaches(false);
            conn.setRequestProperty("Accept", "*/*");
            // 关键: 分段下载绝不能让服务器 gzip, 否则字节位置全部错位
            conn.setRequestProperty("Accept-Encoding", "identity");
            conn.setRequestProperty("User-Agent", ua == null ? DEFAULT_UA : ua);
            // 复用连接, 反复重连时省掉 TCP/TLS 握手
            conn.setRequestProperty("Connection", "keep-alive");
            if (cookie != null && !cookie.isBlank()) {
                conn.setRequestProperty("Cookie", cookie);
            }
            if (referer != null && !referer.isBlank()) {
                conn.setRequestProperty("Referer", referer);
            }
            if (range) {
                conn.setRequestProperty("Range",
                        "bytes=" + from + "-" + (to >= Long.MAX_VALUE / 8 ? "" : String.valueOf(to)));
            }
            int code = conn.getResponseCode();
            if (code >= 300 && code < 400) {
                String location = conn.getHeaderField("Location");
                if (location != null) {
                    conn.disconnect();
                    current = URI.create(current).resolve(location).toString();
                    continue;
                }
            }
            return conn;
        }
        throw new IOException("重定向次数过多: " + url);
    }

    static long[] parseRange(String contentRange) {
        if (contentRange == null) {
            return null;
        }
        // bytes 0-1/1234
        int i = contentRange.indexOf(' ');
        if (i < 0) {
            return null;
        }
        String spec = contentRange.substring(i + 1).trim();
        int slash = spec.indexOf('/');
        if (slash > 0) {
            spec = spec.substring(0, slash);
        }
        int dash = spec.indexOf('-');
        if (dash <= 0) {
            return null;
        }
        try {
            long a = Long.parseLong(spec.substring(0, dash).trim());
            long b = Long.parseLong(spec.substring(dash + 1).trim());
            return new long[]{a, b};
        } catch (NumberFormatException e) {
            return null;
        }
    }

    static long parseTotalFromContentRange(String contentRange) {
        if (contentRange == null) {
            return -1L;
        }
        int slash = contentRange.lastIndexOf('/');
        if (slash < 0) {
            return -1L;
        }
        String tail = contentRange.substring(slash + 1).trim();
        if (tail.isEmpty() || "*".equals(tail)) {
            return -1L;
        }
        try {
            return Long.parseLong(tail);
        } catch (NumberFormatException e) {
            return -1L;
        }
    }

    static String fileNameFromUrl(String url) {
        try {
            String path = URI.create(url).getPath();
            int slash = path.lastIndexOf('/');
            String name = slash >= 0 ? path.substring(slash + 1) : path;
            if (!name.isEmpty()) {
                return java.net.URLDecoder.decode(name, java.nio.charset.StandardCharsets.UTF_8);
            }
        } catch (Exception ignored) {
        }
        return null;
    }

    static String fileNameFromHeader(String disposition) {
        if (disposition == null) {
            return null;
        }
        String lower = disposition.toLowerCase(Locale.ROOT);
        int idx = lower.indexOf("filename*=");
        if (idx >= 0) {
            String v = disposition.substring(idx + 10);
            int semi = v.indexOf(';');
            if (semi >= 0) {
                v = v.substring(0, semi);
            }
            v = v.trim();
            int q = v.indexOf("''");
            if (q >= 0) {
                v = v.substring(q + 2);
            }
            try {
                return java.net.URLDecoder.decode(v, java.nio.charset.StandardCharsets.UTF_8);
            } catch (Exception ignored) {
            }
        }
        idx = lower.indexOf("filename=");
        if (idx >= 0) {
            String v = disposition.substring(idx + 9).trim();
            int semi = v.indexOf(';');
            if (semi >= 0) {
                v = v.substring(0, semi);
            }
            v = v.trim();
            if (v.length() >= 2 && v.startsWith("\"") && v.endsWith("\"")) {
                v = v.substring(1, v.length() - 1);
            }
            return v;
        }
        return null;
    }

    static String sanitize(String name) {
        String s = name.replaceAll("[\\\\/:*?\"<>|\\r\\n\\t]", "_").trim();
        if (s.isEmpty()) {
            s = "download.bin";
        }
        return s;
    }

    private static void skip(InputStream in, long count) throws IOException {
        long left = count;
        byte[] tmp = new byte[64 * 1024];
        while (left > 0) {
            int n = in.read(tmp, 0, (int) Math.min(tmp.length, left));
            if (n < 0) {
                return;
            }
            left -= n;
        }
    }

    private static void sleep(long ms) {
        try {
            Thread.sleep(ms);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        }
    }
}
