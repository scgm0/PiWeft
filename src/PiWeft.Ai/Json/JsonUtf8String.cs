using System.Buffers;
using System.Text.Json;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai.Json;

/// 把延迟存储的 UTF-8 正文直接写进 <see cref="Utf8JsonWriter"/>，不经过 UTF-16。
/// 大工具结果读进来只留 UTF-8，写回时再解码成字符串等于把省下的分配原样付回去：
/// 50 KiB 正文每行多出 100 KiB 临时字符串，600 行就是 60 MB。
/// 直接写路径与 <c>WriteStringValue</c> 字节一致的前提是 writer 使用
/// <see cref="System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/>，各 provider 请求都经 JsonPayload。
internal static class JsonUtf8String
{
	/// <summary>写一个 JSON 字符串值（含引号），转义规则与 <c>Utf8JsonWriter.WriteStringValue</c> 一致。</summary>
	public static void Write(Utf8JsonWriter writer, ReadOnlySpan<byte> utf8)
	{
		if (!NeedsEscape(utf8))
		{
			var plain = PooledArray<byte>.Rent(utf8.Length + 2);
			try
			{
				plain[0] = (byte)'"';
				utf8.CopyTo(plain.AsSpan(1));
				plain[utf8.Length + 1] = (byte)'"';
				writer.WriteRawValue(plain.AsSpan(0, utf8.Length + 2), skipInputValidation: true);
			}
			finally
			{
				PooledArray<byte>.Return(plain);
			}

			return;
		}

		// 先精确计数再租精确长度：按最坏 6 倍租会白白把大缓冲顶进更大的池桶。
		var escaped = PooledArray<byte>.Rent(DirectEncodedLength(utf8));
		try
		{
			var written = 0;
			escaped[written++] = (byte)'"';
			var index = 0;
			while (index < utf8.Length)
			{
				// 用 SearchValues 找下一个要转义的字节，中间整段复制，不再逐字节分支。
				var relative = utf8[index..].IndexOfAny(Escapable);
				if (relative < 0)
				{
					utf8[index..].CopyTo(escaped.AsSpan(written));
					written += utf8.Length - index;
					break;
				}

				var next = index + relative;
				if (next > index)
				{
					utf8[index..next].CopyTo(escaped.AsSpan(written));
					written += next - index;
				}

				var value = utf8[next];
				switch (value)
				{
					case (byte)'"':
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'"';
						break;
					case (byte)'\\':
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'\\';
						break;
					case (byte)'\b':
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'b';
						break;
					case (byte)'\f':
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'f';
						break;
					case (byte)'\n':
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'n';
						break;
					case (byte)'\r':
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'r';
						break;
					case (byte)'\t':
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'t';
						break;
					default:
						escaped[written++] = (byte)'\\';
						escaped[written++] = (byte)'u';
						escaped[written++] = (byte)'0';
						escaped[written++] = (byte)'0';
						escaped[written++] = Hex(value >> 4);
						escaped[written++] = Hex(value & 0xF);
						break;
				}

				index = next + 1;
			}

			escaped[written++] = (byte)'"';
			writer.WriteRawValue(escaped.AsSpan(0, written), skipInputValidation: true);
		}
		finally
		{
			PooledArray<byte>.Return(escaped);
		}
	}

	/// <summary>写 <c>"propertyName": 思考签名</c>；延迟签名直接写 UTF-8，其他情况按字符串或 null 写出。</summary>
	public static void WriteSignatureProperty(Utf8JsonWriter writer, string propertyName, ThinkingContent thinking, bool nullAsEmpty = false)
	{
		writer.WritePropertyName(propertyName);
		WriteSignatureValue(writer, thinking, nullAsEmpty);
	}

	/// <summary>写思考签名的 JSON 字符串值（含引号）。</summary>
	public static void WriteSignatureValue(Utf8JsonWriter writer, ThinkingContent thinking, bool nullAsEmpty = false)
	{
		if (thinking.TryGetSignatureUtf8(out var utf8))
		{
			if (!NeedsStringPath(utf8))
			{
				Write(writer, utf8);
				return;
			}

			writer.WriteStringValue(thinking.ThinkingSignature ?? string.Empty);
			return;
		}

		if (thinking.RawSignature is { } signature)
		{
			writer.WriteStringValue(signature);
		}
		else if (thinking.IsSignatureStreaming)
		{
			writer.WriteStringValue(thinking.ThinkingSignature ?? string.Empty);
		}
		else if (nullAsEmpty)
		{
			writer.WriteStringValue(string.Empty);
		}
		else
		{
			writer.WriteNullValue();
		}
	}

