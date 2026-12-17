using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Utils;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Providers.Anthropic;

internal static class AnthropicWire
{
	public static void WriteRequest(
		Utf8JsonWriter writer,
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		ThinkingConfig thinking,
		int maxTokens,
		bool oauth = false,
		bool disablePreferredStrictTools = false,
		bool claudeCodeToolNames = false)
	{
		writer.WriteStartObject();
		writer.WriteString("model", model.Id);
		writer.WriteNumber("max_tokens", maxTokens);
		writer.WriteBoolean("stream", true);

		var systemText = Transcript.GetInitialSystemText(messages);
		var cache = CacheEnabled(model, options);
		// Claude OAuth（sk-ant-oat）要带 Claude Code 身份提示词；官方 API key 不需要。
		if (oauth || !string.IsNullOrWhiteSpace(systemText))
		{
			writer.WritePropertyName("system");
			writer.WriteStartArray();
			if (oauth)
			{
				writer.WriteStartObject();
				writer.WriteString("type", "text");
				writer.WriteString("text", "You are Claude Code, Anthropic's official CLI for Claude.");
				if (cache)
				{
					WriteCacheControl(writer, options);
				}

				writer.WriteEndObject();
			}
			if (!string.IsNullOrWhiteSpace(systemText))
			{
				writer.WriteStartObject();
				writer.WriteString("type", "text");
				writer.WriteString("text", TextSanitizer.SanitizeSurrogates(systemText));
				if (cache)
				{
					WriteCacheControl(writer, options);
				}

				writer.WriteEndObject();
			}
			writer.WriteEndArray();
		}

		// 扩展思考与高版本 Claude 不支持 temperature；Managed effort 模型也一律不发。
		if (options.Temperature is { } temperature &&
			!thinking.Enabled &&
			!ModelCompat.FlagOr(model, "supportsMidConvoEffort", false) &&
			ModelCompat.FlagOr(model, "supportsTemperature", true))
		{
			writer.WriteNumber("temperature", temperature);
		}

		// 工具变化的原生写法：请求级工具列表固定成首条 system 的初始声明，
		// 之后增删以 tool_addition/tool_removal 块挂在 system 消息里，缓存前缀不重写。
		var nativeToolChanges = NativeToolChanges(model, messages);
		var declaredTools = nativeToolChanges ? Transcript.GetInitialTools(messages)! : tools;

		writer.WritePropertyName("messages");
		WriteMessages(writer, messages, options, model, nativeToolChanges, disablePreferredStrictTools, claudeCodeToolNames);

		if (declaredTools.Count > 0)
		{
			var cacheTools = cache && ModelCompat.FlagOr(model, "supportsCacheControlOnTools", true);
			writer.WritePropertyName("tools");
			writer.WriteStartArray();
			for (var index = 0; index < declaredTools.Count; index++)
			{
				WriteToolDefinition(
					writer,
					model,
					declaredTools[index],
					disablePreferredStrictTools,
					cacheTools && index == declaredTools.Count - 1 ? options : null,
					claudeCodeToolNames);
			}

			if (nativeToolChanges)
			{
				// Anthropic 会为中段工具块生成隐藏脚手架；首请求就占住位置，第一次工具变化才不会整段失效。
				WriteDeferredToolPlaceholder(writer);
			}

			writer.WriteEndArray();
		}

		if (thinking.IsAdaptive)
		{
			writer.WritePropertyName("thinking");
			writer.WriteStartObject();
			writer.WriteString("type", "adaptive");
			writer.WriteString("display", "summarized");
			if (ModelCompat.FlagOr(model, "supportsMidConvoEffort", false))
			{
				// 前缀不一致时由服务端丢弃旧 thinking 块，避免历史里残留的签名让整个会话持续 400。
				writer.WritePropertyName("block_binding");
				writer.WriteStartObject();
				writer.WriteString("prefix_mismatch_behavior", "drop_block");
				writer.WriteEndObject();
			}

			writer.WriteEndObject();
			WriteEffort(writer, thinking.Effort);
		}
		else if (thinking.Mode == ThinkingMode.EnabledEffort)
		{
			writer.WritePropertyName("thinking");
			writer.WriteStartObject();
			writer.WriteString("type", "enabled");
			writer.WriteEndObject();
			WriteEffort(writer, thinking.Effort);
		}
		else if (thinking.Enabled)
		{
			writer.WritePropertyName("thinking");
			writer.WriteStartObject();
			writer.WriteString("type", "enabled");
			writer.WriteNumber("budget_tokens", thinking.BudgetTokens);
			writer.WriteEndObject();
		}
		else if (thinking.SendDisabled)
		{
			writer.WritePropertyName("thinking");
			writer.WriteStartObject();
			writer.WriteString("type", "disabled");
			writer.WriteEndObject();
		}

		if (options.Metadata?["user_id"] is JsonValue userId && userId.TryGetValue<string>(out var userIdText))
		{
			writer.WritePropertyName("metadata");
			writer.WriteStartObject();
			writer.WriteString("user_id", userIdText);
			writer.WriteEndObject();
		}

		WriteFallbacks(writer, model);

		if (options.SamplingParams is { Count: > 0 } sampling)
		{
			foreach (var (key, value) in sampling)
			{
				if (value is null)
				{
					continue;
				}

				writer.WritePropertyName(key);
				value.WriteTo(writer);
			}
		}

		writer.WriteEndObject();
	}

