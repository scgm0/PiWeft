using System.Reflection;
using PiWeft.Cli;
using ZLogger;
using Aprillz.MewUI;

namespace PiWeft.Desktop;

/// 内嵌字体：界面用到的字体打进程序集，渲染不依赖机器上装了什么。
/// <list type="bullet">
/// <item>正文用 HarmonyOS Sans SC 官方静态字重（Regular / Bold）。可变字体插值后的笔画不均匀，已改回；
/// 界面只用两档，Medium 不嵌。</item>
/// <item>代码与终端用 Maple Mono NF CN（静态 Regular）。CN 版带 CJK，代码里的中文注释能对齐；
/// NF 版的 Nerd Font 图标供 powerline 提示符使用。</item>
/// </list>
/// Regular 最后注册（MewUI 注册表按字族只保留最后一个文件），并注册字族别名
/// <c>HarmonyOS_Sans_SC_Regular</c> 作全局默认，系统装了同名字族也落到内嵌文件。
/// 许可原文在 <c>Resources/fonts</c>；注册失败退回 <c>sans-serif</c>/<c>monospace</c>。
public static class AppFonts
{
	private const string ResourcePrefix = "PiWeft.Desktop.Resources.fonts.";

	public const string UiFamily = "HarmonyOS Sans SC";

	/// 默认正文字体族：Regular 文件的显式别名。默认样式、窗口与框架自绘对话框都用它，
	/// 避免系统同名可变字体抢占，也避免字重回退到 Bold。
	public const string DefaultUiFamily = "HarmonyOS_Sans_SC_Regular";

	public const string MonoFamily = "Maple Mono NF CN";

	internal const double ScrollWheelStepDip = 100;

	private static readonly List<FontResource> KeptFonts = [];
	private static readonly List<CachedFont> CachedFonts = [];
	private static readonly HashSet<string> RestoreFailureLogged = new(StringComparer.Ordinal);
	private static readonly object FontCacheGate = new();
	private static bool _registered;
	private static bool _uiLoaded;
	private static bool _regularLoaded;
	private static bool _monoLoaded;
	private static bool _fontCacheWatchStarted;
	private static FileSystemWatcher? _fontCacheWatcher;
	private static Timer? _fontCacheTimer;

	public static string Mono => _monoLoaded ? MonoFamily : "monospace";

	public static string Ui => _uiLoaded ? UiFamily : ThemeMetrics.SystemFontFamily;

	public static string DefaultUi => _regularLoaded ? DefaultUiFamily : ThemeMetrics.SystemFontFamily;

	public static string UiDisplayName => _regularLoaded ? $"{UiFamily} Regular" : Ui;

	public static bool HasUiFont => _uiLoaded;

	public static bool HasMonoFont => _monoLoaded;

	public static void Register()
	{
		if (_registered)
		{
			return;
		}

		_registered = true;

		// MewUI 源码 的字族注册表只保存最后一个文件，Regular 必须最后注册。
		// 否则 Linux 的 Normal 也会拿到 Bold；粗体由后端按请求字重处理。
		// 同时把 Regular 注册到显式别名，供 ThemeMetrics 的默认字体使用。
		RemoveEmptyFontCacheFiles();
		var boldLoaded = RegisterFont("HarmonyOS_Sans_SC_Bold.ttf");
		_regularLoaded = RegisterFont("HarmonyOS_Sans_SC_Regular.ttf", DefaultUiFamily);
		_uiLoaded = boldLoaded || _regularLoaded;

		_monoLoaded = RegisterFont("MapleMono-NF-CN-Regular.ttf");
		if (CachedFonts.Count > 0)
		{
			StartFontCacheProtection();
		}

		// 正文是全局默认字体：由 ThemeMetrics 下发到每个控件，MewUI 自己画的对话框也跟着变。
		// 用 Regular 的显式别名，确保默认字重拿到官方 Regular 文件。
		// 滚轮步长同时对齐浏览器（Chromium/Electron 一格约 100 DIP）：MewUI 默认 50 DIP 偏小，
		// 同样的手势要走两倍格数，手感会显得「拖」。
		var metrics = ThemeMetrics.Default with { ScrollWheelStep = ScrollWheelStepDip };
		if (_regularLoaded)
		{
			metrics = metrics with
			{
				FontFamily = DefaultUiFamily,
				FontSize = AppTheme.FontSizeControl,
				FontWeight = FontWeight.Normal,
			};
		}
		ThemeManager.DefaultMetrics = metrics;
	}

	private static bool RegisterFont(string fileName, string? nameHint = null)
	{
		var resourceName = ResourcePrefix + fileName;
		try
		{
			using var stream = OpenEmbeddedFont(resourceName);
			if (stream is null)
			{
				AppLog.For<MainWindow>().ZLogWarning($"Embedded font missing: file={fileName}");
				return false;
			}

			var expectedLength = stream.CanSeek ? stream.Length : 0;
			// 留住句柄：MewUI 的缓存寿命与 FontResource 引用计数绑定；路径留给运行期自愈。
			var resource = FontResources.Register(stream, Path.GetExtension(fileName), nameHint);
			KeptFonts.Add(resource);
			if (expectedLength == 0)
			{
				expectedLength = new FileInfo(resource.FilePath).Length;
			}

			var fullPath = Path.GetFullPath(resource.FilePath);
			CachedFonts.Add(new CachedFont(resource.FilePath, fullPath, resourceName, expectedLength));
			return true;
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Register embedded font", ex);
			return false;
		}
	}

