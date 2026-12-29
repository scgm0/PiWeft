using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Providers.OpenAi;

/// <summary>openai-completions 助手消息的回放元数据。签名（<c>thinkingSignature</c>）里存的就是它的编码。</summary>
internal enum CompletionsReasoningKind
{
	/// <summary>思考正文按 <see cref="CompletionsReasoningReplay.Field"/> 命名的字段原样回放。</summary>
	Field,

	/// <summary>OpenRouter 的 <c>reasoning_details</c> 数组，原样回放。</summary>
	Details,

	/// <summary>GitHub Copilot 的 <c>reasoning_opaque</c>，与思考正文一起回放。</summary>
	Opaque,
}

/// <summary>
/// openai-completions 的回放元数据：原文字段名、OpenRouter <c>reasoning_details</c>、Copilot <c>reasoning_opaque</c>。
/// 三种格式各有存储形态，会话会长期保留，所以写入过的格式必须一直能解出来。
/// </summary>
internal sealed record CompletionsReasoningReplay(
	CompletionsReasoningKind Kind,
	string? Field = null,
	JsonArray? Details = null,
	string? Opaque = null)
{
	/// <summary>承载纯思考正文的字段，按流的偏好顺序。llama.cpp 用 reasoning_content，其它端点用后两个。</summary>
	public static readonly string[] Fields = ["reasoning_content", "reasoning", "reasoning_text"];

	private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };

	/// <summary>opencode-go 把思考放在 <c>reasoning</c> 里，回放与存储都按 <c>reasoning_content</c> 记。</summary>
	public static string FieldFor(Model model, string field) =>
		model.Provider == "opencode-go" && field == "reasoning" ? "reasoning_content" : field;

	/// <summary>编码成 <c>thinkingSignature</c>：字段名、details 的 JSON 数组、opaque 的 JSON 对象。</summary>
	public static string Encode(CompletionsReasoningReplay replay) => replay.Kind switch
	{
		CompletionsReasoningKind.Field => replay.Field!,
		CompletionsReasoningKind.Details => replay.Details!.ToJsonString(PiJson.NodeOptions),
		_ => new JsonObject
		{
			["field"] = replay.Field,
			["reasoning_opaque"] = replay.Opaque,
		}.ToJsonString(PiJson.NodeOptions),
	};

	/// <summary>把 <c>thinkingSignature</c> 解回元数据；空值或未知格式返回 null。</summary>
	public static CompletionsReasoningReplay? Decode(string? signature)
	{
		if (string.IsNullOrEmpty(signature))
		{
			return null;
		}

		if (Fields.Contains(signature))
		{
			return new CompletionsReasoningReplay(CompletionsReasoningKind.Field, Field: signature);
		}

		// 每个请求的每个思考块都要走这里，所以先看首字符再解析：其它格式解析会抛异常，代价高得多。
		return signature[0] switch
		{
			'[' => DecodeDetails(signature),
			'{' => DecodeOpaque(signature),
			_ => null,
		};
	}

	private static CompletionsReasoningReplay? Decode(ThinkingContent thinking)
	{
		if (!thinking.TryGetSignatureUtf8(out var utf8))
		{
			return Decode(thinking.ThinkingSignature);
		}

		if (utf8.IsEmpty)
		{
			return null;
		}

		return utf8[0] switch
		{
			(byte)'[' => DecodeDetails(utf8),
			(byte)'{' => DecodeOpaque(utf8),
			_ => null,
		};
	}

	/// 一条助手消息的回放数据：优先 details（没有文本时也要回放），其次 Copilot 的 opaque，
	/// 最后是第一个带正文的思考块的字段名。
	public static CompletionsReasoningReplay? Resolve(IReadOnlyList<ThinkingContent> thinking)
	{
		CompletionsReasoningReplay? opaque = null;
		CompletionsReasoningReplay? firstWithText = null;
		for (var i = 0; i < thinking.Count; i++)
		{
			var replay = Decode(thinking[i]);
			if (replay is null)
			{
				continue;
			}

			if (replay.Kind == CompletionsReasoningKind.Details)
			{
				return replay;
			}

			if (replay.Kind == CompletionsReasoningKind.Opaque)
			{
				// 分块流式时最后一段携带最新的 opaque（与 Copilot 的 VS Code 客户端一致）。
				opaque = replay;
			}
			else if (firstWithText is null && thinking[i].HasNonWhitespace())
			{
				firstWithText = replay;
			}
		}

		return opaque ?? firstWithText;
	}

	/// <summary>
	/// 流式累积 <c>reasoning_details</c> 条目：同一条目续写时只往 StringBuilder 追加，
	/// 收尾时才写回 JsonObject。逐段字符串拼接在长思考上是 O(n²)。
	/// </summary>
	internal sealed class DetailAccumulator
	{
		private JsonObject? _entry;
		private StringBuilder? _text;
		private StringBuilder? _summary;

		/// <summary>追加一段 detail；形状或 index 变了先把上一条并入数组。</summary>
		public void Append(JsonArray details, JsonObject detail)
		{
			if (_entry is not null && !IsSameEntry(_entry, detail))
			{
				Flush(details);
			}

			if (_entry is null)
			{
				_entry = (JsonObject)detail.DeepClone();
				return;
			}

			switch (GetString(_entry, "type"))
			{
				case "reasoning.text":
					(_text ??= new StringBuilder(GetString(_entry, "text"))).Append(GetString(detail, "text"));
					if (detail["signature"] is not null)
					{
						_entry["signature"] ??= detail["signature"]!.DeepClone();
					}

					break;

				case "reasoning.summary":
					(_summary ??= new StringBuilder(GetString(_entry, "summary"))).Append(GetString(detail, "summary"));
					break;
			}

			FillMissingCommonFields(_entry, detail);
		}

		/// <summary>把正在累积的条目并入数组；没有待并入条目时什么都不做。</summary>
		public void Flush(JsonArray details)
		{
			if (_entry is null)
			{
				return;
			}

			if (_text is not null)
			{
				_entry["text"] = _text.ToString();
			}

			if (_summary is not null)
			{
				_entry["summary"] = _summary.ToString();
			}

			// 显式转成 JsonNode 走非泛型重载：泛型 Add<T> 带裁剪/AOT 警告。
			details.Add((JsonNode)_entry);
			_entry = null;
			_text = null;
			_summary = null;
		}
	}

	/// <summary>单条 <c>reasoning_details</c> 是否形状合法。</summary>
	public static bool IsValidDetail(JsonObject detail)
	{
		if (detail["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type) ||
			!HasValidCommonFields(detail))
		{
			return false;
		}

		return type switch
		{
			"reasoning.summary" => IsString(detail, "summary"),
			"reasoning.encrypted" => IsString(detail, "data"),
			"reasoning.text" => IsString(detail, "text") && IsOptionalString(detail, "signature"),
			_ => false,
		};
	}

	/// <summary>
	/// 校验一条流式 <c>reasoning_details</c>。只有签名、没有正文的 <c>reasoning.text</c> 是 Claude 的
	/// 末尾签名块（OpenRouter / Bifrost 会这么发），把正文补成空串，否则整条会被丢掉。
	/// </summary>
	public static JsonObject? ParseDetail(JsonObject detail)
	{
		if (IsValidDetail(detail))
		{
			return detail;
		}

		if (GetString(detail, "type") == "reasoning.text" &&
			(detail["text"] is null || detail["text"] is JsonValue text && text.GetValueKind() is System.Text.Json.JsonValueKind.Null) &&
			HasValidCommonFields(detail) &&
			GetString(detail, "signature") is { Length: > 0 })
		{
			var normalized = (JsonObject)detail.DeepClone();
			normalized["text"] = string.Empty;
			return normalized;
		}

		return null;
	}

	/// <summary>从流式 JSON 元素直接构建 detail，避免先转回 UTF-16 字符串再解析。</summary>
	public static JsonObject? ParseDetail(JsonElement detail)
	{
		if (detail.ValueKind != JsonValueKind.Object)
		{
			return null;
		}

		if (IsValidDetail(detail))
		{
			return ToObject(detail);
		}

		if (GetString(detail, "type") == "reasoning.text" &&
			IsAbsentOrNull(detail, "text") &&
			HasValidCommonFields(detail) &&
			GetString(detail, "signature") is { Length: > 0 })
		{
			var normalized = ToObject(detail);
			normalized["text"] = string.Empty;
			return normalized;
		}

		return null;
	}

	/// <summary>
	/// 追加一条流式 <c>reasoning_details</c>：同一条目（同 type、同 index）的文本 / 摘要 delta 合并，
	/// index 不同或加密条目保持独立。
	/// </summary>
	public static void AppendDetail(JsonArray details, JsonObject detail)
	{
		var last = details.Count > 0 ? details[^1] as JsonObject : null;
		if (last is not null && IsSameEntry(last, detail))
		{
			var type = GetString(detail, "type");
			if (type == "reasoning.text" && GetString(last, "type") == "reasoning.text")
			{
				last["text"] = GetString(last, "text") + GetString(detail, "text");
				if (detail["signature"] is not null)
				{
					last["signature"] ??= detail["signature"]!.DeepClone();
				}

				FillMissingCommonFields(last, detail);
				return;
			}

			if (type == "reasoning.summary" && GetString(last, "type") == "reasoning.summary")
			{
				last["summary"] = GetString(last, "summary") + GetString(detail, "summary");
				FillMissingCommonFields(last, detail);
				return;
			}
		}

		details.Add(detail.DeepClone());
	}

	private static bool IsSameEntry(JsonObject last, JsonObject detail)
	{
		if (GetString(last, "type") != GetString(detail, "type"))
		{
			return false;
		}

		return detail["index"] is null ||
			last["index"] is null ||
			detail["index"] is JsonValue left && last["index"] is JsonValue right &&
			left.GetValueKind() == System.Text.Json.JsonValueKind.Number &&
			right.GetValueKind() == System.Text.Json.JsonValueKind.Number &&
			// 直接 GetValue<double> 会因为装箱的 int 失败，按 JSON 文本比较最稳。
			string.Equals(left.ToJsonString(), right.ToJsonString(), StringComparison.Ordinal);
	}

	private static CompletionsReasoningReplay? DecodeDetails(string signature)
	{
		try
		{
			return DecodeDetails(JsonNode.Parse(signature, NodeOptions));
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static CompletionsReasoningReplay? DecodeDetails(ReadOnlySpan<byte> signature)
	{
		try
		{
			return DecodeDetails(JsonNode.Parse(signature, NodeOptions));
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static CompletionsReasoningReplay? DecodeDetails(JsonNode? node)
	{
		if (node is not JsonArray array || array.Count == 0)
		{
			return null;
		}

		foreach (var item in array)
		{
			if (item is not JsonObject detail || !IsValidDetail(detail))
			{
				return null;
			}
		}

		return new CompletionsReasoningReplay(CompletionsReasoningKind.Details, Details: array);
	}

	private static CompletionsReasoningReplay? DecodeOpaque(string signature)
	{
		try
		{
			return DecodeOpaque(JsonNode.Parse(signature, NodeOptions));
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static CompletionsReasoningReplay? DecodeOpaque(ReadOnlySpan<byte> signature)
	{
		try
		{
			return DecodeOpaque(JsonNode.Parse(signature, NodeOptions));
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static CompletionsReasoningReplay? DecodeOpaque(JsonNode? node)
	{
		if (node is not JsonObject obj ||
			GetString(obj, "reasoning_opaque") is not { Length: > 0 } opaque)
		{
			return null;
		}

		if (obj["field"] is null)
		{
			return new CompletionsReasoningReplay(CompletionsReasoningKind.Opaque, Opaque: opaque);
		}

		return obj["field"] is JsonValue fieldValue &&
			fieldValue.TryGetValue<string>(out var field) &&
			Fields.Contains(field)
				? new CompletionsReasoningReplay(CompletionsReasoningKind.Opaque, Field: field, Opaque: opaque)
				: null;
	}

	private static bool IsValidDetail(JsonElement detail)
	{
		if (GetString(detail, "type") is not { Length: > 0 } type || !HasValidCommonFields(detail))
		{
			return false;
		}

		return type switch
		{
			"reasoning.summary" => IsString(detail, "summary"),
			"reasoning.encrypted" => IsString(detail, "data"),
			"reasoning.text" => IsString(detail, "text") && IsOptionalString(detail, "signature"),
			_ => false,
		};
	}

	private static bool HasValidCommonFields(JsonElement detail) =>
		IsOptionalString(detail, "id") && IsOptionalString(detail, "format") &&
		(IsAbsentOrNull(detail, "index") || GetProperty(detail, "index") is { ValueKind: JsonValueKind.Number });

	private static bool IsAbsentOrNull(JsonElement obj, string name) =>
		!obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

	private static JsonElement? GetProperty(JsonElement obj, string name) =>
		obj.TryGetProperty(name, out var value) ? value : null;

	private static string GetString(JsonElement obj, string name) =>
		obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
			? value.GetString() ?? string.Empty
			: string.Empty;

	private static bool IsString(JsonElement obj, string name) =>
		obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String;

	private static bool IsOptionalString(JsonElement obj, string name) =>
		!obj.TryGetProperty(name, out var value) ||
		value.ValueKind is JsonValueKind.String or JsonValueKind.Null;

	private static JsonObject ToObject(JsonElement detail)
	{
		var obj = new JsonObject();
		foreach (var property in detail.EnumerateObject())
		{
			obj[property.Name] = ToNode(property.Value);
		}

		return obj;
	}

	private static JsonNode? ToNode(JsonElement value) => value.ValueKind switch
	{
		JsonValueKind.Null => null,
		JsonValueKind.True => JsonValue.Create(true),
		JsonValueKind.False => JsonValue.Create(false),
		JsonValueKind.String => JsonValue.Create(value.GetString()),
		JsonValueKind.Number => JsonNode.Parse(value.GetRawText()),
		JsonValueKind.Array => ToArray(value),
		JsonValueKind.Object => ToObject(value),
		_ => null,
	};

	private static JsonArray ToArray(JsonElement array)
	{
		var result = new JsonArray();
		foreach (var item in array.EnumerateArray())
		{
			result.Add(ToNode(item));
		}

		return result;
	}

	private static bool HasValidCommonFields(JsonObject detail) =>
		IsOptionalString(detail, "id") && IsOptionalString(detail, "format") &&
		(detail["index"] is null || detail["index"] is JsonValue index && index.GetValueKind() == JsonValueKind.Number);

	private static bool IsString(JsonObject obj, string name) =>
		obj[name] is JsonValue value && value.TryGetValue<string>(out _);

	private static bool IsOptionalString(JsonObject obj, string name) =>
		obj[name] is null || obj[name] is JsonValue value && value.GetValueKind() is JsonValueKind.String or JsonValueKind.Null;

	private static string GetString(JsonObject obj, string name) =>
		obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

	private static void FillMissingCommonFields(JsonObject target, JsonObject source)
	{
		target["id"] ??= source["id"]?.DeepClone();
		if (target["format"] is null)
		{
			target["format"] = source["format"]?.DeepClone();
		}

		target["index"] ??= source["index"]?.DeepClone();
	}
}
