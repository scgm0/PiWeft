using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 并行工具调用里的同文件写入：每次 <c>edit</c> 都是「读—改—写」，
/// 不串行化时后写的那次会拿着旧内容，前一次修改被静默覆盖。
public class FileToolsTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-files-" + Guid.NewGuid().ToString("N")[..8]);

	public FileToolsTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private static AgentToolResult Execute(AgentTool tool, JsonObject arguments) =>
		tool.Execute(new AgentToolInvocation
		{
			ToolCallId = Guid.NewGuid().ToString("N"),
			ToolName = tool.Name,
			Arguments = arguments,
		}).GetAwaiter().GetResult();

	private static JsonObject EditArguments(string path, string marker) => new()
	{
		["path"] = path,
		["edits"] = new JsonArray(new JsonObject
		{
			["oldText"] = "anchor",
			["newText"] = "anchor " + marker,
		}),
	};

	[Fact]
	public async Task ConcurrentEditsToTheSameFileAllApply()
	{
		var file = Path.Combine(_root, "shared.txt");
		File.WriteAllText(file, "anchor");
		var tool = FileTools.Edit(_root);

		var edits = Enumerable.Range(1, 16)
			.Select(index => Task.Run(() => Execute(tool, EditArguments("shared.txt", "#" + index))))
			.ToArray();

		await Task.WhenAll(edits);

		var text = File.ReadAllText(file);
		for (var index = 1; index <= 16; index++)
		{
			Assert.Contains($"#{index}", text, StringComparison.Ordinal);
		}
	}

	[Fact]
	public async Task CurrentContentIsReadAfterThePreviousEditWrote()
	{
		// 每次 edit 都建立在上一份内容之上：把唯一标记逐个追加，最后一次必须包含全部。
		var file = Path.Combine(_root, "chain.txt");
		File.WriteAllText(file, "anchor");
		var tool = FileTools.Edit(_root);

		for (var index = 0; index < 8; index++)
		{
			await Task.Run(() => Execute(tool, new JsonObject
			{
				["path"] = "chain.txt",
				["edits"] = new JsonArray(new JsonObject
				{
					["oldText"] = "anchor",
					["newText"] = "anchor " + index,
				}),
			}));
		}

		var text = File.ReadAllText(file);
		Assert.StartsWith("anchor", text, StringComparison.Ordinal);
		Assert.Equal(8, text.Split(' ').Length - 1);
	}

	[Fact]
	public async Task SymlinkAliasesShareTheSameLock()
	{
		if (OperatingSystem.IsWindows())
		{
			return; // 创建符号链接需要额外权限，Windows 上不作为回归用例。
		}

		var real = Path.Combine(_root, "real.txt");
		var alias = Path.Combine(_root, "alias.txt");
		File.WriteAllText(real, "anchor");
		File.CreateSymbolicLink(alias, real);
		var tool = FileTools.Edit(_root);

		var edits = Enumerable.Range(1, 8)
			.Select(index => Task.Run(() => Execute(
				tool,
				EditArguments(index % 2 == 0 ? "real.txt" : "alias.txt", "#" + index))))
			.ToArray();

		await Task.WhenAll(edits);

		var text = File.ReadAllText(real);
		for (var index = 1; index <= 8; index++)
		{
			Assert.Contains($"#{index}", text, StringComparison.Ordinal);
		}
	}

	[Fact]
	public void WriteFollowsSymlinksInsteadOfReplacingThem()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var real = Path.Combine(_root, "link-real.txt");
		var alias = Path.Combine(_root, "link-alias.txt");
		File.WriteAllText(real, "old");
		File.CreateSymbolicLink(alias, real);

		Execute(FileTools.Write(_root), new JsonObject
		{
			["path"] = "link-alias.txt",
			["content"] = "new",
		});

		Assert.Equal("new", File.ReadAllText(real));
		Assert.NotNull(new FileInfo(alias).LinkTarget);
	}

	[Fact]
	public void WriteKeepsTheInodeSoAlreadyOpenHandlesSeeTheNewContent()
	{
		if (OperatingSystem.IsWindows())
		{
			return; // Windows 上「重命名覆盖被占用的文件」直接失败，不比这层语义。
		}

		var file = Path.Combine(_root, "inode.txt");
		File.WriteAllText(file, "old");
		// 先拿着旧 inode，再让工具覆盖：临时文件 + rename 会让这个句柄指着已经被注销的旧 inode，
		// 硬链接也罢、别的进程打开的句柄也罢，都会停在旧内容上。就地写才与 pi 的 fs.writeFile 一致。
		using var handle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		using var reader = new StreamReader(handle, leaveOpen: true);

		Execute(FileTools.Write(_root), new JsonObject
		{
			["path"] = "inode.txt",
			["content"] = "new",
		});

		handle.Position = 0;
		Assert.Equal("new", reader.ReadToEnd());
	}

	[Fact]
	public void EditStillFailsOnMissingFile()
	{
		var tool = FileTools.Edit(_root);

		Assert.Throws<FileNotFoundException>(() => Execute(tool, EditArguments("missing.txt", "#1")));
	}

	[Fact]
	public void EditAfterAnExternalChangeIsRejected()
	{
		var state = new FileReadState();
		var file = Path.Combine(_root, "stale.txt");
		File.WriteAllText(file, "anchor\nfirst line\n");

		Execute(FileTools.Read(_root, readState: state), new JsonObject { ["path"] = "stale.txt" });
		// 内容变长、时间戳也换：另一种会话（或 bash、编辑器）改过的样子。
		File.WriteAllText(file, "anchor\nfirst line\nsecond line\n");

		var result = Execute(FileTools.Edit(_root, state), EditArguments("stale.txt", "#1"));

		Assert.True(result.IsError);
		Assert.Contains("STALE_FILE", Text(result), StringComparison.Ordinal);
		Assert.DoesNotContain("anchor #1", File.ReadAllText(file), StringComparison.Ordinal);
	}

	[Fact]
	public void WriteAfterAnExternalChangeIsRejected()
	{
		var state = new FileReadState();
		var file = Path.Combine(_root, "stale-write.txt");
		File.WriteAllText(file, "anchor");

		Execute(FileTools.Read(_root, readState: state), new JsonObject { ["path"] = "stale-write.txt" });
		File.WriteAllText(file, "anchor plus something");

		var result = Execute(FileTools.Write(_root, state), new JsonObject
		{
			["path"] = "stale-write.txt",
			["content"] = "overwritten",
		});

		Assert.True(result.IsError);
		Assert.Contains("STALE_FILE", Text(result), StringComparison.Ordinal);
		Assert.Equal("anchor plus something", File.ReadAllText(file));
	}

	[Fact]
	public void ReadingWithoutAChangeKeepsEditsAllowed()
	{
		var state = new FileReadState();
		var file = Path.Combine(_root, "fresh.txt");
		File.WriteAllText(file, "anchor");

		Execute(FileTools.Read(_root, readState: state), new JsonObject { ["path"] = "fresh.txt" });

		// 写完自己的改动之后会重新记一次，所以同一个会话里的第二次 edit 不该被自己拦。
		Assert.False(Execute(FileTools.Edit(_root, state), EditArguments("fresh.txt", "#1")).IsError);
		Assert.False(Execute(FileTools.Edit(_root, state), EditArguments("fresh.txt", "#2")).IsError);
		Assert.Equal("anchor #2 #1", File.ReadAllText(file));
	}

	[Fact]
	public void WriteAfterTheFileWasDeletedCreatesItAgain()
	{
		var state = new FileReadState();
		var file = Path.Combine(_root, "gone.txt");
		File.WriteAllText(file, "anchor");

		Execute(FileTools.Read(_root, readState: state), new JsonObject { ["path"] = "gone.txt" });
		// 读之后被外部工具删了（git clean、dotnet clean）：读过的内容也没了，不该拦新建。
		File.Delete(file);

		var result = Execute(FileTools.Write(_root, state), new JsonObject
		{
			["path"] = "gone.txt",
			["content"] = "recreated",
		});

		Assert.False(result.IsError);
		Assert.Equal("recreated", File.ReadAllText(file));
	}

	[Fact]
	public void AnotherSpellingOfTheSamePathKeepsTheGuard()
	{
		var state = new FileReadState();
		var file = Path.Combine(_root, "spelled.txt");
		File.WriteAllText(file, "anchor");

		Execute(FileTools.Read(_root, readState: state), new JsonObject { ["path"] = "spelled.txt" });
		File.WriteAllText(file, "anchor plus something");

		var result = Execute(FileTools.Edit(_root, state), EditArguments("./spelled.txt", "#1"));

		Assert.True(result.IsError);
		Assert.Contains("STALE_FILE", Text(result), StringComparison.Ordinal);
	}

	[Fact]
	public void UnreadFilesStayWritable()
	{
		var file = Path.Combine(_root, "never-read.txt");
		File.WriteAllText(file, "anchor");

		Assert.False(Execute(FileTools.Edit(_root, new FileReadState()), EditArguments("never-read.txt", "#1")).IsError);
	}

	private static string Text(AgentToolResult result) =>
		string.Join("\n", result.Content.OfType<TextContent>().Select(content => content.Text));

	[Fact]
	public void SessionEditToolUsesTheSessionsReadRecord()
	{
		var file = Path.Combine(_root, "wired.txt");
		File.WriteAllText(file, "anchor");
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Session = SessionManager.InMemory(_root),
			Tools = null,
			Skills = [],
			PromptTemplates = [],
			Model = new Model { Id = "test", Provider = "test", ContextWindow = 128000 },
			StreamFn = static (_, _, _) => throw new InvalidOperationException(),
		});

		Execute(session.Tools.Single(tool => tool.Name == "read"), new JsonObject { ["path"] = "wired.txt" });
		File.WriteAllText(file, "anchor plus something");

		var result = Execute(session.Tools.Single(tool => tool.Name == "edit"), EditArguments("wired.txt", "#1"));

		Assert.True(result.IsError);
		Assert.Contains("STALE_FILE", Text(result), StringComparison.Ordinal);
	}
}
