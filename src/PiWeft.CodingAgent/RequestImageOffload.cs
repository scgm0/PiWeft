using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using PiWeft.Ai;

namespace PiWeft.CodingAgent;

/// <summary>
/// 请求体里的图片总量超上限时，把最旧的几张写到磁盘，上下文只留路径。
/// </summary>
/// <remarks>
/// 只作用于请求投影：会话文件与界面里的原图不动。一次会话里累积十几张桌面截图，
/// base64 就能顶到网关的请求体上限，此后每一轮都发不出去；把最旧的换掉既能让请求过，
/// 也符合「越旧的画面越没用」这个事实。
/// </remarks>
internal static class RequestImageOffload
{
	/// <summary>落盘目录名，位于 agent 目录下。</summary>
	public const string DirectoryName = "attachments";

	/// <summary>目录里保留的文件数上限。超过就从最旧的开始删。</summary>
	public const int MaxFiles = 400;

	// 长会话里同一批图每轮都要重新投影一次。投影复用的是同一批 ImageContent 实例，
	// 按实例记住落盘路径，省掉每轮把几十 MB 附件读一遍再算一次 SHA256。
	private static readonly ConditionalWeakTable<ImageContent, string> _savedPaths = new();

	/// <summary>
	/// 从最旧开始，把超出 <paramref name="budget"/> 的图片写进
	/// <c>&lt;agentDir&gt;/attachments</c> 并换成含路径的文本。
	/// </summary>
	/// <returns>
	/// 替换后的消息。没有超预算时返回原实例；落盘失败时仍然替换，
	/// 只是括注里没有路径（「request image budget exceeded」），请求体一样能降下来。
	/// </returns>
	public static IReadOnlyList<Message> Apply(IReadOnlyList<Message> messages, int budget, string agentDir)
	{
		if (budget <= 0)
		{
			return messages;
		}

		var total = 0L;
		foreach (var message in messages)
		{
			total += imageBytes(message);
		}

		if (total <= budget)
		{
			return messages;
		}

		var overflow = total - budget;
		List<Message>? replaced = null;
		for (var index = 0; index < messages.Count; index++)
		{
			var message = messages[index];
			if (overflow <= 0 || imageBytes(message) == 0)
			{
				replaced?.Add(message);
				continue;
			}

			var (next, dropped) = offload(message, ref overflow, agentDir);
			if (next is null || dropped == 0)
			{
				replaced?.Add(message);
				continue;
			}

			(replaced ??= [.. messages.Take(index)]).Add(next);
		}

		return replaced ?? messages;
	}

	/// <summary>按内容哈希命名落盘；同一张图重复调用只会写一次。</summary>
	/// <returns>文件路径；写不出去时返回 <see langword="null"/>。</returns>
	public static string? TrySave(string agentDir, ReadOnlySpan<byte> bytes, string mimeType)
	{
		var directory = Path.Combine(agentDir, DirectoryName);
		var name = string.Concat(Convert.ToHexStringLower(SHA256.HashData(bytes)).AsSpan(0, 32), extension(mimeType));
		var path = Path.Combine(directory, name);
		if (File.Exists(path))
		{
			return path;
		}

		// 临时名要唯一：两个会话同时落盘同一张图时，同名临时文件会在对方 File.Move 之前被删掉。
		var temporary = string.Concat(path, ".", Guid.NewGuid().ToString("N"), ".tmp");
		try
		{
			Directory.CreateDirectory(directory);
			using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
			{
				stream.Write(bytes);
			}

			File.Move(temporary, path, overwrite: true);
			trim(directory);
			return path;
		}
		catch (IOException)
		{
			return discard(temporary);
		}
		catch (UnauthorizedAccessException)
		{
			return discard(temporary);
		}

		static string? discard(string temporary)
		{
			try
			{
				File.Delete(temporary);
			}
			catch (IOException)
			{
				// 临时文件残留只是脏磁盘，压过它也不再重试。
			}
			catch (UnauthorizedAccessException)
			{
			}

			return null;
		}

		// 附件只被写它的那次请求用到，留着超过几百张就是白占磁盘。删最旧的，
		// 上下文里那些路径会失效，但模型要图本来也得重新截一次。
		static void trim(string directory)
		{
			try
			{
				var files = Directory.GetFiles(directory);
				if (files.Length <= MaxFiles)
				{
					return;
				}

				foreach (var file in files
					.OrderBy(static file => File.GetLastWriteTimeUtc(file))
					.Take(files.Length - MaxFiles))
				{
					File.Delete(file);
				}
			}
			catch (IOException)
			{
				// 清理失败不影响这次落盘。
			}
			catch (UnauthorizedAccessException)
			{
			}
		}
	}

	/// <summary>消息里图片的 base64 长度合计，与请求体口径一致。</summary>
	public static long BytesOf(Message message) => imageBytes(message);

	private static long imageBytes(Message message)
	{
		var total = 0L;
		foreach (var block in blocks(message))
		{
			if (block is ImageContent image)
			{
				total += image.DataLength;
			}
		}

		return total;
	}

	private static (Message? Message, int Dropped) offload(Message message, ref long overflow, string agentDir)
	{
		var source = blocks(message);
		List<ContentBlock>? replaced = null;
		var dropped = 0;
		for (var index = 0; index < source.Count; index++)
		{
			var block = source[index];
			if (overflow <= 0 || block is not ImageContent image)
			{
				replaced?.Add(block);
				continue;
			}

			var note = SavedPath(agentDir, image) is { } path
				? $"(image omitted: saved to {path})"
				: "(image omitted: request image budget exceeded)";

			overflow -= image.DataLength;
			dropped++;
			(replaced ??= [.. source.Take(index)]).Add(new TextContent { Text = note });
		}

		if (replaced is null)
		{
			return (null, 0);
		}

		return (message switch
		{
			UserMessage user => user with { Content = MessageContent.FromBlocks(replaced) },
			ToolResultMessage result => result with { Content = replaced },
			CustomMessage custom => custom with { Content = MessageContent.FromBlocks(replaced) },
			_ => message,
		}, dropped);
	}

	/// <summary>落盘路径。缓存命中但文件已被 trim 删掉时重写一次。</summary>
	private static string? SavedPath(string agentDir, ImageContent image)
	{
		if (_savedPaths.TryGetValue(image, out var cached) && File.Exists(cached))
		{
			return cached;
		}

		if (!image.TryGetBytes(out var bytes))
		{
			return null;
		}

		var path = TrySave(agentDir, bytes.Span, image.MimeType);
		if (path is not null)
		{
			_savedPaths.AddOrUpdate(image, path);
		}

		return path;
	}

	private static IReadOnlyList<ContentBlock> blocks(Message message) => message switch
	{
		UserMessage user => user.Content.Blocks ?? [],
		ToolResultMessage result => result.Content,
		CustomMessage custom => custom.Content.Blocks ?? [],
		_ => [],
	};

	private static string extension(string mimeType) => mimeType switch
	{
		"image/png" => ".png",
		"image/jpeg" or "image/jpg" => ".jpg",
		"image/webp" => ".webp",
		"image/gif" => ".gif",
		"image/bmp" => ".bmp",
		_ => ".bin",
	};
}
