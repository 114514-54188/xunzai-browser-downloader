package com.xunzai.browser;

import android.os.Handler;
import android.os.Looper;

import java.io.File;
import java.util.ArrayList;
import java.util.List;

/**
 * 下载中心：Android 侧的任务管理。
 * 真正的下载由 {@link PclDownloader}（与桌面版同一套 PCL 分段算法）负责。
 */
public final class DownloadCenter {

    private static final PclDownloader ENGINE = new PclDownloader();
    private static final List<Entry> ENTRIES = new ArrayList<Entry>();
    private static final Handler UI = new Handler(Looper.getMainLooper());
    private static int seq;

    private DownloadCenter() {
    }

    public static final class Entry {
        public final int id;
        public final String url;
        public final PclDownloader.Job job;
        public String state = "running";

        Entry(int id, String url, PclDownloader.Job job) {
            this.id = id;
            this.url = url;
            this.job = job;
        }
    }

    public static int defaultThreads() {
        int cores = Runtime.getRuntime().availableProcessors();
        return Math.max(8, Math.min(64, cores * 4));
    }

    public static Entry start(String url, String dir, String cookie, String referer, String ua) {
        PclDownloader.Options opt = new PclDownloader.Options();
        opt.url = url;
        opt.dir = dir;
        opt.cookie = cookie;
        opt.referer = referer;
        opt.userAgent = ua;
        opt.threads = defaultThreads();
        PclDownloader.Job job = ENGINE.create(opt);
        job.start();
        Entry entry = new Entry(++seq, url, job);
        synchronized (ENTRIES) {
            ENTRIES.add(entry);
        }
        return entry;
    }

    public static List<Entry> entries() {
        synchronized (ENTRIES) {
            return new ArrayList<Entry>(ENTRIES);
        }
    }

    public static void refresh() {
        for (Entry e : entries()) {
            e.state = e.job.state();
        }
    }

    public static void cancel(Entry entry) {
        entry.job.cancel();
    }

    public static void onUi(Runnable r) {
        UI.post(r);
    }

    public static String formatBytes(long value) {
        if (value <= 0) {
            return "0 B";
        }
        String[] units = {"B", "KB", "MB", "GB", "TB"};
        double size = value;
        int i = 0;
        while (size >= 1024 && i < units.length - 1) {
            size /= 1024;
            i++;
        }
        return (size >= 100 ? String.format("%.0f", size)
                : size >= 10 ? String.format("%.1f", size)
                : String.format("%.2f", size)) + " " + units[i];
    }

    public static File downloadDir() {
        File base = android.os.Environment.getExternalStoragePublicDirectory(
                android.os.Environment.DIRECTORY_DOWNLOADS);
        File dir = new File(base, "迅载");
        if (!dir.exists()) {
            dir.mkdirs();
        }
        return dir;
    }
}
