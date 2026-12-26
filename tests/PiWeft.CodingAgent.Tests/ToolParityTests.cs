using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 针对与 pi / PiDeck 行为对齐的回归用例。工具名、参数与真实 CLI 调用一致。
public sealed class ToolParityTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-parity-" + Guid.NewGuid().ToString("N")[..8]);

	public ToolParityTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private static AgentToolInvocation Invoke(string tool, JsonObject arguments, CancellationToken cancellationToken = default) => new()
	{
		ToolCallId = "call-1",
		ToolName = tool,
		Arguments = arguments,
		CancellationToken = cancellationToken,
	};

	private static string Text(AgentToolResult result) =>
		string.Concat(result.Content.OfType<TextContent>().Select(static block => block.Text));

	private string Write(string relativePath, string content)
	{
		var path = Path.Combine(_root, relativePath);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content);
		return path;
	}

	[Fact]
	public async Task Edit_PreservesMixedLineEndingsOnUntouchedLines()
	{
		var path = Write("mixed.txt", "a\nb\r\nc\n");

		await FileTools.Edit(_root).Execute(Invoke("edit", new JsonObject
		{
			["path"] = "mixed.txt",
			["edits"] = new JsonArray(new JsonObject { ["oldText"] = "b", ["newText"] = "B" }),
		}));

		Assert.Equal("a\nB\r\nc\n", File.ReadAllText(path));
	}

	[Theory]
	[InlineData("""[{"oldText":"hello","newText":"hi"}]""")]
	[InlineData("""{"oldText":"hello","newText":"hi"}""")]
	public async Task Edit_AcceptsPiArgumentVariants(string edits)
	{
		var path = Write("coerce.txt", "hello world");
		var arguments = new JsonObject
		{
			["path"] = "coerce.txt",
			["edits"] = edits,
		};

		await FileTools.Edit(_root).Execute(Invoke("edit", arguments));

		Assert.Equal("hi world", File.ReadAllText(path));
	}

	[Fact]
	public async Task Edit_AcceptsLegacyTopLevelOldTextAndNewText()
	{
		var path = Write("legacy.txt", "hello world");

		await FileTools.Edit(_root).Execute(Invoke("edit", new JsonObject
		{
			["path"] = "legacy.txt",
			["oldText"] = "hello",
			["newText"] = "hi",
		}));

		Assert.Equal("hi world", File.ReadAllText(path));
	}

	[Fact]
	public async Task Write_DoesNotReplaceAReadOnlyFileOnUnix()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var path = Write("readonly.txt", "old");
		File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

		await Assert.ThrowsAsync<InvalidOperationException>(() =>
			FileTools.Write(_root).Execute(Invoke("write", new JsonObject
			{
				["path"] = "readonly.txt",
				["content"] = "new",
			})));

		Assert.Equal("old", File.ReadAllText(path));
	}

	[Fact]
	public async Task Read_AcceptsFileUrlsAndAtPrefixedPaths()
	{
		var path = Write("url target.txt", "hello");
		var uri = new Uri(path).AbsoluteUri;

		var byUrl = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = uri }));
		Assert.Equal("hello", Text(byUrl));

		var byAt = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "@" + path }));
		Assert.Equal("hello", Text(byAt));
	}

	[Fact]
	public async Task Read_MatchesPiSpellingVariantsForExistingFiles()
	{
		Write("会議 メモ.md", "plain");
		var spaced = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "会議\u3000メモ.md" }));
		Assert.Equal("plain", Text(spaced));

		// 同目录两种写法都存在时原写法优先。
		Write("会議\u3000メモ.md", "unicode");
		var exact = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "会議\u3000メモ.md" }));
		Assert.Equal("unicode", Text(exact));

		Write("report 9.30\u202FAM.txt", "narrow");
		var ampm = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "report 9.30 AM.txt" }));
		Assert.Equal("narrow", Text(ampm));

		Write("it\u2019s.txt", "curly");
		var quote = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "it's.txt" }));
		Assert.Equal("curly", Text(quote));

		var decomposed = "caf\u00E9.txt".Normalize(NormalizationForm.FormD);
		Write(decomposed, "decomposed");
		var nfd = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "caf\u00E9.txt" }));
		Assert.Equal("decomposed", Text(nfd));
	}

	[Fact]
	public async Task Write_KeepsPathAsWrittenForAtPrefixAndUnicodeSpaces()
	{
		Write("plain.txt", "old");
		await FileTools.Write(_root).Execute(Invoke("write", new JsonObject
		{
			["path"] = "@plain.txt",
			["content"] = "new",
		}));

		Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "plain.txt")));
		Assert.Equal("new", File.ReadAllText(Path.Combine(_root, "@plain.txt")));

		await FileTools.Write(_root).Execute(Invoke("write", new JsonObject
		{
			["path"] = "会議\u3000メモ.md",
			["content"] = "unicode",
		}));

		Assert.True(File.Exists(Path.Combine(_root, "会議\u3000メモ.md")));
	}

	[Fact]
	public async Task Edit_ReportsAndPatchesMatchedSpelling()
	{
		Write("会議 メモ.md", "hello");

		var result = await FileTools.Edit(_root).Execute(Invoke("edit", new JsonObject
		{
			["path"] = "会議\u3000メモ.md",
			["edits"] = new JsonArray(new JsonObject { ["oldText"] = "hello", ["newText"] = "hi" }),
		}));

		// 命中的是普通空格那个拼写，消息与 patch 都报它，不报请求里的全角空格写法。
		Assert.Contains("会議 メモ.md", Text(result));
		Assert.Contains("会議 メモ.md", result.Details?["patch"]?.GetValue<string>());
	}

	[Fact]
	public async Task Read_DoesNotFallBackPastAFileWhereADirectoryWasExpected()
	{
		if (OperatingSystem.IsWindows()) return;
		Write("dir space/x.txt", "alternative");
		Write("dir\u3000space", "blocker");

		var result = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject
		{
			["path"] = "dir\u3000space/x.txt",
		}));
		Assert.True(result.IsError);
		Assert.Contains("Could not check", Text(result));
		Assert.DoesNotContain("alternative", Text(result));

		await Assert.ThrowsAsync<InvalidOperationException>(() => FileTools.Edit(_root).Execute(Invoke("edit", new JsonObject
		{
			["path"] = "dir\u3000space/x.txt",
			["edits"] = new JsonArray(new JsonObject { ["oldText"] = "alternative", ["newText"] = "changed" }),
		})));
		Assert.Equal("alternative", File.ReadAllText(Path.Combine(_root, "dir space/x.txt")));

		var lsError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
			SearchTools.Ls(_root).Execute(Invoke("ls", new JsonObject { ["path"] = "dir\u3000space/x.txt" })));
		Assert.Contains("Could not check", lsError.Message);
	}

	[Fact]
	public async Task DanglingSymlinkWinsOverPlainSpaceAlternate()
	{
		if (OperatingSystem.IsWindows()) return;
		Write("dangling space.txt", "alternative");
		var link = Path.Combine(_root, "dangling\u3000space.txt");
		File.CreateSymbolicLink(link, Path.Combine(_root, "missing-target"));

		var probe = ToolPaths.ProbeExisting("dangling\u3000space.txt", _root);
		Assert.Equal(ToolPaths.PathLookupStatus.Found, probe.Status);
		Assert.Equal(link, probe.Candidate.AbsolutePath);

		await Assert.ThrowsAnyAsync<IOException>(() => FileTools.Read(_root).Execute(Invoke("read", new JsonObject
		{
			["path"] = "dangling\u3000space.txt",
		})));
		await Assert.ThrowsAnyAsync<IOException>(() => FileTools.Edit(_root).Execute(Invoke("edit", new JsonObject
		{
			["path"] = "dangling\u3000space.txt",
			["edits"] = new JsonArray(new JsonObject { ["oldText"] = "alternative", ["newText"] = "changed" }),
		})));
		Assert.Equal("alternative", File.ReadAllText(Path.Combine(_root, "dangling space.txt")));
	}

	[Fact]
	public async Task PermissionFailureStopsBeforeTryingAlternateSpelling()
	{
		if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
		var locked = Path.Combine(_root, "locked\u3000dir");
		Directory.CreateDirectory(locked);
		File.WriteAllText(Path.Combine(locked, "file.txt"), "real");
		Write("locked dir/file.txt", "alternative");
		File.SetUnixFileMode(locked, UnixFileMode.None);
		try
		{
			var result = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject
			{
				["path"] = "locked\u3000dir/file.txt",
			}));
			Assert.True(result.IsError);
			Assert.Contains("Could not check", Text(result));
			Assert.DoesNotContain("alternative", Text(result));

			await Assert.ThrowsAsync<InvalidOperationException>(() => FileTools.Edit(_root).Execute(Invoke("edit", new JsonObject
			{
				["path"] = "locked\u3000dir/file.txt",
				["edits"] = new JsonArray(new JsonObject { ["oldText"] = "alternative", ["newText"] = "changed" }),
			})));
			Assert.Equal("alternative", File.ReadAllText(Path.Combine(_root, "locked dir/file.txt")));
		}
		finally
		{
			File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		}
	}

	[Fact]
	public async Task Read_DetectsImagesByMagicBytesNotByExtension()
	{
		Write("fake.png", "this is plain text");
		var textResult = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "fake.png" }));
		Assert.DoesNotContain(textResult.Content, static block => block is ImageContent);

		var pngPath = Path.Combine(_root, "image.txt");
		File.WriteAllBytes(pngPath, RealOnePixelPng());

		var imageResult = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "image.txt" }));
		Assert.Contains(imageResult.Content, static block => block is ImageContent);
		Assert.Contains("Read image file image.txt [image/png]", Text(imageResult));
	}

	[Fact]
	public async Task Read_KeepsOriginalBytesWhenAutoResizeIsOff()
	{
		var png = Sdcb.SimdCodecs.Png.PngWriter.Encode(new byte[4 * 4 * 4], 4, 4);
		File.WriteAllBytes(Path.Combine(_root, "shot.png"), png);
		var model = ScriptedSessions.Model() with
		{
			Input = ["text", "image"],
			InputLimits = new JsonObject
			{
				["images"] = new JsonObject { ["resize"] = new JsonObject { ["maxWidth"] = 2, ["maxHeight"] = 2 } },
			},
		};
		var tool = FileTools.Read(_root, () => model, static () => false);

		var result = await tool.Execute(Invoke("read", new JsonObject { ["path"] = "shot.png" }));

		var image = Assert.Single(result.Content.OfType<ImageContent>());
		Assert.Equal(Convert.ToBase64String(png), image.Data);
		Assert.DoesNotContain("[Image: original", Text(result));
	}

	[Fact]
	public async Task Read_KeepsTheNonVisionWarningOutOfTheModelText()
	{
		File.WriteAllBytes(Path.Combine(_root, "image.png"), RealOnePixelPng());
		var tool = FileTools.Read(_root, static () => ScriptedSessions.Model() with { Id = "text-only", Input = ["text"] });

		var result = await tool.Execute(Invoke("read", new JsonObject { ["path"] = "image.png" }));

		// pi 1.5.2+：警告只在 details 里，历史不会因为换到视觉模型而回放过期文本。
		Assert.DoesNotContain("does not support images", Text(result));
		Assert.Equal("text-only", result.Details?["imageUnsupportedByModel"]?.GetValue<string>());
	}

	[Fact]
	public async Task Read_OmitsAThumbnailThatCannotBeDecodedInsteadOfSendingBrokenData()
	{
		// 只有 PNG 签名与 IHDR、没有 IDAT/IEND：嗅探得到 image/png，但解码必然失败。
		// pi 的 read 同样只回一句括注，不会把坏图塞进上下文。
		File.WriteAllBytes(Path.Combine(_root, "truncated.png"),
		[
			0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
			0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
			0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
			0x08, 0x06, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
		]);

		var result = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = "truncated.png" }));

		Assert.DoesNotContain(result.Content, static block => block is ImageContent);
		Assert.Contains("[Image omitted: could not be resized below the inline image size limit.]", Text(result));
	}

	private static byte[] RealOnePixelPng() => Convert.FromBase64String(
		"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

	[Fact]
	public async Task Bash_NonZeroExitIsAnErrorAndCarriesStructuredContent()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var result = await BashTool.Create(_root).Execute(Invoke("bash", new JsonObject
		{
			["command"] = "printf 'boom'; exit 3",
		}));

		Assert.True(result.IsError);
		Assert.Contains("Command exited with code 3", Text(result));
		Assert.Equal(3, result.StructuredContent!["exit_code"]!.GetValue<int>());
	}

	[Fact]
	public async Task Bash_PreservesExactOutputAndReportsEmptyOutputLikePi()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var exact = await BashTool.Create(_root).Execute(Invoke("bash", new JsonObject
		{
			["command"] = "printf 'hello'",
		}));
		Assert.Equal("hello", Text(exact));

		var carriageReturn = await BashTool.Create(_root).Execute(Invoke("bash", new JsonObject
		{
			["command"] = "printf 'a\\rb\\r\\nc'",
		}));
		Assert.Equal("a\rb\r\nc", Text(carriageReturn));

		var empty = await BashTool.Create(_root).Execute(Invoke("bash", new JsonObject
		{
			["command"] = "true",
		}));
		Assert.Equal("(no output)", Text(empty));
	}

	[Fact]
	public async Task Bash_CancellationKeepsPartialOutput()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		using var cancellation = new CancellationTokenSource(300);
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
			BashTool.Create(_root).Execute(Invoke(
				"bash",
				new JsonObject { ["command"] = "printf 'partial'; sleep 5" },
				cancellation.Token)));

		Assert.Contains("partial", error.Message);
		Assert.Contains("Command aborted", error.Message);
	}

	[Fact]
	public async Task Find_GlobWithoutSlashMatchesBasenamesRecursively()
	{
		Write("a.ts", "x");
		Write("sub/b.ts", "x");
		Write("sub/c.js", "x");

		var result = await SearchTools.Find(_root).Execute(Invoke("find", new JsonObject
		{
			["pattern"] = "*.ts",
		}));

		var text = Text(result);
		Assert.Contains("a.ts", text);
		Assert.Contains("sub/b.ts", text);
		Assert.DoesNotContain("c.js", text);
	}

	[Fact]
	public async Task Find_And_Grep_HonorParentGitIgnoreWhenSearchingASubdirectory()
	{
		// ripgrep 只在仓库内读 .gitignore；没有 .git 时这组断言会被（正确地）跳过。
		Directory.CreateDirectory(Path.Combine(_root, ".git"));
		Write(".gitignore", "ignored.txt\n");
		Write("sub/ignored.txt", "needle");
		Write("sub/keep.txt", "needle");

		var grep = await SearchTools.Grep(_root).Execute(Invoke("grep", new JsonObject
		{
			["pattern"] = "needle",
			["path"] = "sub",
		}));
		Assert.DoesNotContain("ignored.txt", Text(grep));
		Assert.Contains("keep.txt", Text(grep));

		var find = await SearchTools.Find(_root).Execute(Invoke("find", new JsonObject
		{
			["pattern"] = "*.txt",
			["path"] = "sub",
		}));
		Assert.DoesNotContain("ignored.txt", Text(find));
		Assert.Contains("keep.txt", Text(find));
	}

	[Fact]
	public async Task Grep_ClampsLimitsAndContextAndCapsTheOutput()
	{
		Write("g.txt", "x\na\ny\n");

		var zeroLimit = await SearchTools.Grep(_root).Execute(Invoke("grep", new JsonObject
		{
			["pattern"] = "a",
			["limit"] = 0,
		}));
		Assert.Contains("g.txt:2: a", Text(zeroLimit));

		var negativeContext = await SearchTools.Grep(_root).Execute(Invoke("grep", new JsonObject
		{
			["pattern"] = "a",
			["context"] = -1,
		}));
		Assert.Contains("g.txt:2: a", Text(negativeContext));

		var big = string.Join("\n", Enumerable.Range(1, 100).Select(static _ => new string('z', 500) + " MATCH"));
		Write("big.txt", big);
		var capped = await SearchTools.Grep(_root).Execute(Invoke("grep", new JsonObject
		{
			["pattern"] = "MATCH",
			["path"] = "big.txt",
		}));
		Assert.Contains("50.0KB limit reached", Text(capped));
		Assert.True(capped.Details!["truncation"] is JsonObject);
	}

	[Fact]
	public async Task Grep_LiteralPatternKeepsSpaces()
	{
		Write("lit.txt", "foo bar\nfoobar\n");

		var result = await SearchTools.Grep(_root).Execute(Invoke("grep", new JsonObject
		{
			["pattern"] = "foo bar",
			["literal"] = true,
		}));

		Assert.Contains("lit.txt:1: foo bar", Text(result));
		Assert.DoesNotContain("lit.txt:2", Text(result));
	}

	[Fact]
	public async Task Grep_RejectsLookaroundLikeRipgrepRatherThanBacktracking()
	{
		Write("re.txt", "xa");

		await Assert.ThrowsAsync<InvalidOperationException>(() =>
			SearchTools.Grep(_root).Execute(Invoke("grep", new JsonObject
			{
				["pattern"] = "(?<=x)a",
			})));
	}

	[Fact]
	public async Task Ls_SortsCaseInsensitivelyAndClampsZeroLimit()
	{
		Write("ls/B.txt", "x");
		Write("ls/a.txt", "x");
		Write("ls/C.txt", "x");

		var all = await SearchTools.Ls(_root).Execute(Invoke("ls", new JsonObject { ["path"] = "ls" }));
		var lines = Text(all).Split('\n');
		Assert.Equal(["a.txt", "B.txt", "C.txt"], lines);

		var one = await SearchTools.Ls(_root).Execute(Invoke("ls", new JsonObject
		{
			["path"] = "ls",
			["limit"] = 0,
		}));
		Assert.StartsWith("a.txt", Text(one));
		Assert.Contains("1 entries limit reached", Text(one));
	}

	[Fact]
	public void AskQuestion_DetailsKeepOptionsAndAnswerLabelsForPiDeckReplay()
	{
		var questions = new List<AskQuestion>
		{
			new("q1", "select", "pick", [new AskOption("A", "a", "first")], "placeholder", "prefill"),
		};
		var answers = new List<AskAnswer> { new("q1", "select", JsonValue.Create("a"), "A", WasCustom: false) };

		var details = AskQuestions.ResultDetails(questions, answers, cancelled: false);

		var question = details["questions"]![0]!.AsObject();
		Assert.Equal("a", question["options"]![0]!["value"]!.GetValue<string>());
		Assert.True(question["allowOther"]!.GetValue<bool>());
		Assert.Equal("placeholder", question["placeholder"]!.GetValue<string>());
		Assert.Equal("prefill", question["prefill"]!.GetValue<string>());
		Assert.Equal("A", details["answers"]![0]!["label"]!.GetValue<string>());
	}

	[Fact]
	public void AskQuestion_LegacySingleQuestionUsesDefaultId()
	{
		var questions = AskQuestions.FromToolArguments(new JsonObject { ["question"] = "继续吗？" });

		Assert.Equal("default", Assert.Single(questions).Id);
	}

	[Fact]
	public async Task CoreToolsDeclareTheSameStructuredOutputsAsPi()
	{
		Assert.NotNull(FileTools.Read(_root).OutputSchema);
		Assert.NotNull(BashTool.Create(_root).OutputSchema);
		Assert.Null(FileTools.Write(_root).OutputSchema);
		Assert.Null(FileTools.Edit(_root).OutputSchema);

		var read = await FileTools.Read(_root).Execute(Invoke("read", new JsonObject { ["path"] = Write("r.txt", "hello") }));
		Assert.Equal("hello", read.StructuredContent!.GetValue<string>());

		if (!OperatingSystem.IsWindows())
		{
			var bash = await BashTool.Create(_root).Execute(Invoke("bash", new JsonObject
			{
				["command"] = "printf 'hi'",
			}));
			Assert.Equal("hi", bash.StructuredContent!["output"]!.GetValue<string>());
		}
	}

	[Fact]
	public void FileAndShellToolsDeclarePreferStrictJsonSampling()
	{
		// pi 只给 read / bash / edit / write 声明严格 JSON schema；grep/find/ls 与 powershell 不声明。
		var tools = BuiltinTools.Create("/tmp");
		var byName = tools.ToDictionary(tool => tool.Tool.Name, tool => tool.Tool, StringComparer.Ordinal);

		foreach (var name in new[] { "read", "bash", "edit", "write" })
		{
			Assert.True(byName[name].ConstrainedSampling is JsonObject config &&
				config["type"]!.GetValue<string>() == ConstrainedSampling.JsonSchemaType &&
				config["strict"]!.GetValue<string>() == "prefer", name);
		}

		foreach (var name in new[] { "grep", "find", "ls" })
		{
			Assert.Null(byName[name].ConstrainedSampling);
		}

		// 声明要跟着工具一起进 transcript：恢复会话后仍然按同一套严格规则发请求。
		var declaration = byName["read"].ToDeclaration();
		Assert.NotNull(declaration.ConstrainedSampling);
		Assert.True(ConstrainedSampling.PrefersStrictJsonSchema(declaration));
	}

	[Fact]
	public void StrictJsonSchemaIsAcceptableForEveryDeclaredTool()
	{
		// 声明了 prefer 的工具必须能被改写成严格版，否则等于白声明（每次都回落）。
		foreach (var tool in BuiltinTools.Create("/tmp").Select(static builtin => builtin.Tool))
		{
			if (tool.ConstrainedSampling is null)
			{
				continue;
			}

			var strict = ConstrainedSampling.MakeStrictJsonSchema(tool.Parameters);
			Assert.All(strict["required"]!.AsArray(), node => Assert.NotNull(node));
			Assert.False(strict["additionalProperties"]!.GetValue<bool>());
		}
	}

	[Fact]
	public async Task PowerShell_IsDeclaredOnEveryPlatformButRejectsExecutionOutsideWindows()
	{
		// 与 pi 一致：工具始终在目录里、默认不启用；非 Windows 上执行才报这句话。
		var tool = BuiltinTools.CatalogTools(Path.GetTempPath()).Single(static t => t.Name == "powershell");
		Assert.Equal("Execute PowerShell commands", BuiltinTools.Catalog(Path.GetTempPath()).Single(t => t.Tool.Name == "powershell").Snippet);
		// 默认集（session/CLI 按 DefaultToolNames 过滤）不含它。
		Assert.DoesNotContain("powershell", PiWeft.CodingAgent.Settings.CodingAgentSettings.DefaultToolNames);

		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.Execute(Invoke("powershell", new JsonObject
		{
			["command"] = "echo hi",
		})));
		Assert.Contains("The powershell tool is only available on Windows.", error.Message);
	}
}
