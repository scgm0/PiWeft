using System.Runtime.CompilerServices;
using System.Text;
using PiWeft.Ai.Json;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai;

/// 各 provider 共用的会话记录辅助方法。provider 会依据回放状态重建开头的 system 消息，
/// 因此每次流式请求都只携带一条 system 消息。
public static class Transcript
{
	/// 把 <see cref="Context.SystemPrompt"/> 与 <see cref="Context.Tools"/> 折叠进消息列表，
	/// 并把所有 system 消息合并成开头的一条。其余消息保持原有顺序。
	/// 模型声明 <c>supportsMidConvoSystemMessages</c> 时，只有第一条 system 参与折叠，
	/// 其后的 system 留在原位：会话层把每轮变化的章节放在那里，开头前缀因此逐字节不变。
	/// 不支持中段 system 的模型（以及协议不能就地渲染的）把章节发成 <c>system-reminder</c>
	/// 用户消息，工具增删合并进开头声明。拼进开头等于每轮重写整个前缀。
	public static List<Message> Normalize(Context context, Model? model = null)
	{
		ArgumentNullException.ThrowIfNull(context);

		var midConvo = model is { } compatModel
			&& SupportsMidConvoSystem(compatModel.Api)
			&& ModelCompat.FlagOr(compatModel, "supportsMidConvoSystemMessages", false);
		var source = model is null ? context.Messages : MessageTransform.Transform(context.Messages, model);
		// 只有一段文本时直接复用原字符串：每轮把几十 KB 的 system prompt 再复制一遍不划算。
		// 需要拼接多段时才落到 StringBuilder。
		string? promptText = string.IsNullOrEmpty(context.SystemPrompt) ? null : context.SystemPrompt;
		StringBuilder? promptBuilder = null;
		void AppendPrompt(string text)
		{
			if (text.Length == 0)
			{
				return;
			}

			if (promptBuilder is not null)
			{
				promptBuilder.Append("\n\n").Append(text);
				return;
			}

			if (promptText is null)
			{
				promptText = text;
				return;
			}

			promptBuilder = new StringBuilder(promptText);
			promptBuilder.Append("\n\n").Append(text);
			promptText = null;
		}

		// 多数请求没有章节：字典按需建，省掉每次归一化的一份空表。
		Dictionary<string, string?>? sections = null;
		IReadOnlyList<Tool>? tools = context.Tools;

		// 多留一格：head 要插在最前面，容量不够会整份扩容复制一遍。
		var rest = new List<Message>(source.Count + 1);
		// Context.SystemPrompt 就是开头那一份：它非空时，消息里第一条 system 已经算中段，
		// 否则中段章节会被当成首条折进开头，工具差量也会顶掉冻结的初始全集。
		var leadingSeen = promptText is not null;
		IReadOnlyList<Tool>? leadingTools = null;
		// 折叠路径上中段 system 去不了原位，它们的工具增删得叠进开头。按需建：多数请求只有一条 system。
		// 容器与 Transcript.GetTools 一致，两处重放出的顺序才对得上。
		Dictionary<string, Tool>? folded = null;
		foreach (var message in source)
		{
			if (message is SystemMessage system)
			{
				if (midConvo && leadingSeen)
				{
					// 中段 system 逐条保留：折叠成文本会丢掉章节名，provider 就无法渲染成补丁。
					rest.Add(system);
					continue;
				}

				if (!midConvo && leadingSeen)
				{
					if (system.ToolsRemoved is { Count: > 0 } removedTools)
					{
						folded ??= new Dictionary<string, Tool>(StringComparer.Ordinal);
						foreach (var removed in removedTools)
						{
							folded.Remove(removed.Name);
						}
					}

					if (system.ToolsAdded is { Count: > 0 } declared)
					{
						folded ??= new Dictionary<string, Tool>(StringComparer.Ordinal);
						foreach (var tool in declared)
						{
							folded[tool.Name] = tool;
						}
					}

					if (AddFoldedSystem(rest, system, model) is { } foldedText)
					{
						AppendPrompt(foldedText);
					}

					continue;
				}

				leadingSeen = true;
				if (system.ToolsRemoved is { Count: > 0 } removedOnHead)
				{
					folded ??= new Dictionary<string, Tool>(StringComparer.Ordinal);
					foreach (var removed in removedOnHead)
					{
						folded.Remove(removed.Name);
					}
				}

				if (system.ToolsAdded is { Count: > 0 } declaredOnHead)
				{
					if (midConvo)
					{
						// 首条的声明是冻结的初始集合；合并后的首条要保留它，不能换成当前工具集。
						leadingTools = declaredOnHead;
					}
					else
					{
						folded ??= new Dictionary<string, Tool>(StringComparer.Ordinal);
						foreach (var tool in declaredOnHead)
						{
							folded[tool.Name] = tool;
						}
					}
				}

				AppendPrompt(GetText(system));

				if (system.Sections is { Count: > 0 } systemSections)
				{
					sections ??= new Dictionary<string, string?>(StringComparer.Ordinal);
					foreach (var (name, value) in systemSections)
					{
						// null 表示删除章节，不能留成键值都存在的 null。
						if (value is null)
						{
							sections.Remove(name);
						}
						else
						{
							sections[name] = value;
						}
					}
				}

				if (system.ToolsAdded is { Count: > 0 } added && tools is not { Count: > 0 })
				{
					// 只在调用方没给工具集时用声明兜底：首条 system 的声明是冻结的初始集合，
					// 覆盖当前集合会让后来新增的工具发不出去。
					tools = added;
				}

				continue;
			}

			rest.Add(message);
		}

		if (promptText is not null || promptBuilder is not null || sections is { Count: > 0 } || (tools is { Count: > 0 }))
		{
			// 直接插在 rest 前面，不再复制一份：一万八千条消息的会话上，这一份列表就是 144 KB。
			rest.Insert(0, new SystemMessage
			{
				// 章节已经拼进 Content：这里再留 Sections，provider 取初始系统文本时会再追加一遍，
				// 同一段提示词发两遍（占 token 也可能让模型看到重复规则）。
				Content = MessageContent.FromText(promptBuilder is not null ? promptBuilder.ToString() : promptText ?? string.Empty),
				// folded 非空说明有声明可重放（可能全删完）；否则用调用方给的当前工具集或首条声明兜底。
				ToolsAdded = folded is not null
					? (folded.Count > 0 ? [.. folded.Values] : null)
					: leadingTools ?? (tools is { Count: > 0 } ? tools : null),
				Timestamp = rest.Count > 0 ? rest[0].Timestamp : 0,
			});
		}

		return rest;
	}

