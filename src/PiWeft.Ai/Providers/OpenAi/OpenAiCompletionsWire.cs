using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Utils;

using PiWeft.Ai.Json;
namespace PiWeft.Ai.Providers.OpenAi;

internal static class OpenAiCompletionsWire
{
	public static void WriteRequest(
		Utf8JsonWriter writer,
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		string? reasoningEffort,
		string? thinkingMode,
		int? maxTokens,
		string? promptCacheKey = null,
		string? promptCacheRetention = null,
		string? level = null)
	{
		var effectiveLevel = level ?? ThinkingLevelResolver.Clamp(model, options.ThinkingLevel ?? ThinkingLevels.Medium);
		var thinkingFormat = ModelCompat.Text(model, "thinkingFormat");
		var mappedEffort = MappedEffort(model, effectiveLevel);
		var thinkingEnabled = model.Reasoning && effectiveLevel != ThinkingLevels.Off;
		writer.WriteStartObject();
		writer.WriteString("model", model.Id);

		if (maxTokens is { } tokens)
		{
			// OpenAI 已用 max_completion_tokens 取代 max_tokens，但多数兼容服务端
			// （vLLM、llama.cpp、DeepSeek 等）仍然只接受 max_tokens。
			var field = UsesMaxCompletionTokens(model) ? "max_completion_tokens" : "max_tokens";
			writer.WriteNumber(field, tokens);
		}

		if (options.Temperature is { } temperature)
		{
			writer.WriteNumber("temperature", temperature);
		}

		WriteThinkingParams(writer, model, options, thinkingFormat, reasoningEffort, thinkingMode, effectiveLevel, mappedEffort, thinkingEnabled, maxTokens);

		if (ModelCompat.FlagOr(model, "supportsStore", false))
		{
			// pi 的 compat.supportsStore 是「能接受 store:false」的开关，多数兼容摘要不支持。
			writer.WriteBoolean("store", false);
		}

		writer.WriteBoolean("stream", true);
		if (ModelCompat.FlagOr(model, "supportsUsageInStreaming", true))
		{
			writer.WritePropertyName("stream_options");
			writer.WriteStartObject();
			writer.WriteBoolean("include_usage", true);
			writer.WriteEndObject();
		}

		if (promptCacheKey is { Length: > 0 })
		{
			writer.WriteString("prompt_cache_key", promptCacheKey);
			if (promptCacheRetention is { Length: > 0 })
			{
				writer.WriteString("prompt_cache_retention", promptCacheRetention);
			}
		}

		if (ModelCompat.FlagOr(model, "zaiToolStream", false) && tools.Count > 0)
		{
			// ZAI 的端点能把工具参数流式送出来，首包不必等整个 arguments 生成完。
			writer.WriteBoolean("tool_stream", true);
		}

		if (!string.Equals(thinkingFormat, "baseten", StringComparison.Ordinal) &&
			ResolveChatTemplateArgs(model, thinkingMode, options.ThinkingLevel) is { } chatTemplateArgs)
		{
			writer.WritePropertyName("chat_template_args");
			chatTemplateArgs.WriteTo(writer);
		}

		// llama.cpp 1.9 起的模板：llama.cpp 报出的 reasoning_effort_levels 决定可选档位，
		// 实际值走 chat_template_kwargs（与 llama-ui 一致），顶层 reasoning_effort 只负责关。
		if (string.Equals(thinkingFormat, "chat-template", StringComparison.Ordinal) &&
			ResolveChatTemplateKwargs(model, options, maxTokens, reasoningEffort is not null) is { } chatTemplateKwargs)
		{
			writer.WritePropertyName("chat_template_kwargs");
			chatTemplateKwargs.WriteTo(writer);
		}

		// OpenRouter 上的 Anthropic 模型能接受 anthropic 风格的 cache_control：透传断点才有缓存读折扣。
		var anthropicCache = UsesAnthropicCacheControl(model, options);

		// 只支持追加工具变化的端点（Kimi 等）：顶层工具固定成折叠后的集合，
		// 后面新增的工具以一条带 tools 的 system 消息追加。
		var additionsMode = ModelCompat.FlagOr(model, "supportsMidConvoSystemMessages", false)
			&& ModelCompat.FlagOr(model, "supportsMidConvoToolAdditions", false);
		var folded = additionsMode ? Transcript.ResolveFoldedTools(messages) : (tools, -1);
		var declaredTools = folded.Item1;

		writer.WritePropertyName("messages");
		WriteMessages(writer, messages, model, anthropicCache ? options : null, folded.Item2);

		if (declaredTools.Count > 0)
		{
			WriteTools(writer, declaredTools, StrictSamplingFor(model), anthropicCache ? options : null);
		}
		else if (ModelCompat.FlagOr(model, "requiresToolsWithToolHistory", false) && HasToolHistory(messages))
		{
			// 老 LiteLLM 这类端点要求有过工具调用的会话仍带 tools 字段，即使为空。
			writer.WritePropertyName("tools");
			writer.WriteStartArray();
			writer.WriteEndArray();
		}

		if (options.Metadata?["toolChoice"] is JsonValue toolChoice && toolChoice.TryGetValue<string>(out var choice))
		{
			writer.WriteString("tool_choice", choice);
		}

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

	internal static void WriteMessages(
		Utf8JsonWriter writer,
		IReadOnlyList<Message> messages,
		Model? model = null,
		StreamOptions? anthropicCache = null,
		int additionsFromSystemIndex = -1)
	{
		var supportsStrictMode = model is not null && StrictSamplingFor(model);
		var systemOrdinal = 0;
		var bridgeAfterToolResult = model is not null &&
			ModelCompat.FlagOr(model, "requiresAssistantAfterToolResult", false);
		var supportsImages = model?.SupportsImages ?? false;
		var lastWasToolResult = false;
		var leadingSystemSeen = false;

		// 断点：首条 system 与最后一条对话消息，中间内容共享前缀就能命中。
		var cacheSystemIndex = -1;
		var cacheTalkIndex = -1;
		if (anthropicCache is not null)
		{
			for (var i = 0; i < messages.Count; i++)
			{
				if (messages[i] is SystemMessage)
				{
					if (cacheSystemIndex < 0)
					{
						cacheSystemIndex = i;
					}
				}
				else
				{
					cacheTalkIndex = i;
				}
			}
		}

		writer.WriteStartArray();
		for (var i = 0; i < messages.Count; i++)
		{
			switch (messages[i])
			{
				case SystemMessage system:
					// 折叠之后的 system 上新增的工具靠"带 tools 的 system 消息"追加（Kimi 等端点）。
					if (additionsFromSystemIndex >= 0 &&
						systemOrdinal >= additionsFromSystemIndex &&
						system.ToolsAdded is { Count: > 0 } addedTools)
					{
						writer.WriteStartObject();
						writer.WriteString("role", "system");
						writer.WritePropertyName("tools");
						WriteToolItems(writer, addedTools, supportsStrictMode);
						writer.WriteEndObject();
					}

					WriteSystem(writer, system, model, leading: !leadingSystemSeen, cache: i == cacheSystemIndex ? anthropicCache : null);
					systemOrdinal++;
					leadingSystemSeen = true;
					lastWasToolResult = false;
					break;

				case UserMessage user:
					if (bridgeAfterToolResult && lastWasToolResult)
					{
						WriteAssistantBridge(writer);
					}

					WriteUser(writer, user, cache: i == cacheTalkIndex ? anthropicCache : null);
					lastWasToolResult = false;
					break;

				case AssistantMessage assistant:
					WriteAssistant(writer, assistant, model, cache: i == cacheTalkIndex ? anthropicCache : null);
					lastWasToolResult = false;
					break;

				case ToolResultMessage:
				{
					// tool 消息只能带文本，图片单独放进紧随其后的 user 消息。工具结果常常
					// 连续出现（并行 read），所以先收集整批再一次性写，避免每个结果各配一条消息。
					var images = new List<ImageContent>();
					while (i < messages.Count && messages[i] is ToolResultMessage result)
					{
						WriteToolResult(writer, result, model, cache: i == cacheTalkIndex ? anthropicCache : null);
						if (supportsImages)
						{
							images.AddRange(result.Content.OfType<ImageContent>());
						}

						i++;
					}

					i--;
					if (images.Count > 0)
					{
						if (bridgeAfterToolResult)
						{
							WriteAssistantBridge(writer);
						}

						WriteToolResultImages(writer, images);
						// 图片消息已经是 user，后面紧跟的 user 消息不必再插桥接。
						lastWasToolResult = false;
					}
					else
					{
						lastWasToolResult = true;
					}

					break;
				}
			}
		}

		writer.WriteEndArray();
	}

	private static void WriteToolResultImages(Utf8JsonWriter writer, IReadOnlyList<ImageContent> images)
	{
		writer.WriteStartObject();
		writer.WriteString("role", "user");
		writer.WritePropertyName("content");
		writer.WriteStartArray();
		writer.WriteStartObject();
		writer.WriteString("type", "text");
		writer.WriteString("text", "Attached image(s) from tool result:");
		writer.WriteEndObject();
		foreach (var image in images)
		{
			writer.WriteStartObject();
			writer.WriteString("type", "image_url");
			writer.WritePropertyName("image_url");
			writer.WriteStartObject();
			PiJsonValue.WriteDataUri(writer, "url", image);
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	private static void WriteAssistantBridge(Utf8JsonWriter writer)
	{
		writer.WriteStartObject();
		writer.WriteString("role", "assistant");
		writer.WriteString("content", "I have processed the tool results.");
		writer.WriteEndObject();
	}

	private static void WriteSystem(
		Utf8JsonWriter writer,
		SystemMessage message,
		Model? model,
		bool leading = true,
		StreamOptions? cache = null)
	{
		// 中段 system 只带章节差量，要按名字渲染成补丁；首条直接拼全文。
		var text = leading ? Transcript.GetText(message) : Transcript.RenderSystemMessageUpdate(message);
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}

		// developer 角色只给推理模型与 OpenAI 官方端点（含兼容代理的 baseUrl）：其余宿主拒绝该角色。
		var supportsDeveloperRole = model is not null && model.Reasoning &&
			ModelCompat.FlagOr(model, "supportsDeveloperRole",
				string.Equals(model.Provider, "openai", StringComparison.Ordinal) ||
				model.BaseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase));
		writer.WriteStartObject();
		writer.WriteString("role", supportsDeveloperRole ? "developer" : "system");
		WriteTextContent(writer, text, cache);
		writer.WriteEndObject();
	}

	private static void WriteUser(Utf8JsonWriter writer, UserMessage message, StreamOptions? cache = null)
	{
		if (message.Content.IsText)
		{
			if (string.IsNullOrWhiteSpace(message.Content.Text))
			{
				return;
			}

			writer.WriteStartObject();
			writer.WriteString("role", "user");
			WriteTextContent(writer, message.Content.Text, cache);
			writer.WriteEndObject();
			return;
		}

		var blocks = message.Content.Blocks ?? [];
		if (!blocks.Any(static b => b is ImageContent || (b is TextContent t && t.HasNonWhitespace())))
		{
			return;
		}

		var lastText = -1;
		if (cache is not null)
		{
			for (var index = 0; index < blocks.Count; index++)
			{
				if (blocks[index] is TextContent text && text.HasNonWhitespace())
				{
					lastText = index;
				}
			}
		}
		writer.WriteStartObject();
		writer.WriteString("role", "user");
		writer.WritePropertyName("content");
		writer.WriteStartArray();
		for (var index = 0; index < blocks.Count; index++)
		{
			var block = blocks[index];
			switch (block)
			{
				case TextContent text when text.HasNonWhitespace():
					writer.WriteStartObject();
					writer.WriteString("type", "text");
					JsonUtf8String.WriteTextProperty(writer, "text", text);
					if (index == lastText)
					{
						WriteAnthropicCacheControl(writer, cache);
					}

					writer.WriteEndObject();
					break;
				case ImageContent image:
					writer.WriteStartObject();
					writer.WriteString("type", "image_url");
					writer.WritePropertyName("image_url");
					writer.WriteStartObject();
					PiJsonValue.WriteDataUri(writer, "url", image);
					writer.WriteEndObject();
					writer.WriteEndObject();
					break;
			}
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	private static void WriteAssistant(
		Utf8JsonWriter writer,
		AssistantMessage message,
		Model? model,
		StreamOptions? cache = null)
	{
		TextContent? onlyText = null;
		var visibleTextCount = 0;
		foreach (var block in message.Content)
		{
			if (block is TextContent text && text.HasNonWhitespace())
			{
				visibleTextCount++;
				if (visibleTextCount == 1)
				{
					onlyText = text;
				}
			}
		}

		var calls = message.Content.OfType<ToolCall>().ToList();
		if (visibleTextCount == 0 && calls.Count == 0)
		{
			return;
		}

		writer.WriteStartObject();
		writer.WriteString("role", "assistant");
		if (onlyText is not null)
		{
			if (visibleTextCount == 1)
			{
				WriteTextContent(writer, onlyText, cache);
			}
			else
			{
				WriteTextContent(
					writer,
					string.Concat(message.Content
						.OfType<TextContent>()
						.Where(static t => t.HasNonWhitespace())
						.Select(static t => t.Text)),
					cache);
			}
		}
		else if (model is not null && ModelCompat.FlagOr(model, "requiresNonNullAssistantContent", false))
		{
			writer.WriteString("content", string.Empty);
		}
		else
		{
			writer.WriteNull("content");
		}

		// 思考回放：签名记着这段思考来自哪个字段（reasoning_content 等），或带着 OpenRouter 的
		// reasoning_details、Copilot 的 reasoning_opaque；按原格式写回，端点才能续上上下文。
		var allThinking = message.Content
			.OfType<ThinkingContent>()
			.Where(static block => block.Redacted != true)
			.ToList();
		var thinking = allThinking.Where(static block => !string.IsNullOrWhiteSpace(block.Thinking)).ToList();
		var replay = CompletionsReasoningReplay.Resolve(allThinking);
		var wroteReasoningField = false;
		if (replay is { Kind: CompletionsReasoningKind.Details, Details: { } details })
		{
			writer.WritePropertyName("reasoning_details");
			details.WriteTo(writer);
		}
		else if (replay is { Kind: CompletionsReasoningKind.Opaque, Opaque: { Length: > 0 } opaque })
		{
			if (replay.Field is { Length: > 0 } field)
			{
				writer.WriteString(
					field,
					TextSanitizer.SanitizeSurrogates(string.Join("\n", thinking.Select(static block => block.Thinking))));
				wroteReasoningField = true;
			}

			writer.WriteString("reasoning_opaque", TextSanitizer.SanitizeSurrogates(opaque));
		}
		else if (replay is { Kind: CompletionsReasoningKind.Field, Field: { Length: > 0 } plainField })
		{
			writer.WriteString(
				plainField,
				TextSanitizer.SanitizeSurrogates(string.Join("\n", thinking.Select(static block => block.Thinking))));
			wroteReasoningField = true;
		}

		if (!wroteReasoningField && model is { Reasoning: true } && RequiresReasoningContent(model))
		{
			// DeepSeek 带工具的请求要求每条助手消息都有 reasoning_content；这一轮没有思考就发空串。
			writer.WriteString("reasoning_content", string.Empty);
		}

		if (calls.Count > 0)
		{
			writer.WritePropertyName("tool_calls");
			writer.WriteStartArray();
			foreach (var call in calls)
			{
				writer.WriteStartObject();
				writer.WriteString("id", call.Id);
				writer.WriteString("type", "function");
				writer.WritePropertyName("function");
				writer.WriteStartObject();
				writer.WriteString("name", call.Name);
				writer.WriteString("arguments", call.Arguments.ToJsonString(PiJson.NodeOptions));
				writer.WriteEndObject();
				writer.WriteEndObject();
			}

			writer.WriteEndArray();
		}

		writer.WriteEndObject();
	}

	private static void WriteToolResult(
		Utf8JsonWriter writer,
		ToolResultMessage message,
		Model? model = null,
		StreamOptions? cache = null)
	{
		TextContent? onlyText = null;
		var textCount = 0;
		var hasVisibleText = false;
		var hasImages = false;
		foreach (var block in message.Content)
		{
			if (block is TextContent text)
			{
				textCount++;
				if (textCount == 1)
				{
					onlyText = text;
				}

				hasVisibleText |= text.HasNonWhitespace();
			}
			else if (block is ImageContent)
			{
				hasImages = true;
			}
		}

		writer.WriteStartObject();
		writer.WriteString("role", "tool");
		writer.WriteString("tool_call_id", message.ToolCallId);
		if (model is not null && message.HasToolName && message.ToolName.Length > 0 &&
			ModelCompat.FlagOr(model, "requiresToolResultName", false))
		{
			writer.WriteString("name", message.ToolName);
		}

		if (onlyText is not null && textCount == 1 && hasVisibleText)
		{
			WriteTextContent(writer, onlyText, cache);
		}
		else if (hasVisibleText)
		{
			WriteTextContent(
				writer,
				string.Join("\n", message.Content.OfType<TextContent>().Select(static t => t.Text)),
				cache);
		}
		else
		{
			WriteTextContent(writer, hasImages ? "(see attached image)" : "(no tool output)", cache);
		}

		writer.WriteEndObject();
	}

	/// 写 thinkingFormat 对应的思考参数；各端点线格式不同，互斥分支避免重复发字段。
	private static void WriteThinkingParams(
		Utf8JsonWriter writer,
		Model model,
		StreamOptions options,
		string? thinkingFormat,
		string? reasoningEffort,
		string? thinkingMode,
		string effectiveLevel,
		string? mappedEffort,
		bool thinkingEnabled,
		int? maxTokens)
	{
		// 只有开关、没有强度档的模型用一个预算字段限制思考长度，避免吃掉整个输出额度。
		if (reasoningEffort is not null && ThinkingTokenBudgetField(model) is { Length: > 0 } budgetField &&
			ThinkingBudget(model, options, maxTokens) is { } budget)
		{
			writer.WriteNumber(budgetField, budget);
		}

		if (model.Reasoning && thinkingFormat == "zai")
		{
			// ZAI 的思考开关用 thinking.type，支持强度时再发 reasoning_effort。
			writer.WritePropertyName("thinking");
			writer.WriteStartObject();
			writer.WriteString("type", thinkingEnabled ? "enabled" : "disabled");
			if (thinkingEnabled) writer.WriteBoolean("clear_thinking", false);
			writer.WriteEndObject();
			if (thinkingEnabled && ModelCompat.FlagOr(model, "supportsReasoningEffort", true) && mappedEffort is not null)
			{
				writer.WriteString("reasoning_effort", mappedEffort);
			}

			return;
		}

		if (model.Reasoning && thinkingFormat == "qwen")
		{
			// Qwen Token Plan 一类网关用 enable_thinking 开关，强度仍走 reasoning_effort。
			writer.WriteBoolean("enable_thinking", thinkingEnabled);
			if (thinkingEnabled && ModelCompat.FlagOr(model, "supportsReasoningEffort", true) && mappedEffort is not null)
			{
				writer.WriteString("reasoning_effort", mappedEffort);
			}

			return;
		}

		if (model.Reasoning && thinkingFormat == "qwen-chat-template")
		{
			writer.WritePropertyName("chat_template_kwargs");
			writer.WriteStartObject();
			writer.WriteBoolean("enable_thinking", thinkingEnabled);
			writer.WriteBoolean("preserve_thinking", true);
			writer.WriteEndObject();
			return;
		}

		if (model.Reasoning && thinkingFormat == "baseten")
		{
			// baseten 的模板变量走 chat_template_args，强度走 reasoning_effort。
			if (ResolveChatTemplateArgs(model, thinkingMode, options.ThinkingLevel) is { } chatTemplateArgs)
			{
				writer.WritePropertyName("chat_template_args");
				chatTemplateArgs.WriteTo(writer);
			}

			if (ModelCompat.FlagOr(model, "supportsReasoningEffort", false) &&
				(thinkingEnabled ? mappedEffort : OffEffort(model)) is { Length: > 0 } effort)
			{
				writer.WriteString("reasoning_effort", effort);
			}

			return;
		}

		if (model.Reasoning && thinkingFormat == "openrouter")
		{
			// OpenRouter 用嵌套 reasoning 对象统一各家的思考强度；关闭时按目录的 off 映射。
			if (thinkingEnabled)
			{
				writer.WritePropertyName("reasoning");
				writer.WriteStartObject();
				writer.WriteString("effort", mappedEffort ?? effectiveLevel);
				writer.WriteEndObject();
			}
			else if (!OffDeclaredAsOmitted(model))
			{
				writer.WritePropertyName("reasoning");
				writer.WriteStartObject();
				writer.WriteString("effort", OffEffort(model) ?? "none");
				writer.WriteEndObject();
			}

			return;
		}

		if (thinkingMode is not null)
		{
			// DeepSeek 的开关与强度是两个字段：type 决定是否思考，reasoning_effort 只管档位。
			// 默认是「开启」，关闭要显式写出来。
			writer.WritePropertyName("thinking");
			writer.WriteStartObject();
			writer.WriteString("type", thinkingMode);
			writer.WriteEndObject();
			if (reasoningEffort is not null && ModelCompat.FlagOr(model, "supportsReasoningEffort", true) && mappedEffort is not null)
			{
				writer.WriteString("reasoning_effort", mappedEffort);
			}

			return;
		}

		if (model.Reasoning && thinkingFormat == "together")
		{
			writer.WritePropertyName("reasoning");
			writer.WriteStartObject();
			writer.WriteBoolean("enabled", thinkingEnabled);
			writer.WriteEndObject();
			if (thinkingEnabled && ModelCompat.FlagOr(model, "supportsReasoningEffort", false) && mappedEffort is not null)
			{
				writer.WriteString("reasoning_effort", mappedEffort);
			}

			return;
		}

		if (model.Reasoning && thinkingFormat == "string-thinking")
		{
			if (thinkingEnabled)
			{
				writer.WriteString("thinking", mappedEffort ?? effectiveLevel);
			}
			else if (!OffDeclaredAsOmitted(model))
			{
				writer.WriteString("thinking", OffEffort(model) ?? "none");
			}

			return;
		}

		if (model.Reasoning && ModelCompat.FlagOr(model, "supportsReasoningEffort", true) &&
			!string.Equals(thinkingFormat, "chat-template", StringComparison.Ordinal))
		{
			if (reasoningEffort is not null)
			{
				writer.WriteString("reasoning_effort", mappedEffort ?? reasoningEffort);
			}
			else if (OffEffort(model) is { Length: > 0 } offEffort)
			{
				// pi：关闭思考且 off 映射是字符串时发 reasoning_effort（如 "none" 或 "off"）。
				writer.WriteString("reasoning_effort", offEffort);
			}
		}
	}

	private static string? MappedEffort(Model model, string level)
	{
		if (level == ThinkingLevels.Off)
		{
			return null;
		}

		return model.ThinkingLevelMap?.TryGetValue(level, out var mapped) == true && mapped is not null
			? mapped
			: level;
	}

	private static bool OffDeclaredAsOmitted(Model model) =>
		model.ThinkingLevelMap?.TryGetValue(ThinkingLevels.Off, out var off) == true && off is null;

	private static string? OffEffort(Model model) =>
		model.ThinkingLevelMap?.TryGetValue(ThinkingLevels.Off, out var off) == true ? off : null;

	/// 这个模型的工具是否带 <c>strict</c>。pi 1.10 起未知端点默认不带
	/// （<c>compat.supportsStrictMode !== true</c> 就不发，参考 commit 890f92088）；
	/// 不认 strict 的中转站看到它会拒绝或把工具调用漏成文本，目录里显式开启的才发。
	private static bool HasToolHistory(IReadOnlyList<Message> messages) =>
		messages.Any(static message => message is ToolResultMessage ||
			(message is AssistantMessage assistant && assistant.Content.Any(static block => block is ToolCall)));

	internal static bool StrictSamplingFor(Model model) => ModelCompat.FlagOr(model, "supportsStrictMode", false);

	internal static void WriteTools(
		Utf8JsonWriter writer,
		IReadOnlyList<Tool> tools,
		bool supportsStrictMode,
		StreamOptions? anthropicCache = null)
	{
		writer.WritePropertyName("tools");
		WriteToolItems(writer, tools, supportsStrictMode, anthropicCache);
	}

	/// 写工具定义数组。顶层 tools 与中段"带 tools 的 system"共用。
	private static void WriteToolItems(
		Utf8JsonWriter writer,
		IReadOnlyList<Tool> tools,
		bool supportsStrictMode,
		StreamOptions? anthropicCache = null)
	{
		writer.WriteStartArray();
		for (var index = 0; index < tools.Count; index++)
		{
			var tool = tools[index];
			var strict = ConstrainedSampling.ResolveStrictJsonSchema(tool, supportsStrictMode);
			writer.WriteStartObject();
			writer.WriteString("type", "function");
			writer.WritePropertyName("function");
			writer.WriteStartObject();
			writer.WriteString("name", tool.Name);
			writer.WriteString("description", tool.Description);
			writer.WritePropertyName("parameters");
			ConstrainedSampling.GetJsonSchemaToolParameters(tool, strict).WriteTo(writer);
			if (supportsStrictMode)
			{
				// 只支持严格模式的端点不必看到这个字段；不支持的端点看到它会直接拒绝。
				writer.WriteBoolean("strict", strict == true);
			}

			writer.WriteEndObject();
			if (anthropicCache is not null && index == tools.Count - 1)
			{
				// 断点落在最后一个工具上：之前的工具定义共享同一段前缀。
				WriteAnthropicCacheControl(writer, anthropicCache);
			}

			writer.WriteEndObject();
		}

		writer.WriteEndArray();
	}

	/// 该端点是否接受 anthropic 风格的 cache_control（OpenRouter 上的 Anthropic 模型）。
	internal static bool UsesAnthropicCacheControl(Model model, StreamOptions options) =>
		string.Equals(ModelCompat.Text(model, "cacheControlFormat"), "anthropic", StringComparison.Ordinal) &&
		(options.CacheRetention ?? CacheRetentions.Short) != CacheRetentions.None;

	/// 文本内容。要带缓存断点时写成单块数组，字符串形式放不下 cache_control。
	private static void WriteTextContent(Utf8JsonWriter writer, string text, StreamOptions? cache)
	{
		if (cache is null)
		{
			writer.WriteString("content", TextSanitizer.SanitizeSurrogates(text));
			return;
		}

		writer.WritePropertyName("content");
		writer.WriteStartArray();
		writer.WriteStartObject();
		writer.WriteString("type", "text");
		writer.WriteString("text", TextSanitizer.SanitizeSurrogates(text));
		WriteAnthropicCacheControl(writer, cache);
		writer.WriteEndObject();
		writer.WriteEndArray();
	}

	private static void WriteTextContent(Utf8JsonWriter writer, TextContent text, StreamOptions? cache)
	{
		if (cache is null)
		{
			JsonUtf8String.WriteTextProperty(writer, "content", text);
			return;
		}

		writer.WritePropertyName("content");
		writer.WriteStartArray();
		writer.WriteStartObject();
		writer.WriteString("type", "text");
		JsonUtf8String.WriteTextProperty(writer, "text", text);
		WriteAnthropicCacheControl(writer, cache);
		writer.WriteEndObject();
		writer.WriteEndArray();
	}

	private static void WriteAnthropicCacheControl(Utf8JsonWriter writer, StreamOptions? options = null)
	{
		var retention = options?.CacheRetention ?? CacheRetentions.Short;
		writer.WritePropertyName("cache_control");
		writer.WriteStartObject();
		writer.WriteString("type", "ephemeral");
		if (retention == CacheRetentions.Long)
		{
			writer.WriteString("ttl", "1h");
		}

		writer.WriteEndObject();
	}

	/// <c>compat.chatTemplateArgs</c> 里的 <c>$var</c> 占位按当前思考状态展开；<c>omitWhenOff</c> 在关闭时不发。
	private static JsonObject? ResolveChatTemplateArgs(Model model, string? thinkingMode, string? thinkingLevel)
	{
		if (model.Compat?["chatTemplateArgs"] is not JsonObject templateArgs)
		{
			return null;
		}

		var thinkingEnabled = !string.Equals(thinkingMode, "disabled", StringComparison.Ordinal) &&
			!string.Equals(thinkingLevel, "off", StringComparison.OrdinalIgnoreCase);
		var resolved = new JsonObject();
		foreach (var (key, value) in templateArgs)
		{
			if (value is JsonObject spec)
			{
				var varName = spec["$var"] is JsonValue varValue && varValue.TryGetValue<string>(out var name) ? name : null;
				if (varName is not null)
				{
					if (spec["omitWhenOff"] is JsonValue omit && omit.TryGetValue<bool>(out var omitWhenOff) && omitWhenOff && !thinkingEnabled)
					{
						continue;
					}

					if (string.Equals(varName, "thinking.enabled", StringComparison.Ordinal))
					{
						resolved[key] = thinkingEnabled;
					}

					continue;
				}
			}

			resolved[key] = value?.DeepClone();
		}

		return resolved.Count > 0 ? resolved : null;
	}

	/// <c>compat.chatTemplateKwargs</c> 同样支持 <c>$var</c>；<c>thinking.effort</c> 取映射后的档位，
	/// 关闭且映射没给值时省略该项。
	private static JsonObject? ResolveChatTemplateKwargs(
		Model model,
		StreamOptions options,
		int? maxTokens,
		bool thinkingEnabled)
	{
		if (model.Compat?["chatTemplateKwargs"] is not JsonObject templateKwargs)
		{
			return null;
		}

		var level = ThinkingLevelResolver.Clamp(model, options.ThinkingLevel ?? ThinkingLevels.Medium);
		var mappedEffort = model.ThinkingLevelMap?.TryGetValue(level, out var mapped) == true ? mapped : level;
		var budget = ThinkingBudget(model, options, maxTokens);
		var resolved = new JsonObject();
		foreach (var (key, value) in templateKwargs)
		{
			if (value is JsonObject spec)
			{
				if (!thinkingEnabled && spec["omitWhenOff"] is JsonValue omit && omit.TryGetValue<bool>(out var omitWhenOff) && omitWhenOff)
				{
					continue;
				}

				var varName = spec["$var"] is JsonValue varValue && varValue.TryGetValue<string>(out var name) ? name : null;
				if (varName is not null)
				{
					if (string.Equals(varName, "thinking.enabled", StringComparison.Ordinal))
					{
						resolved[key] = thinkingEnabled;
						continue;
					}

					if (string.Equals(varName, "thinking.budget", StringComparison.Ordinal) && budget is { } capped)
					{
						resolved[key] = capped;
						continue;
					}

					if (string.Equals(varName, "thinking.effort", StringComparison.Ordinal) && mappedEffort is not null)
					{
						resolved[key] = mappedEffort;
						continue;
					}

					continue;
				}
			}

			resolved[key] = value?.DeepClone();
		}

		return resolved.Count > 0 ? resolved : null;
	}

	/// 思考档对应的预算，按 maxTokens 留下答话空间。没有开启思考时返回 null。
	private static int? ThinkingBudget(Model model, StreamOptions options, int? maxTokens)
	{
		var level = ThinkingLevelResolver.Clamp(model, options.ThinkingLevel ?? ThinkingLevels.Medium);
		if (string.Equals(level, ThinkingLevels.Off, StringComparison.Ordinal)) return null;
		var budget = options.ThinkingBudgets?.TryGetValue(level, out var custom) == true && custom > 0
			? custom
			: Anthropic.AnthropicProvider.BudgetFor(level, options.ThinkingBudgets);
		var ceiling = maxTokens ?? model.MaxTokens;
		var clamped = Math.Min(budget, Math.Max(0, ceiling - 1024));
		return clamped > 0 ? clamped : null;
	}

	/// <c>thinkingTokenBudgetField</c> 或旧布尔键 <c>supportsThinkingTokenBudget</c> 指定的预算字段。
	private static string? ThinkingTokenBudgetField(Model model) =>
		ModelCompat.Text(model, "thinkingTokenBudgetField") is { Length: > 0 } field
			? field
			: ModelCompat.FlagOr(model, "supportsThinkingTokenBudget", false) ? "thinking_token_budget" : null;

	internal static bool UsesMaxCompletionTokens(Model model) =>
		ModelCompat.Text(model, "maxTokensField") is { Length: > 0 } field
			? string.Equals(field, "max_completion_tokens", StringComparison.Ordinal)
			: model.BaseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase);


	internal static bool RequiresReasoningContent(Model model) =>
		model.Compat?["requiresReasoningContentOnAssistantMessages"] is JsonValue flag &&
		flag.TryGetValue<bool>(out var required) &&
		required;
}
