using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Prompts;
using PiWeft.CodingAgent.Resources;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Tools;
using PiWeft.CodingAgent.Workspaces;

namespace PiWeft.CodingAgent;

/// 会话级隔离副本：当前目录与进入过的副本栈都跟着分支走。
/// 副本只换当前工作目录，<see cref="Cwd"/> 仍是原项目，侧栏分组与项目设置不受影响。
public sealed partial class CodingAgentSession
{
	/// <summary>隔离副本记录的 custom entry 类型。</summary>
	public const string WorktreeEntryType = "piweft-worktree";

	private readonly List<SessionWorktreeLocation> _worktrees = [];

	// UI 线程会在渲染时读当前副本；用快照避免和工具线程的压栈/弹栈交错。
	private SessionWorktreeLocation? _currentWorktree;
	private string[] _worktreePaths = [];

	// 进入/退出会重建工具集与提示词，不能和另一次切换交错。
	private readonly SemaphoreSlim _worktreeGate = new(1, 1);

	private int _workspaceSwitch;

	/// <summary>宿主提供的隔离副本能力；为 null 时不注册 enter_worktree / exit_worktree。</summary>
	public ISessionWorktreeHost? WorktreeHost { get; private set; }

	/// <summary>当前工作目录。进入副本后是副本路径，<see cref="Cwd"/> 仍是原项目。</summary>
	public string WorkingDirectory { get; private set; } = string.Empty;

	/// <summary>当前所在副本；不在副本时为 null。</summary>
	public SessionWorktreeLocation? CurrentWorktree => Volatile.Read(ref _currentWorktree);

	/// <summary>会话当前是否在隔离副本里。</summary>
	public bool InWorktree => Volatile.Read(ref _currentWorktree) is not null;

	/// <summary>这个路径是否是会话当前目录，或在会话的副本栈里（当前或父副本）。</summary>
	public bool IsUsingWorktree(string path) =>
		SameDirectory(WorkingDirectory, path) ||
		Volatile.Read(ref _worktreePaths).Any(existing => SameDirectory(existing, path));

	/// <summary>当前工作目录变化；界面据此刷新文件、Git、终端与副本标记。</summary>
	public event Action<string>? WorkingDirectoryChanged;

