using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Utils;

using PiWeft.Ai.Json;
namespace PiWeft.Ai.Providers.OpenAi;

internal static class OpenAiResponsesWire
{
	public static void WriteRequest(
		Utf8JsonWriter writer,
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		string? reasoningEffort,
		int? maxOutputTokens,
		string? modelNameOverride = null,
		bool store = false,
		string? promptCacheKey = null,
		string? promptCacheRetention = null,
		JsonObject? promptCacheOptions = null,
		bool supportsStrictMode = false,
		bool systemPromptAsInputItem = false,
		string? configurationUpdateEffort = null)
	{
		writer.WriteStartObject();
		// Azure 使用的是部署名，它通常等于模型 id，但并不总是。
		writer.WriteString("model", modelNameOverride ?? model.Id);
		writer.WriteBoolean("stream", true);

		if (!store)
		{
			// ChatGPT Codex 后端拒绝存储响应。
			writer.WriteBoolean("store", false);
		}

		if (promptCacheKey is { Length: > 0 })
		{
			writer.WriteString("prompt_cache_key", promptCacheKey);
		}

		if (promptCacheRetention is { Length: > 0 })
		{
			writer.WriteString("prompt_cache_retention", promptCacheRetention);
		}

		if (promptCacheOptions is { Count: > 0 })
		{
			writer.WritePropertyName("prompt_cache_options");
			promptCacheOptions.WriteTo(writer);
		}

		var systemPrompt = Transcript.GetInitialSystemText(messages);
		if (!systemPromptAsInputItem && !string.IsNullOrWhiteSpace(systemPrompt))
		{
			writer.WriteString("instructions", TextSanitizer.SanitizeSurrogates(systemPrompt));
		}

		if (maxOutputTokens is { } tokens)
		{
			writer.WriteNumber("max_output_tokens", tokens);
		}

		if (options.Temperature is { } temperature && reasoningEffort is null)
		{
			writer.WriteNumber("temperature", temperature);
		}

		if (reasoningEffort is not null)
		{
			writer.WritePropertyName("reasoning");
			writer.WriteStartObject();
			// 思考档变化改走 configuration_update 输入项，这里的 effort 固定：否则每次换档
			// 都会改掉请求前缀，提示词缓存在 GPT-6 上全部失效。
			writer.WriteString("effort", configurationUpdateEffort is null ? reasoningEffort : ConfigurationUpdateRequestEffort);
			writer.WriteString("summary", "auto");
			writer.WriteEndObject();

			writer.WritePropertyName("include");
			writer.WriteStartArray();
			writer.WriteStringValue("reasoning.encrypted_content");
			writer.WriteEndArray();
		}

		// 三种表达工具变化的方式（与 pi 的 getResponsesToolSupport 同序）：
		// additional_tools 项能改不能删；tool search 项只能加；都没有时全靠请求级列表。
		var midConvo = ModelCompat.FlagOr(model, "supportsMidConvoSystemMessages", false);
		var additionalTools = midConvo && ModelCompat.FlagOr(model, "supportsAdditionalTools", false);
		var toolSearchAdditions = midConvo && !additionalTools && ModelCompat.FlagOr(model, "supportsToolSearch", false);
		// 折叠范围内的声明已经进了请求级 tools；只给之后的 system 写搜索项，否则同一份声明发两遍。
		var foldedTools = toolSearchAdditions ? Transcript.ResolveFoldedTools(messages) : default;
		var declaredTools = additionalTools
			? []
			: toolSearchAdditions
				? foldedTools.Tools
				: tools;

		writer.WritePropertyName("input");
		WriteInput(
			writer,
			model,
			messages,
			systemPromptAsInputItem ? systemPrompt : null,
			configurationUpdateEffort,
			additionalTools,
			toolSearchAdditions,
			supportsStrictMode,
			toolSearchAdditions ? foldedTools.FoldedSystemMessages : 0);

		if (declaredTools.Count > 0)
		{
			writer.WritePropertyName("tools");
			WriteResponseToolItems(writer, declaredTools, supportsStrictMode);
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

	private const string ConfigurationUpdateRequestEffort = "medium";

	private static void WriteInput(
		Utf8JsonWriter writer,
		Model model,
		IReadOnlyList<Message> messages,
		string? leadingSystemText,
		string? configurationUpdateEffort,
		bool additionalTools = false,
		bool toolSearchAdditions = false,
		bool supportsStrictMode = false,
		int toolSearchFoldedSystems = 0)
	{
		writer.WriteStartArray();
		// 系统提示词作为首条输入项：GPT-6.2 的后端把顶层 instructions 排在 input 之后，
		// 新回合一追加用户消息就把它挤掉，提示词缓存永远命不中。
		if (!string.IsNullOrWhiteSpace(leadingSystemText))
		{
			// 与 pi 同形：developer/system 项的 content 直接是字符串，不包一层 input_text 数组。
			writer.WriteStartObject();
			writer.WriteString("role", InstructionRole(model));
			writer.WriteString("content", TextSanitizer.SanitizeSurrogates(leadingSystemText));
			writer.WriteEndObject();
		}

		var leadingSystemSeen = false;
		var declaredAdditionalTools = false;
		// 宣告过移除、之后没有重新声明的工具。additional_tools 项不能删除工具，只能靠文本提示。
		// 输出顺序按宣告顺序：这段文本进请求前缀，顺序变一次缓存就失效。
		var unavailableTools = new List<string>();
		var messageIndex = -1;
		// system 消息序号：折叠范围内的那几条已经进了请求级 tools，不再写搜索项。
		var systemOrdinal = 0;
		foreach (var message in messages)
		{
			messageIndex++;
			switch (message)
			{
				case SystemMessage system:
				{
					var anchorsToolChanges = systemOrdinal++ >= toolSearchFoldedSystems;

					// additional_tools：首条 system 的初始声明也走输入项，之后只追加新增的工具。
					if (additionalTools)
					{
						var addedTools = system.ToolsAdded ?? [];
						foreach (var tool in addedTools)
						{
							unavailableTools.Remove(tool.Name);
						}

						if (addedTools.Count > 0)
						{
							if (declaredAdditionalTools)
							{
								// 增量项之前先说明语义：之前的工具仍可用，除非被标为不可用。
								WriteInstruction(writer, model, RenderIncrementalToolsNotice(unavailableTools));
							}

							declaredAdditionalTools = true;
							writer.WriteStartObject();
							writer.WriteString("type", "additional_tools");
							writer.WriteString("role", "developer");
							writer.WritePropertyName("tools");
							WriteResponseToolItems(writer, addedTools, supportsStrictMode);
							writer.WriteEndObject();
						}
					}

					if (toolSearchAdditions && anchorsToolChanges && system.ToolsAdded is { Count: > 0 } searchTools)
					{
						// 合成的工具搜索项：把「这一段工具已加载」写成一次已完成的客户端搜索，
						// 模型据此拿到新声明，而请求级 tools 列表保持折叠后的集合。
						WriteToolSearchItems(writer, searchTools, supportsStrictMode, messageIndex);
					}

					// 首条已作为 leadingSystemText 写过（若被调用方取走）。
					if (!leadingSystemSeen)
					{
						leadingSystemSeen = true;
						break;
					}

					// 中段 system 作为 developer/system 输入项就地发，开头提示词不动。
					var text = Transcript.RenderSystemMessageUpdate(system);
					if (additionalTools)
					{
						// 同名工具的重定义算新增，不再报移除；真移除才告知模型。
						var redefined = new HashSet<string>(
							(system.ToolsAdded ?? []).Select(static tool => tool.Name),
							StringComparer.Ordinal);
						var removed = (system.ToolsRemoved ?? [])
							.Select(static tool => tool.Name)
							.Where(name => !redefined.Contains(name))
							.ToList();
						if (removed.Count > 0)
						{
							text = JoinBlocks(text, RenderToolRemovalNotice(removed));
							foreach (var name in removed)
							{
								if (!unavailableTools.Contains(name))
								{
									unavailableTools.Add(name);
								}
							}
						}
					}

					if (string.IsNullOrWhiteSpace(text))
					{
						break;
					}

					WriteInstruction(writer, model, text);
					break;
				}

				case UserMessage user:
					WriteUser(writer, user);
					break;

				case AssistantMessage assistant:
					// 历史里记录过供应商真实档位时，在那条回复前重申一次：换档不再改请求前缀。
					if (configurationUpdateEffort is not null &&
						assistant.Api == model.Api && assistant.Provider == model.Provider && assistant.Model == model.Id &&
						assistant.ProviderThinkingLevel is { Length: > 0 } previousEffort)
					{
						WriteConfigurationUpdate(writer, previousEffort);
					}

					WriteAssistant(writer, assistant);
					break;

				case ToolResultMessage result:
					WriteToolResult(writer, result);
					break;
			}
		}

		if (configurationUpdateEffort is not null)
		{
			WriteConfigurationUpdate(writer, configurationUpdateEffort);
		}

		writer.WriteEndArray();
	}

	/// 写一条 developer/system 文本输入项。中段 system 与工具变化的两类通知共用。
	private static void WriteInstruction(Utf8JsonWriter writer, Model model, string text)
	{
		writer.WriteStartObject();
		writer.WriteString("role", InstructionRole(model));
		writer.WriteString("content", TextSanitizer.SanitizeSurrogates(text));
		writer.WriteEndObject();
	}

	private static string JoinBlocks(string first, string second) =>
		first.Length == 0 ? second : second.Length == 0 ? first : first + "\n\n" + second;

	/// 增量工具项之前的说明。与 pi 同措辞：之前的工具仍可用，同名再声明即替换。
	internal static string RenderIncrementalToolsNotice(IReadOnlyCollection<string> unavailable)
	{
		const string Notice =
			"This is an incremental tools update. Previously declared tools remain available unless explicitly marked unavailable. " +
			"A tool declared again here is available again, and its latest definition replaces the earlier one.";
		return unavailable.Count == 0
			? Notice
			: Notice + "\nStill unavailable: " + string.Join(", ", unavailable) + ".";
	}

	/// 真移除的告知。工具仍声明着，必须让模型知道不能再调。
	internal static string RenderToolRemovalNotice(IReadOnlyList<string> names) =>
		"The following tools are no longer available. Do not call them:\n" +
		string.Join("\n", names.Select(static name => "- " + name));

	/// 写工具定义数组。顶层 tools 与 additional_tools 输入项共用。
	private static void WriteResponseToolItems(
		Utf8JsonWriter writer,
		IReadOnlyList<Tool> tools,
		bool supportsStrictMode,
		bool deferLoading = false)
	{
		writer.WriteStartArray();
		foreach (var tool in tools)
		{
			var strict = ConstrainedSampling.ResolveStrictJsonSchema(tool, supportsStrictMode);
			writer.WriteStartObject();
			writer.WriteString("type", "function");
			writer.WriteString("name", tool.Name);
			writer.WriteString("description", tool.Description);
			writer.WritePropertyName("parameters");
			ConstrainedSampling.GetJsonSchemaToolParameters(tool, strict).WriteTo(writer);
			if (supportsStrictMode)
			{
				writer.WriteBoolean("strict", strict == true);
			}

			if (deferLoading)
			{
				// 工具搜索结果的工具声明默认延迟加载，声明本身只为让模型看见。
				writer.WriteBoolean("defer_loading", true);
			}

			writer.WriteEndObject();
		}

		writer.WriteEndArray();
	}

	/// 合成一对工具搜索输入项：<c>call</c> 说明加载了什么，<c>output</c> 带上声明本身。
	/// <c>execution: client</c> 与 <c>status: completed</c> 让模型把它当成已经发生过的客户端搜索。
	private static void WriteToolSearchItems(
		Utf8JsonWriter writer,
		IReadOnlyList<Tool> tools,
		bool supportsStrictMode,
		int systemIndex)
	{
		var names = new string[tools.Count];
		for (var index = 0; index < tools.Count; index++)
		{
			names[index] = tools[index].Name;
		}

		// call_id 必须让同一段声明在同一次历史里稳定：它进请求前缀，变了缓存就失效。
		var callId = "pi_tool_load_" + ShortHash($"system:{systemIndex}:" + string.Join(',', names));

		writer.WriteStartObject();
		writer.WriteString("type", "tool_search_call");
		writer.WriteString("call_id", callId);
		writer.WriteString("execution", "client");
		writer.WriteString("status", "completed");
		writer.WritePropertyName("arguments");
		writer.WriteStartObject();
		writer.WriteString("query", string.Join(' ', names));
		writer.WriteNumber("limit", names.Length);
		writer.WriteEndObject();
		writer.WriteEndObject();

		writer.WriteStartObject();
		writer.WriteString("type", "tool_search_output");
		writer.WriteString("call_id", callId);
		writer.WriteString("execution", "client");
		writer.WriteString("status", "completed");
		writer.WritePropertyName("tools");
		WriteResponseToolItems(writer, tools, supportsStrictMode, deferLoading: true);
		writer.WriteEndObject();
	}

	/// 与 pi 的 <c>shortHash</c> 同算法：32 位乘加，base36 输出。两边算出的 call_id 才能一致。
	private static string ShortHash(string value)
	{
		var h1 = 0xdeadbeefu;
		var h2 = 0x41c6ce57u;
		foreach (var character in value)
		{
			h1 = unchecked((h1 ^ character) * 2654435761u);
			h2 = unchecked((h2 ^ character) * 1597334677u);
		}

		h1 = unchecked((h1 ^ (h1 >> 16)) * 2246822507u) ^ unchecked((h2 ^ (h2 >> 13)) * 3266489909u);
		h2 = unchecked((h2 ^ (h2 >> 16)) * 2246822507u) ^ unchecked((h1 ^ (h1 >> 13)) * 3266489909u);
		return ToBase36(h2) + ToBase36(h1);
	}

	private static string ToBase36(uint value)
	{
		Span<char> buffer = stackalloc char[8];
		var index = buffer.Length;
		do
		{
			var digit = (int)(value % 36);
			buffer[--index] = (char)(digit < 10 ? '0' + digit : 'a' + digit - 10);
			value /= 36;
		}
		while (value > 0);

		return new string(buffer[index..]);
	}

	private static string InstructionRole(Model model) =>
		model.Reasoning && ModelCompat.Flag(model, "supportsDeveloperRole") != false ? "developer" : "system";

	private static void WriteConfigurationUpdate(Utf8JsonWriter writer, string effort)
	{
		writer.WriteStartObject();
		writer.WriteString("type", "configuration_update");
		writer.WritePropertyName("reasoning");
		writer.WriteStartObject();
		writer.WriteString("effort", effort);
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	private static void WriteUser(Utf8JsonWriter writer, UserMessage message)
	{
		if (message.Content.IsText)
		{
			if (string.IsNullOrWhiteSpace(message.Content.Text))
			{
				return;
			}

			writer.WriteStartObject();
			writer.WriteString("role", "user");
			writer.WritePropertyName("content");
			writer.WriteStartArray();
			writer.WriteStartObject();
			writer.WriteString("type", "input_text");
			writer.WriteString("text", TextSanitizer.SanitizeSurrogates(message.Content.Text));
			writer.WriteEndObject();
			writer.WriteEndArray();
			writer.WriteEndObject();
			return;
		}

		var blocks = message.Content.Blocks ?? [];
		if (!blocks.Any(static b => b is ImageContent || (b is TextContent t && t.HasNonWhitespace())))
		{
			return;
		}

		writer.WriteStartObject();
		writer.WriteString("role", "user");
		writer.WritePropertyName("content");
		writer.WriteStartArray();
		foreach (var block in blocks)
		{
			switch (block)
			{
				case TextContent text when text.HasNonWhitespace():
					writer.WriteStartObject();
					writer.WriteString("type", "input_text");
					JsonUtf8String.WriteTextProperty(writer, "text", text);
					writer.WriteEndObject();
					break;
				case ImageContent image:
					writer.WriteStartObject();
					writer.WriteString("type", "input_image");
					writer.WriteString("detail", "auto");
					PiJsonValue.WriteDataUri(writer, "image_url", image);
					writer.WriteEndObject();
					break;
			}
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	private static void WriteReasoningReplay(Utf8JsonWriter writer, ThinkingContent thinking)
	{
		// 回放不透明的推理项，让 provider 能与自己的状态配对。
		try
		{
			if (thinking.TryGetSignatureMemory(out var memory))
			{
				using var document = JsonDocument.Parse(memory);
				document.RootElement.WriteTo(writer);
			}
			else if (thinking.ThinkingSignature is { Length: > 0 } signature)
			{
				using var document = JsonDocument.Parse(signature);
				document.RootElement.WriteTo(writer);
			}
		}
		catch (JsonException)
		{
			// 签名损坏时直接丢弃，不让整个请求失败。
		}
	}

	private static void WriteAssistant(Utf8JsonWriter writer, AssistantMessage message)
	{
		var textIndex = 0;
		foreach (var block in message.Content)
		{
			switch (block)
			{
				case ThinkingContent thinking when thinking.HasSignature:
					WriteReasoningReplay(writer, thinking);
					break;

				case TextContent text when text.TextLength > 0:
					writer.WriteStartObject();
					writer.WriteString("type", "message");
					writer.WriteString("role", "assistant");
					writer.WritePropertyName("content");
					writer.WriteStartArray();
					writer.WriteStartObject();
					writer.WriteString("type", "output_text");
					JsonUtf8String.WriteTextProperty(writer, "text", text);
					writer.WritePropertyName("annotations");
					writer.WriteStartArray();
					writer.WriteEndArray();
					writer.WriteEndObject();
					writer.WriteEndArray();
					writer.WriteString("status", "completed");
					writer.WriteString("id", $"msg_pi_{textIndex}");
					writer.WriteEndObject();
					textIndex++;
					break;

				case ToolCall call:
					writer.WriteStartObject();
					writer.WriteString("type", "function_call");
					writer.WriteString("call_id", call.Id);
					writer.WriteString("name", call.Name);
					writer.WriteString("arguments", call.Arguments.ToJsonString(PiJson.NodeOptions));
					writer.WriteEndObject();
					break;
			}
		}
	}

	private static void WriteToolResult(Utf8JsonWriter writer, ToolResultMessage message)
	{
		TextContent? onlyText = null;
		var textCount = 0;
		var hasVisibleText = false;
		List<ImageContent>? images = null;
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
			else if (block is ImageContent image)
			{
				(images ??= [with(capacity: 1)]).Add(image);
			}
		}

		var imageCount = images?.Count ?? 0;

		writer.WriteStartObject();
		writer.WriteString("type", "function_call_output");
		writer.WriteString("call_id", message.ToolCallId);

		var placeholder = imageCount == 0 ? "(no tool output)" : "(see attached image)";
		// 常见形态是单个文本块：直接写延迟 UTF-8，不拼临时字符串；多块仍按原格式用换行拼。
		var singleText = textCount == 1 && hasVisibleText ? onlyText : null;
		var joinedText = textCount > 1 && hasVisibleText ? JoinToolText(message) : null;
		if (imageCount == 0)
		{
			if (singleText is not null)
			{
				JsonUtf8String.WriteTextProperty(writer, "output", singleText);
			}
			else if (joinedText is not null)
			{
				writer.WriteString("output", TextSanitizer.SanitizeSurrogates(joinedText));
			}
			else
			{
				writer.WriteString("output", placeholder);
			}
		}
		else
		{
			writer.WritePropertyName("output");
			writer.WriteStartArray();
			writer.WriteStartObject();
			writer.WriteString("type", "input_text");
			if (singleText is not null)
			{
				JsonUtf8String.WriteTextProperty(writer, "text", singleText);
			}
			else if (joinedText is not null)
			{
				writer.WriteString("text", TextSanitizer.SanitizeSurrogates(joinedText));
			}
			else
			{
				writer.WriteString("text", placeholder);
			}

			writer.WriteEndObject();

			foreach (var image in images!)
			{
				writer.WriteStartObject();
				writer.WriteString("type", "input_image");
				writer.WriteString("detail", "auto");
				PiJsonValue.WriteDataUri(writer, "image_url", image);
				writer.WriteEndObject();
			}

			writer.WriteEndArray();
		}

		writer.WriteEndObject();
	}

	private static string JoinToolText(ToolResultMessage message) =>
		string.Join("\n", message.Content.OfType<TextContent>().Select(static block => block.Text));
}