	/// <summary>写一个文本块的 JSON 字符串值（不含属性名）：延迟 UTF-8 直接写，其余解码并去除落单代理项后再写。</summary>
	public static void WriteTextValue(Utf8JsonWriter writer, TextContent text)
	{
		if (text.TryGetUtf8(out var utf8) && !NeedsStringPath(utf8))
		{
			Write(writer, utf8);
			return;
		}

		writer.WriteStringValue(TextSanitizer.SanitizeSurrogates(text.Text));
	}

	/// <summary>写 <c>"propertyName": 文本块正文</c>。</summary>
	public static void WriteTextProperty(Utf8JsonWriter writer, string propertyName, TextContent text)
	{
		writer.WritePropertyName(propertyName);
		WriteTextValue(writer, text);
	}

	/// <summary>写一个思考块的 JSON 字符串值（不含属性名）：延迟 UTF-8 直接写，其余解码并去除落单代理项后再写。</summary>
	public static void WriteThinkingValue(Utf8JsonWriter writer, ThinkingContent thinking)
	{
		if (thinking.TryGetUtf8(out var utf8) && !NeedsStringPath(utf8))
		{
			Write(writer, utf8);
			return;
		}

		writer.WriteStringValue(TextSanitizer.SanitizeSurrogates(thinking.Thinking));
	}

	/// <summary>写 <c>"propertyName": 思考块正文</c>。</summary>
	public static void WriteThinkingProperty(Utf8JsonWriter writer, string propertyName, ThinkingContent thinking)
	{
		writer.WritePropertyName(propertyName);
		WriteThinkingValue(writer, thinking);
	}

	/// <summary>直接写路径的输出字节数（含两侧引号）。调用前须确认 <see cref="NeedsStringPath"/> 为 false。</summary>
	public static int DirectEncodedLength(ReadOnlySpan<byte> utf8)
	{
		var length = utf8.Length + 2;
		var index = 0;
		while (index < utf8.Length)
		{
			var relative = utf8[index..].IndexOfAny(Escapable);
			if (relative < 0)
			{
				break;
			}

			var position = index + relative;
			length += EscapeExtraBytes(utf8[position]);
			index = position + 1;
		}

		return length;
	}

	private static int EscapeExtraBytes(byte value) =>
		value is (byte)'"' or (byte)'\\' or (byte)'\b' or (byte)'\f' or (byte)'\n' or (byte)'\r' or (byte)'\t' ? 1 : 5;

	private static bool NeedsEscape(ReadOnlySpan<byte> utf8) => utf8.IndexOfAny(Escapable) >= 0;

	/// <summary>
	/// 这些多字节码点在 <see cref="Utf8JsonWriter"/> 里会被转义：C1 控制符（U+0080–U+009F）
	/// 与 U+2028 / U+2029。本类只处理单字节转义，调用方遇到它们要走字符串路径。
	/// </summary>
	public static bool NeedsStringPath(ReadOnlySpan<byte> utf8)
	{
		var index = 0;
		while (index < utf8.Length)
		{
			var relative = utf8[index..].IndexOfAny(StringPathCandidates);
			if (relative < 0)
			{
				return false;
			}

			var position = index + relative;
			var value = utf8[position];
			// 非 BMP（emoji 与扩展 CJK）：encoder 会写成一对 \uXXXX。
			if (value >= 0xF0)
			{
				return true;
			}

			if (value == 0xC2 && position + 1 < utf8.Length && utf8[position + 1] is >= 0x80 and <= 0x9F)
			{
				return true;
			}

			if (value == 0xE2 && position + 2 < utf8.Length && utf8[position + 1] == 0x80 && utf8[position + 2] is 0xA8 or 0xA9)
			{
				return true;
			}

			index = position + 1;
		}

		return false;
	}

	// 可能触发字符串路径的起始字节：非 BMP 前导（含非法 F5-FF 兜底）、C2、E2。
	private static readonly SearchValues<byte> StringPathCandidates = SearchValues.Create(BuildStringPathCandidates());

	private static byte[] BuildStringPathCandidates()
	{
		var values = new byte[18];
		for (var index = 0; index < 16; index++)
		{
			values[index] = (byte)(0xF0 + index);
		}

		values[16] = 0xC2;
		values[17] = 0xE2;
		return values;
	}

	private static readonly SearchValues<byte> Escapable = SearchValues.Create(BuildEscapable());

	private static byte[] BuildEscapable()
	{
		var values = new byte[35];
		for (var index = 0; index < 0x20; index++)
		{
			values[index] = (byte)index;
		}

		values[0x20] = (byte)'"';
		values[0x21] = (byte)'\\';
		values[0x22] = 0x7F;
		return values;
	}

	private static byte Hex(int nibble) => (byte)(nibble < 10 ? '0' + nibble : 'A' + nibble - 10);
}
