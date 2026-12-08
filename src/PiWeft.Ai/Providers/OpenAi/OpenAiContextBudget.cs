using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiWeft.Ai.Providers.OpenAi;

/// pi 的 <c>clampMaxTokensToContext</c> 轻量版：输入按字符粗估，给输出留 15% 输入余量。
/// OpenRouter 用自己的 tokenizer 计数，输入可能比 provider 估算高十几个百分点；不收敛会在
/// 远未满窗时收到 400，再被误判成上下文溢出。
internal static class OpenAiContextBudget
{
	private const int SafetyTokens = 4096;
	private const int MinOutputWithRatioMargin = 32768;

	public static int? Clamp(Model model, IReadOnlyList<Message> messages, int? requested)
	{
		if (requested is not { } maxTokens || model.ContextWindow <= 0)
		{
			return requested;
		}

		var input = Estimate(messages);
		var margin = Math.Max(SafetyTokens, (int)Math.Ceiling(input * 0.15));
		var room = model.ContextWindow - input - margin;
		if (room < MinOutputWithRatioMargin)
		{
			room = Math.Min(MinOutputWithRatioMargin, model.ContextWindow - input - SafetyTokens);
		}

		return (int)Math.Min(maxTokens, Math.Max(1L, room));
	}

	private static long Estimate(IReadOnlyList<Message> messages)
	{
		// 字符与图片都在这趟里数完：每请求都要过一遍全部历史，多一次遍历就多一次开销。
		long chars = 0;
		long images = 0;
		foreach (var message in messages)
		{
			switch (message)
			{
				case SystemMessage system:
					chars += Transcript.GetText(system).Length;
					if (system.ToolsAdded is { Count: > 0 } tools)
					{
						foreach (var tool in tools)
						{
							chars += tool.Name.Length + tool.Description.Length + tool.ParametersJson.Length;
						}
					}

					break;

				case UserMessage user:
					chars += ContentChars(user.Content, ref images);
					break;

				case AssistantMessage assistant:
					foreach (var block in assistant.Content)
					{
						// ThinkingLength 直接读流式缓冲长度，Thinking 会把整段思考物化成字符串。
						chars += block switch
						{
							TextContent text => text.TextLength,
							ThinkingContent thinking => thinking.ThinkingLength,
							ToolCall call => call.Name.Length + JsonSize(call.Arguments),
							_ => 0,
						};

						if (block is ImageContent)
						{
							images++;
						}
					}

					break;

				case ToolResultMessage result:
					chars += ContentChars(result.Content, ref images);
					break;

				case CustomMessage custom:
					chars += ContentChars(custom.Content, ref images);
					break;
			}
		}

		// 图片无法按字符估：每张按 1024 token 留余量，宁可少请求输出也不要 400。
		return chars / 4 + images * 1024L;
	}

	private static long ContentChars(MessageContent content, ref long images) =>
		content.Blocks is { Count: > 0 } blocks ? ContentChars(blocks, ref images) : content.Text?.Length ?? 0;

	private static long ContentChars(IReadOnlyList<ContentBlock> blocks, ref long images)
	{
		long chars = 0;
		for (var index = 0; index < blocks.Count; index++)
		{
			switch (blocks[index])
			{
				case TextContent text:
					chars += text.TextLength;
					break;

				case ImageContent:
					images++;
					break;
			}
		}

		return chars;
	}

	/// 估算一个 JSON 节点序列化后的字符数，不分配字符串：每个请求都要过一遍全部工具参数与调用参数，
	/// <c>ToJsonString()</c> 会给每个调用分配一份完整副本。
	private static long JsonSize(JsonNode? node) => node switch
	{
		null => 4, // "null"
		JsonValue value => value.GetValueKind() switch
		{
			JsonValueKind.String => 2 + (value.TryGetValue<string>(out var text) ? text.Length : 8),
			JsonValueKind.True or JsonValueKind.False => 5,
			_ => 12, // 数字：按平均长度估
		},
		JsonArray array => 2 + array.Sum(static item => JsonSize(item) + 1),
		JsonObject obj => 2 + obj.Sum(static pair => pair.Key.Length + 4 + JsonSize(pair.Value)),
		_ => 8,
	};
}