	/// 折叠模型拿不到中段 system：能接受连续 user 的协议把章节发成 <c>system-reminder</c> 并追加到
	/// <paramref name="rest"/>，返回 null；只有不知道协议（<paramref name="model"/> 为空）时才把文本返回给开头提示词。
	private static string? AddFoldedSystem(List<Message> rest, SystemMessage system, Model? model)
	{
		var text = RenderFoldedSystemText(system);
		if (text.Length == 0)
		{
			return null;
		}

		if (model is not null && SupportsSystemReminder(model.Api))
		{
			rest.Add(new UserMessage
			{
				Content = MessageContent.FromText(RenderSystemReminder(text)),
				Timestamp = system.Timestamp,
			});
			return null;
		}

		return text;
	}

	/// 折叠路径上的章节文本：正文之后按序补上撤回说明。
	/// 撤回在 wire 上表现为 <c>sections[name] = null</c>，只取正文的话模型根本不知道那一节没了。
	private static string RenderFoldedSystemText(SystemMessage system)
	{
		var text = GetText(system);
		if (system.Sections is not { Count: > 0 } sections)
		{
			return text;
		}

		var builder = new StringBuilder(text);
		foreach (var (name, value) in sections)
		{
			if (value is not null)
			{
				continue;
			}

			if (builder.Length > 0)
			{
				builder.Append("\n\n");
			}

			// 与 deepseek-harness 的 retirement 通知同一句，模型能看懂「早先那套不再适用」。
			builder.Append("The earlier instructions from \"").Append(name).Append("\" no longer apply.");
		}

		return builder.ToString();
	}

