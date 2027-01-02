using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace PiWeft.Ai;

/// 请求前的消息归一化。对应 pi 的 <c>api/transform-messages.ts</c>：
/// 丢弃不属于当前模型的 thinking、跳过失败的助手回合、主动中止的回放保留正文与思考、
/// 为孤儿工具调用补结果、归一工具调用 id，并把不支持图片的模型收到的图片降级为文本。
public static class MessageTransform
{
	private const string UserImagePlaceholder = "(image omitted: model does not support images)";
	private const string ToolImagePlaceholder = "(tool image omitted: model does not support images)";

	public static List<Message> Transform(IReadOnlyList<Message> messages, Model model)
	{
		ArgumentNullException.ThrowIfNull(messages);
		ArgumentNullException.ThrowIfNull(model);

		// 多数请求同模型、id 也合法：表只在真的要归一化时才建，省掉每轮一份哈希表。
		Dictionary<string, string>? toolCallIds = null;
		var transformed = new List<Message>(messages.Count);

		foreach (var message in messages)
		{
			switch (message)
			{
				case UserMessage user:
					transformed.Add(DowngradeUserImages(user, model));
					break;

				case ToolResultMessage result:
					transformed.Add(DowngradeToolImages(result, model, toolCallIds));
					break;

				case AssistantMessage assistant:
					transformed.Add(TransformAssistant(assistant, model, ref toolCallIds));
					break;

				default:
					transformed.Add(message);
					break;
			}
		}

		return ReconcileToolCalls(transformed);
	}

	private static AssistantMessage TransformAssistant(
		AssistantMessage message,
		Model model,
		ref Dictionary<string, string>? toolCallIds)
	{
		// 旧会话/手写消息可能没有 provider/api/model 元数据；此时按当前模型处理，
		// 否则升级后所有历史 thinking 都会被当成“别的模型”丢掉。
		var hasIdentity = message.Provider.Length > 0 || message.Api.Length > 0 || message.Model.Length > 0;
		var sameModel = !hasIdentity ||
			(string.Equals(message.Provider, model.Provider, StringComparison.Ordinal) &&
			 string.Equals(message.Api, model.Api, StringComparison.Ordinal) &&
			 string.Equals(message.Model, model.Id, StringComparison.Ordinal));

		// 同模型且没有要剔除的空思考块：直接返回原消息。
		// 长会话每请求都会跑一遍转换，无改动的克隆是稳定存在的分配。
		if (sameModel && !HasEmptyThinking(message.Content))
		{
			return message;
		}

		var content = new List<ContentBlock>(message.Content.Count);
		foreach (var block in message.Content)
		{
			switch (block)
			{
				case ThinkingContent thinking:
					// 其它模型的 thinking/signature 不可重放；同模型的空思考块也没有价值。
					if (!sameModel)
					{
						continue;
					}

					if (!thinking.Redacted.GetValueOrDefault() &&
						!thinking.HasSignature &&
						!thinking.HasNonWhitespace())
					{
						continue;
					}

					content.Add(thinking);
					break;

				case TextContent text:
					// 只清签名，保留延迟 UTF-8 存储；直接解码成新字符串会让每条历史大正文每轮都多一份 UTF-16。
					content.Add(sameModel ? text : text with { TextSignature = null });
					break;

				case ToolCall call:
				{
					var transformed = call;
					if (!sameModel)
					{
						if (transformed.ThoughtSignature is not null)
						{
							transformed = transformed with { ThoughtSignature = null };
						}

						var normalizedId = NormalizeToolCallId(transformed.Id);
						if (!string.Equals(normalizedId, transformed.Id, StringComparison.Ordinal))
						{
							(toolCallIds ??= new Dictionary<string, string>(StringComparer.Ordinal))[transformed.Id] = normalizedId;
							transformed = transformed with { Id = normalizedId };
						}
					}

					content.Add(transformed);
					break;
				}

				default:
					content.Add(block);
					break;
			}
		}

		return message with { Content = content };
	}

	private static bool HasEmptyThinking(IReadOnlyList<ContentBlock> content)
	{
		for (var index = 0; index < content.Count; index++)
		{
			if (content[index] is ThinkingContent thinking &&
				!thinking.Redacted.GetValueOrDefault() &&
				!thinking.HasSignature &&
				!thinking.HasNonWhitespace())
			{
				return true;
			}
		}

		return false;
	}

	private static UserMessage DowngradeUserImages(UserMessage message, Model model)
	{
		if (model.SupportsImages || message.Content.IsText || message.Content.Blocks is not { Count: > 0 } blocks ||
			!ContainsImage(blocks))
		{
			return message;
		}

		return message with
		{
			Content = MessageContent.FromBlocks(ReplaceImages(blocks, UserImagePlaceholder)),
		};
	}

	private static ToolResultMessage DowngradeToolImages(
		ToolResultMessage message,
		Model model,
		Dictionary<string, string>? toolCallIds)
	{
		var result = message;
		if (!model.SupportsImages && ContainsImage(result.Content))
		{
			result = result with { Content = ReplaceImages(result.Content, ToolImagePlaceholder) };
		}

		if (toolCallIds is not null && toolCallIds.TryGetValue(result.ToolCallId, out var normalizedId))
		{
			result = result with { ToolCallId = normalizedId };
		}

		return result;
	}

