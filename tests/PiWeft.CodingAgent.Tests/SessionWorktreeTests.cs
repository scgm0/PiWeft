using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Tools;
using PiWeft.CodingAgent.Workspaces;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

[Collection("process-environment")]
public sealed class SessionWorktreeTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-worktree-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir;

	public SessionWorktreeTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private string SessionsDir => Path.Combine(_root, "sessions");

	private CodingAgentSession Open(SessionManager session, ISessionWorktreeHost? host) =>
		new(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = new ScriptedStreamFn().Invoke,
			Session = session,
			Skills = [],
			WorktreeHost = host,
		});

	[Fact]
	public void WorktreeToolsAreOnlyRegisteredWhenTheHostExists()
	{
		using var withoutHost = Open(SessionManager.Create(_root, SessionsDir), host: null);
		Assert.DoesNotContain(withoutHost.Tools, tool => WorktreeTools.IsName(tool.Name));

		var host = new FakeWorktreeHost(Path.Combine(_root, "wt"));
		using var withHost = Open(SessionManager.Create(_root, SessionsDir), host);
		Assert.Contains(withHost.Tools, tool => tool.Name == WorktreeTools.EnterName);
		Assert.Contains(withHost.Tools, tool => tool.Name == WorktreeTools.ExitName);
	}

	[Fact]
	public async Task EnterAndExitMovesTheWorkingDirectoryAndKeepsTheProject()
	{
		var worktree = Path.Combine(_root, "wt");
		var host = new FakeWorktreeHost(worktree);
		using var session = Open(SessionManager.Create(_root, SessionsDir), host);

		var entered = await session.EnterWorktreeAsync("alpha", "HEAD");

		Assert.True(entered.Ok);
		Assert.Equal(worktree, session.WorkingDirectory);
		Assert.Equal(_root, session.Cwd);
		Assert.True(session.InWorktree);
		Assert.Equal("piweft/alpha", session.CurrentWorktree?.Branch);
		Assert.Equal("HEAD", host.LastFrom);
		Assert.Single(
			session.Session.GetBranch(),
			entry => entry is CustomEntry { CustomType: CodingAgentSession.WorktreeEntryType });

		var exited = await session.ExitWorktreeAsync();

		Assert.True(exited.Ok);
		Assert.Equal(_root, session.WorkingDirectory);
		Assert.False(session.InWorktree);
		Assert.Equal(2, session.Session.GetBranch().Count(
			entry => entry is CustomEntry { CustomType: CodingAgentSession.WorktreeEntryType }));
	}

	[Fact]
	public async Task EnteringTheSameWorktreeTwiceDoesNotPushAnotherLevel()
	{
		var worktree = Path.Combine(_root, "wt");
		var host = new FakeWorktreeHost(worktree);
		using var session = Open(SessionManager.Create(_root, SessionsDir), host);

		Assert.True((await session.EnterWorktreeAsync("alpha", "HEAD")).Ok);
		var again = await session.EnterWorktreeAsync("alpha", "HEAD");

		Assert.True(again.Ok);
		Assert.Equal("WORKTREE_UNCHANGED", again.Code);
		Assert.Single(
			session.Session.GetBranch(),
			entry => entry is CustomEntry { CustomType: CodingAgentSession.WorktreeEntryType });

		Assert.True((await session.ExitWorktreeAsync()).Ok);
		Assert.Equal(_root, session.WorkingDirectory);
	}

	[Fact]
	public async Task NavigatingBeforeTheEnterEntryReturnsToTheProject()
	{
		var worktree = Path.Combine(_root, "wt");
		var host = new FakeWorktreeHost(worktree);
		var manager = SessionManager.Create(_root, SessionsDir);
		var before = manager.AppendCustom("test-marker", null);
		using var session = Open(manager, host);

		Assert.True((await session.EnterWorktreeAsync("alpha", "HEAD")).Ok);
		manager.AppendCustom("test-marker-after", null);
		session.NavigateTo(before);

		Assert.Equal(_root, session.WorkingDirectory);
		Assert.False(session.InWorktree);
	}

	[Fact]
	public async Task ReopeningRestoresTheWorktreeFromTheBranch()
	{
		var worktree = Path.Combine(_root, "wt");
		var host = new FakeWorktreeHost(worktree);
		var manager = SessionManager.Create(_root, SessionsDir);
		var file = manager.SessionFile!;

		using (var first = Open(manager, host))
		{
			Assert.True((await first.EnterWorktreeAsync("alpha", "HEAD")).Ok);
		}

		var reopened = SessionManager.Open(file, _root);
		using var second = Open(reopened, host);

		Assert.Equal(worktree, second.WorkingDirectory);
		Assert.Equal(_root, second.Cwd);
		Assert.Equal("piweft/alpha", second.CurrentWorktree?.Branch);
	}

	[Fact]
	public async Task AMissingWorktreeFallsBackToTheProject()
	{
		var worktree = Path.Combine(_root, "wt");
		var host = new FakeWorktreeHost(worktree);
		var manager = SessionManager.Create(_root, SessionsDir);
		var file = manager.SessionFile!;

		using (var first = Open(manager, host))
		{
			Assert.True((await first.EnterWorktreeAsync("gone", "HEAD")).Ok);
		}

		Directory.Delete(worktree, recursive: true);

		var reopened = SessionManager.Open(file, _root);
		using var second = Open(reopened, host);

		Assert.Equal(_root, second.WorkingDirectory);
		Assert.False(second.InWorktree);
		Assert.Contains(second.Warnings, warning => warning.Contains("隔离副本不在了", StringComparison.Ordinal));
	}

	[Fact]
	public async Task EnterIsRejectedInPlanMode()
	{
		var host = new FakeWorktreeHost(Path.Combine(_root, "wt"));
		using var session = Open(SessionManager.Create(_root, SessionsDir), host);
		session.SetPlanMode(true);

		var entered = await session.EnterWorktreeAsync("alpha", "HEAD");

		Assert.False(entered.Ok);
		Assert.Equal("WORKTREE_PLAN_MODE", entered.Code);
		Assert.Equal(0, host.Calls);
		Assert.Equal(_root, session.WorkingDirectory);
	}

	[Fact]
	public async Task BashRunsInTheWorktreeAndSurvivesReload()
	{
		var worktree = Path.Combine(_root, "wt");
		var host = new FakeWorktreeHost(worktree);
		using var session = Open(SessionManager.Create(_root, SessionsDir), host);
		Assert.True((await session.EnterWorktreeAsync("alpha", "HEAD")).Ok);

		var before = await Run(session.Tools.First(tool => tool.Name == "bash"), "pwd");
		Assert.Contains(worktree, before, StringComparison.Ordinal);

		// /reload 会从 _builtinTools 重建工具集：绑定不能退回原目录。
		session.ReloadResources();

		var after = await Run(session.Tools.First(tool => tool.Name == "bash"), "pwd");
		Assert.Contains(worktree, after, StringComparison.Ordinal);
	}

	private static async Task<string> Run(AgentTool tool, string command)
	{
		var result = await tool.Execute(new AgentToolInvocation
		{
			ToolCallId = Guid.NewGuid().ToString("N"),
			ToolName = tool.Name,
			Arguments = new JsonObject { ["command"] = command },
		});
		return string.Join("\n", result.Content.OfType<TextContent>().Select(static content => content.Text));
	}

	[Fact]
	public void IsUsingWorktreeCoversParentEntries()
	{
		var outer = Path.Combine(_root, "outer");
		var inner = Path.Combine(_root, "inner");
		Directory.CreateDirectory(outer);
		Directory.CreateDirectory(inner);
		var manager = SessionManager.Create(_root, SessionsDir);
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, EnterEntry(outer, "piweft/outer"));
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, EnterEntry(inner, "piweft/inner"));

		using var session = Open(manager, host: null);

		Assert.True(session.IsUsingWorktree(outer));
		Assert.True(session.IsUsingWorktree(inner));
		Assert.False(session.IsUsingWorktree(_root));
	}

	[Fact]
	public void AMissingNestedWorktreeDoesNotPopThePreviousEntryOnReplay()
	{
		var outer = Path.Combine(_root, "outer");
		var inner = Path.Combine(_root, "inner");
		Directory.CreateDirectory(outer);
		Directory.CreateDirectory(inner);
		var manager = SessionManager.Create(_root, SessionsDir);
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, EnterEntry(outer, "piweft/outer"));
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, EnterEntry(inner, "piweft/inner"));
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, new JsonObject
		{
			["action"] = "exit",
			["path"] = inner,
		});

		Directory.Delete(inner, recursive: true);

		using var session = Open(manager, host: null);

		Assert.Equal(outer, session.WorkingDirectory);
		Assert.Equal(outer, session.CurrentWorktree?.Path);
	}

	[Fact]
	public void AMissingParentStopsTheReplayInsteadOfReusingALaterChild()
	{
		var outer = Path.Combine(_root, "outer");
		var inner = Path.Combine(_root, "inner");
		Directory.CreateDirectory(outer);
		Directory.CreateDirectory(inner);
		var manager = SessionManager.Create(_root, SessionsDir);
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, EnterEntry(outer, "piweft/outer"));
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, EnterEntry(inner, "piweft/inner"));
		manager.AppendCustom(CodingAgentSession.WorktreeEntryType, new JsonObject { ["action"] = "exit" });

		Directory.Delete(outer, recursive: true);

		using var session = Open(manager, host: null);

		Assert.Equal(_root, session.WorkingDirectory);
		Assert.False(session.InWorktree);
	}

	private static JsonObject EnterEntry(string path, string branch) => new()
	{
		["action"] = "enter",
		["path"] = path,
		["branch"] = branch,
		["baseCommit"] = "base",
		["repositoryRoot"] = path,
		["created"] = true,
	};

	private sealed class FakeWorktreeHost(string path, string branch = "piweft/alpha") : ISessionWorktreeHost
	{
		public int Calls { get; private set; }

		public string? LastFrom { get; private set; }

		public Task<SessionWorktreeOutcome> EnterAsync(
			string cwd,
			string? sessionFile,
			string? name,
			string? from,
			CancellationToken cancellationToken)
		{
			Calls++;
			LastFrom = from;
			Directory.CreateDirectory(path);
			return Task.FromResult(new SessionWorktreeOutcome(
				true,
				$"entered `{path}` on `{branch}`",
				new SessionWorktreeLocation(path, branch, "base", cwd, Created: true),
				"WORKTREE_ENTERED"));
		}
	}
}