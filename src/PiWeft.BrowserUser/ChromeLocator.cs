namespace PiWeft.BrowserUser;

/// <summary>找一个能开调试端口的 Chromium 内核浏览器。装多个时按「用户自己的浏览器」优先。</summary>
public static class ChromeLocator
{
	private static readonly string[] LinuxNames =
	[
		"google-chrome",
		"google-chrome-stable",
		"chromium",
		"chromium-browser",
		"brave-browser",
		"microsoft-edge",
		"microsoft-edge-stable",
	];

	private static readonly string[] MacCandidates =
	[
		"/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
		"/Applications/Chromium.app/Contents/MacOS/Chromium",
		"/Applications/Brave Browser.app/Contents/MacOS/Brave Browser",
		"/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
	];

	public static string? Find()
	{
		if (OperatingSystem.IsWindows())
		{
			return FirstExisting(WindowsCandidates());
		}

		if (OperatingSystem.IsMacOS())
		{
			return FirstExisting(MacCandidates.Concat(FromPath(PathNames())));
		}

		return FirstExisting(LinuxCandidates());
	}

	private static IEnumerable<string> LinuxCandidates() =>
		FromPath(LinuxNames).Concat([
			"/opt/google/chrome/chrome",
			"/opt/google/chrome/google-chrome",
			"/usr/lib/chromium/chromium",
		]);

	private static IEnumerable<string> WindowsCandidates()
	{
		var roots = new[]
		{
			Environment.GetEnvironmentVariable("ProgramFiles"),
			Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
			Environment.GetEnvironmentVariable("LocalAppData"),
		};

		foreach (var root in roots.Where(static root => !string.IsNullOrEmpty(root)))
		{
			yield return Path.Combine(root!, "Google", "Chrome", "Application", "chrome.exe");
			yield return Path.Combine(root!, "Microsoft", "Edge", "Application", "msedge.exe");
			yield return Path.Combine(root!, "Chromium", "Application", "chrome.exe");
		}
	}

	private static string[] PathNames() => OperatingSystem.IsMacOS() ? MacCandidates : LinuxNames;

	private static IEnumerable<string> FromPath(IEnumerable<string> names)
	{
		var path = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrEmpty(path))
		{
			yield break;
		}

		foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			foreach (var name in names)
			{
				yield return Path.Combine(directory, name);
			}
		}
	}

	private static string? FirstExisting(IEnumerable<string> candidates)
	{
		foreach (var candidate in candidates)
		{
			try
			{
				if (File.Exists(candidate))
				{
					return candidate;
				}
			}
			catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
			{
				// PATH 里可能有非法项：跳过继续找。
			}
		}

		return null;
	}
}