	private static List<ContentBlock> ReplaceImages(IReadOnlyList<ContentBlock> blocks, string placeholder)
	{
		var replaced = new List<ContentBlock>(blocks.Count);
		var previousWasPlaceholder = false;

		foreach (var block in blocks)
		{
			if (block is ImageContent)
			{
				if (!previousWasPlaceholder)
				{
					replaced.Add(new TextContent { Text = placeholder });
				}

				previousWasPlaceholder = true;
				continue;
			}

			replaced.Add(block);
			// 延迟正文动辄几十 KB，长度不同就不可能是占位文本，不必解码整段来比。
			previousWasPlaceholder = block is TextContent text &&
				text.TextLength == placeholder.Length &&
				string.Equals(text.Text, placeholder, StringComparison.Ordinal);
		}

		return replaced;
	}

	private static bool ContainsImage(IReadOnlyList<ContentBlock> blocks)
	{
		for (var index = 0; index < blocks.Count; index++)
		{
			if (blocks[index] is ImageContent)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>中止的助手回合重放正文与思考，丢掉没执行完的工具调用；两者都没有时返回 null。</summary>
	private static AssistantMessage? AbortedReplay(AssistantMessage message)
	{
		List<ContentBlock>? replay = null;
		foreach (var block in message.Content)
		{
			switch (block)
			{
				// TextLength 不解码延迟正文：这里只关心有没有字，不把整段 UTF-8 展开。
				case TextContent { TextLength: > 0 } text:
					(replay ??= []).Add(text);
					break;

				// 半截思考跟着重放：同名模型能续上；没签名的由 provider 侧降级成文本。
				case ThinkingContent thinking:
					if (!thinking.Redacted.GetValueOrDefault() &&
						!thinking.HasSignature &&
						!thinking.HasNonWhitespace())
					{
						break;
					}

					(replay ??= []).Add(thinking);
					break;
			}
		}

		return replay is null ? null : message with { Content = replay };
	}

	/// 重放前整理工具调用与结果：跳过 error 助手消息，为没有结果的调用补一条
	/// “No result provided”，并把 system 消息挪到工具结果之后。
	private static List<Message> ReconcileToolCalls(IReadOnlyList<Message> messages)
	{
		var result = new List<Message>(messages.Count);
		var pendingCalls = new List<ToolCall>();
		// 纯文本回合不碰工具配对：结果集与暂存系统消息按需建。
		HashSet<string>? existingResults = null;
		List<Message>? heldSystem = null;

		void ClosePending()
		{
			if (pendingCalls.Count == 0 && heldSystem is not { Count: > 0 })
			{
				return;
			}

			foreach (var call in pendingCalls)
			{
				if (existingResults is not null && existingResults.Contains(call.Id))
				{
					continue;
				}

				result.Add(new ToolResultMessage
				{
					ToolCallId = call.Id,
					ToolName = call.Name,
					Content = [new TextContent { Text = "No result provided" }],
					IsError = true,
					Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
				});
			}

			pendingCalls.Clear();
			existingResults?.Clear();

			if (heldSystem is { Count: > 0 })
			{
				result.AddRange(heldSystem);
				heldSystem.Clear();
			}
		}

		foreach (var message in messages)
		{
			switch (message)
			{
				case AssistantMessage assistant:
					ClosePending();

					// 失败的助手回合可能只包含半截推理或不完整工具调用，不能重放。
					if (assistant.StopReason == StopReason.Error)
					{
						continue;
					}

					// 主动中止的回合重放正文与思考，让「继续生成」接着那半截回答或推理写；
					// 没执行完的工具调用仍然丢掉。
					if (assistant.StopReason == StopReason.Aborted)
					{
						if (AbortedReplay(assistant) is { } replay)
						{
							result.Add(replay);
						}

						continue;
					}

					// 空助手回合没有可回放的内容；Anthropic / Google / Bedrock 会拒绝空 content。
					if (assistant.Content.Count == 0)
					{
						continue;
					}

					// 手写循环：OfType().ToList() 对每个助手回合都建一份列表，长会话每请求几千次。
					foreach (var block in assistant.Content)
					{
						if (block is ToolCall call)
						{
							pendingCalls.Add(call);
						}
					}

					result.Add(assistant);
					break;

				case ToolResultMessage toolResult:
					// 没有待配对的调用时这份 id 不会被任何 ClosePending 查到。
					if (pendingCalls.Count > 0)
					{
						(existingResults ??= new HashSet<string>(StringComparer.Ordinal)).Add(toolResult.ToolCallId);
					}

					result.Add(toolResult);
					break;

				case SystemMessage system:
					if (pendingCalls.Count > 0)
					{
						(heldSystem ??= new List<Message>()).Add(system);
					}
					else
					{
						result.Add(system);
					}

					break;

				case UserMessage:
					// 新的用户回合意味着上一批工具调用已经结束。
					ClosePending();
					result.Add(message);
					break;

				default:
					result.Add(message);
					break;
			}
		}

		ClosePending();
		return result;
	}

	private static string NormalizeToolCallId(string id)
	{
		if (id.Length is > 0 and <= 64 && id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
		{
			return id;
		}

		// .NET 9+ 的 ToHexStringLower 一次成型；旧写法先转大写 hex 再 ToLowerInvariant 会多分配一份字符串。
		var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
		return $"call_{hash[..32]}";
	}
}
