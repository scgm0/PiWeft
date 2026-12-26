using Aprillz.MewUI;
using Microsoft.Extensions.Logging;
using PiWeft.Cli;
using ZLogger;

namespace PiWeft.Desktop;

/// 桌面外壳的入口：注册平台宿主与渲染后端、保证单实例、然后运行主窗口。
/// 用法：<c>PiWeft [--cwd &lt;目录&gt;] [--self-check]</c>。
public static class Program
{
	public static int Main(string[] args)
	{
		// 级别优先取 PI_LOG_LEVEL（临时排障），否则用设置页存下的值。
		using var logging = AppLog.Start("desktop", logToConsole: true,
			minimumLevel: LogLevelOf(DesktopPreference.Load().MinimumLogLevel));
		try
		{
			var exitCode = Run(args);
			AppLog.For<MainWindow>().ZLogInformation($"Desktop stopped: exitCode={exitCode}");
			return exitCode;
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Desktop startup", ex);
			CrashLog.Record(CrashKind.FatalError, ex);
			Console.Error.WriteLine($"PiWeft: {Strings.WindowStartFailed(ex.Message)}");
			return 1;
		}
	}

	/// 把设置页存的级别转成枚举；认不出来就用 null（退回 PI_LOG_LEVEL 或默认值）。
	private static LogLevel? LogLevelOf(string? value) =>
		Enum.TryParse<LogLevel>(value, ignoreCase: true, out var level) && Enum.IsDefined(level) ? level : null;