	/// Anthropic 只认根部的 <c>type</c>/<c>properties</c>/<c>required</c> 与共享定义：
	/// 根级 <c>anyOf</c>/<c>oneOf</c>/<c>allOf</c> 会直接 400。严格模式发完整 schema，
	/// 普通模式只发根部四个字段（与 pi 的 <c>legacyInputSchema</c> 一致）。
	private static void WriteInputSchema(Utf8JsonWriter writer, JsonObject parameters, bool strict)
	{
		writer.WriteStartObject();
		if (strict)
		{
			foreach (var (key, value) in parameters)
			{
				if (key is "type" or "properties" or "required" or "$defs" or "definitions")
				{
					continue;
				}

				writer.WritePropertyName(key);
				value?.WriteTo(writer);
			}
		}

		writer.WriteString("type", "object");
		writer.WritePropertyName("properties");
		(parameters["properties"] as JsonObject ?? new JsonObject()).WriteTo(writer);
		writer.WritePropertyName("required");
		(parameters["required"] as JsonArray ?? new JsonArray()).WriteTo(writer);
		// pi 1.5.2+：非严格模式也保留根 additionalProperties，模型才会知道是否允许多余参数。
		if (!strict && parameters["additionalProperties"] is { } additionalProperties)
		{
			writer.WritePropertyName("additionalProperties");
			additionalProperties.WriteTo(writer);
		}

		foreach (var key in new[] { "$defs", "definitions" })
		{
			if (parameters[key] is { } definitions)
			{
				writer.WritePropertyName(key);
				definitions.WriteTo(writer);
			}
		}

		writer.WriteEndObject();
	}

	private static bool CacheEnabled(Model model, StreamOptions options) =>
		!DeepSeekCompat.IsDeepSeek(model) &&
		(options.CacheRetention ?? CacheRetentions.Short) != CacheRetentions.None;

	private static void WriteEffort(Utf8JsonWriter writer, string? effort)
	{
		writer.WritePropertyName("output_config");
		writer.WriteStartObject();
		writer.WriteString("effort", effort ?? "high");
		writer.WriteEndObject();
	}

