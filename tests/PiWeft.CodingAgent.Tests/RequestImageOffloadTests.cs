using PiWeft.Ai;
using PiWeft.CodingAgent;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 请求体图片预算：超了从最旧开始落盘，上下文只留路径。
public sealed class RequestImageOffloadTests : IDisposable
{
	private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "piweft-offload-" + Guid.NewGuid().ToString("N"));

	public void Dispose()
	{
		try
		{
			if (Directory.Exists(_agentDir))
			{
				Directory.Delete(_agentDir, recursive: true);
			}
		}
		catch (IOException)
		{
			// 清理失败不影响断言结果。
		}
	}

	[Fact]
	public void LeavesMessagesAloneWhenTheBudgetFits()
	{
		var messages = new Message[] { UserWithImage("old", 32), UserWithImage("new", 32) };

		var result = RequestImageOffload.Apply(messages, 10_000, _agentDir);

		Assert.Same(messages, result);
		Assert.False(Directory.Exists(Path.Combine(_agentDir, RequestImageOffload.DirectoryName)));
	}

	[Fact]
	public void DropsTheOldestImagesFirstAndKeepsTheNewest()
	{
		var messages = new Message[]
		{
			UserWithImage("oldest", 400),
			UserWithImage("middle", 400),
			UserWithImage("newest", 400),
		};

		var result = RequestImageOffload.Apply(messages, 600, _agentDir);

		Assert.Equal(3, result.Count);
		Assert.StartsWith("(image omitted:", noteOf(result[0]));
		Assert.StartsWith("(image omitted:", noteOf(result[1]));
		Assert.IsType<ImageContent>(blocks(result[2])[1]);
		// 预算 600 只够留一张：留哪张看的是先后，不是体积。
		Assert.Equal(0, RequestImageOffload.BytesOf(result[0]));
	}

	[Fact]
	public void SavesTheDroppedImageAndNamesThePath()
	{
		var messages = new Message[] { UserWithImage("oldest", 400), UserWithImage("newest", 400) };

		var result = RequestImageOffload.Apply(messages, 400, _agentDir);

		var note = noteOf(result[0]);
		var path = note[(note.IndexOf("saved to ", StringComparison.Ordinal) + "saved to ".Length)..].TrimEnd(')');
		Assert.True(File.Exists(path), path);
		Assert.Equal(imageOf(messages[0]).Data, Convert.ToBase64String(File.ReadAllBytes(path)));
		Assert.EndsWith(".png", path, StringComparison.Ordinal);
	}

	[Fact]
	public void WritesTheSameImageOnlyOnce()
	{
		var messages = new Message[] { UserWithImage("same", 400), UserWithImage("same", 400) };

		RequestImageOffload.Apply(messages, 400, _agentDir);
		RequestImageOffload.Apply(messages, 400, _agentDir);

		Assert.Single(Directory.GetFiles(Path.Combine(_agentDir, RequestImageOffload.DirectoryName)));
	}

	[Fact]
	public void FallsBackToAPlainNoteWhenTheFileCannotBeWritten()
	{
		// agent 目录被一个文件占住，建子目录必然失败。
		Directory.CreateDirectory(Path.GetDirectoryName(_agentDir)!);
		File.WriteAllText(_agentDir, string.Empty);
		try
		{
			var messages = new Message[] { UserWithImage("oldest", 400), UserWithImage("newest", 400) };

			var result = RequestImageOffload.Apply(messages, 400, _agentDir);

			Assert.Equal("(image omitted: request image budget exceeded)", noteOf(result[0]));
		}
		finally
		{
			File.Delete(_agentDir);
		}
	}

	[Fact]
	public void TrimsTheAttachmentDirectoryWhenItGrowsTooLarge()
	{
		var directory = Path.Combine(_agentDir, RequestImageOffload.DirectoryName);
		Directory.CreateDirectory(directory);
		for (var index = 0; index <= RequestImageOffload.MaxFiles; index++)
		{
			var path = Path.Combine(directory, $"seed{index}.png");
			File.WriteAllBytes(path, [1]);
			File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(index));
		}

		var messages = new Message[] { UserWithImage("oldest", 400), UserWithImage("newest", 400) };
		RequestImageOffload.Apply(messages, 400, _agentDir);

		var files = Directory.GetFiles(directory);
		Assert.Equal(RequestImageOffload.MaxFiles, files.Length);
		// 按修改时间从旧到新删，刚写进去的那张一定还在。
		Assert.DoesNotContain(files, file => file.EndsWith("seed0.png", StringComparison.Ordinal));
		Assert.Contains(files, file => file.EndsWith(".png", StringComparison.Ordinal) && !file.Contains("seed", StringComparison.Ordinal));
	}

	[Fact]
	public void CoversToolResultAndCustomMessages()
	{
		var messages = new Message[]
		{
			new ToolResultMessage
			{
				ToolCallId = "call-1",
				ToolName = "computer_read",
				Content = [Image(500)],
			},
			new CustomMessage
			{
				CustomRole = "user",
				Content = MessageContent.FromBlocks([Image(500)]),
			},
		};

		// 预算只比一张多一点点：刚好落盘最旧那张，最新的留着。
		var result = RequestImageOffload.Apply(messages, (int)RequestImageOffload.BytesOf(messages[0]) + 1, _agentDir);

		Assert.Contains("saved to ", noteOf(result[0]), StringComparison.Ordinal);
		Assert.IsType<ImageContent>(Assert.Single(((CustomMessage)result[1]).Content.Blocks!));
	}

	// 原消息是「正文 + 图」，替换后是「正文 + 括注」，两者都是两块。
	private static string noteOf(Message message) => Assert.IsType<TextContent>(blocks(message)[^1]).Text;

	private static ImageContent? ImageOf(Message message)
	{
		foreach (var block in blocks(message))
		{
			if (block is ImageContent image)
			{
				return image;
			}
		}

		return null;
	}

	private static IReadOnlyList<ContentBlock> blocks(Message message) => message switch
	{
		UserMessage user => user.Content.Blocks ?? [],
		ToolResultMessage result => result.Content,
		CustomMessage custom => custom.Content.Blocks ?? [],
		_ => [],
	};

	private static ImageContent imageOf(Message message) => ImageOf(message)!;

	private static ContentBlock Image(int size) => ImageContent.FromBytes(new byte[size], "image/png");

	private static UserMessage UserWithImage(string text, int size) => new()
	{
		Content = MessageContent.FromBlocks([new TextContent { Text = text }, Image(size)]),
	};

	[Fact]
	public void RewritesTheFileWhenTheCachedOneWasTrimmedAway()
	{
		var messages = new Message[] { UserWithImage("cached", 400) };
		var first = RequestImageOffload.Apply(messages, 400, _agentDir);
		var path = Assert.Single(Directory.GetFiles(Path.Combine(_agentDir, RequestImageOffload.DirectoryName)));
		Assert.Contains(path, noteOf(first[0]), StringComparison.Ordinal);

		// 缓存的路径记在实例上；文件被 trim 删掉后必须能重新写出来，而不是给出一个空路径。
		File.Delete(path);
		var second = RequestImageOffload.Apply(messages, 400, _agentDir);

		Assert.True(File.Exists(path));
		Assert.Contains(path, noteOf(second[0]), StringComparison.Ordinal);
	}
}
