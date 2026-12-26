using System.Text;
using System.Text.RegularExpressions;

namespace PiWeft.CodingAgent.Tools;

public static partial class ToolPaths
{
	public static string ResolveToCwd(string path, string cwd)
	{
		var expanded = Expand(path);
		return Path.IsPathRooted(expanded)
			? Path.GetFullPath(expanded)
			: Path.GetFullPath(Path.Combine(cwd, expanded));
	}

	public static string Expand(string path)
	{
		var value = NormalizeWindowsShellPath(path);

		if (value == "~")
		{
			return HomeDirectory;
		}

		if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
		{
			return Path.Combine(HomeDirectory, value[2..]);
		}

		// pi 的 normalizePath 接受 file:// URL；Path.GetFullPath 会把它当成相对路径。
		if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
			Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
			uri.IsFile)
		{
			return uri.LocalPath;
		}

		return value;
	}

	/// Git Bash / MSYS / WSL 的 /c/foo、/mnt/c/foo、/cygdrive/c/foo 在 Windows 上
	/// 需要转成 C:\foo；pi 的 normalizeWindowsShellPath 同义。
	private static string NormalizeWindowsShellPath(string value)
	{
		if (!OperatingSystem.IsWindows() ||
			!value.StartsWith('/') ||
			value.StartsWith("//", StringComparison.Ordinal) ||
			value.Contains('\\'))
		{
			return value;
		}

		var match = WindowsShellPath().Match(value);
		if (!match.Success)
		{
			return value;
		}

		var drive = char.ToUpperInvariant(match.Groups[1].Value[0]);
		var suffix = match.Groups[2].Value.Replace('/', '\\');
		return $"{drive}:\\{suffix}";
	}

	[System.Text.RegularExpressions.GeneratedRegex(
		"^/(?:mnt/|cygdrive/)?([a-z])(?:/(.*))?$",
		System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
	private static partial System.Text.RegularExpressions.Regex WindowsShellPath();

	public static string HomeDirectory =>
		Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

	/// 相对路径。遍历时调用方已经保证 <paramref name="path"/> 在 <paramref name="root"/> 下，
	/// 先走「前缀切片」快路径：`GetRelativePath` 会做两次 `GetFullPath`，每个条目一次太贵。
	public static string RelativeTo(string path, string root)
	{
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (root.Length > 0 && path.Length > root.Length && path.StartsWith(root, comparison))
		{
			// 必须落在分隔符上：`/a/b` 不能把 `/a/bc/d` 当成子路径。
			// 根自带尾分隔符（`/`、`C:\`）时直接从这里切。
			var start = root[^1] is '/' or '\\'
				? root.Length
				: path[root.Length] is '/' or '\\' ? root.Length + 1 : -1;

			if (start > 0 && start < path.Length)
			{
				return path[start..].Replace('\\', '/');
			}
		}

		return Path.GetRelativePath(root, path).Replace('\\', '/');
	}

	public static void EnsureParentDirectory(string path)
	{
		var directory = Path.GetDirectoryName(path);
		if (!string.IsNullOrEmpty(directory))
		{
			Directory.CreateDirectory(directory);
		}
	}

	/// 路径的几种等价写法，顺序与 pi 的 readCandidates 一致：原样、AM/PM 前的普通空格改窄空格、
	/// NFD 分解、直撇号改弯撇号、NFD 后再改弯撇号。Unicode 空格（含全角空格）再做一遍普通空格替换。
	private static IReadOnlyList<string> Forms(string path)
	{
		var variants = Variants(path).ToList();
		var plain = NormalizeUnicodeSpaces(path);
		if (!string.Equals(plain, path, StringComparison.Ordinal))
		{
			variants.AddRange(Variants(plain));
		}

		return variants;
	}

	private static string[] Variants(string path) =>
	[
		path,
		Regex.Replace(path, " (AM|PM)\\.", "\u202F$1.", RegexOptions.IgnoreCase),
		path.Normalize(NormalizationForm.FormD),
		path.Replace('\'', '\u2019'),
		path.Normalize(NormalizationForm.FormD).Replace('\'', '\u2019'),
	];

	public static IReadOnlyList<string> ReadVariants(string resolved)
	{
		var forms = Forms(resolved);
		var variants = new List<string>(forms.Count - 1);
		var seen = new HashSet<string>(StringComparer.Ordinal) { resolved };
		for (var i = 0; i < forms.Count; i++)
		{
			if (seen.Add(forms[i]))
			{
				variants.Add(forms[i]);
			}
		}

		return variants;
	}

	internal readonly record struct PathCandidate(string Spelling, string AbsolutePath);

	/// 文件工具查既有条目时逐个试候选拼写；找不到时第一个候选就是按写法解析的原路径。
	internal static IReadOnlyList<PathCandidate> ReadCandidates(string path, string cwd)
	{
		var candidates = new List<PathCandidate>(8);
		var seen = new HashSet<string>(
			OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

		void Add(string spelling)
		{
			var absolute = ResolveToCwd(spelling, cwd);
			if (seen.Add(absolute))
			{
				candidates.Add(new PathCandidate(spelling, absolute));
			}
		}

		if (path.StartsWith("file://", comparison))
		{
			Add(path);
			foreach (var form in Forms(Expand(path)))
			{
				Add(form);
			}
		}
		else
		{
			foreach (var form in Forms(path))
			{
				Add(form);
			}

			// 桌面端把 @file 引用原样发出，模型复制进工具参数时才能找到文件。只放在
			// 既有条目查询里，写新文件仍按写法落盘，不误改别的路径。
			if (path.StartsWith('@') && path.Length > 1)
			{
				foreach (var form in Forms(path[1..]))
				{
					Add(form);
				}
			}
		}

		return candidates;
	}

	internal enum PathLookupStatus
	{
		Missing,
		Found,
		Failed,
	}

	internal readonly record struct PathLookupResult(PathCandidate Candidate, PathLookupStatus Status, Exception? Error);

	/// 与 pi 的 lstat 探测一致：ENOENT/不存在继续试下一个拼写；ENOTDIR、无权限等立即停下，
	/// 由调用方报告该拼写上的错误，不能退回另一套拼写偷偷打开其它文件。
	internal static PathLookupResult ProbeExisting(string path, string cwd)
	{
		var candidates = ReadCandidates(path, cwd);
		foreach (var candidate in candidates)
		{
			switch (ProbeEntry(candidate.AbsolutePath))
			{
				case (true, _):
					return new(candidate, PathLookupStatus.Found, null);
				case (false, { } error):
					return new(candidate, PathLookupStatus.Failed, error);
			}
		}

		return candidates.Count > 0
			? new(candidates[0], PathLookupStatus.Missing, null)
			: new(new PathCandidate(path, ResolveToCwd(path, cwd)), PathLookupStatus.Missing, null);
	}

	private static (bool Found, Exception? Error) ProbeEntry(string path)
	{
		try
		{
			// GetAttributes 对悬空链接也会返回 ReparsePoint（等价 lstat），目录和文件都算存在。
			File.GetAttributes(path);
			return (true, null);
		}
		catch (FileNotFoundException)
		{
			return (false, null);
		}
		catch (DirectoryNotFoundException exception)
		{
			// 父路径缺失是 ENOENT；父路径是文件才是 ENOTDIR，必须停止候选搜索。
			if (HasNonDirectoryAncestor(path))
			{
				return (false, new IOException($"Not a directory: {path}", exception));
			}
			return (false, null);
		}
		catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PathTooLongException or NotSupportedException or ArgumentException)
		{
			return (false, exception);
		}
	}

	private static bool HasNonDirectoryAncestor(string path)
	{
		var parent = Path.GetDirectoryName(path);
		while (!string.IsNullOrEmpty(parent))
		{
			if (Directory.Exists(parent)) return false;
			if (File.Exists(parent)) return true;
			parent = Path.GetDirectoryName(parent);
		}

		return false;
	}

	internal static string DescribeLookupFailure(PathLookupResult lookup) =>
		$"Could not check {lookup.Candidate.AbsolutePath}: {lookup.Error?.Message}";

	internal static PathCandidate LookupExisting(string path, string cwd) => ProbeExisting(path, cwd).Candidate;

	internal static string ResolveExistingPath(string path, string cwd) => ProbeExisting(path, cwd).Candidate.AbsolutePath;

	public static string ResolveReadPath(string path, string cwd) => ResolveExistingPath(path, cwd);

	public static string NormalizeUnicodeSpaces(string value)
	{
		StringBuilder? builder = null;
		for (var i = 0; i < value.Length; i++)
		{
			var c = value[i];
			var replace = c == '\u00A0' ||
				c == '\u202F' ||
				c == '\u205F' ||
				c == '\u3000' ||
				(c >= '\u2002' && c <= '\u200A');

			if (!replace)
			{
				builder?.Append(c);
				continue;
			}

			builder ??= new StringBuilder(value.Length).Append(value, 0, i);
			builder.Append(' ');
		}

		return builder?.ToString() ?? value;
	}
}