	private static void WriteMessages(
		Utf8JsonWriter writer,
		IReadOnlyList<Message> messages,
		StreamOptions options,
		Model model,
		bool nativeToolChanges,
		bool disablePreferredStrictTools,
		bool claudeCodeToolNames)
	{
		// 会话历史的缓存断点要落在最后一条 user 消息上，否则每轮都把整段历史重算一遍。
		var cacheLast = CacheEnabled(model, options);
		var anchor = LastCacheAnchor(messages);
		var leadingSystemSeen = false;
		writer.WriteStartArray();
		for (var i = 0; i < messages.Count; i++)
		{
			switch (messages[i])
			{
				case SystemMessage system:
					if (!leadingSystemSeen)
					{
						// 首条已由 WriteRequest 写进顶层 system 字段。
						leadingSystemSeen = true;
						break;
					}

					// 中段 system：每轮变化的章节与工具增删就地发，不动开头前缀。
					WriteMidConversationSystem(writer, system, model, nativeToolChanges, disablePreferredStrictTools, claudeCodeToolNames);
					break;

				case UserMessage user:
					WriteUser(writer, user, options, cacheLast && i == anchor);
					break;

				case AssistantMessage assistant:
					WriteAssistant(writer, assistant, model, claudeCodeToolNames);
					break;

				case ToolResultMessage:
				{
					// Anthropic 要求 tool_result 块位于 user 消息中，因此连续的多个结果会合并到一条。
					writer.WriteStartObject();
					writer.WriteString("role", "user");
					writer.WritePropertyName("content");
					writer.WriteStartArray();
					var errorImages = new List<(string Caption, IReadOnlyList<ImageContent> Images)>();
					while (i < messages.Count && messages[i] is ToolResultMessage result)
					{
						var split = SplitErrorImages(result);
						// 断点只能落一个；有后续错误图片时留给最后那张图。
						WriteToolResult(writer, split?.Result ?? result, options, cacheLast && i == anchor && split is null);
						if (split is { } value)
						{
							errorImages.Add((value.Caption, value.Images));
						}

						i++;
					}

					// Anthropic 拒绝错误工具结果里出现图片；把图片放到所有 tool_result 之后。
					var putCache = cacheLast && i - 1 == anchor;
					foreach (var (caption, images) in errorImages)
					{
						writer.WriteStartObject();
						writer.WriteString("type", "text");
						writer.WriteString("text", TextSanitizer.SanitizeSurrogates(caption));
						writer.WriteEndObject();
						for (var imageIndex = 0; imageIndex < images.Count; imageIndex++)
						{
							WriteImage(writer, images[imageIndex], options, putCache && imageIndex == images.Count - 1);
						}
					}

					i--;
					writer.WriteEndArray();
					writer.WriteEndObject();
					break;
				}
			}
		}

		writer.WriteEndArray();
	}

	/// 该模型是否用原生中段工具块声明工具变化。provider 也据此发 inline-tools beta，两处判定必须一致。
	public static bool NativeToolChanges(Model model, IReadOnlyList<Message> messages) =>
		Transcript.GetInitialTools(messages) is { Count: > 0 }
		&& !DeepSeekCompat.IsDeepSeek(model)
		&& ModelCompat.FlagOr(model, "supportsMidConvoSystemMessages", false)
		&& ModelCompat.FlagOr(model, "supportsMidConvoToolChanges", false);

	public static bool SupportsStrictTools(Model model) =>
		!DeepSeekCompat.IsDeepSeek(model) &&
		ModelCompat.FlagOr(model, "supportsStrictTools", false);

	public static bool SupportsEagerToolInputStreaming(Model model) =>
		!DeepSeekCompat.IsDeepSeek(model) &&
		ModelCompat.FlagOr(model, "supportsEagerToolInputStreaming", true);

