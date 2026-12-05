using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;

namespace PiWeft.BrowserUser;

/// <summary>
/// 从 <c>Page.captureScreenshot</c> 的原始响应里解出图片字节。
/// 截图 base64 有几百 KB，走 JsonNode 会先建一条同长度的字符串、再解一次 Base64；
/// 这里直接用 reader 拿值的 UTF-8 切片就地解码，省掉那两笔。
/// </summary>
internal static class ScreenshotPayload
{
	/// <summary>解析 <c>{"data":"&lt;base64&gt;"}</c>；拿不到数据时抛 <see cref="BrowserException"/>。</summary>
	public static byte[] Decode(ReadOnlySpan<byte> payload)
	{
		var reader = new Utf8JsonReader(payload);
		if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
		{
			while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
			{
				var isData = reader.ValueTextEquals("data"u8);
				if (!reader.Read())
				{
					break;
				}

				if (isData && reader.TokenType == JsonTokenType.String)
				{
					var bytes = reader.ValueIsEscaped
						? Convert.FromBase64String(reader.GetString() ?? string.Empty)
						: FromBase64(reader.ValueSpan);
					if (bytes.Length == 0)
					{
						throw new BrowserException("截图返回空数据。");
					}

					return bytes;
				}

				if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
				{
					reader.Skip();
				}
			}
		}

		throw new BrowserException("截图返回空数据。");
	}

	private static byte[] FromBase64(ReadOnlySpan<byte> encoded)
	{
		// 每 4 个字符出 3 个字节，带 padding 的末组会少写，按 written 裁。
		var decoded = new byte[encoded.Length / 4 * 3];
		// 注意参数顺序：bytesConsumed 在前，bytesWritten 在后。
		if (Base64.DecodeFromUtf8(encoded, decoded, out _, out var written) != OperationStatus.Done)
		{
			throw new BrowserException("截图数据不是合法的 Base64。");
		}

		if (written == decoded.Length)
		{
			return decoded;
		}

		return written == 0 ? [] : decoded[..written];
	}
}
