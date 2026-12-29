using System.Text;
using System.Text.Unicode;
using PiWeft.Ai;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>引用标签与尺寸格式。</summary>
public static class FoldText
{
	public const string TagOpen = AcpTags.Open;

	public const string TagClose = AcpTags.Close;

	/// <summary>与内核一致的尺寸格式：1K 以下原样，10K 以下一位小数，以上取整。</summary>
	public static string FormatTokens(long tokens)
	{
		if (tokens < 1000)
		{
			return tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
		}

		if (tokens < 10_000)
		{
			return (tokens / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "K";
		}

		return Math.Round(tokens / 1000.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "K";
	}

	/// <summary>nudge / 状态用的尺寸格式：1000 以上固定一位小数。</summary>
	public static string FormatK(long tokens) =>
		tokens >= 1000
			? (tokens / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "K"
			: tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);

	/// <summary>标签里的 type：正文用 text，工具结果用 tool:名字。</summary>
	public static string TypeName(FoldItem item) => item.TypeNameCache ??= item.Kind switch
	{
		FoldKind.ToolResult => "tool:" + (string.IsNullOrEmpty(item.ToolName) ? "tool" : item.ToolName),
		FoldKind.System => "system",
		FoldKind.Reasoning => "reasoning",
		_ => "text",
	};

	/// <summary>一条 <c>&lt;acp …&gt;mNNNNN&lt;/acp&gt;</c> 首行。</summary>
	public static string Tag(string reference, long tokens, string type) =>
		$"{TagOpen}tokens=\"{FormatTokens(tokens)}\" type=\"{type}\">{reference}{TagClose}\n";

	/// <summary>去掉孤立的 UTF-16 代理项：序列化到 JSON 时会让整条请求被上游拒绝。</summary>
	public static string ScrubLoneSurrogates(string text)
	{
		if (Utf16.IsValid(text))
		{
			return text;
		}

		var builder = new StringBuilder(text.Length);
		var index = 0;
		while (true)
		{
			var relative = Utf16.IndexOfInvalidSubsequence(text.AsSpan(index));
			if (relative < 0)
			{
				builder.Append(text, index, text.Length - index);
				break;
			}

			if (relative > 0)
			{
				builder.Append(text, index, relative);
			}

			builder.Append('\uFFFD');
			index += relative + 1;
		}

		return builder.ToString();
	}

	/// <summary>去掉正文里回显的 ACP 引用标签。标签是上下文元数据，不属于用户可见正文。</summary>
	public static string StripTags(string text) => AcpTags.Strip(text);

	/// <summary>清理助手消息里的标签回显；工具调用参数与工具结果 details 不做清洗。</summary>
	public static AssistantMessage StripTags(AssistantMessage message) => AcpTags.Clean(message);

	/// <summary>贴标签会复制到的第一段文本长度；工具结果与系统消息不复制，返回 0。</summary>
	internal static int FirstTaggedTextLength(Message message) => message switch
	{
		UserMessage user => FirstTextLength(user.Content),
		CustomMessage custom => FirstTextLength(custom.Content),
		AssistantMessage assistant => FirstTextLength(assistant.Content),
		_ => 0,
	};

	private static int FirstTextLength(MessageContent content) =>
		content.IsText ? content.Text?.Length ?? 0 : FirstTextLength(content.Blocks);

	private static int FirstTextLength(IReadOnlyList<ContentBlock>? blocks)
	{
		if (blocks is null)
		{
			return 0;
		}

		for (var index = 0; index < blocks.Count; index++)
		{
			if (blocks[index] is TextContent text)
			{
				return text.TextLength;
			}
		}

		return 0;
	}

	/// <summary>把标签插到消息的第一段文本前。没有文本块的消息原样返回。</summary>
	public static Message WithTag(Message message, string reference, long tokens, string type)
	{
		var prefix = Tag(reference, tokens, type);
		switch (message)
		{
			case UserMessage user:
				return user with { Content = Prepend(user.Content, prefix, reference) };

			case CustomMessage custom:
				return custom with { Content = Prepend(custom.Content, prefix, reference) };

			case AssistantMessage assistant:
			{
				var index = FirstTextIndex(assistant.Content);
				if (index < 0)
				{
					return message;
				}

				var blocks = assistant.Content.ToArray();
				var text = (TextContent)blocks[index];
				blocks[index] = TaggedText(text, prefix, reference);
				return assistant with { Content = blocks };
			}

			case ToolResultMessage:
				// 上游 text-only 渲染策略：工具输出不贴 ACP 标签，避免工具内容被当正文元数据。
				return message;

			default:
				return message;
		}
	}

	private static MessageContent Prepend(MessageContent content, string prefix, string reference)
	{
		if (content.IsText)
		{
			return MessageContent.FromText(prefix + AcpTags.StripLeading(content.Text ?? string.Empty, reference));
		}

		var blocks = content.Blocks?.ToArray() ?? [];
		var index = FirstTextIndex(blocks);
		if (index < 0)
		{
			return content;
		}

		var text = (TextContent)blocks[index];
		blocks[index] = TaggedText(text, prefix, reference);
		return MessageContent.FromBlocks(blocks);
	}

	/// 延迟大正文贴标签：前面的旧标签通常不存在，直接在 UTF-8 上拼前缀，不把整段解码成 UTF-16。
	private static TextContent TaggedText(TextContent text, string prefix, string reference)
	{
		if (text.IsTextDeferred && text.TryGetUtf8(out var utf8))
		{
			if (!StartsWithOpenTag(utf8))
			{
				var prefixBytes = Encoding.UTF8.GetBytes(prefix);
				var combined = GC.AllocateUninitializedArray<byte>(prefixBytes.Length + utf8.Length);
				prefixBytes.CopyTo(combined, 0);
				utf8.CopyTo(combined.AsSpan(prefixBytes.Length));
				return TextContent.FromOwnedUtf8(combined, prefix.Length + text.TextLength) with
				{
					TextSignature = text.TextSignature,
				};
			}

			// 延迟正文开头带旧标签时走 UTF-8 剥离：与字符串路径严格一致，
			// 但不把大正文解码成 UTF-16；被删的旧标签以外仍保留延迟存储。
			if (TryStripLeadingUtf8(utf8, reference, out var stripped, out var strippedLength))
			{
				var prefixBytes = Encoding.UTF8.GetBytes(prefix);
				var combined = GC.AllocateUninitializedArray<byte>(prefixBytes.Length + stripped.Length);
				prefixBytes.CopyTo(combined, 0);
				stripped.CopyTo(combined.AsSpan(prefixBytes.Length));
				return TextContent.FromOwnedUtf8(combined, prefix.Length + strippedLength) with
				{
					TextSignature = text.TextSignature,
				};
			}
		}

		return text with { Text = prefix + AcpTags.StripLeading(text.Text, reference) };
	}

	/// 在 UTF-8 上对应 <see cref="AcpTags.StripLeading"/>：开头 <c><acp …>body</c> 的 body 是
	/// 旧引用或纯引用列表时，删掉整段开/闭标签（以及紧随的换行），只返回剩余正文的切片。
	/// 返回 false 表示按原样保留（需要走与字符串路径一致的判定），调用方保持既有行为。
	private static bool TryStripLeadingUtf8(ReadOnlySpan<byte> utf8, string reference, out ReadOnlySpan<byte> body, out int characterLength)
	{
		body = utf8;
		characterLength = 0;
		// 只检查开头这段可能的旧标签：完整标签通常只有几十字节，超长（没有闭标签）直接不认。
		const int MaxLeadingTagBytes = 4096;
		var probe = utf8.Length > MaxLeadingTagBytes ? utf8[..MaxLeadingTagBytes] : utf8;
		var openEnd = probe.IndexOf((byte)'>');
		if (openEnd < 0)
		{
			return false;
		}

		var closeStart = probe[(openEnd + 1)..].IndexOf("</acp>"u8);
		if (closeStart < 0)
		{
			return false;
		}

		closeStart += openEnd + 1;
		var tagBody = utf8.Slice(openEnd + 1, closeStart - openEnd - 1);
		var bodyText = Encoding.UTF8.GetString(tagBody);
		if (!AcpTags.IsLeadingBody(bodyText, reference))
		{
			return false;
		}

		var after = closeStart + "</acp>"u8.Length;
		if (after < utf8.Length && utf8[after] == (byte)'\n')
		{
			after++;
		}

		// 计算剩余正文的 UTF-16 长度：需要精确值给 TextContent 的字符长度；虽然重扫一遍
		// 却不需要构建字符串，只有真正带旧标签的少数消息会走到这里。
		body = utf8[after..];
		characterLength = Encoding.UTF8.GetCharCount(body);
		return true;
	}

	private static bool StartsWithOpenTag(ReadOnlySpan<byte> utf8)
	{
		ReadOnlySpan<byte> open = "<acp "u8;
		if (utf8.Length < open.Length)
		{
			return false;
		}

		for (var index = 0; index < open.Length; index++)
		{
			var value = utf8[index];
			if (value is >= (byte)'A' and <= (byte)'Z')
			{
				value = (byte)(value + ('a' - 'A'));
			}

			if (value != open[index])
			{
				return false;
			}
		}

		return true;
	}

	private static int FirstTextIndex(IReadOnlyList<ContentBlock> blocks)
	{
		for (var index = 0; index < blocks.Count; index++)
		{
			if (blocks[index] is TextContent)
			{
				return index;
			}
		}

		return -1;
	}

	/// <summary>消息的可见文本：工具调用参数不算正文。</summary>
	public static string VisibleText(Message message) => message switch
	{
		SystemMessage system => system.Text,
		UserMessage user => StripTags(ContentText(user.Content)),
		CustomMessage custom => StripTags(ContentText(custom.Content)),
		AssistantMessage assistant => StripTags(JoinText(assistant.Content)),
		ToolResultMessage result => StripTags(JoinText(result.Content)),
		_ => string.Empty,
	};

	/// <summary>消息里全部文本（含思考），用于摘要与检索。</summary>
	public static string FullText(Message message) => message switch
	{
		AssistantMessage assistant => JoinAll(assistant.Content),
		ToolResultMessage result => JoinAll(result.Content),
		_ => VisibleText(message),
	};

	/// <summary>可见文本的字符数：延迟存储的正文不解码。</summary>
	public static int TextLength(Message message) => message switch
	{
		SystemMessage system => ContentLength(system.Content),
		UserMessage user => ContentLength(user.Content),
		CustomMessage custom => ContentLength(custom.Content),
		AssistantMessage assistant => JoinLength(assistant.Content),
		ToolResultMessage result => JoinLength(result.Content),
		_ => 0,
	};

	/// <summary>只取开头一段文本，用于预览与标记判定；不物化整段大正文。</summary>
	public static string Prefix(Message message, int maxChars) => message switch
	{
		SystemMessage system => ContentPrefix(system.Content, maxChars),
		UserMessage user => ContentPrefix(user.Content, maxChars),
		CustomMessage custom => ContentPrefix(custom.Content, maxChars),
		AssistantMessage assistant => FirstTextPrefix(assistant.Content, maxChars),
		ToolResultMessage result => FirstTextPrefix(result.Content, maxChars),
		_ => string.Empty,
	};

	/// <summary>可见文本是否以指定前缀开头；只解码前缀所需的字节。</summary>
	public static bool StartsWithText(Message message, string prefix)
	{
		if (prefix.Length == 0)
		{
			return true;
		}

		return message switch
		{
			SystemMessage system => ContentStartsWith(system.Content, prefix),
			UserMessage user => ContentStartsWith(user.Content, prefix),
			CustomMessage custom => ContentStartsWith(custom.Content, prefix),
			AssistantMessage assistant => FirstTextStartsWith(assistant.Content, prefix),
			ToolResultMessage result => FirstTextStartsWith(result.Content, prefix),
			_ => false,
		};
	}

	/// <summary>正文里是否出现代码围栏；只看每段文本的前 4K 字符，避免为分类解码整段输出。</summary>
	public static bool ContainsCodeFence(Message message) => message switch
	{
		SystemMessage system => ContentContainsFence(system.Content),
		UserMessage user => ContentContainsFence(user.Content),
		CustomMessage custom => ContentContainsFence(custom.Content),
		AssistantMessage assistant => BlocksContainFence(assistant.Content),
		_ => false,
	};

	private static int ContentLength(MessageContent content) =>
		content.IsText ? content.Text?.Length ?? 0 : JoinLength(content.Blocks ?? []);

	private static int JoinLength(IReadOnlyList<ContentBlock> blocks)
	{
		var length = 0;
		var count = 0;
		foreach (var block in blocks)
		{
			if (block is TextContent text)
			{
				length += text.TextLength;
				count++;
			}
		}

		// VisibleText 用单个换行连接多个文本块。
		return count > 1 ? length + count - 1 : length;
	}

	private static string ContentPrefix(MessageContent content, int maxChars)
	{
		if (content.IsText)
		{
			var text = content.Text ?? string.Empty;
			return text.Length <= maxChars ? text : text[..maxChars];
		}

		return FirstTextPrefix(content.Blocks ?? [], maxChars);
	}

	private static string FirstTextPrefix(IReadOnlyList<ContentBlock> blocks, int maxChars)
	{
		foreach (var block in blocks)
		{
			if (block is TextContent text)
			{
				return text.Prefix(maxChars);
			}
		}

		return string.Empty;
	}

	private static bool ContentStartsWith(MessageContent content, string prefix)
	{
		if (content.IsText)
		{
			return (content.Text ?? string.Empty).StartsWith(prefix, StringComparison.Ordinal);
		}

		return FirstTextStartsWith(content.Blocks ?? [], prefix);
	}

	private static bool FirstTextStartsWith(IReadOnlyList<ContentBlock> blocks, string prefix)
	{
		foreach (var block in blocks)
		{
			if (block is TextContent text)
			{
				return text.Prefix(prefix.Length + 4).StartsWith(prefix, StringComparison.Ordinal);
			}
		}

		return false;
	}

	private static bool ContentContainsFence(MessageContent content)
	{
		if (content.IsText)
		{
			var text = content.Text ?? string.Empty;
			// 只看开头 4K，和块路径一致；正文再长也不该为一处围栏把整篇扫一遍。
			return text.AsSpan(0, Math.Min(4096, text.Length)).Contains("```", StringComparison.Ordinal);
		}

		return BlocksContainFence(content.Blocks ?? []);
	}

	private static bool BlocksContainFence(IReadOnlyList<ContentBlock> blocks)
	{
		foreach (var block in blocks)
		{
			if (block is TextContent text && text.Prefix(4096).Contains("```", StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	private static string ContentText(MessageContent content)
	{
		if (content.IsText)
		{
			return content.Text ?? string.Empty;
		}

		return JoinText(content.Blocks ?? []);
	}

	private static string JoinText(IReadOnlyList<ContentBlock> blocks)
	{
		// 单文本块是最常见形状：直接返回原串，免掉 StringBuilder 的扩容与拷贝。
		TextContent? only = null;
		var count = 0;
		var length = 0;
		foreach (var block in blocks)
		{
			if (block is TextContent text)
			{
				only = text;
				count++;
				length += text.TextLength;
			}
		}

		if (count == 0)
		{
			return string.Empty;
		}

		if (count == 1)
		{
			return only!.Text;
		}

		var builder = new StringBuilder(length + count - 1);
		var first = true;
		foreach (var block in blocks)
		{
			if (block is not TextContent text)
			{
				continue;
			}

			if (!first)
			{
				builder.Append('\n');
			}

			builder.Append(text.Text);
			first = false;
		}

		return builder.ToString();
	}

	private static string JoinAll(IReadOnlyList<ContentBlock> blocks)
	{
		if (blocks.Count == 1)
		{
			return blocks[0] switch
			{
				TextContent text => text.Text,
				ThinkingContent thinking => thinking.Thinking,
				_ => string.Empty,
			};
		}

		var length = 0;
		var count = 0;
		foreach (var block in blocks)
		{
			switch (block)
			{
				case TextContent { TextLength: > 0 } text:
					length += text.TextLength;
					count++;
					break;
				case ThinkingContent { ThinkingLength: > 0 } thinking:
					length += thinking.ThinkingLength;
					count++;
					break;
			}
		}

		if (count == 0)
		{
			return string.Empty;
		}

		var builder = new StringBuilder(length + count - 1);
		var first = true;
		foreach (var block in blocks)
		{
			var text = block switch
			{
				TextContent value => value.Text,
				ThinkingContent thinking => thinking.Thinking,
				_ => null,
			};

			if (string.IsNullOrEmpty(text))
			{
				continue;
			}

			if (!first)
			{
				builder.Append('\n');
			}

			builder.Append(text);
			first = false;
		}

		return builder.ToString();
	}
}
