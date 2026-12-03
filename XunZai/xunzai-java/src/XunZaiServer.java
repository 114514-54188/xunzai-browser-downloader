package xunzai;

import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.concurrent.Executors;

/**
 * HyperDL 高速下载后端。
 *
 * 只依赖 JDK, 用 127.0.0.1 上的 HTTP 接口给 HyperDL.exe(WebView2 外壳) 调用,
 * 下载引擎本身完全在 Java 里跑 (PclDownloader)。
 *
 *   POST /download        {url, dir, fileName?, threads, speedLimit?, cookie?, referer?, userAgent?}
 *   GET  /jobs            全部任务
 *   GET  /job/{id}        单个任务
 *   POST /job/{id}/pause
 *   POST /job/{id}/resume
 *   POST /job/{id}/cancel
 *   GET  /health
 */
public final class XunZaiServer {

    /** 应用版本，构建脚本会改写。 */
    public static final String VERSION = "1.2.0";

    private static final PclDownloader ENGINE = new PclDownloader();

    public static void main(String[] args) throws Exception {
        int port = 0;
        String host = "127.0.0.1";
        long parentPid = -1L;
        for (int i = 0; i < args.length; i++) {
            switch (args[i]) {
                case "--port" -> port = Integer.parseInt(args[++i]);
                case "--host" -> host = args[++i];
                case "--parent" -> parentPid = Long.parseLong(args[++i]);
                default -> {
                }
            }
        }

        if (parentPid > 0) {
            startParentWatchdog(parentPid);
        }

        HttpServer server = HttpServer.create(new InetSocketAddress(InetAddress.getByName(host), port), 0);
        server.setExecutor(Executors.newFixedThreadPool(6));
        server.createContext("/health", XunZaiServer::handleHealth);
        server.createContext("/download", XunZaiServer::handleDownload);
        server.createContext("/jobs", XunZaiServer::handleJobs);
        server.createContext("/job", XunZaiServer::handleJob);
        server.start();

        int actual = server.getAddress().getPort();
        System.out.println("XUNZAI_READY " + actual);
        System.out.flush();
        // 保持进程存活
        Thread.currentThread().join();
    }

    /* ---------------- handlers ---------------- */

    /** 宿主(HyperDL.exe)退出后自己退出，避免留下孤儿进程。 */
    private static void startParentWatchdog(long parentPid) {
        Thread t = new Thread(() -> {
            while (true) {
                try {
                    Thread.sleep(2000L);
                } catch (InterruptedException e) {
                    return;
                }
                boolean alive = ProcessHandle.of(parentPid).map(ProcessHandle::isAlive).orElse(false);
                if (!alive) {
                    System.out.println("parent gone, exiting");
                    System.exit(0);
                }
            }
        }, "xunzai-parent-watchdog");
        t.setDaemon(true);
        t.start();
    }

    private static void handleHealth(HttpExchange ex) throws IOException {
        reply(ex, 200, "{\"ok\":true,\"app\":\"XunZai\",\"version\":\"" + VERSION + "\",\"engine\":\"pcl-java\",\"jobs\":" + ENGINE.all().size() + "}");
    }

    private static void handleDownload(HttpExchange ex) throws IOException {
        if (!"POST".equalsIgnoreCase(ex.getRequestMethod())) {
            reply(ex, 405, "{\"ok\":false,\"error\":\"POST only\"}");
            return;
        }
        try {
            String body = readBody(ex);
            Map<String, Object> json = Json.parseObject(body);
            String url = Json.str(json, "url");
            if (url == null || url.isBlank()) {
                reply(ex, 400, "{\"ok\":false,\"error\":\"缺少 url\"}");
                return;
            }
            PclDownloader.Options opt = new PclDownloader.Options();
            opt.url = url;
            opt.dir = Json.str(json, "dir");
            opt.fileName = Json.str(json, "fileName");
            opt.cookie = Json.str(json, "cookie");
            opt.referer = Json.str(json, "referer");
            opt.userAgent = Json.str(json, "userAgent");
            opt.threads = (int) Json.num(json, "threads", 16);
            opt.speedLimit = (long) Json.num(json, "speedLimit", 0);
            PclDownloader.Job job = ENGINE.create(opt);
            job.start();
            String name = job.fileName();
            StringBuilder sb = new StringBuilder();
            sb.append("{\"ok\":true,\"id\":\"").append(job.id()).append("\",\"fileName\":");
            sb.append(name == null ? "null" : Json.quote(name));
            sb.append(",\"state\":").append(Json.quote(job.state())).append('}');
            reply(ex, 200, sb.toString());
        } catch (Exception e) {
            reply(ex, 500, "{\"ok\":false,\"error\":" + Json.quote(String.valueOf(e.getMessage())) + "}");
        }
    }

