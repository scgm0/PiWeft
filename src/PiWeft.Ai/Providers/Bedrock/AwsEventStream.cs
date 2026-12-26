using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace PiWeft.Ai.Providers.Bedrock;

public sealed record AwsEventStreamMessage
{
	public required IReadOnlyDictionary<string, string> Headers { get; init; }

	public required byte[] Payload { get; init; }

	public string? EventType => Headers.GetValueOrDefault(":event-type");

	public string? MessageType => Headers.GetValueOrDefault(":message-type");

	public string? ErrorCode => Headers.GetValueOrDefault(":error-code");

	public string? ErrorMessage => Headers.GetValueOrDefault(":error-message");

	public bool IsEvent => MessageType is null or "event";

	public bool IsError => MessageType is "error" or "exception";

	public JsonDocument? ParseJson()
	{
		if (Payload.Length == 0)
		{
			return null;
		}

		return JsonDocument.Parse(Payload);
	}
}

/// <c>application/vnd.amazon.eventstream</c> 分帧的解码器，Bedrock 等 AWS 流式 API 都用这种格式。
/// 每条消息依次为：总长度、头部长度、前导 CRC、头部、payload、消息 CRC，全部大端序。
public static class AwsEventStream
{
	public const int PreludeLength = 12;

	public const int TrailerLength = 4;

	public static async IAsyncEnumerable<AwsEventStreamMessage> ReadAsync(
		Stream stream,
		[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		var prelude = new byte[PreludeLength];
		byte[]? frame = null;

		try
		{
			while (true)
			{
				if (!await ReadExactlyAsync(stream, prelude, cancellationToken).ConfigureAwait(false))
				{
					yield break;
				}

				var totalLength = (int)BinaryPrimitives.ReadUInt32BigEndian(prelude.AsSpan(0, 4));
				var headersLength = (int)BinaryPrimitives.ReadUInt32BigEndian(prelude.AsSpan(4, 4));
				var preludeCrc = BinaryPrimitives.ReadUInt32BigEndian(prelude.AsSpan(8, 4));

				if (totalLength < PreludeLength + TrailerLength || headersLength < 0 || headersLength > totalLength - PreludeLength - TrailerLength)
				{
					throw new InvalidDataException($"Malformed event stream frame: total={totalLength} headers={headersLength}");
				}

				// 前导 CRC 只覆盖两个长度字，不含 CRC 字段自身。
				if (Crc32.Compute(prelude.AsSpan(0, 8)) != preludeCrc)
				{
					throw new InvalidDataException("Event stream prelude CRC mismatch");
				}

				// 整帧读进复用的池缓冲，消息 CRC 直接对连续内存计算，不再把前导+其余部分复制一遍。
				if (frame is null || frame.Length < totalLength)
				{
					if (frame is not null)
					{
						ArrayPool<byte>.Shared.Return(frame);
					}

					frame = ArrayPool<byte>.Shared.Rent(Math.Max(totalLength, 4096));
				}

				prelude.CopyTo(frame, 0);
				if (!await ReadExactlyAsync(stream, frame.AsMemory(PreludeLength, totalLength - PreludeLength), cancellationToken).ConfigureAwait(false))
				{
					yield break; // 流在一帧中间结束，等同于连接被关闭
				}

				var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(totalLength - TrailerLength, TrailerLength));
				if (Crc32.Compute(frame.AsSpan(0, totalLength - TrailerLength)) != expectedCrc)
				{
					throw new InvalidDataException("Event stream message CRC mismatch");
				}

				var headers = ParseHeaders(frame.AsSpan(PreludeLength, headersLength));
				var payloadLength = totalLength - PreludeLength - headersLength - TrailerLength;
				var payload = frame.AsSpan(PreludeLength + headersLength, payloadLength).ToArray();

				yield return new AwsEventStreamMessage { Headers = headers, Payload = payload };
			}
		}
		finally
		{
			if (frame is not null)
			{
				ArrayPool<byte>.Shared.Return(frame);
			}
		}
	}

