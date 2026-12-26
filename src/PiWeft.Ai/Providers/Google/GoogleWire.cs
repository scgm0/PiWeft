using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Utils;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Providers.Google;

internal static class GoogleWire
{
	public static void WriteRequest(
		Utf8JsonWriter writer,
		Model model,
		IReadOnlyList<Message> messages,
		IReadOnlyList<Tool> tools,
		StreamOptions options,
		GoogleThinkingConfig? thinking,
		int? maxOutputTokens)
	{
		writer.WriteStartObject();

		if (Transcript.GetInitialSystemText(messages) is { Length: > 0 } systemText)
		{
			writer.WritePropertyName("systemInstruction");
			writer.WriteStartObject();
			writer.WritePropertyName("parts");
			writer.WriteStartArray();
			writer.WriteStartObject();
			writer.WriteString("text", TextSanitizer.SanitizeSurrogates(systemText));
			writer.WriteEndObject();
			writer.WriteEndArray();
			writer.WriteEndObject();
		}

		writer.WritePropertyName("contents");
		WriteContents(writer, model, messages);

		// 工具表与 toolConfig 判定共用一次；严格模式只看模型，与具体工具无关。
		var supportsStrictMode = SupportsStrictToolSampling(model);
		var anyStrictTool = false;
		if (tools.Count > 0)
		{
			writer.WritePropertyName("tools");
			writer.WriteStartArray();
			writer.WriteStartObject();
			writer.WritePropertyName("functionDeclarations");
			writer.WriteStartArray();
			foreach (var tool in tools)
			{
				var strict = ConstrainedSampling.ResolveStrictJsonSchema(tool, supportsStrictMode);
				anyStrictTool |= strict == true;
				writer.WriteStartObject();
				writer.WriteString("name", tool.Name);
				writer.WriteString("description", tool.Description);
				writer.WritePropertyName("parametersJsonSchema");
				// Gemini 忽略 parametersJsonSchema 中的 const，改写成单值 enum（与 pi 一致）。
				RewriteConstAsEnum(ConstrainedSampling.GetJsonSchemaToolParameters(tool, strict)).WriteTo(writer);
				writer.WriteEndObject();
			}

			writer.WriteEndArray();
			writer.WriteEndObject();
			writer.WriteEndArray();
		}

		if (options.Metadata?["toolChoice"] is JsonValue toolChoice && toolChoice.TryGetValue<string>(out var choice))
		{
			writer.WritePropertyName("toolConfig");
			writer.WriteStartObject();
			writer.WritePropertyName("functionCallingConfig");
			writer.WriteStartObject();
			writer.WriteString("mode", choice switch
			{
				"none" => "NONE",
				"any" => "ANY",
				_ => "AUTO",
			});
			writer.WriteEndObject();
			writer.WriteEndObject();
		}
		else if (anyStrictTool)
		{
			// 有严格工具时必须用 VALIDATED 模式：否则 Gemini 不会真的执行受约束解码。
			writer.WritePropertyName("toolConfig");
			writer.WriteStartObject();
			writer.WritePropertyName("functionCallingConfig");
			writer.WriteStartObject();
			writer.WriteString("mode", "VALIDATED");
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		writer.WritePropertyName("generationConfig");
		writer.WriteStartObject();

		if (options.Temperature is { } temperature)
		{
			writer.WriteNumber("temperature", temperature);
		}

		if (maxOutputTokens is { } tokens)
		{
			writer.WriteNumber("maxOutputTokens", tokens);
		}

		if (thinking is { } thinkingConfig)
		{
			writer.WritePropertyName("thinkingConfig");
			writer.WriteStartObject();
			if (thinkingConfig.IncludeThoughts)
			{
				writer.WriteBoolean("includeThoughts", true);
			}

			if (thinkingConfig.Level is { Length: > 0 } level)
			{
				writer.WriteString("thinkingLevel", level.ToUpperInvariant());
			}
			else if (thinkingConfig.Budget is { } budget)
			{
				writer.WriteNumber("thinkingBudget", budget);
			}

			writer.WriteEndObject();
		}

		writer.WriteEndObject();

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

	private static void WriteContents(Utf8JsonWriter writer, Model model, IReadOnlyList<Message> messages)
	{
		writer.WriteStartArray();
		var pendingToolResults = new List<ToolResultMessage>();
		var supportsImages = model.SupportsImages;
		// Gemini 3+ 接受 functionResponse.parts 里的图片；更老的模型只能另起一条 user content。
		var inlineFunctionImages = SupportsMultimodalFunctionResponse(model.Id);
		// 只有一部分模型用 id 配对工具调用；两边要么都带，要么都不带。
		var includeToolCallId = RequiresToolCallId(model);

		void FlushToolResults()
		{
			if (pendingToolResults.Count == 0)
			{
				return;
			}

			var trailingImages = new List<ImageContent>();

			// Gemini 要求同一轮次的所有 functionResponse 放在同一条 user content 内。
			writer.WriteStartObject();
			writer.WriteString("role", "user");
			writer.WritePropertyName("parts");
			writer.WriteStartArray();
			foreach (var result in pendingToolResults)
			{
				var images = supportsImages ? result.Content.OfType<ImageContent>().ToList() : [];
				writer.WriteStartObject();
				writer.WritePropertyName("functionResponse");
				writer.WriteStartObject();
				writer.WriteString("name", result.ToolName);
				if (includeToolCallId && result.ToolCallId.Length > 0)
				{
					writer.WriteString("id", result.ToolCallId);
				}

				writer.WritePropertyName("response");
				writer.WriteStartObject();
				WriteToolResultText(writer, result.IsError ? "error" : "output", result);

				writer.WriteEndObject();

				if (images.Count > 0)
				{
					if (inlineFunctionImages)
					{
						writer.WritePropertyName("parts");
						writer.WriteStartArray();
						foreach (var image in images)
						{
							WriteInlineData(writer, image);
						}

						writer.WriteEndArray();
					}
					else
					{
						trailingImages.AddRange(images);
					}
				}

				writer.WriteEndObject();
				writer.WriteEndObject();
			}

			writer.WriteEndArray();
			writer.WriteEndObject();

			if (trailingImages.Count > 0)
			{
				writer.WriteStartObject();
				writer.WriteString("role", "user");
				writer.WritePropertyName("parts");
				writer.WriteStartArray();
				writer.WriteStartObject();
				writer.WriteString("text", "Tool result image:");
				writer.WriteEndObject();
				foreach (var image in trailingImages)
				{
					WriteInlineData(writer, image);
				}

				writer.WriteEndArray();
				writer.WriteEndObject();
			}

			pendingToolResults.Clear();
		}

		foreach (var message in messages)
		{
			switch (message)
			{
				case SystemMessage:
					// 由 systemInstruction 承载。
					break;

				case ToolResultMessage toolResult:
					pendingToolResults.Add(toolResult);
					continue;

				case UserMessage user:
					FlushToolResults();
					WriteUser(writer, user);
					break;

				case AssistantMessage assistant:
					FlushToolResults();
					WriteAssistant(writer, model, assistant);
					break;
			}
		}

		FlushToolResults();
		writer.WriteEndArray();
	}

	private static void WriteToolResultText(Utf8JsonWriter writer, string propertyName, ToolResultMessage message)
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

		if (onlyText is not null && textCount == 1 && hasVisibleText)
		{
			JsonUtf8String.WriteTextProperty(writer, propertyName, onlyText);
			return;
		}

		if (hasVisibleText)
		{
			writer.WriteString(
				propertyName,
				TextSanitizer.SanitizeSurrogates(
					string.Join("\n", message.Content.OfType<TextContent>().Select(static block => block.Text))));
			return;
		}

		writer.WriteString(propertyName, hasImages ? "(see attached image)" : "(no output)");
	}

	private static void WriteInlineData(Utf8JsonWriter writer, ImageContent image)
	{
		writer.WriteStartObject();
		writer.WritePropertyName("inlineData");
		writer.WriteStartObject();
		writer.WriteString("mimeType", image.MimeType);
		PiJsonValue.WriteBase64(writer, "data", image);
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
			writer.WritePropertyName("parts");
			writer.WriteStartArray();
			writer.WriteStartObject();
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
		writer.WritePropertyName("parts");
		writer.WriteStartArray();
		foreach (var block in blocks)
		{
			switch (block)
			{
				case TextContent text when text.HasNonWhitespace():
					writer.WriteStartObject();
					JsonUtf8String.WriteTextProperty(writer, "text", text);
					writer.WriteEndObject();
					break;
				case ImageContent image:
					WriteInlineData(writer, image);
					break;
			}
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	private static void WriteAssistant(Utf8JsonWriter writer, Model model, AssistantMessage message)
	{
		// 思考块只会回放给产生它的那个 provider 与模型。
		var isSameModel =
			string.Equals(message.Provider, model.Provider, StringComparison.Ordinal) &&
			string.Equals(message.Model, model.Id, StringComparison.Ordinal);

		writer.WriteStartObject();
		writer.WriteString("role", "model");
		writer.WritePropertyName("parts");
		writer.WriteStartArray();

		foreach (var block in message.Content)
		{
			switch (block)
			{
				case TextContent text:
				{
					var signature = text.TextSignature;
					if (!text.HasNonWhitespace() && string.IsNullOrEmpty(signature))
					{
						break;
					}

					writer.WriteStartObject();
					JsonUtf8String.WriteTextProperty(writer, "text", text);
					if (!string.IsNullOrEmpty(signature))
					{
						writer.WriteString("thoughtSignature", signature);
					}

					writer.WriteEndObject();
					break;
				}

				case ThinkingContent thinking:
				{
					if (string.IsNullOrWhiteSpace(thinking.Thinking) && string.IsNullOrEmpty(thinking.ThinkingSignature))
					{
						break;
					}

					writer.WriteStartObject();
					if (isSameModel)
					{
						writer.WriteBoolean("thought", true);
					}

					writer.WriteString("text", TextSanitizer.SanitizeSurrogates(thinking.Thinking));
					if (isSameModel && !string.IsNullOrEmpty(thinking.ThinkingSignature))
					{
						writer.WriteString("thoughtSignature", thinking.ThinkingSignature);
					}

					writer.WriteEndObject();
					break;
				}

				case ToolCall call:
					writer.WriteStartObject();
					writer.WritePropertyName("functionCall");
					writer.WriteStartObject();
					writer.WriteString("name", call.Name);
					writer.WritePropertyName("args");
					call.Arguments.WriteTo(writer);
					if (RequiresToolCallId(model) && !string.IsNullOrEmpty(call.Id))
					{
						writer.WriteString("id", call.Id);
					}

					writer.WriteEndObject();
					if (!string.IsNullOrEmpty(call.ThoughtSignature))
					{
						writer.WriteString("thoughtSignature", call.ThoughtSignature);
					}

					writer.WriteEndObject();
					break;
			}
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	/// Gemini 3+ 在 VALIDATED 工具模式里强制 required 参数；更老的模型没有这个模式。
	/// <c>compat.supportsStrictMode</c> 覆盖 ID 推断，给版本号藏在名字里的 Gemini 3+ 用。
	internal static bool SupportsStrictToolSampling(Model model) =>
		ModelCompat.Flag(model, "supportsStrictMode") ?? (GeminiMajorVersion(model.Id) is { } major && major >= 3);

	/// 只有 Gemini 3+ 接受 functionResponse.parts 里的图片；其他模型另起一条 user content。
	internal static bool SupportsMultimodalFunctionResponse(string modelId) =>
		GeminiMajorVersion(modelId) is not { } major || major >= 3;

	/// 只有 Claude、gpt-oss 和 Gemini 3+ 用 id 配对工具调用；其余模型收到 id 会被当成未知字段。
	/// <c>compat.requiresToolCallId</c> 覆盖 ID 推断，给版本号藏在名字里的 Gemini 3+ 用。
	internal static bool RequiresToolCallId(Model model) =>
		ModelCompat.Flag(model, "requiresToolCallId") ?? (
			model.Id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ||
			model.Id.StartsWith("gpt-oss-", StringComparison.OrdinalIgnoreCase) ||
			GeminiMajorVersion(model.Id) is { } major && major >= 3);

	/// 该模型用离散的 <c>thinkingLevel</c> 而非 <c>thinkingBudget</c>：<c>compat.thinkingConfig</c> 优先，
	/// 缺省时按模型 ID 推断。
	internal static bool UsesThinkingLevel(Model model) =>
		ModelCompat.Text(model, "thinkingConfig") is { } format
			? string.Equals(format, "level", StringComparison.OrdinalIgnoreCase)
			: UsesThinkingLevelById(model.Id);

	/// 关闭思考时的 <c>thinkingConfig</c>：预算型模型给 0；级别型模型若不能关则回落到它支持的最低档位。
	internal static GoogleThinkingConfig DisabledThinkingConfig(Model model)
	{
		if (UsesThinkingLevel(model))
		{
			var fallback = ThinkingLevelResolver.Clamp(model, ThinkingLevels.Off);
			if (!string.Equals(fallback, ThinkingLevels.Off, StringComparison.Ordinal))
			{
				return new GoogleThinkingConfig(null, ResolveThinkingLevel(model, fallback), IncludeThoughts: false);
			}
		}

		return new GoogleThinkingConfig(0, null, IncludeThoughts: false);
	}

	/// 把 pi 档位按模型映射成 Google 的 <c>thinkingLevel</c> 值（小写，写请求时转大写）。
	internal static string ResolveThinkingLevel(Model model, string level)
	{
		var mapped = model.ThinkingLevelMap?.TryGetValue(level, out var value) == true ? value : null;
		var resolved = mapped is { Length: > 0 } ? mapped.ToLowerInvariant() : level;
		return resolved switch
		{
			"minimal" or "low" or "medium" or "high" or "xhigh" => resolved,
			"max" => "xhigh",
			_ => level is "minimal" or "low" or "medium" or "high" or "xhigh" ? level : "medium",
		};
	}

	/// 预算型模型的 token 预算：自定义预算优先，其次模型 ID 的默认档，最后 -1（动态）。
	/// 旧版目录的数字映射由调用方处理。
	internal static int ResolveThinkingBudget(
		Model model,
		string level,
		IReadOnlyDictionary<string, int>? customBudgets)
	{
		var budgetLevel = string.Equals(level, ThinkingLevels.XHigh, StringComparison.Ordinal) ? ThinkingLevels.High : level;
		if (customBudgets?.TryGetValue(budgetLevel, out var custom) == true)
		{
			return custom;
		}

		if (model.Id.Contains("2.5-pro", StringComparison.Ordinal))
		{
			return budgetLevel switch { "minimal" => 128, "low" => 2048, "medium" => 8192, _ => 32768 };
		}

		if (model.Id.Contains("2.5-flash-lite", StringComparison.Ordinal))
		{
			return budgetLevel switch { "minimal" => 512, "low" => 2048, "medium" => 8192, _ => 24576 };
		}

		if (model.Id.Contains("2.5-flash", StringComparison.Ordinal))
		{
			return budgetLevel switch { "minimal" => 128, "low" => 2048, "medium" => 8192, _ => 24576 };
		}

		return -1;
	}

	/// 模型 ID 是否指向用 <c>thinkingLevel</c> 的模型：Gemini 3 Pro/Flash、Gemini 4+、Gemma 4，
	/// 以及两个不带版本号的 rolling alias。
	internal static bool UsesThinkingLevelById(string modelId)
	{
		var id = modelId.ToLowerInvariant();
		if (id is "gemini-flash-latest" or "gemini-flash-lite-latest")
		{
			return true;
		}

		if (id.Contains("gemma4", StringComparison.Ordinal) || id.Contains("gemma-4", StringComparison.Ordinal))
		{
			return true;
		}

		if (GeminiMajorVersion(id) is { } major && major >= 4)
		{
			return true;
		}

		var index = id.IndexOf("gemini-3", StringComparison.Ordinal);
		if (index < 0)
		{
			return false;
		}

		var next = index + "gemini-3".Length;
		if (next < id.Length && id[next] == '.')
		{
			next++;
			while (next < id.Length && char.IsAsciiDigit(id[next])) next++;
		}

		if (next >= id.Length || id[next] != '-')
		{
			return false;
		}

		var rest = id[(next + 1)..];
		return rest.StartsWith("pro", StringComparison.Ordinal) || rest.StartsWith("flash", StringComparison.Ordinal);
	}

	// 每个请求要问好几次版本号；手写解析避开正则与 ToLowerInvariant 的分配。
	// 版本号可以带供应商前缀（vendor-gemini-4-argon），所以不在开头锚定。
	private static int? GeminiMajorVersion(string modelId)
	{
		var span = modelId.AsSpan().Trim();
		var index = span.IndexOf("gemini", StringComparison.OrdinalIgnoreCase);
		if (index < 0)
		{
			return null;
		}

		span = span[(index + 6)..];
		if (span.StartsWith("-live", StringComparison.OrdinalIgnoreCase))
		{
			span = span[5..];
		}

		if (span.Length < 2 || span[0] != '-')
		{
			return null;
		}

		var major = 0;
		var digits = 0;
		for (var i = 1; i < span.Length && char.IsAsciiDigit(span[i]); i++)
		{
			major = major * 10 + (span[i] - '0');
			digits++;
		}

		return digits > 0 ? major : null;
	}

	// 改写结果只取决于源 schema，按实例缓存：与 StrictSchemas 同法，源 schema 构造后不再修改。
	private static readonly ConditionalWeakTable<JsonObject, JsonObject> ConstAsEnumSchemas = new();

	/// Gemini 忽略 parametersJsonSchema 里的 <c>const</c>：字符串/数字常量改写成单值 enum。
	private static JsonObject RewriteConstAsEnum(JsonObject schema)
	{
		if (ConstAsEnumSchemas.TryGetValue(schema, out var cached))
		{
			return cached;
		}

		var cloned = (JsonObject)schema.DeepClone();
		Rewrite(cloned);
		ConstAsEnumSchemas.AddOrUpdate(schema, cloned);
		return cloned;

		static void Rewrite(JsonNode? node)
		{
			switch (node)
			{
				case JsonObject obj:
					if (obj["const"] is JsonValue constant &&
						(constant.GetValueKind() is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number))
					{
						obj.Remove("const");
						obj["enum"] = new JsonArray(constant.DeepClone());
					}

					foreach (var (_, value) in obj)
					{
						Rewrite(value);
					}

					break;

				case JsonArray array:
					foreach (var item in array)
					{
						Rewrite(item);
					}

					break;
			}
		}
	}
}