	/// MewUI 按文件名复用已有缓存，零字节文件会让之后的 FreeType 永远打不开；注册前清掉。
	private static void RemoveEmptyFontCacheFiles()
	{
		try
		{
			var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			var directory = Path.Combine(root, "Aprillz", "MewUI", "FontCache");
			if (!Directory.Exists(directory))
			{
				return;
			}

			foreach (var file in Directory.EnumerateFiles(directory))
			{
				var extension = Path.GetExtension(file);
				if (!extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
					!extension.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
					!extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				try
				{
					if (new FileInfo(file).Length == 0)
					{
						File.Delete(file);
					}
				}
				catch
				{
					// 删不掉就交给 Register/自愈流程继续处理。
				}
			}
		}
		catch
		{
			// 扫描失败不阻塞字体注册。
		}
	}

	private static Stream? OpenEmbeddedFont(string resourceName)
		=> Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);

	/// 缓存文件缺失、为空或长度不对时从内嵌字体原子重建；已完好返回 false。
	internal static bool EnsureCacheFileMatches(string path, long expectedLength, Func<Stream?> openExpected)
	{
		var info = new FileInfo(path);
		if (info.Exists && info.Length == expectedLength)
		{
			return false;
		}

		using var source = openExpected()
			?? throw new InvalidOperationException($"Embedded font missing: file={Path.GetFileName(path)}");
		var directory = Path.GetDirectoryName(path);
		if (string.IsNullOrEmpty(directory))
		{
			throw new InvalidOperationException($"Font cache path has no directory: path={path}");
		}

		Directory.CreateDirectory(directory);
		var tempPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
		try
		{
			using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				source.CopyTo(output);
			}

			File.Move(tempPath, path, overwrite: true);
		}
		finally
		{
			if (File.Exists(tempPath))
			{
				try
				{
					File.Delete(tempPath);
				}
				catch
				{
					// 清理失败留着也无妨。
				}
			}
		}

		return true;
	}

	private static void StartFontCacheProtection()
	{
		if (_fontCacheWatchStarted)
		{
			return;
		}

		_fontCacheWatchStarted = true;
		StartFontCacheWatcher();
		// inotify 不可用或目录整体被删时靠定时检查兜底；正常由 Watcher 立刻补回。
		_fontCacheTimer = new Timer(_ => RestoreMissingFonts(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
	}

	private static void StartFontCacheWatcher()
	{
		lock (FontCacheGate)
		{
			try
			{
				_fontCacheWatcher?.Dispose();
			}
			catch
			{
				// 旧监听已失效，继续建新的。
			}

			_fontCacheWatcher = null;
			try
			{
				var directory = Path.GetDirectoryName(CachedFonts[0].FullPath);
				if (string.IsNullOrEmpty(directory))
				{
					return;
				}

				Directory.CreateDirectory(directory);
				var watcher = new FileSystemWatcher(directory)
				{
					IncludeSubdirectories = false,
					NotifyFilter = NotifyFilters.FileName,
				};
				watcher.Deleted += (_, e) => RestoreCachedFontByPath(e.FullPath);
				watcher.Renamed += (_, e) => RestoreCachedFontByPath(e.OldFullPath);
				watcher.Error += (_, _) => ThreadPool.QueueUserWorkItem(_ =>
				{
					// inotify 溢出或目录被删后旧监听不会再报事件：重建监听再全量补一次。
					// 不在事件回调线程里 Dispose 自己。
					StartFontCacheWatcher();
					RestoreMissingFonts();
				});
				watcher.EnableRaisingEvents = true;
				_fontCacheWatcher = watcher;
			}
			catch (Exception error)
			{
				AppLog.Failure(AppLog.For<MainWindow>(), "Watch embedded font cache", error);
			}
		}
	}

	private static void RestoreCachedFontByPath(string path)
	{
		var fullPath = Path.GetFullPath(path);
		var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;
		foreach (var font in CachedFonts)
		{
			if (string.Equals(font.FullPath, fullPath, comparison))
			{
				RestoreCachedFont(font);
				return;
			}
		}
	}

	private static void RestoreMissingFonts()
	{
		foreach (var font in CachedFonts)
		{
			RestoreCachedFont(font);
		}
	}

	private static void RestoreCachedFont(CachedFont font)
	{
		lock (FontCacheGate)
		{
			try
			{
				var restored = EnsureCacheFileMatches(font.Path, font.Length, () => OpenEmbeddedFont(font.ResourceName));
				if (restored)
				{
					RestoreFailureLogged.Remove(font.Path);
					AppLog.For<MainWindow>().ZLogWarning($"Embedded font cache restored: file={font.Path}");
				}
			}
			catch (Exception error)
			{
				if (RestoreFailureLogged.Add(font.Path))
				{
					AppLog.Failure(AppLog.For<MainWindow>(), "Restore embedded font cache", error);
				}
			}
		}
	}

	private sealed record CachedFont(string Path, string FullPath, string ResourceName, long Length);
}
