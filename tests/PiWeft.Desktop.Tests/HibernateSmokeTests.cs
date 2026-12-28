using System.Diagnostics;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using Xunit;
using Xunit.Abstractions;

namespace PiWeft.Desktop.Tests;

/// 真窗口演练：两个会话标签，休眠非当前标签后再切回，核对草稿、面板与页签位置都恢复。
[Collection("native-desktop")]
public sealed class HibernateSmokeTests(ITestOutputHelper output)
{
	[Fact]
	public async Task DormantTabRestoresDraftAndPanelInPlace()
	{
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
		{
			return;
		}

		var root = Path.Combine(Path.GetTempPath(), "piweft-hibernate-" + Guid.NewGuid().ToString("N"));
		var agent = Path.Combine(root, "agent");
		Directory.CreateDirectory(agent);
		File.WriteAllText(Path.Combine(agent, "desktop.json"), """{"theme":"dark","sidebarProjects":true}""");
		File.WriteAllText(Path.Combine(agent, "settings.json"), "{\"defaultProvider\":\"fixture\",\"defaultModel\":\"fixture-model\"}");
		File.WriteAllText(Path.Combine(agent, "models.json"), new JsonObject
		{
			["providers"] = new JsonObject
			{
				["fixture"] = new JsonObject
				{
					["baseUrl"] = "http://127.0.0.1:9", ["api"] = "openai-completions", ["apiKey"] = "fixture-token",
					["models"] = new JsonArray(new JsonObject
					{
						["id"] = "fixture-model", ["name"] = "Fixture",
						["contextWindow"] = 128000, ["maxTokens"] = 4096,
					}),
				},
			},
		}.ToJsonString());

		var sessions = Path.Combine(agent, "sessions", SessionPaths.EncodeCwd(root));
		var first = SessionManager.Create(root, sessions);
		first.AppendMessage(new UserMessage { Content = MessageContent.FromText("第一个会话") });
		first.AppendMessage(new AssistantMessage { Content = [new TextContent { Text = "第一个会话的回答" }] });
		var second = SessionManager.Create(root, sessions);
		second.AppendMessage(new UserMessage { Content = MessageContent.FromText("第二个会话") });
		second.AppendMessage(new AssistantMessage { Content = [new TextContent { Text = "第二个会话的回答" }] });
		File.SetLastWriteTimeUtc(first.SessionFile!, DateTime.UtcNow.AddMinutes(5));
		File.SetLastWriteTimeUtc(second.SessionFile!, DateTime.UtcNow);

		var shell = Path.Combine(AppContext.BaseDirectory, "PiWeft.dll");
		Assert.True(File.Exists(shell), $"the shell is not built next to the tests: {shell}");
		var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
		info.ArgumentList.Add(shell);
		info.ArgumentList.Add("--ui-smoke");
		info.ArgumentList.Add("hibernate");
		info.ArgumentList.Add("--cwd");
		info.ArgumentList.Add(root);
		info.Environment["PI_CODING_AGENT_DIR"] = agent;
		info.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "0";

		using var process = Process.Start(info)!;
		var stdoutTask = process.StandardOutput.ReadToEndAsync();
		var stderrTask = process.StandardError.ReadToEndAsync();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
		try
		{
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException)
		{
			process.Kill(entireProcessTree: true);
			await process.WaitForExitAsync();
			throw;
		}

		var stdout = await stdoutTask;
		var stderr = await stderrTask;
		output.WriteLine(stdout);
		output.WriteLine(stderr);

		Assert.Contains("PiWeft: hibernate dormant=1 live=1 evicted=1", stdout);
		Assert.Contains("PiWeft: hibernate restored live=2 dormant=0 evicted=1 draft=True panel=True", stdout);
		Assert.Contains("PiWeft: ui smoke ok", stdout);
		Assert.Equal(0, process.ExitCode);
		TempDirectory.Delete(root);
	}
}
