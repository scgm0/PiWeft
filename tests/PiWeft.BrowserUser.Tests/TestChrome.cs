namespace PiWeft.BrowserUser.Tests;

/// 集成测试找浏览器：PI_BROWSER_CHROME 优先，其次系统安装，最后是本机 Playwright/Puppeteer 下载的 Chromium。
internal static class TestChrome
{
	public static string? Find()
	{
		if (Environment.GetEnvironmentVariable("PI_BROWSER_CHROME") is { Length: > 0 } configured && File.Exists(configured))
		{
			return configured;
		}

		if (ChromeLocator.Find() is { } system)
		{
			return system;
		}

		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		foreach (var candidate in new[]
		{
			Path.Combine(home, ".cache", "ms-playwright"),
			Path.Combine(home, ".cache", "puppeteer"),
		})
		{
			if (!Directory.Exists(candidate))
			{
				continue;
			}

			foreach (var found in Directory.EnumerateFiles(candidate, "chrome", SearchOption.AllDirectories))
			{
				if (Path.GetFileName(found) == "chrome" && File.Exists(found))
				{
					return found;
				}
			}
		}

		return null;
	}
}