	private static int Run(string[] args)
	{
		var cwd = Environment.CurrentDirectory;
		var selfCheck = false;
		var explicitCwd = false;
		var themeSmoke = false;
		string? smokeTab = null;
		string? uiSmoke = null;

		for (var i = 0; i < args.Length; i++)
		{
			if (args[i] is "--cwd" or "-C" && i + 1 < args.Length)
			{
				cwd = Path.GetFullPath(args[++i]);
				explicitCwd = true;
			}
			else if (args[i] == "--self-check")
			{
				selfCheck = true;
			}
			else if (args[i] == "--theme-smoke")
			{
				themeSmoke = true;
			}
			else if (args[i] == "--smoke-tab" && i + 1 < args.Length)
			{
				smokeTab = args[++i];
			}
			else if (args[i] == "--ui-smoke" && i + 1 < args.Length)
			{
				uiSmoke = args[++i];
			}
		}

		// 从二进制目录直接启动时恢复最近项目；Finder/开始菜单启动时 cwd 是文件系统根，
		// 同样退回最近项目或用户主目录。终端传入的目录和自检语义保持不变。
		if (!explicitCwd && !selfCheck)
		{
			var launchCwd = cwd;
			cwd = StartupDirectory.Resolve(
				cwd,
				AppContext.BaseDirectory,
				StartupDirectory.LaunchedByShell,
				DesktopPreference.Load().RecentProjects,
				Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

			if (!string.Equals(cwd, launchCwd, StringComparison.Ordinal))
			{
				AppLog.For<MainWindow>().ZLogInformation($"Startup directory: {launchCwd} -> {cwd}");
			}
		}

		// 同一目录的不同写法（结尾带分隔符）落到同一个实例键；否则再启动一次同一文件夹
		// 会得到第二个窗口，两个进程同时编辑同一批会话。
		try
		{
			cwd = SessionGroups.ProjectPath(cwd);
		}
		catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
		{
			AppLog.Warning(AppLog.For<MainWindow>(), "Invalid working directory", ex);
		}

		if (!Directory.Exists(cwd))
		{
			AppLog.For<MainWindow>().ZLogWarning($"Working directory does not exist");
			Console.Error.WriteLine($"PiWeft: {Strings.NoSuchDirectory(cwd)}");
			return 2;
		}

		// 日志脱敏按实际工作目录算：启动目录可能被替换成最近项目，启动那一刻并不准。
		AppLog.ConfigureRedaction(cwd);

		// 启动期迁移（pi 的 migrations.ts）：旧凭据、旧会话落点与 commands/ 目录先搬到当前格式。
		// 项目级迁移只处理已受信项目；启动时还没来得及询问的，会在下次受信启动时迁移。
		try
		{
			var migration = PiWeft.CodingAgent.Migrations.AgentMigrations.Run(cwd);
			foreach (var warning in migration.Warnings)
			{
				AppLog.For<MainWindow>().ZLogWarning($"startup migration: {warning}");
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
		{
			AppLog.Warning(AppLog.For<MainWindow>(), "startup migrations failed", exception);
		}

		// 离线模式与代理在启动时按全局设置装入；代理策略也支持运行中重新应用。
		PiWeft.CodingAgent.PiEnvironment.Configure();
		var proxy = PiWeft.CodingAgent.Settings.CodingAgentSettings.LoadHttpProxySettings();
		var proxyWarning = PiWeft.CodingAgent.PiEnvironment.ApplyHttpProxy(proxy.Proxy, proxy.Bypass, proxy.Direct);
		if (proxyWarning is not null)
		{
			AppLog.For<MainWindow>().ZLogWarning($"network proxy: {proxyWarning}");
			Console.Error.WriteLine($"PiWeft: {proxyWarning}");
		}

		// 启动期配置：主题模式、内嵌字体、框架内置文案。三者都必须在创建控件之前就位，
		// 并且对 --self-check 同样生效，便于自检反映真实启动状态。
		// UI 线程上的未处理异常交给 MewUI 的事件，打印完整堆栈便于定位（默认只有一句概览）。
		Application.DispatcherUnhandledException += args =>
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "UI dispatcher", args.Exception);
			// 拦下来不等于没出事：界面态可能已经错乱，留一条记录给下次启动提示。
			CrashLog.Record(CrashKind.DispatcherException, args.Exception, cwd: cwd);
			Console.Error.WriteLine($"PiWeft: UI 线程异常：{args.Exception}");
			args.Handled = true;
		};

		// 诊断要在建窗口之前就开：启动各段（字体、平台宿主、窗口构造、首帧）都值得量。
		// 偏好文件读起来很便宜，读不到就按默认关闭。
		Diagnostics.SetEnabled(DesktopPreference.Load().Diagnostics);
		var startupWatch = System.Diagnostics.Stopwatch.StartNew();

		ApplyTheme();
		AppFonts.Register();
		MewUiLocalization.ApplyChinese();
		Diagnostics.Record("startup.theme-and-fonts", startupWatch);

		// 无窗口自检：检查模型、会话与设置是否装配正确，供 CI 与故障排查使用。
		if (selfCheck)
		{
			return SelfCheck(cwd);
		}

		// 每个工作目录一个实例，避免两个窗口同时编辑同一批会话。
		// Windows/macOS 的路径大小写不敏感：同一个目录换了写法也要落到同一个实例键。
		var identity = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? cwd.ToUpperInvariant() : cwd;
		var instanceKey = Convert.ToHexString(
			System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..12];

		using var instance = SingleInstance.Acquire(instanceKey);
		if (!instance.IsFirstInstance)
		{
			SingleInstance.SignalRunningInstance(instanceKey);
			AppLog.For<MainWindow>().ZLogInformation($"Existing desktop instance activated");
			Console.Error.WriteLine($"PiWeft: {Strings.AnotherInstance}");
			return 0;
		}

		// 强杀、崩溃、调试器 Stop 都走不到 Dispose，socket 文件会留在 agent 目录。
		// 清扫放在拿到实例之后：自己的 socket 已在监听，不会被当成残留删掉。
		var staleSockets = SingleInstance.CleanupStaleSockets();
		if (staleSockets > 0)
		{
			AppLog.For<MainWindow>().ZLogInformation($"Removed {staleSockets} stale desktop sockets");
		}

#if MEWUI_X11
		RenderAdapterPreference.Apply();
#endif
		RegisterPlatform();
		ReadingPreferences.Initialize(DesktopPreference.Load());
		using var primarySelection = LinuxPrimarySelection.Create();
		PrimarySelectionText.Service = primarySelection;
		// 图片剪贴板是平台原生实现；没有实现的平台保持 null，界面会退回纯文本粘贴。
		using var clipboardImages = ClipboardImages.Create();
		ClipboardImages.Service = clipboardImages;

		var buildWatch = System.Diagnostics.Stopwatch.StartNew();
		var window = new MainWindow(cwd) { ThemeSmoke = themeSmoke, SmokeTab = smokeTab, UiSmoke = uiSmoke };
		Diagnostics.Record("startup.window-build", buildWatch);
		instance.Listen(() => Application.Current.Dispatcher?.BeginInvoke(window.Reveal));

		try
		{
			// startup 回调在 UI 线程、dispatcher 就绪之后、窗口显示之前触发：
			// 在这里挂一个 Render 优先级的工作项，它一定排在首帧绘制之后，用来量首屏时延。
			Action startup = () =>
			{
				DesktopMotion.Initialize();
				if (Application.Current?.Dispatcher is not { } dispatcher)
				{
					return;
				}

				var firstPaint = Diagnostics.Enabled ? System.Diagnostics.Stopwatch.StartNew() : null;
				dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
				{
					if (firstPaint is not null)
					{
						Diagnostics.Record("startup.first-paint", firstPaint);
						Console.WriteLine($"PiWeft: first-paint {firstPaint.Elapsed.TotalMilliseconds:0} ms");
					}

					ReportPreviousCrash(window);
				});
			};

			// 应用标识必须在首个窗口之前交给平台：Windows 设为 AppUserModelID，Linux 用作 WM_CLASS。
			Application.Create()
				.WithApplicationId(AppInfo.ApplicationId)
				.OnStartup(startup)
				.Run(window);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Desktop runtime", ex);
			CrashLog.Record(CrashKind.FatalError, ex, cwd: cwd);
			Console.Error.WriteLine($"PiWeft: {Strings.WindowStartFailed(ex.ToString())}");
			return 1;
		}
		finally
		{
			// 界面循环结束但 OAuth 刷新可能已轮换 token 还没写回 auth.json；等它落盘再退。
			PiWeft.Ai.Auth.CredentialWrites.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
			PrimarySelectionText.Service = null;
			ClipboardImages.Service = null;
		}

		return 0;
	}

