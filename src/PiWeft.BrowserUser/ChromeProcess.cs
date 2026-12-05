using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace PiWeft.BrowserUser;

/// <summary>
/// 一个受管的 Chrome 子进程。用 <c>--remote-debugging-port=0</c> 让浏览器自己挑端口，
/// 端口与 browser 路径写在 profile 目录的 <c>DevToolsActivePort</c> 里，读到再连。
/// </summary>
internal sealed class ChromeProcess : IAsyncDisposable
{
	private static readonly HttpClient VersionClient = new(new SocketsHttpHandler { UseProxy = false })
	{
		Timeout = TimeSpan.FromSeconds(10),
	};

	private readonly Process _process;
	// stderr 的排空任务。释放进程之前必须等它结束，否则它还在读一个已经 Dispose 的流。
	private readonly Task _stderrDrain;

	private ChromeProcess(
		Process process,
		Uri browserWebSocketUri,
		string executablePath,
		string userDataDir,
		Task stderrDrain)
	{
		_process = process;
		_stderrDrain = stderrDrain;
		BrowserWebSocketUri = browserWebSocketUri;
		ExecutablePath = executablePath;
		UserDataDir = userDataDir;
	}

	public Uri BrowserWebSocketUri { get; }

	public string ExecutablePath { get; }

	public string UserDataDir { get; }

