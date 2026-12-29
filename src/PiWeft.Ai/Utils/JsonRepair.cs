using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiWeft.Ai.Utils;

/// 宽容的 JSON 读取：修复模型常见的非法转义与控制字符，并在失败时保留原文。
/// 对应 pi 的 <c>utils/json-parse.ts</c>。
public static class JsonRepair
{
	private static bool IsValidEscape(char value) => value is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't';

	public static string Repair(string json)
	{
		var repaired = new StringBuilder(json.Length + 16);
		var inString = false;

		for (var index = 0; index < json.Length; index++)
		{
			var current = json[index];
			if (!inString)
			{
				repaired.Append(current);
				if (current == '"')
				{
					inString = true;
				}

				continue;
			}

			if (current == '"')
			{
				repaired.Append(current);
				inString = false;
				continue;
			}

			if (current != '\\')
			{
				if (IsControl(current))
				{
					EscapeControl(repaired, current);
				}
				else
				{
					repaired.Append(current);
				}

				continue;
			}

			if (index + 1 >= json.Length)
			{
				repaired.Append("\\\\");
				continue;
			}

			var next = json[index + 1];
			if (next == 'u')
			{
				// 不为了校验四位十六进制而 Substring：直接在自己的下标窗口上判，
				// 一段含大量 \uXXXX 的正文能省掉同样数量的短字符串。
				var digits = index + 6 <= json.Length ? json.AsSpan(index + 2, 4) : default;
				if (!digits.IsEmpty && IsHexQuad(digits))
				{
					repaired.Append("\\u").Append(digits);
					index += 5;
					continue;
				}

				repaired.Append("\\\\u");
				index++;
				continue;
			}

			if (IsValidEscape(next))
			{
				repaired.Append('\\').Append(next);
				index++;
				continue;
			}

			repaired.Append("\\\\");
		}

		return repaired.ToString();
	}

	public static (JsonObject? Value, string? Error) ParseObject(string? json)
	{
		if (string.IsNullOrWhiteSpace(json))
		{
			return (new JsonObject(), null);
		}

		try
		{
			return (ParseObjectCore(json), null);
		}
		catch (JsonException first)
		{
			try
			{
				var repaired = Repair(json);
				if (!string.Equals(repaired, json, StringComparison.Ordinal))
				{
					return (ParseObjectCore(repaired), null);
				}
			}
			catch (JsonException)
			{
				// 使用第一次的错误文本，它更接近模型实际发送的内容。
			}

			return (null, $"{first.Message}\n\nReceived arguments:\n{json}");
		}
	}

	/// <summary>把 <see cref="JsonElement"/> 转成节点树；重复键取最后一个，与 <c>JSON.parse</c> 一致。</summary>
	public static JsonNode? ToNode(JsonElement element) => element.ValueKind switch
	{
		JsonValueKind.Object => ToObject(element),
		JsonValueKind.Array => ToArray(element),
		JsonValueKind.String => JsonValue.Create(element.GetString()),
		JsonValueKind.Number => JsonNode.Parse(element.GetRawText()),
		JsonValueKind.True => JsonValue.Create(true),
		JsonValueKind.False => JsonValue.Create(false),
		_ => null,
	};

	private static JsonObject ParseObjectCore(string json)
	{
		using var document = JsonDocument.Parse(json, new JsonDocumentOptions
		{
			AllowTrailingCommas = true,
			CommentHandling = JsonCommentHandling.Skip,
		});

		return document.RootElement.ValueKind switch
		{
			JsonValueKind.Object => ToObject(document.RootElement),
			JsonValueKind.Null => new JsonObject(),
			_ => throw new JsonException("Tool arguments must be a JSON object"),
		};
	}

	private static JsonObject ToObject(JsonElement element)
	{
		var result = new JsonObject();
		foreach (var property in element.EnumerateObject())
		{
			// JsonObject 的延迟字典遇到重复键会抛 ArgumentException；模型偶尔写两次
			// 同一个键（实测 deepseek 给出 "timeout":10,"timeout":10），按 JS 语义收敛。
			result[property.Name] = ToNode(property.Value);
		}

		return result;
	}

	private static JsonArray ToArray(JsonElement element)
	{
		var result = new JsonArray();
		foreach (var item in element.EnumerateArray())
		{
			result.Add(ToNode(item));
		}

		return result;
	}

	private static bool IsControl(char value) => value is >= '\u0000' and <= '\u001f';

	private static bool IsHexQuad(ReadOnlySpan<char> digits)
	{
		foreach (var digit in digits)
		{
			if (!char.IsAsciiHexDigit(digit))
			{
				return false;
			}
		}

		return true;
	}

	private static void EscapeControl(StringBuilder builder, char value)
	{
		switch (value)
		{
			case '\b':
				builder.Append("\\b");
				break;
			case '\f':
				builder.Append("\\f");
				break;
			case '\n':
				builder.Append("\\n");
				break;
			case '\r':
				builder.Append("\\r");
				break;
			case '\t':
				builder.Append("\\t");
				break;
			default:
				builder.Append("\\u00");
				builder.Append(HexDigit((value >> 4) & 0xF));
				builder.Append(HexDigit(value & 0xF));
				break;
		}

		static char HexDigit(int value) => (char)(value < 10 ? '0' + value : 'a' + value - 10);
	}
}