	/// 上次运行崩了就提示一次：日志放在 agent 目录里，用户不主动找是看不到的。
	private static void ReportPreviousCrash(MainWindow window)
	{
		if (CrashLog.TakeUnnotified() is not { } crash)
		{
			return;
		}

		Toasts.Error(window, Strings.CrashNotice(crash.Timestamp.ToLocalTime()));
	}

	/// 不打开窗口地校验运行环境：模型解析、provider 网关、发现的工具与会话目录。
	/// 外壳能够启动时返回 0，否则返回 1。
	private static int SelfCheck(string cwd)
	{
		Console.WriteLine(Strings.SelfCheckTitle);
		Console.WriteLine($"  {Strings.SelfCheckCwd}: {cwd}");
		Console.WriteLine($"  {Strings.SelfCheckAgentDir}: {PiWeft.CodingAgent.Session.SessionPaths.GetAgentDir()}");

		var (environment, error) = PiWeft.Cli.CliEnvironment.CreateForDesktop(
			PiWeft.Cli.CliArguments.Parse(["--mode", "text"]).Arguments!,
			cwd);

		if (environment is null)
		{
			Console.Error.WriteLine($"  {Strings.SelfCheckFailed(error ?? string.Empty)}");
			return 1;
		}

		Console.WriteLine($"  {Strings.SelfCheckModel}: {environment.Model.Provider}/{environment.Model.Id} ({environment.Model.Api})");
		Console.WriteLine($"  {Strings.SelfCheckTools}: {string.Join(", ", environment.Tools.Select(static tool => tool.Name))}");
		Console.WriteLine($"  {Strings.SelfCheckUiFont}: {AppFonts.UiDisplayName}");
		Console.WriteLine($"  {Strings.SelfCheckMonoFont}: {AppFonts.Mono}");

		// 框架文案是否已切到中文（例如右键菜单），一眼可查。
		Console.WriteLine($"  {Strings.SelfCheckLocalization}: {MewUIStrings.CommandCopy.Value} / {MewUIStrings.CommonCancel.Value}");

		var models = environment.ListModels();
		Console.WriteLine($"  {Strings.SelfCheckModels}: {models.Count}");

		var sessions = new SessionCatalog().List(cwd);
		Console.WriteLine($"  {Strings.SelfCheckSessions}: {sessions.Count}");
		foreach (var session in sessions.Take(5))
		{
			Console.WriteLine($"    {session.Id}  {session.Display}");
		}

		Console.WriteLine($"  {Strings.SelfCheckOk}");
		return 0;
	}

	private static void ApplyTheme()
	{
		var preference = DesktopPreference.Load();
		// 主题名可能是内建名，也可能是 <agentDir>/themes 下的自定义 pi 主题。
		var resolution = DesktopTheme.Resolve(preference.Theme, Directory.GetCurrentDirectory(), null);
		AppTheme.UseCustomPalette(resolution.Light, resolution.Dark);

		ThemeManager.Default = resolution.Variant;
		// A raw startup color stays fixed across variants. Gray resolves per theme, including System.
		ThemeManager.DefaultAccentColor = null;
		ThemeManager.DefaultAccent = Accent.Gray;
		ThemeManager.DefaultLightSeed = AppTheme.Seed(resolution.Light ?? AppPalette.Light);
		ThemeManager.DefaultDarkSeed = AppTheme.Seed(resolution.Dark ?? AppPalette.Dark);
	}

	/// 注册平台宿主与渲染后端。这里按**构建时**的目标平台选择（csproj 用 <c>TargetPlatform</c> 与
	/// 条件包引用决定），不在运行时探测：MewUI 的注册 API 按包提供，编译进哪个包就用哪个。
	private static void RegisterPlatform()
	{
#if MEWUI_WIN32
		Win32Platform.Register();
		Direct2DBackend.Register();
#elif MEWUI_MACOS
		MacOSPlatform.Register();
		MewVGMacOSBackend.Register();
#elif MEWUI_X11
		X11Platform.Register();
		MewVGX11Backend.Register();
#else
#error 没有选择平台：请在 csproj 里设置 TargetPlatform（linux/windows/macos）或传入 -r <rid>。
#endif
	}
}