	/// 中段章节在不能就地发 system 的协议上的形态，与 deepseek-harness 的 <c>system-reminder</c> 同形。
	/// 内容里的结束标签要转义，否则章节文本能提前闭合标记。
	internal static string RenderSystemReminder(string text) =>
		"<system-reminder>\n" +
		text.Replace("</system-reminder>", "<\\/system-reminder>", StringComparison.Ordinal) +
		"\n</system-reminder>";

	/// 能保住开头提示词不变的协议：章节作为提醒消息夹在历史里发。
	/// Bedrock Converse 要求 user/assistant 严格交替，wire 会把提醒并进相邻的 user 消息。
	private static bool SupportsSystemReminder(string api) => api is
		"anthropic-messages" or "openai-completions" or "openai-responses" or
		"openai-codex-responses" or "azure-openai-responses" or
		"google-generative-ai" or "google-vertex" or "mistral-conversations" or
		"bedrock-converse-stream";

	/// 中段 system 的渲染文本：章节变化带上名字，模型才能与开头提示词里的章节对上。
	/// 与 pi 的 <c>renderSystemMessageUpdate</c> 同形。
	public static string RenderSystemMessageUpdate(SystemMessage message)
	{
		var parts = new List<string>();
		if (!string.IsNullOrEmpty(message.Text))
		{
			parts.Add(message.Text);
		}

		if (message.Sections is { Count: > 0 } sections)
		{
			foreach (var (name, value) in sections)
			{
				parts.Add(value is null
					? $"Removed system prompt section \"{name}\"."
					: $"Updated system prompt section \"{name}\":\n\n{value}");
			}
		}

		return string.Join("\n\n", parts);
	}

	/// 能就地渲染中段 system 的线上协议。其余（Bedrock、Gemini、Mistral）只能折叠，
	/// 数据里的标记再真也发不出去，所以判定还要看 api。
	/// <para>新增 provider 时必须在这里表态：漏掉一行不会报错，只会静默折叠，
	/// 章节与工具差量全进开头，每轮重写前缀。</para>
	private static bool SupportsMidConvoSystem(string api) => api is
		"anthropic-messages" or "openai-completions" or "openai-responses" or
		"openai-codex-responses" or "azure-openai-responses";

	public static string GetText(SystemMessage message)
	{
		if (message.Sections is not { Count: > 0 } sections)
		{
			return message.Text;
		}

		// 系统提示每请求读一次，拼接结果是几十 KB：按实例缓存。
		// 用弱表而不是 record 字段：`with` 复制出来的检查点快照不该继承旧文本，
		// 新实例是新 key，自然重新拼。
		if (SystemTextCache.TryGetValue(message, out var cached))
		{
			return cached;
		}

		var builder = new StringBuilder(message.Text);
		foreach (var (_, value) in sections)
		{
			if (string.IsNullOrEmpty(value))
			{
				continue;
			}

			if (builder.Length > 0)
			{
				builder.Append("\n\n");
			}

			builder.Append(value);
		}

		var text = builder.ToString();
		SystemTextCache.AddOrUpdate(message, text);
		return text;
	}

	private static readonly ConditionalWeakTable<SystemMessage, string> SystemTextCache = new();