    private static void handleJobs(HttpExchange ex) throws IOException {
        StringBuilder sb = new StringBuilder("{\"ok\":true,\"jobs\":[");
        boolean first = true;
        for (PclDownloader.Job job : ENGINE.all()) {
            if (!first) {
                sb.append(',');
            }
            first = false;
            sb.append(jobJson(job));
        }
        sb.append("]}");
        reply(ex, 200, sb.toString());
    }

    private static void handleJob(HttpExchange ex) throws IOException {
        String path = ex.getRequestURI().getPath();
        String rest = path.startsWith("/job/") ? path.substring(5) : path.substring(4);
        rest = rest.replaceFirst("^/+", "");
        String[] parts = rest.split("/");
        String id = parts.length > 0 ? parts[0] : "";
        if (id.isBlank()) {
            reply(ex, 400, "{\"ok\":false,\"error\":\"缺少任务 id\"}");
            return;
        }
        PclDownloader.Job job = ENGINE.get(id);
        if (job == null) {
            reply(ex, 404, "{\"ok\":false,\"error\":\"任务不存在\"}");
            return;
        }
        String action = parts.length > 1 ? parts[1] : "";
        switch (action) {
            case "pause" -> job.pause();
            case "resume" -> job.resume();
            case "cancel" -> job.cancel();
            case "" -> {
                // 只查询
            }
            default -> {
                reply(ex, 400, "{\"ok\":false,\"error\":\"未知操作\"}");
                return;
            }
        }
        reply(ex, 200, "{\"ok\":true,\"job\":" + jobJson(job) + "}");
    }

    /* ---------------- helpers ---------------- */

    private static String jobJson(PclDownloader.Job job) {
        StringBuilder sb = new StringBuilder();
        sb.append("{\"id\":").append(Json.quote(job.id()));
        sb.append(",\"url\":").append(Json.quote(job.url()));
        sb.append(",\"state\":").append(Json.quote(job.state()));
        sb.append(",\"total\":").append(job.total());
        sb.append(",\"received\":").append(job.received());
        sb.append(",\"speed\":").append(Math.round(job.speed() * 100.0d) / 100.0d);
        sb.append(",\"fileName\":").append(job.fileName() == null ? "null" : Json.quote(job.fileName()));
        sb.append(",\"savePath\":").append(job.savePath() == null ? "null" : Json.quote(job.savePath()));
        sb.append(",\"threads\":").append(job.threads());
        sb.append(",\"supportsRange\":").append(job.supportsRange());
        sb.append(",\"elapsedMs\":").append(job.elapsedMs());
        sb.append(",\"error\":").append(job.error() == null ? "null" : Json.quote(job.error()));
        sb.append('}');
        return sb.toString();
    }

    private static String readBody(HttpExchange ex) throws IOException {
        try (InputStream in = ex.getRequestBody()) {
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            byte[] buf = new byte[8192];
            int n;
            while ((n = in.read(buf)) > 0) {
                bos.write(buf, 0, n);
            }
            return bos.toString(StandardCharsets.UTF_8);
        }
    }

    private static void reply(HttpExchange ex, int status, String body) throws IOException {
        byte[] data = body.getBytes(StandardCharsets.UTF_8);
        ex.getResponseHeaders().set("Content-Type", "application/json; charset=utf-8");
        ex.getResponseHeaders().set("Cache-Control", "no-store");
        ex.sendResponseHeaders(status, data.length);
        try (OutputStream out = ex.getResponseBody()) {
            out.write(data);
        }
    }

    /* ---------------- 极简 JSON ---------------- */

