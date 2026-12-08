namespace PiWeft.CodingAgent.Tools;

/// <summary>
/// 这一轮看过某个文件之后，它是什么样。只记长度与最后写入时刻：两者都一致的
/// 中间改动需要外部工具在同一时间刻度内发出同样长度的内容，概率远低于真正在
/// 防的场景（编辑器保存、bash、别的会话改了同一文件）。
/// </summary>
public sealed class FileReadState
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, Stamp> _stamps = new(StringComparer.Ordinal);

	/// <summary>记下文件此刻的状态。文件不存在时什么都不记，由调用方报自己的错。</summary>
	public void Remember(string absolutePath)
	{
		if (StampOf(absolutePath) is not { } stamp)
		{
			return;
		}

		lock (_gate)
		{
			_stamps[Key(absolutePath)] = stamp;
		}
	}

	/// <summary>读过的文件是否已被外部改动。<see cref="FileReadVerdict.Never"/> 表示这一轮没读过，不拦。</summary>
	public FileReadVerdict Verdict(string absolutePath)
	{
		Stamp? remembered;
		lock (_gate)
		{
			if (!_stamps.TryGetValue(Key(absolutePath), out var stamp))
			{
				return FileReadVerdict.Never;
			}

			remembered = stamp;
		}

		// 文件消失时交给调用方的存在性检查报「File not found」，这里只答「变了」。
		return StampOf(absolutePath) is { } current && current == remembered.Value
			? FileReadVerdict.Same
			: FileReadVerdict.Changed;
	}

	private static string Key(string absolutePath) => Path.GetFullPath(absolutePath);

	private static Stamp? StampOf(string absolutePath)
	{
		try
		{
			var info = new FileInfo(absolutePath);
			return info.Exists ? new Stamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
		{
			// 读不到元数据（权限、路径过长）时当作「没记过」：宁可漏拦，也不把写入挡死。
			return null;
		}
	}

	private readonly record struct Stamp(long Length, long WriteTicks);
}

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
