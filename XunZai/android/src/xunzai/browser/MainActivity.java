package com.xunzai.browser;

import android.Manifest;
import android.annotation.SuppressLint;
import android.app.AlertDialog;
import android.content.Context;
import android.content.DialogInterface;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Typeface;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.WindowManager;
import android.view.inputmethod.EditorInfo;
import android.webkit.CookieManager;
import android.webkit.DownloadListener;
import android.webkit.JavascriptInterface;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.util.List;
import java.util.Locale;

/**
 * 迅载 Android 端：内置浏览器 + 自动抓链 + PCL 分段高速下载。
 */
public class MainActivity extends android.app.Activity {

    /** 打进 APK 的本地首页（assets/ui/home.html），不联网也能显示。 */
    private static final String HOME = "file:///android_asset/ui/home.html";
    private static final int BG = 0xFF0A0E17;
    private static final int CARD = 0xFF121826;
    private static final int FG = 0xFFE6EDF7;
    private static final int DIM = 0xFF8B98AD;
    private static final int ACCENT = 0xFF3B6EF6;

    private WebView web;
    private EditText address;
    private ProgressBar pageProgress;
    private TextView downloadsBtn;
    private Handler ui;
    private AlertDialog downloadDialog;
    private LinearLayout downloadList;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        ui = new Handler(Looper.getMainLooper());
        if (Build.VERSION.SDK_INT >= 23
                && checkSelfPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE)
                != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.WRITE_EXTERNAL_STORAGE}, 1);
        }
        setContentView(buildUi());
        if (web == null) {
            return;
        }
        web.addJavascriptInterface(new Bridge(), "XunZai");
        web.loadUrl(initialUrl());
        ui.postDelayed(ticker, 800);
    }

    /* ---------------- UI ---------------- */

    private View buildUi() {
        if (!webViewAvailable()) {
            return buildWebViewMissingView();
        }
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setBackgroundColor(BG);

        LinearLayout bar = new LinearLayout(this);
        bar.setOrientation(LinearLayout.HORIZONTAL);
        bar.setGravity(Gravity.CENTER_VERTICAL);
        bar.setPadding(dp(6), dp(8), dp(6), dp(6));

        bar.addView(iconButton("◀", new View.OnClickListener() {
            public void onClick(View v) {
                if (web.canGoBack()) {
                    web.goBack();
                }
            }
        }));
        bar.addView(iconButton("▶", new View.OnClickListener() {
            public void onClick(View v) {
                if (web.canGoForward()) {
                    web.goForward();
                }
            }
        }));
        bar.addView(iconButton("⟳", new View.OnClickListener() {
            public void onClick(View v) {
                web.reload();
            }
        }));

        address = new EditText(this);
        address.setSingleLine(true);
        address.setHint("搜索或输入网址");
        address.setHintTextColor(0xFF55617A);
        address.setTextColor(FG);
        address.setTextSize(13);
        address.setBackgroundColor(CARD);
        address.setPadding(dp(12), dp(8), dp(12), dp(8));
        address.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        address.setImeOptions(EditorInfo.IME_ACTION_GO);
        address.setOnEditorActionListener(new TextView.OnEditorActionListener() {
            public boolean onEditorAction(TextView v, int actionId, KeyEvent event) {
                navigate(address.getText().toString());
                return true;
            }
        });
        LinearLayout.LayoutParams addrLp = new LinearLayout.LayoutParams(0,
                ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        addrLp.setMargins(dp(6), 0, dp(6), 0);
        bar.addView(address, addrLp);

        downloadsBtn = iconButton("下载", new View.OnClickListener() {
            public void onClick(View v) {
                showDownloads();
            }
        });
        downloadsBtn.setTextSize(12);
        bar.addView(downloadsBtn);
        root.addView(bar);

        pageProgress = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        pageProgress.setMax(100);
        pageProgress.setVisibility(View.GONE);
        root.addView(pageProgress, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, dp(3)));

        web = new WebView(this);
        web.setBackgroundColor(BG);
        WebSettings settings = web.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setDomStorageEnabled(true);
        settings.setLoadWithOverviewMode(true);
        settings.setUseWideViewPort(true);
        settings.setBuiltInZoomControls(true);
        settings.setDisplayZoomControls(false);
        settings.setUserAgentString(settings.getUserAgentString() + " XunZai/1.2.0");
        CookieManager.getInstance().setAcceptCookie(true);
        CookieManager.getInstance().setAcceptThirdPartyCookies(web, true);

        web.setWebChromeClient(new WebChromeClient() {
            public void onProgressChanged(WebView view, int progress) {
                pageProgress.setVisibility(progress < 100 ? View.VISIBLE : View.GONE);
                pageProgress.setProgress(progress);
            }

            public void onReceivedTitle(WebView view, String title) {
                if (title != null && !title.isEmpty()) {
                    setTitle(title);
                }
            }

            @Override
            public boolean onConsoleMessage(android.webkit.ConsoleMessage message) {
                android.util.Log.w("XunZai", "console [" + message.messageLevel() + "] "
                        + message.message() + " @ " + message.sourceId() + ":" + message.lineNumber());
                return true;
            }
        });

        web.setWebViewClient(new WebViewClient() {
            @Override
            public boolean shouldOverrideUrlLoading(WebView view, String url) {
                if (looksLikeDownload(url)) {
                    startDownload(url, null);
                    return true;
                }
                return false;
            }

            @Override
            public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                return shouldOverrideUrlLoading(view, request.getUrl().toString());
            }

            @Override
            public void onPageFinished(WebView view, String url) {
                address.setText(isLocalPage(url) ? "" : url);
            }

            @Override
            public void onReceivedError(WebView view, WebResourceRequest request, WebResourceError error) {
                if (request.isForMainFrame()) {
                    android.util.Log.w("XunZai", "load-error " + request.getUrl()
                            + " code=" + error.getErrorCode() + " desc=" + error.getDescription());
                }
            }

            @Override
            public void onReceivedHttpError(WebView view, WebResourceRequest request,
                                            android.webkit.WebResourceResponse response) {
                if (request.isForMainFrame()) {
                    android.util.Log.w("XunZai", "http-error " + request.getUrl()
                            + " status=" + response.getStatusCode() + " " + response.getReasonPhrase());
                }
            }

            @Override
            public void onReceivedSslError(WebView view,
                                           android.webkit.SslErrorHandler handler,
                                           android.net.http.SslError error) {
                android.util.Log.w("XunZai", "ssl-error " + error.getUrl() + " " + error.getPrimaryError());
                handler.cancel();
            }
        });

        web.setDownloadListener(new DownloadListener() {
            public void onDownloadStart(String url, String userAgent, String contentDisposition,
                                        String mimeType, long contentLength) {
                startDownload(url, userAgent);
            }
        });

        root.addView(web, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        return root;
    }

    /** 从别的应用"用浏览器打开"过来时，直接打开那个链接。 */
    private String initialUrl() {
        try {
            Intent intent = getIntent();
            if (intent != null) {
                Uri data = intent.getData();
                if (data != null) {
                    String text = data.toString();
                    if (text.startsWith("http://") || text.startsWith("https://")) {
                        return text;
                    }
                }
            }
        } catch (Exception ignored) {
        }
        return HOME;
    }

    private static boolean isLocalPage(String url) {
        return url != null && url.startsWith("file:///android_asset");
    }

    /** 当前设备有没有可用的 WebView 实现。 */
    private static boolean webViewAvailable() {
        try {
            if (Build.VERSION.SDK_INT >= 26) {
                return WebView.getCurrentWebViewPackage() != null;
            }
            return true;
        } catch (Throwable t) {
            return false;
        }
    }

    /** 这台机器上 WebView 的名字和版本，用于首页底部那行小字。 */
    private static String webViewVersion() {
        try {
            android.content.pm.PackageInfo info = WebView.getCurrentWebViewPackage();
            if (info == null) {
                return "缺失";
            }
            return info.versionName;
        } catch (Throwable t) {
            return "未知";
        }
    }

    /** 没有 WebView 时的提示页：告诉用户怎么装，而不是给一片白。 */
    private View buildWebViewMissingView() {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setBackgroundColor(BG);
        box.setGravity(Gravity.CENTER);
        box.setPadding(dp(28), dp(28), dp(28), dp(28));

        TextView title = new TextView(this);
        title.setText("这台设备没有可用的 WebView");
        title.setTextColor(FG);
        title.setTextSize(16);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        title.setGravity(Gravity.CENTER);
        box.addView(title);

        TextView body = new TextView(this);
        body.setText("迅载 用系统的 WebView 来渲染网页。\n"
                + "Android 5.0 以上都自带，但个别精简 ROM/模拟器会删掉。\n\n"
                + "安装或更新「Android System WebView」后重新打开即可。");
        body.setTextColor(DIM);
        body.setTextSize(12);
        body.setGravity(Gravity.CENTER);
        LinearLayout.LayoutParams bodyLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        bodyLp.topMargin = dp(14);
        box.addView(body, bodyLp);

        TextView button = iconButton("去安装 / 更新 WebView", new View.OnClickListener() {
            public void onClick(View v) {
                try {
                    startActivity(new Intent(Intent.ACTION_VIEW,
                            Uri.parse("market://details?id=com.google.android.webview")));
                } catch (Exception e) {
                    try {
                        startActivity(new Intent(
                                android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                                Uri.parse("package:com.google.android.webview")));
                    } catch (Exception ignored) {
                    }
                }
            }
        });
        LinearLayout.LayoutParams btnLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        btnLp.topMargin = dp(22);
        box.addView(button, btnLp);

        return box;
    }

    /** 供内置首页调用的桥。 */
    private final class Bridge {
        @JavascriptInterface
        public void openUrl(String url) {
            if (url == null || url.isEmpty()) {
                return;
            }
            runOnUiThread(new Runnable() {
                public void run() {
                    navigate(url);
                }
            });
        }

        @JavascriptInterface
        public String version() {
            return "1.2.0";
        }

        @JavascriptInterface
        public String webViewInfo() {
            return webViewVersion();
        }
    }

    private TextView iconButton(String text, View.OnClickListener listener) {
        TextView tv = new TextView(this);
        tv.setText(text);
        tv.setTextColor(FG);
        tv.setTextSize(15);
        tv.setGravity(Gravity.CENTER);
        tv.setPadding(dp(10), dp(6), dp(10), dp(6));
        tv.setBackgroundColor(CARD);
        tv.setOnClickListener(listener);
        return tv;
    }

    private int dp(int v) {
        return (int) (v * getResources().getDisplayMetrics().density);
    }

    /* ---------------- 浏览 / 抓链 ---------------- */

    private void navigate(String raw) {
        String value = raw == null ? "" : raw.trim();
        if (value.isEmpty()) {
            return;
        }
        if (!value.matches("^(https?|file|about)://.*")) {
            if (value.contains(".") && !value.contains(" ")) {
                value = "https://" + value;
            } else {
                value = "https://www.bing.com/search?q=" + Uri.encode(value);
            }
        }
        address.setText(value);
        web.loadUrl(value);
    }

    private static final String[] DOWNLOAD_EXT = {
            ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst",
            ".exe", ".msi", ".cab", ".iso", ".img", ".dmg", ".pkg", ".deb", ".rpm",
            ".apk", ".apks", ".ipa", ".jar", ".nupkg", ".whl", ".epub", ".mobi",
            ".bin", ".dat", ".torrent", ".mp4", ".mkv", ".flac"
    };

    private static boolean looksLikeDownload(String url) {
        if (url == null) {
            return false;
        }
        try {
            String path = Uri.parse(url).getPath();
            if (path == null) {
                return false;
            }
            String lower = path.toLowerCase(Locale.ROOT);
            for (String ext : DOWNLOAD_EXT) {
                if (lower.endsWith(ext)) {
                    return true;
                }
            }
        } catch (Exception ignored) {
        }
        return false;
    }

    private void startDownload(String url, String userAgent) {
        if (url == null || url.isEmpty()) {
            return;
        }
        String cookie = CookieManager.getInstance().getCookie(url);
        String ua = userAgent != null ? userAgent : web.getSettings().getUserAgentString();
        final DownloadCenter.Entry entry = DownloadCenter.start(
                url, DownloadCenter.downloadDir().getAbsolutePath(), cookie, url, ua);
        Toast.makeText(this, "开始下载（" + DownloadCenter.defaultThreads()
                + " 线程）：" + guessName(url), Toast.LENGTH_SHORT).show();
        updateDownloadButton();
        if (downloadDialog != null && downloadDialog.isShowing()) {
            refreshDownloadList();
        }
    }

    private static String guessName(String url) {
        try {
            String path = Uri.parse(url).getPath();
            if (path != null && path.contains("/")) {
                return Uri.decode(path.substring(path.lastIndexOf('/') + 1));
            }
        } catch (Exception ignored) {
        }
        return "文件";
    }

    /* ---------------- 下载面板 ---------------- */

    private void showDownloads() {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setBackgroundColor(BG);
        box.setPadding(dp(14), dp(12), dp(14), dp(12));

        TextView title = new TextView(this);
        title.setText("下载");
        title.setTextColor(FG);
        title.setTextSize(16);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        box.addView(title);

        downloadList = new LinearLayout(this);
        downloadList.setOrientation(LinearLayout.VERTICAL);
        ScrollView scroll = new ScrollView(this);
        scroll.addView(downloadList);
        LinearLayout.LayoutParams scrollLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, dp(320));
        scrollLp.topMargin = dp(10);
        box.addView(scroll, scrollLp);

        downloadDialog = new AlertDialog.Builder(this)
                .setView(box)
                .setNegativeButton("关闭", null)
                .create();
        downloadDialog.show();
        refreshDownloadList();
    }

    private void refreshDownloadList() {
        if (downloadList == null) {
            return;
        }
        downloadList.removeAllViews();
        List<DownloadCenter.Entry> entries = DownloadCenter.entries();
        if (entries.isEmpty()) {
            TextView empty = new TextView(this);
            empty.setText("还没有下载任务。在网页里点下载链接会自动开始。");
            empty.setTextColor(DIM);
            empty.setTextSize(12);
            downloadList.addView(empty);
            return;
        }
        for (final DownloadCenter.Entry entry : entries) {
            PclDownloader.Job job = entry.job;
            LinearLayout card = new LinearLayout(this);
            card.setOrientation(LinearLayout.VERTICAL);
            card.setBackgroundColor(CARD);
            card.setPadding(dp(12), dp(10), dp(12), dp(10));

            TextView name = new TextView(this);
            String fileName = job.fileName();
            name.setText(fileName == null ? guessName(entry.url) : fileName);
            name.setTextColor(FG);
            name.setTextSize(13);
            card.addView(name);

            long total = job.total();
            long received = job.received();
            double pct = total > 0 ? Math.min(100.0, received * 100.0 / total) : 0;
            String stateText;
            switch (job.state()) {
                case "completed": stateText = "已完成"; break;
                case "failed": stateText = "失败：" + (job.error() == null ? "-" : job.error()); break;
                case "canceled": stateText = "已取消"; break;
                case "paused": stateText = "已暂停"; break;
                case "probing": stateText = "解析中"; break;
                default: stateText = "下载中 · " + job.threads() + " 线程"; break;
            }
            TextView meta = new TextView(this);
            meta.setText(String.format(Locale.ROOT, "%s   %.0f%%   %s / %s   %s/s",
                    stateText, pct,
                    DownloadCenter.formatBytes(received),
                    total > 0 ? DownloadCenter.formatBytes(total) : "?",
                    DownloadCenter.formatBytes((long) job.speed())));
            meta.setTextColor(DIM);
            meta.setTextSize(11);
            card.addView(meta);

            LinearLayout.LayoutParams cardLp = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            cardLp.bottomMargin = dp(8);
            downloadList.addView(card, cardLp);
        }
    }

    private void updateDownloadButton() {
        int active = 0;
        for (DownloadCenter.Entry e : DownloadCenter.entries()) {
            String s = e.job.state();
            if (!"completed".equals(s) && !"failed".equals(s) && !"canceled".equals(s)) {
                active++;
            }
        }
        downloadsBtn.setText(active > 0 ? "下载 " + active : "下载");
        downloadsBtn.setTextColor(active > 0 ? ACCENT : FG);
    }

    private final Runnable ticker = new Runnable() {
        public void run() {
            DownloadCenter.refresh();
            updateDownloadButton();
            if (downloadDialog != null && downloadDialog.isShowing()) {
                refreshDownloadList();
            }
            ui.postDelayed(this, 900);
        }
    };

    /* ---------------- 生命周期 ---------------- */

    @Override
    public void onBackPressed() {
        if (web != null && web.canGoBack()) {
            web.goBack();
        } else {
            super.onBackPressed();
        }
    }

    @Override
    protected void onDestroy() {
        ui.removeCallbacksAndMessages(null);
        if (web != null) {
            web.destroy();
        }
        super.onDestroy();
    }
}
