using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

[assembly: RuntimeCompatibility(WrapNonExceptionThrows = true)]
[assembly: CompilationRelaxations(8)]
[assembly: AssemblyTitle("迅载")]
[assembly: AssemblyDescription("迅载 - 内置浏览器 + 多线程高速下载")]
[assembly: AssemblyProduct("迅载")]
[assembly: AssemblyCompany("XunZai")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
[assembly: AssemblyInformationalVersion("1.2.0")]
namespace XunZai;

internal static class KnownFolders
{
	private static readonly Guid DownloadsId = new Guid("374DE290-123F-4565-9164-39C4925E467B");

	[DllImport("shell32.dll")]
	private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);

	public static string Downloads()
	{
		IntPtr path = IntPtr.Zero;
		try
		{
			Guid folderId = DownloadsId;
			if (SHGetKnownFolderPath(ref folderId, 0u, IntPtr.Zero, out path) == 0 && path != IntPtr.Zero)
			{
				string text = Marshal.PtrToStringUni(path);
				if (!string.IsNullOrEmpty(text))
				{
					return text;
				}
			}
		}
		catch
		{
		}
		finally
		{
			if (path != IntPtr.Zero)
			{
				Marshal.FreeCoTaskMem(path);
			}
		}
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
	}
}
internal sealed class AppSettings
{
	public sealed class State
	{
		public string DownloadDir { get; set; }
	}

	private readonly string path;

	private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();

	private readonly State state = new State();

	public string DownloadDir
	{
		get
		{
			if (!string.IsNullOrEmpty(state.DownloadDir) && Directory.Exists(state.DownloadDir))
			{
				return state.DownloadDir;
			}
			return KnownFolders.Downloads();
		}
	}

	public AppSettings(string path)
	{
		this.path = path;
		Load();
	}

	public void SetDownloadDir(string directory)
	{
		if (!string.IsNullOrEmpty(directory))
		{
			state.DownloadDir = directory;
			Save();
		}
	}

	private void Load()
	{
		try
		{
			if (!File.Exists(path))
			{
				return;
			}
			string text = File.ReadAllText(path);
			if (!string.IsNullOrWhiteSpace(text))
			{
				State state = serializer.Deserialize<State>(text);
				if (state != null && !string.IsNullOrEmpty(state.DownloadDir))
				{
					this.state.DownloadDir = state.DownloadDir;
				}
				Log.Line("settings loaded downloadDir=" + (this.state.DownloadDir ?? "(default)"));
			}
		}
		catch (Exception ex)
		{
			Log.Line("settings load failed: " + ex.Message);
		}
	}

	private void Save()
	{
		try
		{
			string directoryName = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			File.WriteAllText(path, serializer.Serialize(state));
		}
		catch (Exception ex)
		{
			Log.Line("settings save failed: " + ex.Message);
		}
	}
}
internal enum TaskState
{
	Idle,
	Probing,
	Running,
	Paused,
	Completed,
	Failed,
	Canceled
}
internal sealed class RequestContext
{
	public string Cookie;

	public string Referer;

	public string UserAgent;
}
// DownloadTask 已迁移到 Java 引擎（见 JavaEngine.cs）

internal sealed class Bookmark
{
	public string Url { get; set; }

	public string Title { get; set; }

	public long AddedAt { get; set; }
}
internal sealed class HistoryEntry
{
	public string Url { get; set; }

	public string Title { get; set; }

	public long VisitedAt { get; set; }
}
internal sealed class DownloadRecord
{
	public string Url { get; set; }

	public string FileName { get; set; }

	public string SavePath { get; set; }

	public long Total { get; set; }

	public string State { get; set; }

	public long FinishedAt { get; set; }
}
internal sealed class LibraryStore
{
	private sealed class LibraryFile
	{
		public List<Bookmark> Bookmarks { get; set; }

		public List<HistoryEntry> History { get; set; }

		public List<DownloadRecord> Downloads { get; set; }
	}

	private const int MaxHistory = 800;

	private const int MaxDownloads = 300;

	private readonly string path;

	private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();

	private readonly object gate = new object();

	public readonly List<Bookmark> Bookmarks = new List<Bookmark>();

	public readonly List<HistoryEntry> History = new List<HistoryEntry>();

	public readonly List<DownloadRecord> Downloads = new List<DownloadRecord>();

	public LibraryStore(string path)
	{
		this.path = path;
		Load();
	}

