using System.Text;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Workspaces;

namespace PiWeft.Desktop;

/// <summary>
/// 桌面端的会话级隔离副本：复用 Git 面板的 worktree 命令与清理登记。
/// 副本放在 <c>&lt;agentDir&gt;/worktrees</c>，每个会话有自己的分支；退出后目录保留。
/// </summary>
internal sealed class SessionWorktreeHost : ISessionWorktreeHost
{
	/// <inheritdoc />
	public Task<SessionWorktreeOutcome> EnterAsync(
		string cwd,
		string? sessionFile,
		string? name,
		string? from,
		CancellationToken cancellationToken) =>
		Task.Run(() => Enter(cwd, sessionFile, name, from), cancellationToken);

	private static SessionWorktreeOutcome Enter(string cwd, string? sessionFile, string? name, string? from)
	{
		var baseRef = string.IsNullOrWhiteSpace(from) ? "HEAD" : from.Trim();
		if (baseRef.Length > 200 || baseRef[0] == '-')
		{
			return SessionWorktreeOutcome.Fail("from must be a plain ref name such as HEAD or a branch.", "WORKTREE_INVALID_ARGUMENT");
		}

		var (ok, repository, detail) = GitWriter.WorktreeBase(cwd, baseRef);
		if (!ok)
		{
			return SessionWorktreeOutcome.Fail(
				detail.Length > 0 ? detail : Strings.GitNotRepository,
				"WORKTREE_GIT");
		}

		var requested = NormalizeName(name);
		var generated = requested.Length == 0;
		if (!generated && !IsUsableName(requested))
		{
			return SessionWorktreeOutcome.Fail(
				"name must contain at least one letter or digit; use letters, digits and dashes only.",
				"WORKTREE_INVALID_ARGUMENT");
		}

		if (generated && !string.IsNullOrWhiteSpace(name))
		{
			return SessionWorktreeOutcome.Fail(
				"name must contain at least one letter or digit; use letters, digits and dashes only.",
				"WORKTREE_INVALID_ARGUMENT");
		}

		var displayName = generated ? $"session-{ShortId()}" : requested;
		var branch = $"piweft/{displayName}";

		// 有同名分支且目录还在时直接进入：重试一次 enter_worktree 不该再建一条分支。
		if (!generated)
		{
			foreach (var existing in GitWriter.Worktrees(repository))
			{
				if (existing.IsMain ||
					!Directory.Exists(existing.Path) ||
					!string.Equals(existing.BranchName, branch, StringComparison.Ordinal))
				{
					continue;
				}

				var head = GitWriter.WorktreeBase(existing.Path, "HEAD");
				return new SessionWorktreeOutcome(
					true,
					$"entered worktree `{existing.Path}` on branch `{branch}`. File, shell and search tools now run there; the original checkout is untouched.",
					new SessionWorktreeLocation(
						existing.Path,
						branch,
						head.Ok ? head.BaseCommit : string.Empty,
						repository,
						Created: false),
					"WORKTREE_ENTERED");
			}
		}

		var repositoryName = RepositoryName(repository);
		string root;
		try
		{
			root = Path.GetFullPath(Path.Combine(SessionPaths.GetAgentDir(), "worktrees"));
			Directory.CreateDirectory(root);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
		{
			return SessionWorktreeOutcome.Fail($"cannot create worktree root: {exception.Message}", "WORKTREE_GIT");
		}

		var path = Path.Combine(root, $"{repositoryName}-{displayName}-{ShortId()}");

		var result = GitWriter.WorktreeAdd(repository, path, branch, detail);
		if (!result.Ok)
		{
			// 失败时 git 可能留下半个目录；目录是本次生成的，删掉不会碰到用户的文件。
			TryDeleteDirectory(path);
			return SessionWorktreeOutcome.Fail(
				result.Detail is { Length: > 0 } extra ? $"{result.Message}\n{extra}" : result.Message,
				"WORKTREE_GIT");
		}

		try
		{
			WorktreeRegistry.Record(new WorktreeEntry(
				repository,
				path,
				branch,
				sessionFile ?? string.Empty,
				displayName,
				DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
		}
		catch (Exception)
		{
			// 登记表只服务清理入口；写不进去不影响这次进入。
		}

		var baseShort = detail.Length > 12 ? detail[..12] : detail;
		return new SessionWorktreeOutcome(
			true,
			$"created worktree `{path}` on branch `{branch}` from `{baseShort}`. File, shell and search tools now run there; the original checkout is untouched.",
			new SessionWorktreeLocation(path, branch, detail, repository, Created: true),
			"WORKTREE_CREATED");
	}

	private static string NormalizeName(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return string.Empty;
		}

		var builder = new StringBuilder(value.Length);
		foreach (var character in value.Trim().ToLowerInvariant())
		{
			if (char.IsAsciiLetterOrDigit(character))
			{
				builder.Append(character);
			}
			else if (builder.Length > 0 && builder[^1] != '-')
			{
				builder.Append('-');
			}
		}

		var name = builder.ToString().Trim('-');
		return name.Length > 32 ? name[..32].Trim('-') : name;
	}

	private static bool IsUsableName(string name) =>
		name.Length > 0 &&
		name[0] != '-' &&
		name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-');

	private static string RepositoryName(string repository)
	{
		var trimmed = repository.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		var builder = new StringBuilder();
		foreach (var character in Path.GetFileName(trimmed))
		{
			builder.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '-');
		}

		var name = builder.ToString().Trim('-');
		return name.Length > 0 ? name[..Math.Min(name.Length, 40)].Trim('-') : "repo";
	}

	private static string ShortId() => Guid.NewGuid().ToString("N")[..6];

	private static void TryDeleteDirectory(string path)
	{
		try
		{
			if (Directory.Exists(path))
			{
				Directory.Delete(path, recursive: true);
			}
		}
		catch (Exception)
		{
			// 清理失败留给清理入口；这次调用已经失败，不把清理异常盖在原始错误上。
		}
	}
}