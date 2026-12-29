using System.Globalization;
using System.Text;
using PiWeft.CodingAgent.Session;

namespace PiWeft.Desktop;

/// 超长文本粘贴落盘：写入 agent 目录的 paste-files，输入框只保留一枚可预览的路径引用。
internal static class ComposerPasteFiles
{
	/// 超过这个字符数的整段粘贴转成文件，避免把数万行日志塞进编辑框与草稿库。
	public const int MaxInlineChars = 5000;

	private const int RetentionDays = 7;

	/// 把粘贴文本存成 UTF-8 文件并返回绝对路径；调用方负责提示写入失败。
	public static string SaveText(string text, string? agentDir = null)
	{
		var directory = Path.Combine(agentDir ?? SessionPaths.GetAgentDir(), "paste-files");
		Directory.CreateDirectory(directory);
		Cleanup(directory);
		var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
		var name = $"pasted-{stamp}-{Guid.NewGuid().ToString("N")[..6]}.txt";
		var path = Path.Combine(directory, name);
		File.WriteAllText(path, text, new UTF8Encoding(false));
		return path;
	}

	private static void Cleanup(string directory)
	{
		try
		{
			var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
			foreach (var file in Directory.EnumerateFiles(directory, "pasted-*.txt"))
			{
				try
				{
					if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
				}
				catch (Exception error) when (error is IOException or UnauthorizedAccessException)
				{
					// 清理旧文件失败不影响本次粘贴。
				}
			}
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			// 目录枚举失败同样不阻挡写入。
		}
	}
}
