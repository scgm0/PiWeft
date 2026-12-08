namespace PiWeft.CodingAgent.Tools;

/// <summary>
/// 这一轮看过某个文件之后，它是什么样。只记长度与最后写入时刻：两者都一致的
/// 中间改动需要外部工具在同一时间刻度内发出同样长度的内容，概率远低于真正在
/// 防的场景（编辑器保存、bash、别的会话改了同一文件）。
/// </summary>
public sealed class FileReadState
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, FileStamp> _stamps = new(StringComparer.Ordinal);

	/// <summary>
	/// 读内容之前先取一次戳。读完再取会把读期间的并发改动记成「我看到的版本」，
	/// 之后的 edit 拿旧内容去比就判成没变。
	/// </summary>
	public static FileStamp? Capture(string absolutePath) => StampOf(absolutePath);

	/// <summary>记下文件此刻的状态。文件不存在时什么都不记，由调用方报自己的错。</summary>
	public void Remember(string absolutePath)
	{
		if (StampOf(absolutePath) is { } stamp)
		{
			Remember(absolutePath, stamp);
		}
	}

	/// <summary>记下读内容之前取到的那个戳。</summary>
	public void Remember(string absolutePath, FileStamp stamp)
	{
		lock (_gate)
		{
			_stamps[Key(absolutePath)] = stamp;
		}
	}

	/// <summary>读过的文件是否已被外部改动。<see cref="FileReadVerdict.Never"/> 表示这一轮没读过，不拦。</summary>
	public FileReadVerdict Verdict(string absolutePath)
	{
		FileStamp remembered;
		lock (_gate)
		{
			if (!_stamps.TryGetValue(Key(absolutePath), out var stamp))
			{
				return FileReadVerdict.Never;
			}

			remembered = stamp;
		}

		// 文件已经不在了：读过的内容也随之消失，之后的新建不该被当成覆盖。
		// 真的被删了而调用方要改，它自己的存在性检查会先报 File not found。
		return StampOf(absolutePath) is { } current
			? current == remembered ? FileReadVerdict.Same : FileReadVerdict.Changed
			: FileReadVerdict.Never;
	}

	// 与 FileMutationQueue 用同一套归一化：符号链接、Windows 大小写、./ 前缀
	// 换一种写法不能变成另一个键，否则读记录对不上，保护静默失效。
	private static string Key(string absolutePath) => FileMutationQueue.Canonical(absolutePath);

	private static FileStamp? StampOf(string absolutePath)
	{
		try
		{
			var info = new FileInfo(absolutePath);
			return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
		{
			// 读不到元数据（权限、路径过长）时当作「没记过」：宁可漏拦，也不把写入挡死。
			return null;
		}
	}
}

/// <summary>一个文件在某一刻的可比对状态：长度与最后写入时刻。</summary>
public readonly record struct FileStamp(long Length, long WriteTicks);

/// <summary>这一轮对某个文件的读取记录相对当前状态的判定。</summary>
public enum FileReadVerdict
{
	/// <summary>这一轮没读过它。</summary>
	Never,

	/// <summary>读之后没变过。</summary>
	Same,

	/// <summary>读之后被改过，基于旧内容的修改会覆盖别人的改动。</summary>
	Changed,
}