	public bool IsBookmarked(string url)
	{
		lock (gate)
		{
			foreach (Bookmark bookmark in Bookmarks)
			{
				if (string.Equals(bookmark.Url, url, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
		}
		return false;
	}

	public bool ToggleBookmark(string url, string title)
	{
		if (string.IsNullOrEmpty(url))
		{
			return false;
		}
		bool result;
		lock (gate)
		{
			int num = -1;
			for (int i = 0; i < Bookmarks.Count; i++)
			{
				if (string.Equals(Bookmarks[i].Url, url, StringComparison.OrdinalIgnoreCase))
				{
					num = i;
					break;
				}
			}
			if (num >= 0)
			{
				Bookmarks.RemoveAt(num);
				result = false;
			}
			else
			{
				Bookmark bookmark = new Bookmark();
				bookmark.Url = url;
				bookmark.Title = (string.IsNullOrEmpty(title) ? url : title);
				bookmark.AddedAt = Now();
				Bookmarks.Insert(0, bookmark);
				result = true;
			}
		}
		Save();
		return result;
	}

	public void AddHistory(string url, string title)
	{
		if (string.IsNullOrEmpty(url) || !IsHttp(url))
		{
			return;
		}
		lock (gate)
		{
			if (History.Count > 0 && string.Equals(History[0].Url, url, StringComparison.OrdinalIgnoreCase))
			{
				History[0].Title = (string.IsNullOrEmpty(title) ? History[0].Title : title);
				History[0].VisitedAt = Now();
			}
			else
			{
				HistoryEntry historyEntry = new HistoryEntry();
				historyEntry.Url = url;
				historyEntry.Title = (string.IsNullOrEmpty(title) ? url : title);
				historyEntry.VisitedAt = Now();
				History.Insert(0, historyEntry);
			}
			while (History.Count > 800)
			{
				History.RemoveAt(History.Count - 1);
			}
		}
		Save();
	}

	public void AddDownload(DownloadRecord record)
	{
		if (record == null || string.IsNullOrEmpty(record.Url))
		{
			return;
		}
		record.FinishedAt = Now();
		lock (gate)
		{
			Downloads.Insert(0, record);
			while (Downloads.Count > 300)
			{
				Downloads.RemoveAt(Downloads.Count - 1);
			}
		}
		Save();
	}

	public void ClearHistory()
	{
		lock (gate)
		{
			History.Clear();
		}
		Save();
	}

	public void ClearDownloads()
	{
		lock (gate)
		{
			Downloads.Clear();
		}
		Save();
	}

	public void ClearBookmarks()
	{
		lock (gate)
		{
			Bookmarks.Clear();
		}
		Save();
	}

	private static long Now()
	{
		return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
	}

	private static bool IsHttp(string url)
	{
		if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
		{
			return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private void Load()
	{
		try
		{
			if (!File.Exists(path))
			{
				return;
			}
			string text = File.ReadAllText(path);
			if (string.IsNullOrWhiteSpace(text))
			{
				return;
			}
			LibraryFile libraryFile = serializer.Deserialize<LibraryFile>(text);
			if (libraryFile != null)
			{
				if (libraryFile.Bookmarks != null)
				{
					Bookmarks.AddRange(libraryFile.Bookmarks);
				}
				if (libraryFile.History != null)
				{
					History.AddRange(libraryFile.History);
				}
				if (libraryFile.Downloads != null)
				{
					Downloads.AddRange(libraryFile.Downloads);
				}
				Log.Line("library loaded bookmarks=" + Bookmarks.Count + " history=" + History.Count + " downloads=" + Downloads.Count);
			}
		}
		catch (Exception ex)
		{
			Log.Line("library load failed: " + ex.Message);
		}
	}

	public void Save()
	{
		try
		{
			LibraryFile libraryFile = new LibraryFile();
			lock (gate)
			{
				libraryFile.Bookmarks = new List<Bookmark>(Bookmarks);
				libraryFile.History = new List<HistoryEntry>(History);
				libraryFile.Downloads = new List<DownloadRecord>(Downloads);
			}
			string directoryName = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			File.WriteAllText(path, serializer.Serialize(libraryFile));
		}
		catch (Exception ex)
		{
			Log.Line("library save failed: " + ex.Message);
		}
	}
}
internal sealed class MainForm : Form
{
	private sealed class BrowserTab
	{
		public int Id;

		public WebView2 View;

		public CoreWebView2 Core;

		public string Title = "新标签页";

		public string Url = "";

		public string PendingNavigation;

		public bool HandedOff;

		public bool Loading;

		public int RetryCount;
	}

	private sealed class DownloadJob
	{
		public int Id;

		public string Url;

		public string State = "queued";

		public DownloadTask Task;

		public string Error;
	}

	private sealed class ProbeResult
	{
		public bool IsFile;

		public string ContentType;

		public string Disposition;

		public long Length;

		public string FileName;

		public string Error;
	}

	private const string TranslatePageScript = "(function () {  var state = window.__hdlt || (window.__hdlt = { nodes: [], originals: [], prefixes: [], suffixes: [], translated: false });  window.__hdltCollect = function () {    var skip = ['SCRIPT','STYLE','NOSCRIPT','CODE','PRE','TEXTAREA','INPUT','SELECT','CANVAS','SVG','IFRAME'];    state.nodes = []; state.originals = []; state.prefixes = []; state.suffixes = []; state.translated = false;    var walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT, null, false);    var node, out = [];    while ((node = walker.nextNode())) {      var text = node.nodeValue;      if (!text || !/[A-Za-z]/.test(text)) continue;      var trimmed = text.trim();      if (trimmed.length < 2) continue;      var parent = node.parentNode;      if (!parent) continue;      if (skip.indexOf(parent.nodeName.toUpperCase()) >= 0) continue;      if (parent.isContentEditable) continue;      var offset = text.indexOf(trimmed);      state.nodes.push(node); state.originals.push(text);      state.prefixes.push(text.substring(0, offset));      state.suffixes.push(text.substring(offset + trimmed.length));      out.push(trimmed);    }    return JSON.stringify(out);  };  window.__hdltApply = function (list) {    for (var i = 0; i < state.nodes.length && i < list.length; i++) {      if (!list[i]) continue;      state.nodes[i].nodeValue = state.prefixes[i] + list[i] + state.suffixes[i];    }    state.translated = true;    return String(state.nodes.length);  };  window.__hdltRestore = function () {    for (var i = 0; i < state.nodes.length && i < state.originals.length; i++) {      state.nodes[i].nodeValue = state.originals[i];    }    state.translated = false;    return 'restored';  };  return 'ready';})()";

	private WebView2 appView;

	private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();

	private readonly System.Windows.Forms.Timer tick;

	private readonly string uiDirectory;

	private readonly bool disableGpu;

	private readonly string capturePath;

	private string evalScript;

	private readonly List<BrowserTab> tabs = new List<BrowserTab>();

	private readonly List<DownloadJob> jobs = new List<DownloadJob>();

	private readonly LibraryStore library;

	private readonly AppSettings settings;

	private readonly Translator translator = new Translator();

	private CoreWebView2Environment environment;

	private SystemInfo info;

	private string startupUrl;

	private int nextTabId = 1;

	private int activeTabId;

	private int nextJobId = 1;

	private DownloadJob activeJob;

	private Rectangle viewportRect = Rectangle.Empty;

	private Rectangle lastViewportLog = Rectangle.Empty;

	private static readonly string[] InlineSuffixes = new string[31]
	{
		".html", ".htm", ".shtml", ".xhtml", ".php", ".asp", ".aspx", ".jsp", ".jspx", ".do",
		".action", ".css", ".js", ".mjs", ".json", ".xml", ".svg", ".png", ".jpg", ".jpeg",
		".gif", ".webp", ".ico", ".bmp", ".avif", ".mp4", ".webm", ".mp3", ".m4a", ".wav",
		".ogg"
	};

	private static readonly string[] DownloadExtensions = new string[38]
	{
		".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".exe",
		".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".cab", ".iso", ".img", ".dmg", ".pkg",
		".deb", ".rpm", ".apk", ".apks", ".ipa", ".jar", ".nupkg", ".whl", ".gem", ".crate",
		".vsix", ".crx", ".epub", ".mobi", ".azw3", ".bin", ".dat", ".torrent"
	};

	private int MaxThreads
	{
		get
		{
			int num = ((info != null && info.LogicalCores > 0) ? info.LogicalCores : Environment.ProcessorCount);
			if (num <= 0)
			{
				num = 4;
			}
			return Math.Max(8, Math.Min(64, num * 4));
		}
	}

	/// <summary>应用版本，取自程序集版本（1.2.0.0 -> 1.2.0）。</summary>
	internal static string AppVersion
	{
		get
		{
			try
			{
				Version version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
				if (version == null)
				{
					return "1.0.0";
				}
				return version.Revision > 0 ? version.ToString() : version.ToString(3);
			}
			catch
			{
				return "1.0.0";
			}
		}
	}

	private BrowserTab ActiveTab
	{
		get
		{
			foreach (BrowserTab tab in tabs)
			{
				if (tab.Id == activeTabId)
				{
					return tab;
				}
			}
			return null;
		}
	}

	public MainForm()
		: this(null, disableGpu: false, null, null)
	{
	}

	public MainForm(string startupUrl, bool disableGpu, string capturePath)
		: this(startupUrl, disableGpu, capturePath, null)
	{
	}

	public MainForm(string startupUrl, bool disableGpu, string capturePath, string evalScript)
	{
		this.startupUrl = startupUrl;
		this.disableGpu = disableGpu;
		this.capturePath = capturePath;
		this.evalScript = evalScript;
		Text = "迅载 " + AppVersion;
		BackColor = Color.FromArgb(8, 11, 18);
		base.StartPosition = FormStartPosition.CenterScreen;
		base.Size = new Size(1280, 820);
		MinimumSize = new Size(760, 520);
		uiDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui");
		library = new LibraryStore(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "library.json"));
		settings = new AppSettings(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "settings.json"));
		Log.Line("download dir=" + settings.DownloadDir);
		appView = new WebView2();
		appView.Dock = DockStyle.Fill;
		appView.DefaultBackgroundColor = Color.FromArgb(8, 11, 18);
		base.Controls.Add(appView);
		tick = new System.Windows.Forms.Timer();
		tick.Interval = 250;
		tick.Tick += OnTick;
		tick.Start();
		base.Load += OnFormLoad;
		base.FormClosed += OnFormClosed;
		base.Resize += OnFormResize;
		Action action = delegate
		{
			DetectAsync();
		};
		Task.Run(action);
		Log.Line("startup baseDir=" + AppDomain.CurrentDomain.BaseDirectory);
	}

	private void OnFormResize(object sender, EventArgs args)
	{
		ApplyViewport();
	}

	private void DetectAsync()
	{
		SystemInfo detected = SystemInfo.Detect();
		RunOnUi(delegate
		{
			info = detected;
			if (appView.CoreWebView2 != null)
			{
				info.WebView = appView.CoreWebView2.Environment.BrowserVersionString;
			}
			Emit("system.info", info.ToPayload());
		});
	}

	private static string ResolveUserDataFolder()
	{
		string[] array = new string[2]
		{
			Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "webview2"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XunZai", "WebView2")
		};
		string[] array2 = array;
		foreach (string text in array2)
		{
			try
			{
				Directory.CreateDirectory(text);
				string path = Path.Combine(text, "write-probe.tmp");
				using (FileStream fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
				{
					fileStream.WriteByte(0);
				}
				File.Delete(path);
				return text;
			}
			catch
			{
			}
		}
		return array[array.Length - 1];
	}

	private async void OnFormLoad(object sender, EventArgs e)
	{
		ApplyDpiLayout();
		try
		{
			string userData = ResolveUserDataFolder();
			Directory.CreateDirectory(userData);
			string flags = (disableGpu ? "--disable-gpu --disable-gpu-compositing" : "--enable-gpu-rasterization --enable-zero-copy --ignore-gpu-blocklist --enable-features=CanvasOopRasterization");
			userDataFolder = userData;
			browserFlags = flags;
			CoreWebView2EnvironmentOptions options = new CoreWebView2EnvironmentOptions(flags);
			Log.Line("browser flags: " + flags);
			environment = await CoreWebView2Environment.CreateAsync(null, userData, options);
			await appView.EnsureCoreWebView2Async(environment);
			CoreWebView2 core = appView.CoreWebView2;
			HookShellCore(core);
			if (info != null)
			{
				info.WebView = core.Environment.BrowserVersionString;
			}
			Log.Line("shell ready version=" + core.Environment.BrowserVersionString);
		}
		catch (Exception ex)
		{
			Log.Line("webview init failed: " + ex);
			MessageBox.Show(this, "WebView2 初始化失败：\n" + ex.Message, "迅载", MessageBoxButtons.OK, MessageBoxIcon.Hand);
			Close();
		}
	}

	/// <summary>界面 WebView 的初始化/重建都要挂同一套处理器。</summary>
	private void HookShellCore(CoreWebView2 core)
	{
		core.Settings.AreDefaultContextMenusEnabled = false;
		core.Settings.IsStatusBarEnabled = false;
		core.Settings.AreDevToolsEnabled = true;
		core.Settings.IsZoomControlEnabled = false;
		core.WebMessageReceived += OnWebMessage;
		core.NavigationCompleted += OnAppNavigationCompleted;
		core.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs args)
		{
			OnAppProcessFailed(args);
		};
		core.SetVirtualHostNameToFolderMapping("xunzai.local", uiDirectory, CoreWebView2HostResourceAccessKind.Allow);
		core.Navigate("https://xunzai.local/index.html");
	}

	private async Task ReloadShellAsync()
	{
		await Task.Delay(500);
		try
		{
			appView.CoreWebView2?.Reload();
		}
		catch (Exception ex)
		{
			Log.Line("shell reload failed: " + ex.Message);
		}
	}

	private bool shellRecovering;
	private string userDataFolder;
	private string browserFlags;

	/// <summary>
	/// 整个浏览器进程挂掉时（不只是渲染进程），CoreWebView2 实例会失效，
	/// 只能把 WebView2 控件整体重建，再把标签页按 URL 恢复回来。
	/// </summary>
	private async Task RecreateBrowserAsync()
	{
		if (shellRecovering || environment == null)
		{
			return;
		}
		shellRecovering = true;
		try
		{
			await Task.Delay(800);
			List<string> urls = new List<string>();
			RunOnUi(delegate
			{
				foreach (BrowserTab tab in tabs)
				{
					urls.Add(tab.Url);
					try
					{
						tab.View?.Dispose();
					}
					catch
					{
					}
				}
				tabs.Clear();
				activeTabId = 0;
				try
				{
					base.Controls.Remove(appView);
					appView.Dispose();
				}
				catch
				{
				}
				appView = new WebView2();
				appView.Dock = DockStyle.Fill;
				appView.DefaultBackgroundColor = Color.FromArgb(8, 11, 18);
				base.Controls.Add(appView);
				appView.SendToBack();
			});
			CoreWebView2EnvironmentOptions options = new CoreWebView2EnvironmentOptions(browserFlags ?? "");
			environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
			await appView.EnsureCoreWebView2Async(environment);
			CoreWebView2 core = appView.CoreWebView2;
			if (core == null)
			{
				Log.Line("browser recreate: core still null");
				return;
			}
			HookShellCore(core);
			Log.Line("browser recreated, restoring " + urls.Count + " tabs");
			foreach (string url in urls)
			{
				int id = CreateTab(url);
				if (string.IsNullOrEmpty(url) || url == "about:blank")
				{
					continue;
				}
				if (LooksLikeDownload(url) || url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
				{
					Log.Line("skip restoring download/error url: " + url);
					continue;
				}
				NavigateTab(id, url);
			}
			ApplyViewport();
			EmitTabs();
		}
		catch (Exception ex)
		{
			Log.Line("browser recreate failed: " + ex);
		}
		finally
		{
			shellRecovering = false;
		}
	}

	/// <summary>界面自身的渲染进程崩了也要自己爬起来，不然整个窗口会变成白板。</summary>
	private void OnAppProcessFailed(CoreWebView2ProcessFailedEventArgs e)
	{
		string kind = e.ProcessFailedKind.ToString();
		Log.Line("shell process failed: " + kind);
		if (kind == "BrowserProcessExited")
		{
			// 必须在 UI 线程上启动，await 之后的续体才会回到 STA 线程
			RunOnUi(delegate
			{
				Task ignored = RecreateBrowserAsync();
			});
			return;
		}
		RunOnUi(delegate
		{
			Task ignored = ReloadShellAsync();
		});
	}

	private void OnAppNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
	{
		LogGeometry();
		// 界面刷新/崩溃重建后把状态重新推给前端，避免列表空白或多出空标签
		try
		{
			EmitTabs();
			EmitJobs();
			Emit("library.changed", LibraryPayload());
		}
		catch (Exception ex)
		{
			Log.Line("resync failed: " + ex.Message);
		}
		if (!string.IsNullOrEmpty(capturePath))
		{
			CaptureAppSurface(capturePath);
		}
		if (!string.IsNullOrEmpty(startupUrl))
		{
			string value = startupUrl;
			startupUrl = null;
			Dictionary<string, object> dictionary = new Dictionary<string, object>();
			dictionary["url"] = value;
			Emit("open.url", dictionary);
		}
		if (!string.IsNullOrEmpty(evalScript))
		{
			string script = evalScript;
			evalScript = null;
			RunEvalScript(script);
		}
	}

	private async void RunEvalScript(string script)
	{
		try
		{
			await Task.Delay(700);
			CoreWebView2 core = appView.CoreWebView2;
			if (core != null)
			{
				string result = await core.ExecuteScriptAsync(script);
				string trimmed = ((result != null && result.Length > 200) ? result.Substring(0, 200) : result);
				Log.Line("eval result: " + trimmed);
			}
		}
		catch (Exception ex)
		{
			Log.Line("eval failed: " + ex.Message);
		}
	}

	private void ApplyDpiLayout()
	{
		try
		{
			float num = 1f;
			using (Graphics graphics = CreateGraphics())
			{
				num = graphics.DpiX / 96f;
			}
			if (!(num < 1.1f))
			{
				Rectangle workingArea = Screen.FromControl(this).WorkingArea;
				int val = (int)Math.Round((double)workingArea.Width * 0.96);
				int val2 = (int)Math.Round((double)workingArea.Height * 0.96);
				base.Size = new Size(Math.Min((int)Math.Round(1280f * num), val), Math.Min((int)Math.Round(820f * num), val2));
				MinimumSize = new Size(Math.Min((int)Math.Round(720f * num), val), Math.Min((int)Math.Round(520f * num), val2));
				base.Location = new Point(workingArea.Left + Math.Max(0, (workingArea.Width - base.Width) / 2), workingArea.Top + Math.Max(0, (workingArea.Height - base.Height) / 2));
				Log.Line("dpi layout scale=" + num.ToString("0.##") + " size=" + base.Width + "x" + base.Height);
			}
		}
		catch (Exception ex)
		{
			Log.Line("dpi layout failed: " + ex.Message);
		}
	}

	private void LogGeometry()
	{
		try
		{
			float num = 1f;
			using (Graphics graphics = CreateGraphics())
			{
				num = graphics.DpiX / 96f;
			}
			Rectangle workingArea = Screen.FromControl(this).WorkingArea;
			Log.Line("geometry client=" + base.ClientRectangle.Width + "x" + base.ClientRectangle.Height + " dpiScale=" + num.ToString("0.##") + " workArea=" + workingArea.Width + "x" + workingArea.Height + " cssViewport=" + (int)((float)base.ClientRectangle.Width / num) + "x" + (int)((float)base.ClientRectangle.Height / num));
		}
		catch (Exception ex)
		{
			Log.Line("geometry failed: " + ex.Message);
		}
	}

	private async void CaptureAppSurface(string path)
	{
		try
		{
			await Task.Delay(1500);
			CoreWebView2 core = appView.CoreWebView2;
			if (core != null)
			{
				using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write))
				{
					await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
				}
				Log.Line("capture saved " + path);
			}
		}
		catch (Exception ex)
		{
			Log.Line("capture failed: " + ex);
		}
	}

	private void OnFormClosed(object sender, FormClosedEventArgs e)
	{
		tick.Stop();
		foreach (DownloadJob job in jobs)
		{
			if (job.Task != null)
			{
				job.Task.Cancel();
			}
		}
		appView.Dispose();
	}

	private int CreateTab(string url)
	{
		BrowserTab browserTab = new BrowserTab();
		browserTab.Id = nextTabId++;
		browserTab.Url = url ?? "";
		WebView2 webView = new WebView2();
		webView.DefaultBackgroundColor = Color.FromArgb(8, 11, 18);
		webView.Visible = false;
		webView.Bounds = Rectangle.Empty;
		base.Controls.Add(webView);
		browserTab.View = webView;
		tabs.Add(browserTab);
		ActivateTab(browserTab.Id);
		return browserTab.Id;
	}

	private void ActivateTab(int id)
	{
		BrowserTab browserTab = null;
		foreach (BrowserTab tab in tabs)
		{
			if (tab.Id == id)
			{
				browserTab = tab;
			}
			else
			{
				tab.View.Visible = false;
			}
		}
		if (browserTab != null)
		{
			activeTabId = id;
			ApplyViewport();
			EmitTabs();
			EmitTabState(browserTab);
		}
	}

	private void CloseTab(int id)
	{
		BrowserTab browserTab = null;
		foreach (BrowserTab tab in tabs)
		{
			if (tab.Id == id)
			{
				browserTab = tab;
			}
		}
		if (browserTab != null)
		{
			tabs.Remove(browserTab);
			try
			{
				base.Controls.Remove(browserTab.View);
				browserTab.View.Dispose();
			}
			catch (Exception ex)
			{
				Log.Line("close tab dispose failed: " + ex.Message);
			}
			if (activeTabId == id)
			{
				activeTabId = ((tabs.Count > 0) ? tabs[Math.Max(0, tabs.Count - 1)].Id : 0);
			}
			if (tabs.Count == 0)
			{
				CreateTab(null);
			}
			ApplyViewport();
			EmitTabs();
		}
	}

	private async Task<CoreWebView2> EnsureTabCoreAsync(BrowserTab tab)
	{
		if (tab.Core != null)
		{
			return tab.Core;
		}
		if (environment == null || tab.View == null)
		{
			return null;
		}
		await tab.View.EnsureCoreWebView2Async(environment);
		CoreWebView2 core = tab.View.CoreWebView2;
		tab.Core = core;
		core.Settings.AreDefaultContextMenusEnabled = true;
		core.Settings.AreDevToolsEnabled = true;
		core.Settings.IsStatusBarEnabled = true;
		core.DownloadStarting += delegate(object sender, CoreWebView2DownloadStartingEventArgs args)
		{
			OnDownloadStarting(tab, args);
		};
		core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs args)
		{
			OnNewWindowRequested(tab, args);
		};
		core.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs args)
		{
			OnNavigationStarting(tab, args);
		};
		core.NavigationCompleted += delegate(object sender, CoreWebView2NavigationCompletedEventArgs args)
		{
			OnNavigationCompleted(tab, args);
		};
		core.SourceChanged += delegate
		{
			OnSourceChanged(tab);
		};
		core.DocumentTitleChanged += delegate
		{
			OnTitleChanged(tab);
		};
		core.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs args)
		{
			OnProcessFailed(tab, args);
		};
		Log.Line("tab core ready id=" + tab.Id);
		return core;
	}

	private void EmitTabs()
	{
		List<object> list = new List<object>();
		foreach (BrowserTab tab in tabs)
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>();
			dictionary["id"] = tab.Id;
			dictionary["title"] = (string.IsNullOrEmpty(tab.Title) ? "新标签页" : tab.Title);
			dictionary["url"] = tab.Url;
			dictionary["active"] = tab.Id == activeTabId;
			list.Add(dictionary);
		}
		Dictionary<string, object> dictionary2 = new Dictionary<string, object>();
		dictionary2["tabs"] = list;
		dictionary2["activeId"] = activeTabId;
		Emit("tabs.changed", dictionary2);
	}

	private void EmitTabState(BrowserTab tab)
	{
		if (tab != null && tab.Core != null)
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>();
			dictionary["id"] = tab.Id;
			dictionary["url"] = tab.Core.Source;
			dictionary["title"] = tab.Core.DocumentTitle;
			dictionary["canGoBack"] = tab.Core.CanGoBack;
			dictionary["canGoForward"] = tab.Core.CanGoForward;
			dictionary["loading"] = tab.Loading;
			dictionary["blank"] = string.IsNullOrEmpty(tab.Core.Source) || tab.Core.Source == "about:blank";
			Emit("tab.state", dictionary);
		}
	}

	private void OnNavigationStarting(BrowserTab tab, CoreWebView2NavigationStartingEventArgs e)
	{
		tab.Loading = true;
		tab.Url = e.Uri;
		tab.PendingNavigation = e.Uri;
		tab.HandedOff = false;
		EmitTabState(tab);
		EmitTabs();
		Log.Line("tab " + tab.Id + " navigating to " + e.Uri);
		if (LooksLikeDownload(e.Uri))
		{
			e.Cancel = true;
			tab.HandedOff = true;
			// 标签页留在原处，别把文件地址记成页面 URL（崩溃恢复时会被再下一次）
			tab.Url = "about:blank";
			Log.Line("intercepted navigation as download: " + e.Uri);
			SniffDownload(tab, e.Uri, null);
		}
		else
		{
			string referer = ((tab.Core != null) ? tab.Core.Source : null);
			ProbeNavigation(tab, e.Uri, referer);
		}
	}

	private static bool ShouldProbe(string uri)
	{
		try
		{
			Uri uri2 = new Uri(uri);
			if (!uri2.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !uri2.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			string text = uri2.AbsolutePath.ToLowerInvariant();
			string[] inlineSuffixes = InlineSuffixes;
			foreach (string value in inlineSuffixes)
			{
				if (text.EndsWith(value, StringComparison.Ordinal))
				{
					return false;
				}
			}
			return true;
		}
		catch
		{
			return false;
		}
	}

	private async void ProbeNavigation(BrowserTab tab, string uri, string referer)
	{
		if (!ShouldProbe(uri))
		{
			return;
		}
		RequestContext context = new RequestContext();
		try
		{
			if (tab.Core != null)
			{
				context.UserAgent = tab.Core.Settings.UserAgent;
				context.Referer = referer;
				IReadOnlyList<CoreWebView2Cookie> cookies = await tab.Core.CookieManager.GetCookiesAsync(uri);
				StringBuilder builder = new StringBuilder();
				foreach (CoreWebView2Cookie item in cookies)
				{
					if (builder.Length > 0)
					{
						builder.Append("; ");
					}
					builder.Append(item.Name).Append('=').Append(item.Value);
				}
				if (builder.Length > 0)
				{
					context.Cookie = builder.ToString();
				}
			}
		}
		catch (Exception ex)
		{
			Log.Line("probe context failed: " + ex.Message);
		}
		ProbeResult probe = await Task.Run(() => ProbeTarget(uri, context));
		if (probe.Error != null)
		{
			Log.Line("probe failed " + uri + ": " + probe.Error);
			return;
		}
		RunOnUi(delegate
		{
			if (!tab.HandedOff && string.Equals(tab.PendingNavigation, uri, StringComparison.OrdinalIgnoreCase))
			{
				Log.Line("probe " + uri + " ct=" + (probe.ContentType ?? "-") + " cd=" + (probe.Disposition ?? "-") + " len=" + probe.Length + " file=" + probe.IsFile);
				if (probe.IsFile)
				{
					tab.HandedOff = true;
					try
					{
						if (tab.Core != null)
						{
							tab.Core.Stop();
						}
					}
					catch (Exception ex2)
					{
						Log.Line("probe stop failed: " + ex2.Message);
					}
					Log.Line("probe intercepted as download: " + uri);
					SniffDownload(tab, uri, probe.FileName);
				}
			}
		});
	}

	private static ProbeResult ProbeTarget(string uri, RequestContext context)
	{
		ProbeResult probeResult = new ProbeResult();
		try
		{
			HttpWebRequest httpWebRequest = (HttpWebRequest)WebRequest.Create(uri);
			httpWebRequest.Method = "HEAD";
			httpWebRequest.UserAgent = (string.IsNullOrEmpty(context.UserAgent) ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) XunZai/1.2.0" : context.UserAgent);
			httpWebRequest.Accept = "*/*";
			httpWebRequest.AllowAutoRedirect = true;
			httpWebRequest.Timeout = 15000;
			httpWebRequest.ReadWriteTimeout = 15000;
			if (!string.IsNullOrEmpty(context.Referer))
			{
				httpWebRequest.Referer = context.Referer;
			}
			if (!string.IsNullOrEmpty(context.Cookie))
			{
				httpWebRequest.Headers["Cookie"] = context.Cookie;
			}
			using HttpWebResponse httpWebResponse = (HttpWebResponse)httpWebRequest.GetResponse();
			probeResult.ContentType = httpWebResponse.ContentType;
			probeResult.Disposition = httpWebResponse.Headers["Content-Disposition"];
			probeResult.Length = httpWebResponse.ContentLength;
		}
		catch (Exception ex)
		{
			probeResult.Error = ex.Message;
		}
		if (probeResult.ContentType == null && probeResult.Disposition == null && probeResult.Error != null)
		{
			return probeResult;
		}
		probeResult.IsFile = IsAttachmentResponse(probeResult.ContentType, probeResult.Disposition);
		probeResult.FileName = NameFromDisposition(probeResult.Disposition);
		probeResult.Error = null;
		return probeResult;
	}

	private static bool IsAttachmentResponse(string contentType, string disposition)
	{
		if (!string.IsNullOrEmpty(disposition))
		{
			string text = disposition.TrimStart();
			if (text.StartsWith("attachment", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		if (string.IsNullOrEmpty(contentType))
		{
			return false;
		}
		string text2 = contentType.ToLowerInvariant();
		int num = text2.IndexOf(';');
		if (num >= 0)
		{
			text2 = text2.Substring(0, num);
		}
		text2 = text2.Trim();
		string[] array = new string[17]
		{
			"text/html", "application/xhtml+xml", "text/plain", "text/css", "text/javascript", "application/javascript", "application/json", "application/xml", "text/xml", "image/",
			"video/", "audio/", "font/", "application/pdf", "application/manifest+json", "application/rss+xml", "application/atom+xml"
		};
		string[] array2 = array;
		foreach (string value in array2)
		{
			if (text2.Equals(value, StringComparison.Ordinal) || text2.StartsWith(value, StringComparison.Ordinal))
			{
				return false;
			}
		}
		string[] array3 = new string[19]
		{
			"application/octet-stream", "application/zip", "application/x-zip-compressed", "application/x-msdownload", "application/x-msi", "application/vnd.microsoft.portable-executable", "application/vnd.android.package-archive", "application/x-7z-compressed", "application/x-rar-compressed", "application/x-tar",
			"application/gzip", "application/x-gzip", "application/x-bzip2", "application/x-xz", "application/vnd.apple.installer+xml", "application/x-apple-diskimage", "application/x-iso9660-image", "application/epub+zip", "application/java-archive"
		};
		string[] array4 = array3;
		foreach (string value2 in array4)
		{
			if (text2.Equals(value2, StringComparison.Ordinal))
			{
				return true;
			}
		}
		return false;
	}

	private static string NameFromDisposition(string disposition)
	{
		if (string.IsNullOrEmpty(disposition))
		{
			return null;
		}
		int num = disposition.IndexOf("filename*=", StringComparison.OrdinalIgnoreCase);
		if (num >= 0)
		{
			string text = disposition.Substring(num + "filename*=".Length).Trim();
			int num2 = text.IndexOf(';');
			if (num2 >= 0)
			{
				text = text.Substring(0, num2);
			}
			text = text.Trim().Trim('"');
			int num3 = text.IndexOf("''", StringComparison.Ordinal);
			if (num3 >= 0)
			{
				text = text.Substring(num3 + 2);
			}
			try
			{
				return Uri.UnescapeDataString(text);
			}
			catch
			{
			}
		}
		int num4 = disposition.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
		if (num4 >= 0)
		{
			string text2 = disposition.Substring(num4 + "filename=".Length).Trim();
			int num5 = text2.IndexOf(';');
			if (num5 >= 0)
			{
				text2 = text2.Substring(0, num5);
			}
			return text2.Trim().Trim('"');
		}
		return null;
	}

	private void OnNavigationCompleted(BrowserTab tab, CoreWebView2NavigationCompletedEventArgs e)
	{
		tab.Loading = false;
		ApplyViewport();
		EmitTabState(tab);
		EmitTabs();
		Log.Line(string.Concat("tab ", tab.Id, " navigated success=", e.IsSuccess, " status=", e.WebErrorStatus, " uri=", (tab.Core != null) ? tab.Core.Source : "?"));
		if (e.IsSuccess && tab.Core != null)
		{
			tab.RetryCount = 0;
			library.AddHistory(tab.Core.Source, tab.Core.DocumentTitle);
			return;
		}
		if (e.IsSuccess || tab.Core == null)
		{
			return;
		}
		// 被当作下载拦掉的导航也会走到这里，这类不算失败
		if (tab.HandedOff || e.WebErrorStatus.ToString() == "OperationCanceled")
		{
			return;
		}
		string target = tab.Url;
		if (string.IsNullOrEmpty(target) || target == "about:blank")
		{
			return;
		}
		if (tab.RetryCount < 1)
		{
			// 网络抖动导致的失败，自动重试一次
			tab.RetryCount++;
			Log.Line("tab " + tab.Id + " navigation failed (" + e.WebErrorStatus + "), retrying once: " + target);
			Task.Run(async delegate
			{
				await Task.Delay(600);
				RunOnUi(delegate
				{
					NavigateTab(tab.Id, target);
				});
			});
			return;
		}
		Log.Line("tab " + tab.Id + " navigation failed permanently: " + e.WebErrorStatus);
		ShowErrorPage(tab, target, e.WebErrorStatus.ToString());
	}

	/// <summary>加载失败时给一个可读的错误页，而不是留一片白。</summary>
	private void ShowErrorPage(BrowserTab tab, string url, string reason)
	{
		if (tab == null || tab.Core == null)
		{
			return;
		}
		string safeUrl = System.Web.HttpUtility.HtmlEncode(url ?? "");
		string html = "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><style>"
			+ "body{margin:0;height:100vh;display:flex;align-items:center;justify-content:center;"
			+ "background:#080b12;color:#e6edf7;font-family:'Microsoft YaHei UI',system-ui,sans-serif}"
			+ ".box{max-width:560px;padding:32px;text-align:center}"
			+ "h1{font-size:20px;font-weight:600;margin:0 0 10px}"
			+ "p{color:#8b98ad;font-size:13px;line-height:1.7;margin:0 0 18px}"
			+ "code{background:#121826;border-radius:6px;padding:2px 6px;color:#9ecbff;font-size:12px}"
			+ "a{display:inline-block;padding:9px 22px;border-radius:8px;background:#3b6ef6;color:#fff;"
			+ "text-decoration:none;font-size:13px}"
			+ "</style></head><body><div class=\"box\"><h1>页面打不开</h1>"
			+ "<p>" + System.Web.HttpUtility.HtmlEncode(reason ?? "") + "<br><code>" + safeUrl + "</code></p>"
			+ "<p>已经自动重试过一次。可以检查网络后点击下面的按钮重新加载。</p>"
			+ "<a href=\"" + safeUrl + "\">重新加载</a></div></body></html>";
		try
		{
			// 用临时文件而不是 NavigateToString：后者的 Source 是 about:blank，
			// 前端会把它当成"新标签页"从而盖住错误页。
			string file = Path.Combine(Path.GetTempPath(), "xunzai-error-" + System.Diagnostics.Process.GetCurrentProcess().Id + ".html");
			File.WriteAllText(file, html, new System.Text.UTF8Encoding(false));
			tab.Core.Navigate("file:///" + file.Replace('\\', '/'));
		}
		catch (Exception ex)
		{
			Log.Line("error page failed: " + ex.Message);
			try
			{
				tab.Core.NavigateToString(html);
			}
			catch
			{
			}
		}
	}

	private async Task RecoverTabAsync(BrowserTab tab, string target)
	{
		await Task.Delay(500);
		try
		{
			CoreWebView2 core = await EnsureTabCoreAsync(tab);
			if (core == null)
			{
				return;
			}
			if (!string.IsNullOrEmpty(target) && target != "about:blank")
			{
				NavigateTab(tab.Id, target);
			}
		}
		catch (Exception ex)
		{
			Log.Line("tab " + tab.Id + " recover failed: " + ex.Message);
			try
			{
				tab.View?.Reload();
			}
			catch
			{
			}
		}
	}

	/// <summary>渲染进程崩溃/无响应时自动拉起，避免标签页变白板。</summary>
	private void OnProcessFailed(BrowserTab tab, CoreWebView2ProcessFailedEventArgs e)
	{
		string kind = e.ProcessFailedKind.ToString();
		Log.Line("tab " + tab.Id + " process failed: " + kind);
		string target = tab.Url;
		if (kind == "BrowserProcessExited")
		{
			tab.Core = null;
		}
		RunOnUi(delegate
		{
			Task ignored = RecoverTabAsync(tab, target);
		});
	}

	private void OnSourceChanged(BrowserTab tab)
	{
		if (tab.Core != null)
		{
			tab.Url = tab.Core.Source;
		}
		EmitTabState(tab);
	}

	private void OnTitleChanged(BrowserTab tab)
	{
		if (tab.Core != null && !string.IsNullOrEmpty(tab.Core.DocumentTitle))
		{
			tab.Title = tab.Core.DocumentTitle;
		}
		EmitTabs();
		EmitTabState(tab);
	}

	private void OnNewWindowRequested(BrowserTab tab, CoreWebView2NewWindowRequestedEventArgs e)
	{
		e.Handled = true;
		if (!string.IsNullOrEmpty(e.Uri))
		{
			int id = CreateTab(e.Uri);
			NavigateTab(id, e.Uri);
		}
	}

	private void OnDownloadStarting(BrowserTab tab, CoreWebView2DownloadStartingEventArgs e)
	{
		string text = ((e.DownloadOperation != null) ? e.DownloadOperation.Uri : null);
		Log.Line("download starting: " + text);
		if (string.IsNullOrEmpty(text) || (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
		{
			return;
		}
		string suggestedName = null;
		try
		{
			if (!string.IsNullOrEmpty(e.ResultFilePath))
			{
				suggestedName = Path.GetFileName(e.ResultFilePath);
			}
		}
		catch
		{
		}
		e.Cancel = true;
		SniffDownload(tab, text, suggestedName);
	}

	private static bool LooksLikeDownload(string uri)
	{
		if (string.IsNullOrEmpty(uri))
		{
			return false;
		}
		try
		{
			Uri uri2 = new Uri(uri);
			if (!uri2.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !uri2.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			string text = uri2.AbsolutePath.ToLowerInvariant();
			string[] downloadExtensions = DownloadExtensions;
			foreach (string value in downloadExtensions)
			{
				if (text.EndsWith(value, StringComparison.Ordinal))
				{
					return true;
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private async void SniffDownload(BrowserTab tab, string uri, string suggestedName)
	{
		string cookie = null;
		string referer = null;
		string agent = null;
		try
		{
			CoreWebView2 core = tab?.Core;
			if (core != null)
			{
				agent = core.Settings.UserAgent;
				referer = core.Source;
				IReadOnlyList<CoreWebView2Cookie> cookies = await core.CookieManager.GetCookiesAsync(uri);
				StringBuilder builder = new StringBuilder();
				foreach (CoreWebView2Cookie item in cookies)
				{
					if (builder.Length > 0)
					{
						builder.Append("; ");
					}
					builder.Append(item.Name).Append('=').Append(item.Value);
				}
				if (builder.Length > 0)
				{
					cookie = builder.ToString();
				}
			}
		}
		catch (Exception ex)
		{
			Log.Line("sniff context failed: " + ex.Message);
		}
		RequestContext context = new RequestContext();
		context.Cookie = cookie;
		context.Referer = referer;
		context.UserAgent = agent;
		RunOnUi(delegate
		{
			int maxThreads = MaxThreads;
			DownloadJob downloadJob = EnqueueJob(uri, settings.DownloadDir, maxThreads, context);
			Dictionary<string, object> payload = new Dictionary<string, object>
			{
				["url"] = uri,
				["fileName"] = suggestedName,
				["threads"] = maxThreads,
				["jobId"] = downloadJob?.Id ?? 0,
				["started"] = downloadJob != null
			};
			Emit("sniff", payload);
			Log.Line("sniffed " + uri + " threads=" + maxThreads + " job=" + (downloadJob?.Id ?? 0));
		});
	}

	private void ApplyViewport()
	{
		BrowserTab activeTab = ActiveTab;
		if (activeTab == null || activeTab.Core == null || viewportRect.IsEmpty)
		{
			foreach (BrowserTab tab in tabs)
			{
				tab.View.Visible = false;
			}
			return;
		}
		Rectangle rectangle = viewportRect;
		rectangle.Intersect(base.ClientRectangle);
		if (rectangle.Width <= 0 || rectangle.Height <= 0)
		{
			return;
		}
		foreach (BrowserTab tab2 in tabs)
		{
			tab2.View.Visible = tab2.Id == activeTabId;
		}
		activeTab.View.Bounds = rectangle;
		activeTab.View.BringToFront();
		if (lastViewportLog != rectangle)
		{
			lastViewportLog = rectangle;
			Log.Line("page surface bounds=" + rectangle.X + "," + rectangle.Y + " " + rectangle.Width + "x" + rectangle.Height + " tab=" + activeTab.Id);
		}
	}

	private void SetViewport(Dictionary<string, object> values)
	{
		if (values != null)
		{
			double num = (values.ContainsKey("dpr") ? Convert.ToDouble(values["dpr"]) : 1.0);
			if (num <= 0.0)
			{
				num = 1.0;
			}
			double num2 = (values.ContainsKey("x") ? Convert.ToDouble(values["x"]) : 0.0);
			double num3 = (values.ContainsKey("y") ? Convert.ToDouble(values["y"]) : 0.0);
			double num4 = (values.ContainsKey("width") ? Convert.ToDouble(values["width"]) : 0.0);
			double num5 = (values.ContainsKey("height") ? Convert.ToDouble(values["height"]) : 0.0);
			viewportRect = new Rectangle((int)Math.Round(num2 * num), (int)Math.Round(num3 * num), Math.Max(1, (int)Math.Round(num4 * num)), Math.Max(1, (int)Math.Round(num5 * num)));
			ApplyViewport();
		}
	}

	private async void NavigateTab(int id, string target)
	{
		BrowserTab tab = null;
		foreach (BrowserTab tab2 in tabs)
		{
			if (tab2.Id == id)
			{
				tab = tab2;
			}
		}
		if (tab == null || string.IsNullOrEmpty(target))
		{
			return;
		}
		try
		{
			CoreWebView2 core = await EnsureTabCoreAsync(tab);
			if (core != null)
			{
				tab.Url = target;
				core.Navigate(target);
				ApplyViewport();
			}
		}
		catch (Exception ex)
		{
			Log.Line("navigate failed: " + ex.Message);
			Emit("tab.error", new Dictionary<string, object>
			{
				{ "id", id },
				{ "message", ex.Message }
			});
		}
	}

	private DownloadJob EnqueueJob(string url, string savePath, int threads, RequestContext context)
	{
		DownloadJob downloadJob = new DownloadJob();
		downloadJob.Id = nextJobId++;
		downloadJob.Url = url;
		downloadJob.State = "queued";
		jobs.Add(downloadJob);
		if (activeJob == null)
		{
			StartJob(downloadJob, savePath, threads, context);
		}
		EmitJobs();
		return downloadJob;
	}

	private void StartJob(DownloadJob job, string savePath, int threads, RequestContext context)
	{
		job.State = "probing";
		activeJob = job;
		DownloadTask created = new DownloadTask(job.Url, savePath, threads, context);
		job.Task = created;
		Task.Run(delegate
		{
			try
			{
				created.Prepare();
				created.Start();
				RunOnUi(delegate
				{
					EmitJobs();
				});
			}
			catch (Exception ex)
			{
				Log.Line("job start failed: " + ex);
				job.Error = ex.Message;
				job.State = "failed";
				activeJob = null;
				RunOnUi(delegate
				{
					EmitJobs();
				});
			}
		});
	}

	private DownloadJob FindJob(int id)
	{
		foreach (DownloadJob job in jobs)
		{
			if (job.Id == id)
			{
				return job;
			}
		}
		return null;
	}

	private void OnTick(object sender, EventArgs e)
	{
		DownloadJob downloadJob = activeJob;
		if (downloadJob != null && downloadJob.Task != null)
		{
			switch (downloadJob.Task.State)
			{
			case TaskState.Completed:
				downloadJob.State = "completed";
				RecordDownload(downloadJob);
				activeJob = null;
				Log.Line("job " + downloadJob.Id + " completed");
				StartNextQueued();
				break;
			case TaskState.Failed:
				downloadJob.State = "failed";
				downloadJob.Error = downloadJob.Task.Error;
				RecordDownload(downloadJob);
				activeJob = null;
				Log.Line("job " + downloadJob.Id + " failed: " + downloadJob.Task.Error);
				StartNextQueued();
				break;
			case TaskState.Canceled:
				downloadJob.State = "canceled";
				RecordDownload(downloadJob);
				activeJob = null;
				StartNextQueued();
				break;
			case TaskState.Paused:
				downloadJob.State = "paused";
				break;
			default:
				downloadJob.State = "running";
				break;
			}
		}
		if (downloadJob != null || jobs.Count > 0)
		{
			EmitJobs();
		}
	}

	private void StartNextQueued()
	{
		foreach (DownloadJob job in jobs)
		{
			if (job.State == "queued")
			{
				StartJob(job, settings.DownloadDir, MaxThreads, null);
				break;
			}
		}
	}

	private void RecordDownload(DownloadJob job)
	{
		DownloadRecord downloadRecord = new DownloadRecord();
		downloadRecord.Url = job.Url;
		downloadRecord.State = job.State;
		if (job.Task != null)
		{
			downloadRecord.FileName = job.Task.FileName;
			downloadRecord.SavePath = job.Task.SavePath;
			downloadRecord.Total = job.Task.Total;
		}
		library.AddDownload(downloadRecord);
		Emit("library.changed", LibraryPayload());
	}

	private Dictionary<string, object> LibraryPayload()
	{
		List<object> list = new List<object>();
		foreach (Bookmark bookmark in library.Bookmarks)
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>();
			dictionary["url"] = bookmark.Url;
			dictionary["title"] = bookmark.Title;
			dictionary["addedAt"] = bookmark.AddedAt;
			list.Add(dictionary);
		}
		List<object> list2 = new List<object>();
		int num = Math.Min(300, library.History.Count);
		for (int i = 0; i < num; i++)
		{
			HistoryEntry historyEntry = library.History[i];
			Dictionary<string, object> dictionary2 = new Dictionary<string, object>();
			dictionary2["url"] = historyEntry.Url;
			dictionary2["title"] = historyEntry.Title;
			dictionary2["visitedAt"] = historyEntry.VisitedAt;
			list2.Add(dictionary2);
		}
		List<object> list3 = new List<object>();
		int num2 = Math.Min(200, library.Downloads.Count);
		for (int j = 0; j < num2; j++)
		{
			DownloadRecord downloadRecord = library.Downloads[j];
			Dictionary<string, object> dictionary3 = new Dictionary<string, object>();
			dictionary3["url"] = downloadRecord.Url;
			dictionary3["fileName"] = downloadRecord.FileName;
			dictionary3["savePath"] = downloadRecord.SavePath;
			dictionary3["total"] = downloadRecord.Total;
			dictionary3["state"] = downloadRecord.State;
			dictionary3["finishedAt"] = downloadRecord.FinishedAt;
			list3.Add(dictionary3);
		}
		Dictionary<string, object> dictionary4 = new Dictionary<string, object>();
		dictionary4["bookmarks"] = list;
		dictionary4["history"] = list2;
		dictionary4["downloads"] = list3;
		return dictionary4;
	}

	private void EmitJobs()
	{
		List<object> list = new List<object>();
		foreach (DownloadJob job in jobs)
		{
			list.Add(JobPayload(job));
		}
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["jobs"] = list;
		Emit("downloads.progress", dictionary);
	}

	private Dictionary<string, object> JobPayload(DownloadJob job)
	{
		Dictionary<string, object> dictionary = ((job.Task != null) ? job.Task.Snapshot() : new Dictionary<string, object>());
		dictionary["id"] = job.Id;
		dictionary["url"] = job.Url;
		dictionary["state"] = ((job.Task != null) ? MapState(job.Task.State) : job.State);
		if (job.Error != null)
		{
			dictionary["error"] = job.Error;
		}
		return dictionary;
	}

	private static string MapState(TaskState state)
	{
		return state switch
		{
			TaskState.Probing => "probing", 
			TaskState.Running => "running", 
			TaskState.Paused => "paused", 
			TaskState.Completed => "completed", 
			TaskState.Failed => "failed", 
			TaskState.Canceled => "canceled", 
			_ => "queued", 
		};
	}

	private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
	{
		string id = null;
		try
		{
			Dictionary<string, object> dictionary = (Dictionary<string, object>)serializer.DeserializeObject(e.WebMessageAsJson);
			if (dictionary == null)
			{
				return;
			}
			id = (dictionary.ContainsKey("id") ? (dictionary["id"] as string) : null);
			string text = (dictionary.ContainsKey("method") ? (dictionary["method"] as string) : null);
			object obj = (dictionary.ContainsKey("params") ? dictionary["params"] : null);
			Dictionary<string, object> dictionary2 = obj as Dictionary<string, object>;
			if (text == null)
			{
				return;
			}
			switch (text)
			{
			case "system.info":
				Reply(id, (info != null) ? info.ToPayload() : new Dictionary<string, object>());
				break;
			case "tabs.new":
			{
				string text4 = ((dictionary2 != null && dictionary2.ContainsKey("url")) ? Convert.ToString(dictionary2["url"]) : null);
				int num = CreateTab(text4);
				if (!string.IsNullOrEmpty(text4))
				{
					NavigateTab(num, text4);
				}
				Reply(id, new Dictionary<string, object> { { "id", num } });
				break;
			}
			case "tabs.activate":
				ActivateTab((dictionary2 != null) ? Convert.ToInt32(dictionary2["id"]) : activeTabId);
				Reply(id, new Dictionary<string, object>());
				break;
			case "tabs.close":
				CloseTab((dictionary2 != null) ? Convert.ToInt32(dictionary2["id"]) : activeTabId);
				Reply(id, new Dictionary<string, object>());
				break;
			case "tab.navigate":
				NavigateTab(Convert.ToInt32(dictionary2["id"]), Convert.ToString(dictionary2["url"]));
				Reply(id, new Dictionary<string, object>());
				break;
			case "tab.back":
			{
				BrowserTab browserTab = TabById(Convert.ToInt32(dictionary2["id"]));
				if (browserTab != null && browserTab.Core != null && browserTab.Core.CanGoBack)
				{
					browserTab.Core.GoBack();
				}
				Reply(id, new Dictionary<string, object>());
				break;
			}
			case "tab.forward":
			{
				BrowserTab browserTab3 = TabById(Convert.ToInt32(dictionary2["id"]));
				if (browserTab3 != null && browserTab3.Core != null && browserTab3.Core.CanGoForward)
				{
					browserTab3.Core.GoForward();
				}
				Reply(id, new Dictionary<string, object>());
				break;
			}
			case "tab.reload":
			{
				BrowserTab browserTab2 = TabById(Convert.ToInt32(dictionary2["id"]));
				if (browserTab2 != null && browserTab2.Core != null)
				{
					browserTab2.Core.Reload();
				}
				Reply(id, new Dictionary<string, object>());
				break;
			}
			case "page.viewport":
				SetViewport(dictionary2);
				Reply(id, new Dictionary<string, object>());
				break;
			case "downloads.start":
			{
				string text2 = ((dictionary2 != null && dictionary2.ContainsKey("url")) ? Convert.ToString(dictionary2["url"]) : null);
				string text3 = ((dictionary2 != null && dictionary2.ContainsKey("savePath")) ? Convert.ToString(dictionary2["savePath"]) : null);
				int threads = ((dictionary2 != null && dictionary2.ContainsKey("threads")) ? Convert.ToInt32(dictionary2["threads"]) : MaxThreads);
				if (string.IsNullOrEmpty(text2))
				{
					ReplyError(id, "请输入下载地址");
					break;
				}
				text2 = text2.Trim();
				if (!text2.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !text2.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
				{
					ReplyError(id, "下载地址需以 http:// 或 https:// 开头");
					break;
				}
				DownloadJob downloadJob3 = EnqueueJob(text2, string.IsNullOrEmpty(text3) ? settings.DownloadDir : text3, threads, null);
				Reply(id, new Dictionary<string, object> { { "id", downloadJob3.Id } });
				break;
			}
			case "downloads.pause":
			{
				DownloadJob downloadJob = FindJob(Convert.ToInt32(dictionary2["id"]));
				if (downloadJob != null && downloadJob.Task != null)
				{
					downloadJob.Task.Pause();
				}
				Reply(id, new Dictionary<string, object>());
				break;
			}
			case "downloads.resume":
			{
				DownloadJob downloadJob4 = FindJob(Convert.ToInt32(dictionary2["id"]));
				if (downloadJob4 != null && downloadJob4.Task != null)
				{
					downloadJob4.Task.Resume();
				}
				Reply(id, new Dictionary<string, object>());
				break;
			}
			case "downloads.cancel":
			{
				DownloadJob downloadJob2 = FindJob(Convert.ToInt32(dictionary2["id"]));
				if (downloadJob2 != null)
				{
					if (downloadJob2.Task != null)
					{
						downloadJob2.Task.Cancel();
					}
					downloadJob2.State = "canceled";
					if (activeJob == downloadJob2)
					{
						activeJob = null;
					}
				}
				Reply(id, new Dictionary<string, object>());
				break;
			}
			case "downloads.openFolder":
			{
				DownloadJob downloadJob5 = FindJob(Convert.ToInt32(dictionary2["id"]));
				string path = ((downloadJob5 != null && downloadJob5.Task != null) ? downloadJob5.Task.SavePath : null);
				OpenFolder(path);
				Reply(id, new Dictionary<string, object>());
				break;
			}
			case "shell.pickFile":
				PickFile(id);
				break;
			case "settings.state":
				Reply(id, SettingsPayload());
				break;
			case "translate.page":
				TranslateActivePage(id);
				break;
			case "translate.revert":
				RevertActivePage(id);
				break;
			case "shell.pickFolder":
				PickFolder(id);
				break;
			case "library.state":
				Reply(id, LibraryPayload());
				break;
			case "library.bookmark.toggle":
			{
				string url = ((dictionary2 != null && dictionary2.ContainsKey("url")) ? Convert.ToString(dictionary2["url"]) : null);
				string title = ((dictionary2 != null && dictionary2.ContainsKey("title")) ? Convert.ToString(dictionary2["title"]) : null);
				library.ToggleBookmark(url, title);
				Dictionary<string, object> dictionary3 = LibraryPayload();
				dictionary3["bookmarked"] = library.IsBookmarked(url);
				Reply(id, dictionary3);
				Emit("library.changed", LibraryPayload());
				break;
			}
			case "library.clear":
				switch ((dictionary2 != null && dictionary2.ContainsKey("kind")) ? Convert.ToString(dictionary2["kind"]) : null)
				{
				case "history":
					library.ClearHistory();
					break;
				case "downloads":
					library.ClearDownloads();
					break;
				case "bookmarks":
					library.ClearBookmarks();
					break;
				}
				Reply(id, LibraryPayload());
				Emit("library.changed", LibraryPayload());
				break;
			default:
				ReplyError(id, "unknown method: " + text);
				break;
			}
		}
		catch (Exception ex)
		{
			Log.Line("bridge error: " + ex);
			ReplyError(id, ex.Message);
		}
	}

	private BrowserTab TabById(int id)
	{
		foreach (BrowserTab tab in tabs)
		{
			if (tab.Id == id)
			{
				return tab;
			}
		}
		return null;
	}

	private Dictionary<string, object> SettingsPayload()
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["downloadDir"] = settings.DownloadDir;
		return dictionary;
	}

	private void PickFolder(string id)
	{
		using FolderBrowserDialog folderBrowserDialog = new FolderBrowserDialog();
		folderBrowserDialog.Description = "选择下载保存位置";
		folderBrowserDialog.ShowNewFolderButton = true;
		string downloadDir = settings.DownloadDir;
		if (!string.IsNullOrEmpty(downloadDir))
		{
			folderBrowserDialog.SelectedPath = downloadDir;
		}
		if (folderBrowserDialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(folderBrowserDialog.SelectedPath))
		{
			settings.SetDownloadDir(folderBrowserDialog.SelectedPath);
			Log.Line("download dir set to " + folderBrowserDialog.SelectedPath);
		}
		Reply(id, SettingsPayload());
	}

	private Dictionary<string, object> TranslateState(int tabId, string state, int count)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["tabId"] = tabId;
		dictionary["state"] = state;
		dictionary["count"] = count;
		return dictionary;
	}

	private async void TranslateActivePage(string id)
	{
		BrowserTab tab = ActiveTab;
		if (tab == null || tab.Core == null)
		{
			ReplyError(id, "当前没有可翻译的页面");
			return;
		}
		int tabId = tab.Id;
		CoreWebView2 core = tab.Core;
		try
		{
			Emit("translate.state", TranslateState(tabId, "working", 0));
			await core.ExecuteScriptAsync("(function () {  var state = window.__hdlt || (window.__hdlt = { nodes: [], originals: [], prefixes: [], suffixes: [], translated: false });  window.__hdltCollect = function () {    var skip = ['SCRIPT','STYLE','NOSCRIPT','CODE','PRE','TEXTAREA','INPUT','SELECT','CANVAS','SVG','IFRAME'];    state.nodes = []; state.originals = []; state.prefixes = []; state.suffixes = []; state.translated = false;    var walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT, null, false);    var node, out = [];    while ((node = walker.nextNode())) {      var text = node.nodeValue;      if (!text || !/[A-Za-z]/.test(text)) continue;      var trimmed = text.trim();      if (trimmed.length < 2) continue;      var parent = node.parentNode;      if (!parent) continue;      if (skip.indexOf(parent.nodeName.toUpperCase()) >= 0) continue;      if (parent.isContentEditable) continue;      var offset = text.indexOf(trimmed);      state.nodes.push(node); state.originals.push(text);      state.prefixes.push(text.substring(0, offset));      state.suffixes.push(text.substring(offset + trimmed.length));      out.push(trimmed);    }    return JSON.stringify(out);  };  window.__hdltApply = function (list) {    for (var i = 0; i < state.nodes.length && i < list.length; i++) {      if (!list[i]) continue;      state.nodes[i].nodeValue = state.prefixes[i] + list[i] + state.suffixes[i];    }    state.translated = true;    return String(state.nodes.length);  };  window.__hdltRestore = function () {    for (var i = 0; i < state.nodes.length && i < state.originals.length; i++) {      state.nodes[i].nodeValue = state.originals[i];    }    state.translated = false;    return 'restored';  };  return 'ready';})()");
			string collected = await core.ExecuteScriptAsync("window.__hdltCollect()");
			string payload;
			try
			{
				payload = serializer.Deserialize<string>(collected);
			}
			catch
			{
				payload = null;
			}
			string[] texts = (string.IsNullOrEmpty(payload) ? null : serializer.Deserialize<string[]>(payload));
			if (texts == null || texts.Length == 0)
			{
				Reply(id, new Dictionary<string, object> { { "count", 0 } });
				Emit("translate.state", TranslateState(tabId, "empty", 0));
				return;
			}
			string[] translated = await translator.TranslateAsync(texts, "zh-Hans");
			await core.ExecuteScriptAsync("window.__hdltApply(" + serializer.Serialize(translated) + ")");
			Reply(id, new Dictionary<string, object> { { "count", texts.Length } });
			Emit("translate.state", TranslateState(tabId, "done", texts.Length));
			Log.Line("translated " + texts.Length + " nodes on tab " + tabId + " first=" + ((translated.Length > 0) ? Shorten(translated[0], 40) : "-"));
		}
		catch (Exception ex)
		{
			Log.Line("translate failed: " + ex);
			ReplyError(id, ex.Message);
			Emit("translate.state", TranslateState(tabId, "failed", 0));
		}
	}

	private async void RevertActivePage(string id)
	{
		BrowserTab tab = ActiveTab;
		if (tab == null || tab.Core == null)
		{
			Reply(id, new Dictionary<string, object>());
			return;
		}
		try
		{
			await tab.Core.ExecuteScriptAsync("window.__hdltRestore && window.__hdltRestore()");
			Reply(id, new Dictionary<string, object>());
			Emit("translate.state", TranslateState(tab.Id, "reverted", 0));
		}
		catch (Exception ex)
		{
			Log.Line("translate revert failed: " + ex.Message);
			ReplyError(id, ex.Message);
		}
	}

	private static string Shorten(string value, int limit)
	{
		if (string.IsNullOrEmpty(value))
		{
			return "";
		}
		if (value.Length > limit)
		{
			return value.Substring(0, limit) + "…";
		}
		return value;
	}

	private void PickFile(string id)
	{
		using SaveFileDialog saveFileDialog = new SaveFileDialog();
		saveFileDialog.Title = "选择保存位置";
		saveFileDialog.Filter = "所有文件 (*.*)|*.*";
		saveFileDialog.OverwritePrompt = true;
		if (saveFileDialog.ShowDialog(this) == DialogResult.OK)
		{
			Reply(id, new Dictionary<string, object> { { "path", saveFileDialog.FileName } });
		}
		else
		{
			Reply(id, new Dictionary<string, object> { { "path", null } });
		}
	}

	private void OpenFolder(string path)
	{
		if (string.IsNullOrEmpty(path))
		{
			return;
		}
		try
		{
			if (File.Exists(path))
			{
				Process.Start("explorer.exe", "/select,\"" + path + "\"");
			}
			else if (Directory.Exists(path))
			{
				Process.Start("explorer.exe", "\"" + path + "\"");
			}
		}
		catch (Exception ex)
		{
			Log.Line("open folder failed: " + ex.Message);
		}
	}

	private void RunOnUi(MethodInvoker action)
	{
		if (base.IsDisposed || !base.IsHandleCreated)
		{
			return;
		}
		if (base.InvokeRequired)
		{
			try
			{
				BeginInvoke(action);
				return;
			}
			catch (Exception)
			{
				return;
			}
		}
		action();
	}

	private void Reply(string id, object result)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["id"] = id;
		dictionary["ok"] = true;
		dictionary["result"] = result;
		Send(dictionary);
	}

	private void ReplyError(string id, string error)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["id"] = id;
		dictionary["ok"] = false;
		dictionary["error"] = error;
		Send(dictionary);
	}

	private void Emit(string kind, object payload)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["event"] = kind;
		dictionary["payload"] = payload;
		Send(dictionary);
	}

	private void Send(Dictionary<string, object> message)
	{
		CoreWebView2 coreWebView = appView.CoreWebView2;
		if (coreWebView == null)
		{
			return;
		}
		try
		{
			coreWebView.PostWebMessageAsJson(serializer.Serialize(message));
		}
		catch (Exception ex)
		{
			Log.Line("post failed: " + ex.Message);
		}
	}
}
internal static class Program
{
	[STAThread]
	private static int Main(string[] args)
	{
		if (args.Length > 0 && args[0] == "--selftest")
		{
			return SelfTest.Run(args);
		}
		string startupUrl = null;
		string capturePath = null;
		string evalScript = null;
		bool disableGpu = false;
		for (int i = 0; i < args.Length; i++)
		{
			if (args[i] == "--open" && i + 1 < args.Length)
			{
				startupUrl = args[i + 1];
			}
			else if (args[i] == "--capture" && i + 1 < args.Length)
			{
				capturePath = args[i + 1];
			}
			else if (args[i] == "--eval" && i + 1 < args.Length)
			{
				evalScript = args[i + 1];
			}
			else if (args[i] == "--no-gpu")
			{
				disableGpu = true;
			}
		}
		DpiAware.Enable();
		EnableTls();
		Application.EnableVisualStyles();
		Application.SetCompatibleTextRenderingDefault(defaultValue: false);
		Application.Run(new MainForm(startupUrl, disableGpu, capturePath, evalScript));
		return 0;
	}

	private static void EnableTls()
	{
		try
		{
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls13;
			ServicePointManager.DefaultConnectionLimit = 64;
			ServicePointManager.Expect100Continue = false;
		}
		catch
		{
		}
	}
}
internal static class Log
{
	private static readonly object Gate = new object();

	private static readonly string Target = ResolveTarget();

	public static string FilePath => Target;

	private static string ResolveTarget()
	{
		string[] array = new string[2]
		{
			Path.Combine(Path.GetTempPath(), "xunzai.log"),
			Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "xunzai.log")
		};
		string[] array2 = array;
		foreach (string text in array2)
		{
			try
			{
				using (new FileStream(text, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
				{
				}
				return text;
			}
			catch
			{
			}
		}
		return array[array.Length - 1];
	}

	public static void Line(string message)
	{
		try
		{
			lock (Gate)
			{
				File.AppendAllText(Target, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
			}
		}
		catch
		{
		}
	}
}
internal static class DpiAware
{
	[DllImport("shcore.dll")]
	private static extern int SetProcessDpiAwareness(int value);

	public static void Enable()
	{
		try
		{
			SetProcessDpiAwareness(2);
		}
		catch
		{
		}
	}
}
internal static class SelfTest
{
	public static int Run(string[] args)
	{
		string text = null;
		string text2 = null;
		string text3 = null;
		int num = 8;
		for (int i = 1; i < args.Length; i++)
		{
			if (args[i] == "--out" && i + 1 < args.Length)
			{
				text2 = args[++i];
			}
			else if (args[i] == "--threads" && i + 1 < args.Length)
			{
				num = int.Parse(args[++i]);
			}
			else if (args[i] == "--report" && i + 1 < args.Length)
			{
				text3 = args[++i];
			}
			else if (text == null)
			{
				text = args[i];
			}
		}
		if (text3 == null)
		{
			text3 = Path.Combine(Path.GetTempPath(), "xunzai-selftest.json");
		}
		if (text == null || text2 == null)
		{
			Say("usage: XunZai.exe --selftest <url> --out <file> [--threads N] [--report path]", error: true);
			return 64;
		}
		Log.Line("selftest start url=" + text + " out=" + text2 + " threads=" + num);
		DownloadTask downloadTask = new DownloadTask(text, text2, num);
		try
		{
			downloadTask.Prepare();
		}
		catch (Exception ex)
		{
			Say("probe failed: " + ex.Message, error: true);
			Log.Line("selftest probe failed: " + ex);
			Write(text3, Fail(ex.Message, downloadTask));
			return 2;
		}
		Say($"total={downloadTask.Total} range={downloadTask.SupportsRange} threads={downloadTask.Threads} file={downloadTask.FileName}", error: false);
		long num2 = Environment.TickCount;
		downloadTask.Start();
		while (!downloadTask.IsFinished)
		{
			Thread.Sleep(250);
			downloadTask.Snapshot();
			Say($"  {((downloadTask.Total > 0) ? (100.0 * (double)downloadTask.Received / (double)downloadTask.Total) : 0.0),6:0.0}%  {downloadTask.Speed / 1048576.0,7:0.00} MB/s  recv={downloadTask.Received}/{downloadTask.Total}", error: false);
		}
		long num3 = Environment.TickCount - num2;
		Say(string.Concat("state=", downloadTask.State, " error=", (downloadTask.Error == null) ? "-" : downloadTask.Error), error: false);
		if (downloadTask.State != TaskState.Completed)
		{
			Write(text3, Fail((downloadTask.Error == null) ? ("state " + downloadTask.State) : downloadTask.Error, downloadTask));
			return 2;
		}
		FileInfo fileInfo = new FileInfo(downloadTask.SavePath);
		string text4 = Hash(downloadTask.SavePath);
		string text5 = "{\"ok\":true,\"bytes\":" + fileInfo.Length + ",\"total\":" + downloadTask.Total + ",\"threads\":" + downloadTask.Threads + ",\"supportsRange\":" + (downloadTask.SupportsRange ? "true" : "false") + ",\"sha256\":\"" + text4 + "\",\"elapsedMs\":" + num3 + ",\"avgMBps\":" + Math.Round((double)fileInfo.Length / 1048576.0 / Math.Max(0.001, (double)num3 / 1000.0), 2) + "}";
		Say(text5, error: false);
		Write(text3, text5);
		Log.Line("selftest ok bytes=" + fileInfo.Length + " elapsedMs=" + num3);
		return 0;
	}

	private static string Fail(string message, DownloadTask task)
	{
		string text = ((message == null) ? "" : message.Replace("\\", "\\\\").Replace("\"", "\\\""));
		return "{\"ok\":false,\"error\":\"" + text + "\",\"received\":" + task.Received + ",\"total\":" + task.Total + "}";
	}

	private static void Write(string path, string content)
	{
		try
		{
			File.WriteAllText(path, content + Environment.NewLine);
		}
		catch
		{
		}
	}

	private static void Say(string line, bool error)
	{
		try
		{
			if (error)
			{
				Console.Error.WriteLine(line);
			}
			else
			{
				Console.WriteLine(line);
			}
		}
		catch
		{
		}
	}

	private static string Hash(string path)
	{
		using SHA256 sHA = SHA256.Create();
		using FileStream inputStream = File.OpenRead(path);
		byte[] array = sHA.ComputeHash(inputStream);
		StringBuilder stringBuilder = new StringBuilder(array.Length * 2);
		byte[] array2 = array;
		foreach (byte b in array2)
		{
			stringBuilder.Append(b.ToString("x2"));
		}
		return stringBuilder.ToString();
	}
}
internal sealed class SystemInfo
{
	public int PhysicalCores;

	public int LogicalCores;

	public string CpuName = "未知";

	public string GpuName = "未知";

	public string Os = "Windows";

	public string Framework = "";

	public string WebView = "";

	public static SystemInfo Detect()
	{
		SystemInfo systemInfo = new SystemInfo();
		systemInfo.LogicalCores = Environment.ProcessorCount;
		systemInfo.PhysicalCores = systemInfo.LogicalCores;
		systemInfo.Framework = ".NET Framework " + Environment.Version;
		systemInfo.Os = ReadOs();
		ReadCpu(systemInfo);
		ReadGpu(systemInfo);
		return systemInfo;
	}

	private static string ReadOs()
	{
		try
		{
			using RegistryKey registryKey = Registry.LocalMachine.OpenSubKey("SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion");
			if (registryKey != null)
			{
				string text = registryKey.GetValue("DisplayVersion") as string;
				string text2 = registryKey.GetValue("CurrentBuild") as string;
				string text3 = "Windows";
				text3 = ((text2 == null || !int.TryParse(text2, out var result) || result < 22000) ? "Windows 10" : "Windows 11");
				if (!string.IsNullOrEmpty(text))
				{
					text3 = text3 + " " + text;
				}
				if (!string.IsNullOrEmpty(text2))
				{
					text3 = text3 + " (" + text2 + ")";
				}
				return text3;
			}
		}
		catch
		{
		}
		return Environment.OSVersion.VersionString;
	}

	private static void ReadCpu(SystemInfo info)
	{
		try
		{
			using ManagementObjectSearcher managementObjectSearcher = new ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
			using ManagementObjectCollection.ManagementObjectEnumerator managementObjectEnumerator = managementObjectSearcher.Get().GetEnumerator();
			if (managementObjectEnumerator.MoveNext())
			{
				ManagementObject managementObject = (ManagementObject)managementObjectEnumerator.Current;
				string text = managementObject["Name"] as string;
				if (!string.IsNullOrEmpty(text))
				{
					info.CpuName = text.Trim();
				}
				object obj = managementObject["NumberOfCores"];
				if (obj != null)
				{
					info.PhysicalCores = Convert.ToInt32(obj);
				}
				object obj2 = managementObject["NumberOfLogicalProcessors"];
				if (obj2 != null)
				{
					info.LogicalCores = Convert.ToInt32(obj2);
				}
			}
		}
		catch
		{
			try
			{
				object value = Registry.GetValue("HKEY_LOCAL_MACHINE\\HARDWARE\\DESCRIPTION\\System\\CentralProcessor\\0", "ProcessorNameString", null);
				if (value is string && ((string)value).Trim().Length > 0)
				{
					info.CpuName = ((string)value).Trim();
				}
			}
			catch
			{
			}
		}
	}

	private static void ReadGpu(SystemInfo info)
	{
		List<string> list = new List<string>();
		try
		{
			using ManagementObjectSearcher managementObjectSearcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
			foreach (ManagementObject item in managementObjectSearcher.Get())
			{
				string text = item["Name"] as string;
				if (!string.IsNullOrEmpty(text) && text.Trim().Length > 0)
				{
					list.Add(text.Trim());
				}
			}
		}
		catch
		{
		}
		if (list.Count > 0)
		{
			info.GpuName = string.Join(" / ", list.ToArray());
		}
	}

	public Dictionary<string, object> ToPayload()
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["physicalCores"] = PhysicalCores;
		dictionary["logicalCores"] = LogicalCores;
		dictionary["cpu"] = CpuName;
		dictionary["gpu"] = GpuName;
		dictionary["os"] = Os;
		dictionary["framework"] = Framework;
		dictionary["webview"] = WebView;
		dictionary["appVersion"] = MainForm.AppVersion;
		dictionary["appName"] = "迅载";
		return dictionary;
	}
}
internal sealed class Translator
{
	private const string Endpoint = "https://api.mymemory.translated.net/get";

	private const int MaxChunkChars = 450;

	private const int MaxCharsPerRun = 6000;

	private const int Concurrency = 3;

	private const int CacheLimit = 4000;

	private static readonly HttpClient Http = CreateClient();

	private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();

	private readonly Dictionary<string, string> cache = new Dictionary<string, string>();

	private readonly SemaphoreSlim gate = new SemaphoreSlim(3);

	private static HttpClient CreateClient()
	{
		try
		{
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls13;
		}
		catch
		{
		}
		HttpClient httpClient = new HttpClient();
		httpClient.Timeout = TimeSpan.FromSeconds(20.0);
		httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
		return httpClient;
	}

	public async Task<string[]> TranslateAsync(string[] texts, string target)
	{
		string[] result = new string[texts.Length];
		List<int> pending = new List<int>();
		int budget = 6000;
		for (int i = 0; i < texts.Length; i++)
		{
			string text = texts[i];
			if (string.IsNullOrEmpty(text))
			{
				result[i] = text;
				continue;
			}
			if (cache.TryGetValue(text, out var value))
			{
				result[i] = value;
				continue;
			}
			if (text.Length > budget)
			{
				result[i] = text;
				continue;
			}
			budget -= text.Length;
			pending.Add(i);
		}
		Log.Line("translate " + pending.Count + " of " + texts.Length + " strings, budget left " + budget);
		List<Task> tasks = new List<Task>();
		foreach (int item in pending)
		{
			int num = item;
			tasks.Add(TranslateIntoAsync(texts[num], result, num, target));
		}
		await Task.WhenAll(tasks.ToArray());
		return result;
	}

	private async Task TranslateIntoAsync(string text, string[] result, int index, string target)
	{
		await gate.WaitAsync();
		try
		{
			int num = default(int);
			_ = num;
			_ = 1;
			try
			{
				result[index] = await TranslateOneAsync(text, target);
			}
			catch (Exception ex)
			{
				Log.Line("translate string failed: " + ex.Message);
				result[index] = text;
			}
		}
		finally
		{
			gate.Release();
		}
	}

	private async Task<string> TranslateOneAsync(string text, string target)
	{
		if (text.Length <= 450)
		{
			string single = await CallAsync(text, target);
			Remember(text, single);
			return single;
		}
		StringBuilder builder = new StringBuilder();
		foreach (string part in Split(text, 450))
		{
			builder.Append(await CallAsync(part, target));
		}
		string joined = builder.ToString();
		Remember(text, joined);
		return joined;
	}

	private async Task<string> CallAsync(string text, string target)
	{
		string url = string.Concat(str3: Uri.EscapeDataString("Autodetect|" + target), str0: "https://api.mymemory.translated.net/get?q=", str1: Uri.EscapeDataString(text), str2: "&langpair=");
		using HttpResponseMessage response = await Http.GetAsync(url);
		string translated = Extract(await response.Content.ReadAsStringAsync());
		if (translated == null)
		{
			throw new InvalidOperationException("翻译接口返回了不可用的结果");
		}
		translated = WebUtility.HtmlDecode(translated).Trim();
		if (translated.Length == 0)
		{
			return text;
		}
		return translated;
	}

	private string Extract(string payload)
	{
		object obj = serializer.DeserializeObject(payload);
		if (!(obj is Dictionary<string, object> dictionary))
		{
			return null;
		}
		if (dictionary.ContainsKey("quotaFinished") && dictionary["quotaFinished"] is bool && (bool)dictionary["quotaFinished"])
		{
			throw new InvalidOperationException("MyMemory 今日匿名翻译额度已用尽，请明天再试");
		}
		Dictionary<string, object> dictionary2 = (dictionary.ContainsKey("responseData") ? (dictionary["responseData"] as Dictionary<string, object>) : null);
		if (dictionary2 == null || !dictionary2.ContainsKey("translatedText"))
		{
			return null;
		}
		string text = Convert.ToString(dictionary2["translatedText"]);
		if (!string.IsNullOrEmpty(text) && text.IndexOf("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			throw new InvalidOperationException("MyMemory 今日匿名翻译额度已用尽，请明天再试");
		}
		return text;
	}

	private static IEnumerable<string> Split(string text, int limit)
	{
		int length;
		for (int start = 0; start < text.Length; start += length)
		{
			length = Math.Min(limit, text.Length - start);
			if (start + length < text.Length)
			{
				int num = -1;
				for (int num2 = length; num2 > length / 3; num2--)
				{
					char c = text[start + num2 - 1];
					if (c == '.' || c == '!' || c == '?' || c == ';' || c == '。' || c == '！' || c == '？' || c == ' ')
					{
						num = num2;
						break;
					}
				}
				if (num > 0)
				{
					length = num;
				}
			}
			yield return text.Substring(start, length);
		}
	}

	private void Remember(string source, string translated)
	{
		if (cache.Count > 4000)
		{
			cache.Clear();
		}
		cache[source] = translated;
	}
}