	[SuppressMessage(
		"Reliability",
		"CA2025:Ensure tasks using IDisposable instances complete before disposal",
		Justification = "stderr 排空任务在 DisposeAsync 里 await、在 Kill 里等 200ms，分析器不跟踪这条路径。")]
	public static async Task<ChromeProcess> StartAsync(BrowserOptions options, CancellationToken cancellationToken)
	{
		var executable = options.ExecutablePath ?? ChromeLocator.Find();
		if (executable is null)
		{
			throw new BrowserException(
				"找不到 Chrome/Chromium/Edge。装一个，或把 PI_BROWSER_CHROME 指向可执行文件。");
		}

		// Chrome 136 起默认 profile 拒绝开调试端口，必须给独立目录；这个目录同时是登录态的载体。
		var userDataDir = options.UserDataDir ?? Path.Combine(Path.GetTempPath(), "piweft-browser-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(userDataDir);
		// 上一次留下的端口文件会让这一次读到已经死掉的端口（close 后再打开就是这条路）。
		try
		{
			File.Delete(Path.Combine(userDataDir, "DevToolsActivePort"));
		}
		catch (IOException)
		{
			// 删不掉就等新文件覆盖；读的时候还有超时兜底。
		}

		var startInfo = new ProcessStartInfo
		{
			FileName = executable,
			UseShellExecute = false,
			RedirectStandardError = true,
			CreateNoWindow = true,
		};

		foreach (var argument in Arguments(options, userDataDir))
		{
			startInfo.ArgumentList.Add(argument);
		}

		Process process;
		try
		{
			process = Process.Start(startInfo) ?? throw new BrowserException($"启动浏览器失败：{executable}");
		}
		catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
		{
			throw new BrowserException($"启动浏览器失败：{executable}（{exception.Message}）", exception);
		}

		// stderr 必须持续排空：管道满了 Chrome 会阻塞在写日志上。
		var stderr = new StringBuilder();
		var drain = DrainAsync(process, stderr);
		try
		{
			var endpoint = await ResolveEndpointAsync(process, userDataDir, options.LaunchTimeoutMs, stderr, cancellationToken).ConfigureAwait(false);
			return new ChromeProcess(process, endpoint, executable, userDataDir, drain);
		}
		catch
		{
			TryKill(process);
			process.Dispose();
			throw;
		}

		static string[] Arguments(BrowserOptions options, string userDataDir)
		{
			var arguments = new List<string>
			{
				"--remote-debugging-port=0",
				"--user-data-dir=" + userDataDir,
				"--no-first-run",
				"--no-default-browser-check",
				"--disable-features=Translate,MediaRouter",
				"--window-size=" + options.ViewportWidth.ToString(CultureInfo.InvariantCulture) + "," + options.ViewportHeight.ToString(CultureInfo.InvariantCulture),
			};

			if (options.Headless)
			{
				arguments.Add("--headless=new");
				arguments.Add("--disable-gpu");
			}

			arguments.Add("about:blank");
			return [.. arguments];
		}
	}

	private static void TryKill(Process process)
	{
		try
		{
			if (!process.HasExited)
			{
				process.Kill(entireProcessTree: true);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
		{
			// 已经退出：无需再杀。
		}
	}

	private static async Task DrainAsync(Process process, StringBuilder sink)
	{
		try
		{
			while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
			{
				lock (sink)
				{
					// 只留最后一小段：Chrome 的 stderr 常带无关噪音，报错时要的是最后那几行。
					if (sink.Length > 8_192)
					{
						sink.Remove(0, sink.Length - 4_096);
					}

					sink.AppendLine(line);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
		{
		}
	}

	private static async Task<Uri> ResolveEndpointAsync(
		Process process,
		string userDataDir,
		int timeoutMs,
		StringBuilder stderr,
		CancellationToken cancellationToken)
	{
		var portFile = Path.Combine(userDataDir, "DevToolsActivePort");
		var deadline = Environment.TickCount64 + timeoutMs;
		while (Environment.TickCount64 < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (process.HasExited)
			{
				throw new BrowserException($"浏览器启动后立即退出（退出码 {process.ExitCode}）。{Tail(stderr)}");
			}

			if (File.Exists(portFile))
			{
				string[] lines;
				try
				{
					lines = await File.ReadAllLinesAsync(portFile, cancellationToken).ConfigureAwait(false);
				}
				catch (IOException)
				{
					lines = [];
				}

				if (lines.Length >= 2 && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0)
				{
					var discovered = await ReadWebSocketUrlAsync(port, cancellationToken).ConfigureAwait(false);
					return discovered ?? new Uri("ws://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + lines[1].Trim());
				}
			}

			await Task.Delay(100, cancellationToken).ConfigureAwait(false);
		}

		throw new BrowserException($"等浏览器开放调试端口超时（{timeoutMs} ms）。{Tail(stderr)}");

		static string Tail(StringBuilder buffer)
		{
			lock (buffer)
			{
				return buffer.Length == 0 ? string.Empty : "\n" + buffer.ToString().TrimEnd();
			}
		}
	}

	/// <summary><c>/json/version</c> 给的地址最完整（带 GUID）；读不到就用文件第二行的路径拼。</summary>
	private static async Task<Uri?> ReadWebSocketUrlAsync(int port, CancellationToken cancellationToken)
	{
		try
		{
			var body = await VersionClient
				.GetStringAsync(
					new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/json/version"),
					cancellationToken)
				.ConfigureAwait(false);
			if (JsonNode.Parse(body) is JsonObject version &&
				version["webSocketDebuggerUrl"] is JsonValue value &&
				value.TryGetValue<string>(out var url) &&
				Uri.TryCreate(url, UriKind.Absolute, out var uri))
			{
				return uri;
			}
		}
		catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or UriFormatException)
		{
			// 还没起来或返回了半截：调用方退回文件里的路径。
		}

		return null;
	}

	public async ValueTask DisposeAsync()
	{
		TryKill(_process);
		try
		{
			if (!_process.HasExited)
			{
				using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
				await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or OperationCanceledException)
		{
			// 已经退出或被系统收走：没有补救动作。
		}
		finally
		{
			try
			{
				await _stderrDrain.ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
			{
				// 排空任务读不到 stderr 不影响进程释放。
			}

			_process.Dispose();
		}
	}

	/// <summary>同步收尾：应用退出时不等异步收尾，直接杀进程树再释放句柄。</summary>
	public void Kill()
	{
		TryKill(_process);
		// 排空任务读的是这个进程的 stderr。进程被杀后流会立刻结束，等一小会儿再释放句柄。
		try
		{
			_stderrDrain.Wait(TimeSpan.FromMilliseconds(200));
		}
		catch (AggregateException)
		{
			// 任务本身的异常只影响 stderr 文本。
		}

		_process.Dispose();
	}
}