	/// 序列化前的请求体大小预估。图片以 base64 存在，字符数就是 UTF8 字节数；
	/// 按它预分配缓冲，大图请求不必反复翻倍扩容。
	public static int EstimateRequestBytes(IReadOnlyList<Message> messages, IReadOnlyList<Tool>? tools = null)
	{
		long total = 4096;
		foreach (var message in messages)
		{
			switch (message)
			{
				case UserMessage user:
					total += user.Content.IsText
						? EstimateText(user.Content.Text)
						: EstimateBlocks(user.Content.Blocks);
					break;

				case AssistantMessage assistant:
					foreach (var block in assistant.Content)
					{
						total += block switch
						{
							TextContent text => EstimateTextContent(text),
							ThinkingContent thinking => EstimateTextLength(thinking.ThinkingLength),
							ToolCall => 512,
							_ => 64,
						};
					}

					break;

				case ToolResultMessage result:
					total += EstimateBlocks(result.Content);
					break;

				case CustomMessage custom:
					total += custom.Content.IsText
						? EstimateText(custom.Content.Text)
						: EstimateBlocks(custom.Content.Blocks);
					break;

				case SystemMessage system:
					// 中段 system 只带章节、正文为空：按渲染后的文本估，否则缓冲区会估小一半。
					total += system.Sections is { Count: > 0 }
						? EstimateText(GetText(system))
						: system.Content.IsText
							? EstimateText(system.Content.Text)
							: EstimateBlocks(system.Content.Blocks);
					// 中段 system 的工具声明不在 tools 参数里（那里只装首条那份）。
					if (system.ToolsAdded is { Count: > 0 } declaredTools)
					{
						total += declaredTools.Count * 2048L;
					}

					break;
			}
		}

		if (tools is { Count: > 0 })
		{
			// 工具 schema 是节点树，遍历统计比直接序列化还贵；按每个 2 KB 的实测上限估。
			total += tools.Count * 2048;
		}

		// 这个值只用来预分配缓冲。累计成 long 再封顶：历史里几张大图就能让 int 溢出成负数，
		// 而超过上限的请求本来就发不出去，按估算值申请只是白占内存。
		return (int)Math.Min(total, MaxEstimateBytes);
	}

	private const int MaxEstimateBytes = 512 * 1024 * 1024;

	// 宁可高估：扩一次容就要整块拷贝，比多分配几百字节贵得多。
	private static int EstimateText(string? text) => text is null ? 0 : text.Length * 2 + 16;

	private static int EstimateTextLength(int length) => length * 2 + 16;

	// 延迟正文知道 UTF-8 字节数，按实际转义后长度预估；缓存避免每轮重扫几十 MB。
	// 48 覆盖每条消息里正文之外的字段名、类型与标点：600 行实测单行约 62 字节，块开销另有 32。
	private const int DeferredEstimateSlack = 48;
	private static readonly ConditionalWeakTable<TextContent, StrongBox<int>> DeferredEstimateCache = new();

	private static int EstimateTextContent(TextContent text)
	{
		if (text.IsTextDeferred)
		{
			if (DeferredEstimateCache.TryGetValue(text, out var cached))
			{
				return cached.Value;
			}

			if (text.TryGetUtf8(out var utf8) && !JsonUtf8String.NeedsStringPath(utf8))
			{
				var estimate = JsonUtf8String.DirectEncodedLength(utf8) + DeferredEstimateSlack;
				DeferredEstimateCache.AddOrUpdate(text, new StrongBox<int>(estimate));
				return estimate;
			}
		}

		return EstimateTextLength(text.TextLength);
	}

	private static int EstimateBlocks(IReadOnlyList<ContentBlock>? blocks)
	{
		if (blocks is not { Count: > 0 })
		{
			return 0;
		}

		var total = 32;
		foreach (var block in blocks)
		{
			total += block switch
			{
				ImageContent image => image.DataLength + 64,
				TextContent text => EstimateTextContent(text),
				ThinkingContent thinking => EstimateTextLength(thinking.ThinkingLength),
				ToolCall => 512,
				_ => 64,
			};
		}

		return total;
	}

	/// 只支持"追加"工具变化的端点（Kimi 等）：把最后一条非纯新增的 system 之前的声明折叠进顶层工具，
	/// 之后的工具只在该条 system 上追加。同名重定义按非纯新增处理。
	public static (IReadOnlyList<Tool> Tools, int FoldedSystemMessages) ResolveFoldedTools(
		IReadOnlyList<Message> messages)
	{
		var systems = messages.OfType<SystemMessage>().ToList();
		var declared = new HashSet<string>(StringComparer.Ordinal);
		var lastNonAdditive = -1;
		for (var index = 0; index < systems.Count; index++)
		{
			var message = systems[index];
			if (message.ToolsRemoved is { Count: > 0 })
			{
				lastNonAdditive = index;
			}

			foreach (var tool in message.ToolsAdded ?? [])
			{
				if (!declared.Add(tool.Name))
				{
					lastNonAdditive = index;
				}
			}
		}

		var folded = Math.Max(systems.Count > 0 ? 1 : 0, lastNonAdditive + 1);
		var head = new List<Message>(folded);
		for (var index = 0; index < folded; index++)
		{
			head.Add(systems[index]);
		}

		return (GetTools(head), folded);
	}