    static final class Json {
        static String quote(String s) {
            if (s == null) {
                return "null";
            }
            StringBuilder sb = new StringBuilder(s.length() + 16);
            sb.append('"');
            for (int i = 0; i < s.length(); i++) {
                char c = s.charAt(i);
                switch (c) {
                    case '"' -> sb.append("\\\"");
                    case '\\' -> sb.append("\\\\");
                    case '\n' -> sb.append("\\n");
                    case '\r' -> sb.append("\\r");
                    case '\t' -> sb.append("\\t");
                    default -> {
                        if (c < 0x20) {
                            sb.append(String.format("\\u%04x", (int) c));
                        } else {
                            sb.append(c);
                        }
                    }
                }
            }
            sb.append('"');
            return sb.toString();
        }

        static Map<String, Object> parseObject(String text) {
            Map<String, Object> map = new LinkedHashMap<>();
            if (text == null) {
                return map;
            }
            Cursor c = new Cursor(text);
            c.skipWs();
            if (!c.eat('{')) {
                return map;
            }
            c.skipWs();
            if (c.eat('}')) {
                return map;
            }
            while (!c.eof()) {
                c.skipWs();
                String key = c.readString();
                c.skipWs();
                c.eat(':');
                c.skipWs();
                Object value = c.readValue();
                map.put(key, value);
                c.skipWs();
                if (c.eat(',')) {
                    continue;
                }
                c.eat('}');
                break;
            }
            return map;
        }

        static String str(Map<String, Object> map, String key) {
            Object v = map.get(key);
            return v == null ? null : String.valueOf(v);
        }

        static double num(Map<String, Object> map, String key, double def) {
            Object v = map.get(key);
            if (v instanceof Number n) {
                return n.doubleValue();
            }
            if (v instanceof String s) {
                try {
                    return Double.parseDouble(s);
                } catch (NumberFormatException ignored) {
                }
            }
            return def;
        }

        private static final class Cursor {
            private final String s;
            private int i;

            Cursor(String s) {
                this.s = s;
            }

            boolean eof() {
                return i >= s.length();
            }

            void skipWs() {
                while (i < s.length() && Character.isWhitespace(s.charAt(i))) {
                    i++;
                }
            }

            boolean eat(char ch) {
                if (i < s.length() && s.charAt(i) == ch) {
                    i++;
                    return true;
                }
                return false;
            }

            String readString() {
                skipWs();
                if (!eat('"')) {
                    return "";
                }
                StringBuilder sb = new StringBuilder();
                while (i < s.length()) {
                    char c = s.charAt(i++);
                    if (c == '"') {
                        break;
                    }
                    if (c == '\\' && i < s.length()) {
                        char n = s.charAt(i++);
                        switch (n) {
                            case 'n' -> sb.append('\n');
                            case 'r' -> sb.append('\r');
                            case 't' -> sb.append('\t');
                            case 'b' -> sb.append('\b');
                            case 'f' -> sb.append('\f');
                            case 'u' -> {
                                if (i + 4 <= s.length()) {
                                    sb.append((char) Integer.parseInt(s.substring(i, i + 4), 16));
                                    i += 4;
                                }
                            }
                            default -> sb.append(n);
                        }
                    } else {
                        sb.append(c);
                    }
                }
                return sb.toString();
            }

            Object readValue() {
                skipWs();
                if (eof()) {
                    return null;
                }
                char c = s.charAt(i);
                if (c == '"') {
                    return readString();
                }
                if (c == '{' || c == '[') {
                    int depth = 0;
                    int start = i;
                    for (; i < s.length(); i++) {
                        char ch = s.charAt(i);
                        if (ch == '{' || ch == '[') {
                            depth++;
                        } else if (ch == '}' || ch == ']') {
                            depth--;
                            if (depth == 0) {
                                i++;
                                break;
                            }
                        } else if (ch == '"') {
                            readString();
                            i--;
                        }
                    }
                    return s.substring(start, Math.min(i, s.length()));
                }
                int start = i;
                while (i < s.length()) {
                    char ch = s.charAt(i);
                    if (ch == ',' || ch == '}' || ch == ']' || Character.isWhitespace(ch)) {
                        break;
                    }
                    i++;
                }
                String token = s.substring(start, i).trim();
                if (token.equals("true")) {
                    return Boolean.TRUE;
                }
                if (token.equals("false")) {
                    return Boolean.FALSE;
                }
                if (token.equals("null")) {
                    return null;
                }
                try {
                    if (token.contains(".") || token.contains("e") || token.contains("E")) {
                        return Double.parseDouble(token);
                    }
                    return Long.parseLong(token);
                } catch (NumberFormatException e) {
                    return token;
                }
            }
        }
    }
}
