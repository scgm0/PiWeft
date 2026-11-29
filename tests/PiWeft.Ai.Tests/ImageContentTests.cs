using System.Text.Json;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 图像块的内存表示：字节常驻，base64 只在写出时生成。
public class ImageContentTests
{
	private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01, 0x02];

	[Fact]
	public void FromBytesGeneratesTheSameBase64()
	{
		var image = ImageContent.FromBytes(Png, "image/png");

		Assert.Equal(Convert.ToBase64String(Png), image.Data);
		Assert.Equal(image.Data.Length, image.DataLength);
		Assert.True(image.TryGetBytes(out var bytes));
		Assert.Equal(Png, bytes.ToArray());
	}

	[Fact]
	public void DataIsNotCachedForByteBackedImages()
	{
		var image = ImageContent.FromBytes(Png, "image/png");

		// 每次访问重新编码：读一次不能把 UTF-16 又常驻回来。
		Assert.NotSame(image.Data, image.Data);
	}

	[Fact]
	public void StringBackedImageDecodesLazily()
	{
		var image = new ImageContent { Data = Convert.ToBase64String(Png), MimeType = "image/png" };

		Assert.True(image.TryGetBytes(out var bytes));
		Assert.Equal(Png, bytes.ToArray());
		Assert.Equal(Convert.ToBase64String(Png).Length, image.DataLength);
	}

	[Fact]
	public void NonCanonicalBase64StaysAStringAndRoundTripsUnchanged()
	{
		var image = new ImageContent { Data = "not base64 !!", MimeType = "image/png" };

		Assert.False(image.TryGetBytes(out _));
		var line = PiJson.SerializeMessage(new UserMessage
		{
			Content = MessageContent.FromBlocks([image]),
		});

		Assert.Contains("\"data\":\"not base64 !!\"", line);
		var back = Assert.IsType<UserMessage>(PiJson.DeserializeMessage(line));
		Assert.Equal("not base64 !!", Assert.IsType<ImageContent>(Assert.Single(back.Content.Blocks!)).Data);
	}

	[Fact]
	public void SerializationIsByteIdenticalToTheStringForm()
	{
		var base64 = Convert.ToBase64String(Png);
		var bytes = new UserMessage
		{
			Content = MessageContent.FromBlocks([ImageContent.FromBytes(Png, "image/png")]),
			Timestamp = 3,
		};
		var stringForm = new UserMessage
		{
			Content = MessageContent.FromBlocks([new ImageContent { Data = base64, MimeType = "image/png" }]),
			Timestamp = 3,
		};

		Assert.Equal(PiJson.SerializeMessage(stringForm), PiJson.SerializeMessage(bytes));
	}

	[Fact]
	public void EqualityIgnoresTheBackingRepresentation()
	{
		var base64 = Convert.ToBase64String(Png);
		var bytes = ImageContent.FromBytes(Png, "image/png");
		var text = new ImageContent { Data = base64, MimeType = "image/png" };

		Assert.Equal(text, bytes);
		Assert.Equal(text.GetHashCode(), bytes.GetHashCode());
	}

	[Fact]
	public void EqualityComparesLazyImagesByBytes()
	{
		var bytes = ImageContent.FromBytes(Png, "image/png");
		var lazy = ImageContent.FromLoader(() => Png, Png.Length, "image/png");

		Assert.Equal(bytes, lazy);
		Assert.Equal(bytes.GetHashCode(), lazy.GetHashCode());
	}

	[Fact]
	public void LargePayloadSerializesToCanonicalBase64()
	{
		var payload = new byte[64 * 1024];
		Random.Shared.NextBytes(payload);
		var image = ImageContent.FromBytes(payload, "image/png");

		var message = new UserMessage { Content = MessageContent.FromBlocks([image]) };
		var json = PiJson.SerializeMessage(message);
		using var document = JsonDocument.Parse(json);
		var data = document.RootElement.GetProperty("content")[0].GetProperty("data").GetString();

		Assert.Equal(Convert.ToBase64String(payload), data);
	}
}
