using System.Diagnostics;
using Xunit;

namespace PiWeft.Desktop.Tests;

/// 会话级副本宿主：同名第二次进入复用已有副本，不重复建分支。
[Collection("worktree-registry")]
public sealed class SessionWorktreeHostTests : IDisposable
{
	private readonly string _root = Path.Combine(
		Path.GetTempPath(),
		"piweft-session-worktree-" + Guid.NewGuid().ToString("N")[..8]);

	private readonly string? _previousAgentDir;

	public SessionWorktreeHostTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
		WorktreeRegistry.UseFileForTests(Path.Combine(_root, "index.json"));
	}

	public void Dispose()
	{
		WorktreeRegistry.UseFileForTests(null);
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		try
		{
			if (Directory.Exists(_root))
			{
				Directory.Delete(_root, recursive: true);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// 临时目录删不掉不影响测试结论。
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public async Task EnteringTheSameNameReusesTheExistingWorktree()
	{
		Git("init", "--initial-branch=main");
		File.WriteAllText(Path.Combine(_root, "a.txt"), "one\n");
		Git("add", "a.txt");
		Git("-c", "user.name=piweft", "-c", "user.email=piweft@example.com", "commit", "-m", "init");

		var host = new SessionWorktreeHost();
		var first = await host.EnterAsync(_root, null, "alpha", "HEAD", CancellationToken.None);

		Assert.True(first.Ok, first.Text);
		Assert.NotNull(first.Location);
		Assert.True(first.Location.Created);
		Assert.Equal("piweft/alpha", first.Location.Branch);
		Assert.True(Directory.Exists(first.Location.Path));

		File.WriteAllText(Path.Combine(first.Location.Path, "b.txt"), "two\n");

		var second = await host.EnterAsync(_root, null, "alpha", "HEAD", CancellationToken.None);

		Assert.True(second.Ok, second.Text);
		Assert.NotNull(second.Location);
		Assert.False(second.Location.Created);
		Assert.Equal(first.Location.Path, second.Location.Path);
		Assert.Equal("two\n", File.ReadAllText(Path.Combine(second.Location.Path, "b.txt")));

		var removed = GitWriter.WorktreeRemove(
			second.Location.RepositoryRoot,
			second.Location.Path,
			second.Location.Branch);
		Assert.True(removed.Ok, removed.Message);
	}

	private void Git(params string[] arguments)
	{
		var start = new ProcessStartInfo("git")
		{
			WorkingDirectory = _root,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
		};
		foreach (var argument in arguments)
		{
			start.ArgumentList.Add(argument);
		}

		using var process = Process.Start(start)!;
		var output = process.StandardOutput.ReadToEnd();
		var error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {output}{error}");
	}
}