	public static Dictionary<string, string> ParseHeaders(ReadOnlySpan<byte> headers)
	{
		var result = new Dictionary<string, string>(StringComparer.Ordinal);
		var index = 0;

		while (index < headers.Length)
		{
			var nameLength = headers[index++];
			if (nameLength == 0 || index + nameLength > headers.Length)
			{
				throw new InvalidDataException("Malformed event stream header name");
			}

			var name = Encoding.UTF8.GetString(headers.Slice(index, nameLength));
			index += nameLength;

			if (index >= headers.Length)
			{
				throw new InvalidDataException($"Missing event stream header type for '{name}'");
			}

			var type = headers[index++];
			switch (type)
			{
				case 0: // 布尔真
					result[name] = "true";
					break;
				case 1: // 布尔假
					result[name] = "false";
					break;
				case 2: // 字节
					Require(headers, index, 1, name);
					result[name] = headers[index].ToString();
					index += 1;
					break;
				case 3: // 短整型
					Require(headers, index, 2, name);
					result[name] = BinaryPrimitives.ReadInt16BigEndian(headers.Slice(index, 2)).ToString();
					index += 2;
					break;
				case 4: // 整型
					Require(headers, index, 4, name);
					result[name] = BinaryPrimitives.ReadInt32BigEndian(headers.Slice(index, 4)).ToString();
					index += 4;
					break;
				case 5: // 长整型
					Require(headers, index, 8, name);
					result[name] = BinaryPrimitives.ReadInt64BigEndian(headers.Slice(index, 8)).ToString();
					index += 8;
					break;
				case 6: // 字节数组
				{
					Require(headers, index, 2, name);
					var length = BinaryPrimitives.ReadUInt16BigEndian(headers.Slice(index, 2));
					index += 2;
					Require(headers, index, length, name);
					result[name] = Convert.ToBase64String(headers.Slice(index, length));
					index += length;
					break;
				}
				case 7: // 字符串
				{
					Require(headers, index, 2, name);
					var length = BinaryPrimitives.ReadUInt16BigEndian(headers.Slice(index, 2));
					index += 2;
					Require(headers, index, length, name);
					result[name] = Encoding.UTF8.GetString(headers.Slice(index, length));
					index += length;
					break;
				}
				case 8: // 时间戳
					Require(headers, index, 8, name);
					result[name] = BinaryPrimitives.ReadInt64BigEndian(headers.Slice(index, 8)).ToString();
					index += 8;
					break;
				case 9: // UUID
				{
					Require(headers, index, 16, name);
					var bytes = headers.Slice(index, 16);
					result[name] = new Guid(bytes, bigEndian: true).ToString();
					index += 16;
					break;
				}
				default:
					// 出现未知的头类型时，后面的内容无法可靠解析。
					return result;
			}
		}

		return result;
	}

	private static void Require(ReadOnlySpan<byte> headers, int index, int length, string name)
	{
		if (index + length > headers.Length)
		{
			throw new InvalidDataException($"Truncated event stream header value for '{name}'");
		}
	}

	public static byte[] Encode(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> payload)
	{
		var headerBlock = EncodeHeaders(headers);
		var totalLength = PreludeLength + headerBlock.Length + payload.Length + TrailerLength;

		var message = new byte[totalLength];
		BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(0, 4), (uint)totalLength);
		BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4, 4), (uint)headerBlock.Length);
		BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(8, 4), Crc32.Compute(message.AsSpan(0, 8)));
		headerBlock.CopyTo(message.AsSpan(PreludeLength));
		payload.CopyTo(message.AsSpan(PreludeLength + headerBlock.Length));
		BinaryPrimitives.WriteUInt32BigEndian(
			message.AsSpan(totalLength - TrailerLength, 4),
			Crc32.Compute(message.AsSpan(0, totalLength - TrailerLength)));

		return message;
	}

	private static byte[] EncodeHeaders(IReadOnlyDictionary<string, string> headers)
	{
		var buffer = new List<byte>(64);
		foreach (var (name, value) in headers)
		{
			var nameBytes = Encoding.UTF8.GetBytes(name);
			buffer.Add((byte)nameBytes.Length);
			buffer.AddRange(nameBytes);
			buffer.Add(7); // 字符串类型

			var valueBytes = Encoding.UTF8.GetBytes(value);
			buffer.Add((byte)(valueBytes.Length >> 8));
			buffer.Add((byte)(valueBytes.Length & 0xFF));
			buffer.AddRange(valueBytes);
		}

		return [.. buffer];
	}

	private static Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken) =>
		ReadExactlyAsync(stream, buffer.AsMemory(), cancellationToken);

	private static async Task<bool> ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
	{
		var offset = 0;
		while (offset < buffer.Length)
		{
			var read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
			if (read == 0)
			{
				return offset == 0 ? false : throw new InvalidDataException("Event stream ended mid-frame");
			}

			offset += read;
		}

		return true;
	}
}

internal static class Crc32
{
	private static readonly uint[] Table = BuildTable();

	public static uint Compute(ReadOnlySpan<byte> data)
	{
		var crc = 0xFFFFFFFFu;
		foreach (var b in data)
		{
			crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
		}

		return crc ^ 0xFFFFFFFFu;
	}

	private static uint[] BuildTable()
	{
		var table = new uint[256];
		for (uint i = 0; i < 256; i++)
		{
			var value = i;
			for (var bit = 0; bit < 8; bit++)
			{
				value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
			}

			table[i] = value;
		}

		return table;
	}
}