	/// <summary>合并所有 system 消息得到当前的工具集：后出现的 ToolsRemoved 删除后出现的 ToolsAdded 添加。</summary>
	public static IReadOnlyList<Tool> GetTools(IReadOnlyList<Message> messages) =>
		CollectTools([messages]);

	/// 分段合并：调用方手里本来就有几段消息（例如历史加本轮待发），不必先拼成一个数组。
	/// <c>params ReadOnlySpan</c> 让这段只落在栈上。
	public static IReadOnlyList<Tool> GetTools(params ReadOnlySpan<IReadOnlyList<Message>> segments)
	{
		// 单段且走的是上面那个重载时不会到这里；这里兜住空调用。
		if (segments.Length == 1)
		{
			return GetTools(segments[0]);
		}

		return CollectTools(segments);
	}

	private static IReadOnlyList<Tool> CollectTools(ReadOnlySpan<IReadOnlyList<Message>> segments)
	{
		var tools = new Dictionary<string, Tool>(StringComparer.Ordinal);
		foreach (var messages in segments)
		{
			foreach (var message in messages)
			{
				if (message is not SystemMessage system)
				{
					continue;
				}

				if (system.ToolsRemoved is { Count: > 0 } removed)
				{
					foreach (var tool in removed)
					{
						tools.Remove(tool.Name);
					}
				}

				if (system.ToolsAdded is { Count: > 0 } added)
				{
					foreach (var tool in added)
					{
						tools[tool.Name] = tool;
					}
				}
			}
		}

		return [.. tools.Values];
	}

	/// 把所有 system 消息重放成一条：正文按顺序拼接，sections 按名字覆盖（null 删除），
	/// 工具按增删顺序合并。压缩的检查点用它保存当时的完整提示词状态。
	public static SystemMessage? GetCurrentSystemMessage(IReadOnlyList<Message> messages)
	{
		var content = new List<string>();
		var sections = new Dictionary<string, string?>(StringComparer.Ordinal);
		long? timestamp = null;
		var found = false;
		foreach (var message in messages)
		{
			if (message is not SystemMessage system)
			{
				continue;
			}

			found = true;
			timestamp ??= system.Timestamp;
			var text = GetText(system);
			if (text.Length > 0)
			{
				content.Add(text);
			}

			if (system.Sections is { Count: > 0 } systemSections)
			{
				foreach (var (name, value) in systemSections)
				{
					if (value is null)
					{
						sections.Remove(name);
					}
					else
					{
						sections[name] = value;
					}
				}
			}
		}

		var tools = GetTools(messages);
		if (!found && tools.Count == 0)
		{
			return null;
		}

		return new SystemMessage
		{
			Content = MessageContent.FromText(string.Join("\n\n", content)),
			Sections = sections.Count > 0 ? sections : null,
			ToolsAdded = tools.Count > 0 ? tools : null,
			Timestamp = timestamp ?? 0,
		};
	}

	/// 首条 system 声明过的工具全集。pi 用它在工具变化时固定请求级工具列表，
	/// 后续增删只发 <c>tool_addition</c>/<c>tool_removal</c> 块。
	public static IReadOnlyList<Tool>? GetInitialTools(IReadOnlyList<Message> messages)
	{
		foreach (var message in messages)
		{
			if (message is SystemMessage system)
			{
				return system.ToolsAdded;
			}
		}

		return null;
	}

	public static string GetInitialSystemText(IReadOnlyList<Message> messages)
	{
		foreach (var message in messages)
		{
			if (message is SystemMessage system)
			{
				return GetText(system);
			}
		}

		return string.Empty;
	}
}