	private static void WriteMidConversationSystem(
		Utf8JsonWriter writer,
		SystemMessage message,
		Model model,
		bool nativeToolChanges,
		bool disablePreferredStrictTools,
		bool claudeCodeToolNames)
	{
		var text = Transcript.RenderSystemMessageUpdate(message);
		var added = nativeToolChanges ? message.ToolsAdded : null;
		var removed = nativeToolChanges ? message.ToolsRemoved : null;
		if (string.IsNullOrWhiteSpace(text) && (added is null or { Count: 0 }) && (removed is null or { Count: 0 }))
		{
			return;
		}

		// Anthropic 接受 messages 里的 role:system（pi 1.8 同形）。
		writer.WriteStartObject();
		writer.WriteString("role", "system");
		writer.WritePropertyName("content");
		writer.WriteStartArray();
		if (!string.IsNullOrWhiteSpace(text))
		{
			writer.WriteStartObject();
			writer.WriteString("type", "text");
			writer.WriteString("text", TextSanitizer.SanitizeSurrogates(text));
			writer.WriteEndObject();
		}

		if (added is { Count: > 0 } || removed is { Count: > 0 })
		{
			// 同名工具按重定义处理：只报新增，不报删除。
			var redefined = new HashSet<string>(StringComparer.Ordinal);
			foreach (var tool in added ?? [])
			{
				redefined.Add(tool.Name);
			}

			foreach (var removal in removed ?? [])
			{
				if (redefined.Contains(removal.Name))
				{
					continue;
				}

				writer.WriteStartObject();
				writer.WriteString("type", "tool_removal");
				writer.WritePropertyName("tool");
				writer.WriteStartObject();
				writer.WriteString("type", "tool_reference");
				writer.WriteString("name", claudeCodeToolNames ? ClaudeCodeNames.ToClaudeCodeName(removal.Name) : removal.Name);
				writer.WriteEndObject();
				writer.WriteEndObject();
			}

			foreach (var tool in added ?? [])
			{
				writer.WriteStartObject();
				writer.WriteString("type", "tool_addition");
				writer.WritePropertyName("tool");
				writer.WriteStartObject();
				writer.WriteString("type", "tool_definition");
				writer.WritePropertyName("definition");
				WriteToolDefinition(writer, model, tool, disablePreferredStrictTools, null, claudeCodeToolNames);
				writer.WriteEndObject();
				writer.WriteEndObject();
			}
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	/// 写一条工具定义。顶层 tools 与中段 tool_addition 块共用，唯一的差别是缓存断点。
	private static void WriteToolDefinition(
		Utf8JsonWriter writer,
		Model model,
		Tool tool,
		bool disablePreferredStrictTools,
		StreamOptions? cacheOptions,
		bool claudeCodeToolNames = false)
	{
		// Claude 的严格工具要模型目录显式声明（compat.supportsStrictTools），
		// 且只接受 JSON Schema 的一个子集；不满足的工具仍按普通 schema 发。
		var supportsStrictTools = SupportsStrictTools(model);
		var strict =
			disablePreferredStrictTools && ConstrainedSampling.PrefersStrictJsonSchema(tool)
				? null
				: ConstrainedSampling.ResolveStrictJsonSchema(
					tool,
					supportsStrictTools,
					ConstrainedSampling.IsAnthropicStrictUnsupportedKeyword);
		var parameters = ConstrainedSampling.GetJsonSchemaToolParameters(tool, strict);
		writer.WriteStartObject();
		writer.WriteString("name", claudeCodeToolNames ? ClaudeCodeNames.ToClaudeCodeName(tool.Name) : tool.Name);
		writer.WriteString("description", tool.Description);
		if (strict == true)
		{
			writer.WriteBoolean("strict", true);
		}

		// 工具参数一有 delta 就能流出来；不支持的端点由 provider 改发旧版 beta。
		if (SupportsEagerToolInputStreaming(model))
		{
			writer.WriteBoolean("eager_input_streaming", true);
		}

		writer.WritePropertyName("input_schema");
		WriteInputSchema(writer, parameters, strict == true);
		if (cacheOptions is not null)
		{
			WriteCacheControl(writer, cacheOptions);
		}

		writer.WriteEndObject();
	}

	/// 永不激活的占位工具：让 Anthropic 的隐藏脚手架留在缓存前缀里。
	private static void WriteDeferredToolPlaceholder(Utf8JsonWriter writer)
	{
		writer.WriteStartObject();
		writer.WriteString("name", "__pi_deferred_placeholder__");
		writer.WriteString("description", "Reserved placeholder. Never available. Never call it.");
		writer.WritePropertyName("input_schema");
		writer.WriteStartObject();
		writer.WriteString("type", "object");
		writer.WritePropertyName("properties");
		writer.WriteStartObject();
		writer.WriteEndObject();
		writer.WritePropertyName("required");
		writer.WriteStartArray();
		writer.WriteEndArray();
		writer.WriteEndObject();
		writer.WriteBoolean("defer_loading", true);
		writer.WriteEndObject();
	}

	/// 缓存断点落在最后一条 user/tool_result 上：尾部的中段 system 不占断点。
	private static int LastCacheAnchor(IReadOnlyList<Message> messages)
	{
		for (var i = messages.Count - 1; i >= 0; i--)
		{
			if (messages[i] is UserMessage or ToolResultMessage)
			{
				return i;
			}
		}

		return -1;
	}

	private static void WriteUser(Utf8JsonWriter writer, UserMessage message, StreamOptions options, bool cache)
	{
		if (message.Content.IsText)
		{
			if (string.IsNullOrWhiteSpace(message.Content.Text))
			{
				return;
			}

			writer.WriteStartObject();
			writer.WriteString("role", "user");
			if (cache)
			{
				// 字符串 content 放不下 cache_control，得改成单块数组。
				writer.WritePropertyName("content");
				writer.WriteStartArray();
				writer.WriteStartObject();
				writer.WriteString("type", "text");
				writer.WriteString("text", TextSanitizer.SanitizeSurrogates(message.Content.Text));
				WriteCacheControl(writer, options);
				writer.WriteEndObject();
				writer.WriteEndArray();
			}
			else
			{
				writer.WriteString("content", TextSanitizer.SanitizeSurrogates(message.Content.Text));
			}

			writer.WriteEndObject();
			return;
		}

		var blocks = message.Content.Blocks ?? [];
		var renderable = 0;
		foreach (var candidate in blocks)
		{
			if (IsRenderableUserBlock(candidate))
			{
				renderable++;
			}
		}

		if (renderable == 0)
		{
			return;
		}

		writer.WriteStartObject();
		writer.WriteString("role", "user");
		writer.WritePropertyName("content");
		writer.WriteStartArray();
		var written = 0;
		foreach (var block in blocks)
		{
			switch (block)
			{
				case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
					written++;
					writer.WriteStartObject();
					writer.WriteString("type", "text");
					writer.WriteString("text", TextSanitizer.SanitizeSurrogates(text.Text));
					if (cache && written == renderable)
					{
						WriteCacheControl(writer, options);
					}

					writer.WriteEndObject();
					break;
				case ImageContent image:
					written++;
					WriteImage(writer, image, options, cache && written == renderable);
					break;
			}
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	private static bool IsRenderableUserBlock(ContentBlock block) => block switch
	{
		TextContent text => !string.IsNullOrWhiteSpace(text.Text),
		ImageContent => true,
		ThinkingContent => false,
		ToolCall => false,
	};

	private static void WriteAssistant(Utf8JsonWriter writer, AssistantMessage message, Model? model = null, bool claudeCodeToolNames = false)
	{
		var deepSeek = model is not null && DeepSeekCompat.IsDeepSeek(model);
		writer.WriteStartObject();
		writer.WriteString("role", "assistant");
		writer.WritePropertyName("content");
		writer.WriteStartArray();

		foreach (var block in message.Content)
		{
			switch (block)
			{
				case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
					writer.WriteStartObject();
					writer.WriteString("type", "text");
					writer.WriteString("text", TextSanitizer.SanitizeSurrogates(text.Text));
					writer.WriteEndObject();
					break;

				case ThinkingContent { Redacted: true } redacted:
					if (deepSeek)
					{
						// DeepSeek 明确不支持 redacted_thinking；跨模型切换时不能把它发回去。
						break;
					}

					writer.WriteStartObject();
					writer.WriteString("type", "redacted_thinking");
					writer.WriteString("data", redacted.ThinkingSignature ?? string.Empty);
					writer.WriteEndObject();
					break;

				case ThinkingContent thinking:
				{
					var hasSignature = !string.IsNullOrWhiteSpace(thinking.ThinkingSignature);
					if (string.IsNullOrWhiteSpace(thinking.Thinking) && !hasSignature)
					{
						break;
					}

					writer.WriteStartObject();
					if (hasSignature)
					{
						writer.WriteString("type", "thinking");
						writer.WriteString("thinking", TextSanitizer.SanitizeSurrogates(thinking.Thinking));
						writer.WriteString("signature", thinking.ThinkingSignature);
					}
					else if (deepSeek)
					{
						// DeepSeek 的 thinking 历史没有签名，省略字段即可；不能降级成 text。
						writer.WriteString("type", "thinking");
						writer.WriteString("thinking", TextSanitizer.SanitizeSurrogates(thinking.Thinking));
					}
					else if (model is not null && ModelCompat.FlagOr(model, "allowEmptySignature", false))
					{
						// 有的兼容端点照样接受空签名：保留 thinking 块，别降级成纯文本。
						writer.WriteString("type", "thinking");
						writer.WriteString("thinking", TextSanitizer.SanitizeSurrogates(thinking.Thinking));
						writer.WriteString("signature", string.Empty);
					}
					else
					{
						// 被中断的流可能留下没有签名的 thinking 块，此时按纯文本发送。
						writer.WriteString("type", "text");
						writer.WriteString("text", TextSanitizer.SanitizeSurrogates(thinking.Thinking));
					}

					writer.WriteEndObject();
					break;
				}

				case ToolCall call:
					writer.WriteStartObject();
					writer.WriteString("type", "tool_use");
					writer.WriteString("id", call.Id);
					writer.WriteString("name", claudeCodeToolNames ? ClaudeCodeNames.ToClaudeCodeName(call.Name) : call.Name);
					writer.WritePropertyName("input");
					call.Arguments.WriteTo(writer);
					writer.WriteEndObject();
					break;
			}
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	private static void WriteToolResult(
		Utf8JsonWriter writer,
		ToolResultMessage message,
		StreamOptions options,
		bool cache)
	{
		writer.WriteStartObject();
		writer.WriteString("type", "tool_result");
		writer.WriteString("tool_use_id", message.ToolCallId);
		writer.WritePropertyName("content");
		writer.WriteStartArray();
		var total = message.Content.Count;
		for (var index = 0; index < total; index++)
		{
			var block = message.Content[index];
			var putCache = cache && index == total - 1;
			switch (block)
			{
				case TextContent text:
					writer.WriteStartObject();
					writer.WriteString("type", "text");
					writer.WriteString("text", TextSanitizer.SanitizeSurrogates(text.Text));
					if (putCache)
					{
						WriteCacheControl(writer, options);
					}

					writer.WriteEndObject();
					break;
				case ImageContent image:
					WriteImage(writer, image, options, putCache);
					break;
			}
		}

		writer.WriteEndArray();
		writer.WriteBoolean("is_error", message.IsError);
		writer.WriteEndObject();
	}

	/// 把一条助手消息按线上形态写成 <c>messages</c> 数组里的一项，供 message thread 记录前缀。
	public static JsonArray WriteAssistantReply(AssistantMessage message, Model? model = null, bool claudeCodeToolNames = false)
	{
		var bytes = JsonPayload.Write(writer =>
		{
			writer.WriteStartArray();
			WriteAssistant(writer, message, model, claudeCodeToolNames);
			writer.WriteEndArray();
		});

		return JsonNode.Parse(bytes.Span) as JsonArray ?? [];
	}

	private const string ErrorToolImagePlaceholder = "(image attached after the tool results)";

	private static void WriteImage(Utf8JsonWriter writer, ImageContent image, StreamOptions? options = null, bool cache = false)
	{
		writer.WriteStartObject();
		writer.WriteString("type", "image");
		writer.WritePropertyName("source");
		writer.WriteStartObject();
		writer.WriteString("type", "base64");
		writer.WriteString("media_type", image.MimeType);
		PiJsonValue.WriteBase64(writer, "data", image);
		writer.WriteEndObject();
		if (cache && options is not null)
		{
			WriteCacheControl(writer, options);
		}

		writer.WriteEndObject();
	}

	/// 错误工具结果的图片要移到所有 tool_result 之后；这里把图片换成占位文字并带上图片列表。
	private static (ToolResultMessage Result, string Caption, IReadOnlyList<ImageContent> Images)? SplitErrorImages(
		ToolResultMessage message)
	{
		if (!message.IsError)
		{
			return null;
		}

		var images = message.Content.OfType<ImageContent>().ToList();
		if (images.Count == 0)
		{
			return null;
		}

		var content = new List<ContentBlock>(message.Content.Count);
		var previousWasPlaceholder = false;
		foreach (var block in message.Content)
		{
			if (block is ImageContent)
			{
				if (!previousWasPlaceholder)
				{
					content.Add(new TextContent { Text = ErrorToolImagePlaceholder });
				}

				previousWasPlaceholder = true;
				continue;
			}

			content.Add(block);
			previousWasPlaceholder = block is TextContent text &&
				string.Equals(text.Text, ErrorToolImagePlaceholder, StringComparison.Ordinal);
		}

		return (
			message with { Content = content },
			$"Images from the error result of tool call {message.ToolCallId} ({message.ToolName}):",
			images);
	}

	private static void WriteFallbacks(Utf8JsonWriter writer, Model model)
	{
		var fallbacks = ModelCompat.Array(model, "allowedFallbackModels")
			.OfType<JsonObject>()
			.Select(static item => item["model"] is JsonValue value && value.TryGetValue<string>(out var id) ? id : null)
			.Where(static id => id is { Length: > 0 })
			.ToList();
		if (fallbacks.Count == 0)
		{
			return;
		}

		writer.WritePropertyName("fallbacks");
		writer.WriteStartArray();
		foreach (var modelId in fallbacks)
		{
			writer.WriteStartObject();
			writer.WriteString("model", modelId);
			writer.WriteEndObject();
		}

		writer.WriteEndArray();
	}

	private static void WriteCacheControl(Utf8JsonWriter writer, StreamOptions options)
	{
		var retention = options.CacheRetention ?? CacheRetentions.Short;
		if (retention == CacheRetentions.None)
		{
			return;
		}

		writer.WritePropertyName("cache_control");
		writer.WriteStartObject();
		writer.WriteString("type", "ephemeral");
		if (retention == CacheRetentions.Long)
		{
			writer.WriteString("ttl", "1h");
		}

		writer.WriteEndObject();
	}
}