	/// <summary>创建或进入一个隔离副本，成功后后续工具都在副本里执行。</summary>
	public async Task<SessionWorktreeOutcome> EnterWorktreeAsync(
		string? name,
		string? from,
		CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		if (WorktreeHost is null)
		{
			return SessionWorktreeOutcome.Fail("这个会话没有隔离副本宿主。", "WORKTREE_UNAVAILABLE");
		}

		// 计划模式的边界是不改工作区；建副本会写文件与 git 元数据，先让用户离开计划模式。
		if (PlanModeEnabled)
		{
			return SessionWorktreeOutcome.Fail("Leave plan mode first; a worktree is a write operation.", "WORKTREE_PLAN_MODE");
		}

		if (Interlocked.CompareExchange(ref _workspaceSwitch, 1, 0) != 0)
		{
			return SessionWorktreeOutcome.Fail("Another workspace switch is already in progress.", "WORKTREE_BUSY");
		}

		try
		{
			await _worktreeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				SessionWorktreeOutcome outcome;
				try
				{
					outcome = await WorktreeHost
						.EnterAsync(WorkingDirectory, Session.SessionFile, name, from, cancellationToken)
						.ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception exception)
				{
					return SessionWorktreeOutcome.Fail($"cannot create worktree: {exception.Message}", "WORKTREE_GIT");
				}

				if (!outcome.Ok)
				{
					return outcome;
				}

				if (outcome.Location is not { } location)
				{
					return SessionWorktreeOutcome.Fail("The worktree host returned no location.", "WORKTREE_MISSING");
				}

				if (!Directory.Exists(location.Path))
				{
					return SessionWorktreeOutcome.Fail($"Worktree path does not exist: {location.Path}", "WORKTREE_MISSING");
				}

				// 重试 enter 同名副本应该幂等：不再压一层，否则 exit 一次看起来没反应。
				if (CurrentWorktree is { } current && SameDirectory(current.Path, location.Path))
				{
					return new SessionWorktreeOutcome(
						true,
						$"already in worktree `{location.Path}`. The working directory is unchanged.",
						current,
						"WORKTREE_UNCHANGED");
				}

				WorkingDirectory = location.Path;
				_worktrees.Add(location);
				SyncWorktreePaths();
				var persisted = PersistWorktreeAction("enter", location);
				RefreshWorkspaceResources();
				RebindWorkspaceTools();
				WorkingDirectoryChanged?.Invoke(WorkingDirectory);

				return persisted
					? outcome
					: outcome with
					{
						Text = $"{outcome.Text}\n\n会话文件没有记下这次切换；重开会话会回到之前的目录。",
					};
			}
			finally
			{
				_worktreeGate.Release();
			}
		}
		finally
		{
			Volatile.Write(ref _workspaceSwitch, 0);
		}
	}

	/// <summary>退出当前副本，回到进入前的目录；副本与分支留在磁盘上。</summary>
	public async Task<SessionWorktreeOutcome> ExitWorktreeAsync(CancellationToken cancellationToken = default)
	{
		ThrowIfDisposed();
		if (Interlocked.CompareExchange(ref _workspaceSwitch, 1, 0) != 0)
		{
			return SessionWorktreeOutcome.Fail("Another workspace switch is already in progress.", "WORKTREE_BUSY");
		}

		try
		{
			await _worktreeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				if (_worktrees.Count == 0 || _worktrees[^1] is not { } current)
				{
					return SessionWorktreeOutcome.Fail("This session is not in a worktree.", "WORKTREE_NOT_ENTERED");
				}

				var target = _worktrees.Count > 1 ? _worktrees[^2].Path : Cwd;
				if (!Directory.Exists(target))
				{
					return SessionWorktreeOutcome.Fail($"The checkout to return to does not exist: {target}", "WORKTREE_MISSING");
				}

				_worktrees.RemoveAt(_worktrees.Count - 1);
				WorkingDirectory = target;
				SyncWorktreePaths();
				var persisted = PersistWorktreeAction("exit", current);
				RefreshWorkspaceResources();
				RebindWorkspaceTools();
				WorkingDirectoryChanged?.Invoke(WorkingDirectory);

				var text =
					$"left worktree `{current.Path}` on branch `{current.Branch}`; " +
					$"working directory is `{target}`. The worktree and its branch stay in place.";
				return persisted
					? new SessionWorktreeOutcome(true, text, current, "WORKTREE_EXITED")
					: new SessionWorktreeOutcome(
						true,
						$"{text}\n\n会话文件没有记下这次切换；重开会话会回到副本。",
						current,
						"WORKTREE_EXITED");
			}
			finally
			{
				_worktreeGate.Release();
			}
		}
		finally
		{
			Volatile.Write(ref _workspaceSwitch, 0);
		}
	}

	/// <summary>从当前分支重放副本记录；构造会话时在工具与资源构建前调用。</summary>
	private void RestoreWorktreeState()
	{
		_worktrees.Clear();
		WorkingDirectory = Cwd;
		SyncWorktreePaths();
		var missing = new List<string>();
		// 栈里出现缺失目录后，后面的 enter/exit 不再重放：否则缺一层会把后面的 exit 错配到上一层。
		var broken = false;

		foreach (var entry in Session.GetBranch())
		{
			if (entry is not CustomEntry { CustomType: WorktreeEntryType, Data: JsonObject data })
			{
				continue;
			}

			if (broken)
			{
				continue;
			}

			switch (ReadText(data["action"]))
			{
				case "enter":
					if (ReadLocation(data) is not { } location)
					{
						continue;
					}

					if (!Directory.Exists(location.Path))
					{
						missing.Add(location.Path);
						broken = true;
						continue;
					}

					_worktrees.Add(location);
					break;

				case "exit":
					if (_worktrees.Count > 0)
					{
						_worktrees.RemoveAt(_worktrees.Count - 1);
					}

					break;

				case "reset":
					_worktrees.Clear();
					break;
			}
		}

		WorkingDirectory = _worktrees.Count > 0 ? _worktrees[^1].Path : Cwd;
		SyncWorktreePaths();
		if (missing.Count > 0)
		{
			var warning = $"隔离副本不在了，会话回到 {WorkingDirectory}：{string.Join(", ", missing)}";
			if (!_warnings.Contains(warning))
			{
				_warnings.Add(warning);
			}
			// 不在这里补 reset：日志里排在缺失父副本之后的有效子副本会被一起清掉；
			// 下次重开重新按目录存在性过滤即可。
		}
	}

	/// <summary>会话文件换了分支或文件后，按新分支重放副本记录并刷新工具。</summary>
	private void ReloadWorktreeState()
	{
		var before = WorkingDirectory;
		RestoreWorktreeState();
		if (string.Equals(before, WorkingDirectory, StringComparison.Ordinal))
		{
			return;
		}

		RefreshWorkspaceResources();
		RebindWorkspaceTools();
		WorkingDirectoryChanged?.Invoke(WorkingDirectory);
	}

	private bool PersistWorktreeAction(string action, SessionWorktreeLocation? location, string? reason = null)
	{
		try
		{
			var data = new JsonObject { ["action"] = action };
			if (location is not null)
			{
				data["path"] = location.Path;
				data["branch"] = location.Branch;
				data["baseCommit"] = location.BaseCommit;
				data["repositoryRoot"] = location.RepositoryRoot;
				data["created"] = location.Created;
			}

			if (reason is not null)
			{
				data["reason"] = reason;
			}

			Session.AppendCustom(WorktreeEntryType, data);
			return true;
		}
		catch (Exception)
		{
			// 与任务板同口径：落盘失败不丢内存状态，但调用方要把「未确认」写进结果。
			return false;
		}
	}

	private void RefreshWorkspaceResources()
	{
		if (_sessionOptions is null)
		{
			return;
		}

		var resolved = ResourceResolver.Resolve(
			WorkingDirectory,
			agentDir: null,
			includeProject: ProjectTrusted,
			settings: Settings);
		Resources = resolved with
		{
			Skills = _explicitSkills ?? resolved.Skills,
			Templates = _explicitTemplates ?? resolved.Templates,
		};

		// 与构造期同一条规则：子代理内置模板只在能委派的会话里出现；
		// --no-prompt-templates 的显式空列表仍然优先。
		if (_sessionOptions.PromptTemplates is null)
		{
			if (Subagents is not null)
			{
				Resources = Resources with
				{
					Templates = Prompts.PromptTemplates.WithSubagentBuiltins(Resources.Templates),
				};
			}
			else
			{
				Resources = Resources with
				{
					Templates = [.. Resources.Templates.Where(static template => template.Origin.Scope != ResourceScope.Builtin)],
				};
			}
		}

		_systemPromptSections = _systemPromptSections with
		{
			Cwd = WorkingDirectory,
			Skills = Skills.Skills.FormatForPrompt(Resources.Skills),
			CustomPrompt = _sessionOptions.CustomSystemPrompt ?? SystemPromptFiles.LoadSystem(WorkingDirectory, ProjectTrusted),
			Addendum = ResolveAddendum(
				SystemPromptFiles.LoadAppend(WorkingDirectory, ProjectTrusted),
				_sessionOptions.AppendSystemPrompt),
			ProjectContext = _sessionOptions.NoContextFiles ? null : ContextFiles.Load(WorkingDirectory),
		};
	}

	/// <summary>把当前工具原样交给 SetTools：它会按名字重新绑定 cwd 相关工具并重建提示词。</summary>
	private void RebindWorkspaceTools()
	{
		// _builtinTools 是 /reload 与扩展并表的基线；它也要换到新目录，
		// 否则重载一次就把 bash/read/edit/write/search 绑回旧目录。
		_builtinTools = [.. _builtinTools.Select(RebindBuiltinForWorkspace)];
		SetTools([.. _fullTools.Select(static tool => tool.Tool)]);
	}

	private BuiltinTool RebindBuiltinForWorkspace(BuiltinTool tool) => tool.Tool.Name switch
	{
		"bash" => tool with { Tool = BashTool.Create(WorkingDirectory, BashEnvironment) },
		"powershell" => tool with { Tool = PowerShellTool.Create(WorkingDirectory, BashEnvironment) },
		"read" => tool with { Tool = FileTools.Read(WorkingDirectory, () => _agent?.Model, () => Settings.Images.AutoResize, _fileReadState) },
		"edit" => tool with { Tool = FileTools.Edit(WorkingDirectory, _fileReadState) },
		"write" => tool with { Tool = FileTools.Write(WorkingDirectory, _fileReadState) },
		"grep" => tool with { Tool = SearchTools.Grep(WorkingDirectory) },
		"find" => tool with { Tool = SearchTools.Find(WorkingDirectory) },
		"ls" => tool with { Tool = SearchTools.Ls(WorkingDirectory) },
		_ => tool,
	};

	private SessionWorktreeLocation? ReadLocation(JsonObject data)
	{
		var path = ReadText(data["path"]);
		if (path is not { Length: > 0 })
		{
			return null;
		}

		try
		{
			path = Path.GetFullPath(path, Cwd);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
		{
			return null;
		}

		return new SessionWorktreeLocation(
			path,
			ReadText(data["branch"]) ?? string.Empty,
			ReadText(data["baseCommit"]) ?? string.Empty,
			ReadText(data["repositoryRoot"]) ?? string.Empty,
			ReadBool(data["created"]));
	}

	/// <summary>把栈顶与路径快照发布给 UI 线程；只在栈变化后调用。</summary>
	private void SyncWorktreePaths()
	{
		Volatile.Write(ref _currentWorktree, _worktrees.Count > 0 ? _worktrees[^1] : null);
		Volatile.Write(ref _worktreePaths, [.. _worktrees.Select(static location => location.Path)]);
	}

	private static bool SameDirectory(string left, string right) =>
		string.Equals(
			Path.TrimEndingDirectorySeparator(left),
			Path.TrimEndingDirectorySeparator(right),
			OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

	private static string? ReadText(JsonNode? node)
	{
		try
		{
			return node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	private static bool ReadBool(JsonNode? node)
	{
		try
		{
			return node is JsonValue value && value.TryGetValue(out bool result) && result;
		}
		catch (Exception)
		{
			return false;
		}
	}
}