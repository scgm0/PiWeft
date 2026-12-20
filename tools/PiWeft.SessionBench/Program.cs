using System.Diagnostics;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;

// 第一个参数选模式：缺省跑原来的用量统计刷新，`memory` 跑大会话打开的稳态堆，
// `parse` 对比逐行解析路径的分配，`write` 跑写回成本，`images` 跑含图像会话的堆与请求体成本，
// `tagged` 跑上下文折叠标签缓存的稳态堆与每轮分配。
if (args.Length > 0 && args[0] is "memory" or "large")
{
	return LargeSessionBenchmarks.Run(args.Length > 1 ? args[1] : null);
}

if (args.Length > 0 && args[0] == "parse")
{
	return ParseBenchmarks.Run();
}

if (args.Length > 0 && args[0] == "write")
{
	return WriteBenchmarks.Run();
}

if (args.Length > 0 && args[0] == "entries")
{
	return EntrySnapshotBenchmarks.Run();
}

if (args.Length > 0 && args[0] == "images")
{
	return PiWeft.SessionBenchmarks.ImageSessionBenchmarks.Run(args.Length > 1 ? args[1] : null);
}

if (args.Length > 0 && args[0] == "tagged")
{
	return PiWeft.SessionBenchmarks.TaggedCacheBenchmarks.Run();
}

var manager = SessionManager.InMemory(Environment.CurrentDirectory);
for (var i = 0; i < 5_000; i++)
{
	manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("benchmark prompt") });
	manager.AppendMessage(new AssistantMessage
	{
		Content = [new TextContent { Text = "benchmark response" }],
		StopReason = StopReason.Stop,
		Usage = new Usage { Input = 100, Output = 20, CacheRead = 800, CacheWrite = 100, TotalTokens = 1020 },
	});
}
using var session = new CodingAgentSession(new CodingAgentSessionOptions
{
	Cwd = manager.Cwd,
	Session = manager,
	Model = new Model { Id = "bench", Provider = "test", Api = "test", ContextWindow = 128_000 },
	StreamFn = static (_, _, _) => throw new InvalidOperationException("No network in benchmark"),
	Tools = [],
	Skills = [],
	PromptTemplates = [],
});
long checksum = 0;
for (var i = 0; i < 10; i++) Refresh();
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
var allocated = GC.GetAllocatedBytesForCurrentThread();
var started = Stopwatch.GetTimestamp();
const int iterations = 1000;
for (var i = 0; i < iterations; i++) Refresh();
var elapsed = Stopwatch.GetElapsedTime(started);
allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
Console.WriteLine($"Entries={manager.EntryCount}; refreshes={iterations}; elapsed={elapsed.TotalMilliseconds:F2} ms; allocated={allocated:N0} bytes; checksum={checksum}");

void Refresh()
{
	checksum += session.UsageTotals().Tokens;
	checksum += session.UsageBreakdown().Input;
	checksum += session.ContextTokens().Tokens;
}

return 0;

/// 每追加一条就要读一次 Entries 的场景：切面每轮刷新都会读它，
/// 拿它量「追加后重摊整份条目」的成本。
internal static class EntrySnapshotBenchmarks
{
	private const int Seed = 20_000;
	private const int Appends = 2_000;

	public static int Run()
	{
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		for (var index = 0; index < Seed; index++)
		{
			manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("seed") });
		}

		long checksum = 0;
		for (var index = 0; index < 10; index++)
		{
			manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("warm") });
			checksum += manager.Entries.Count;
		}

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var allocated = GC.GetAllocatedBytesForCurrentThread();
		var watch = Stopwatch.StartNew();
		for (var index = 0; index < Appends; index++)
		{
			manager.AppendMessage(new UserMessage { Content = MessageContent.FromText("more") });
			checksum += manager.Entries.Count;
		}

		watch.Stop();
		var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
		Console.WriteLine(
			$"Entries append+snapshot: {watch.Elapsed.TotalMilliseconds:F1} ms / {Appends} appends, {bytes:N0} bytes, checksum={checksum}");
		return 0;
	}
}

/// 大会话打开的内存基准：600 条 50 KB 的工具结果，量打开耗时与打开后的稳态托管堆。
internal static class LargeSessionBenchmarks
{
	private const int ToolResults = 600;
	private const int ResultBytes = 50 * 1024;

	public static int Run(string? existing)
	{
		var directory = Path.Combine(Path.GetTempPath(), "piweft-session-bench");
		Directory.CreateDirectory(directory);
		// 传入路径就只打开它：A/B 对比必须是同一份文件。
		var path = existing is { Length: > 0 } && File.Exists(existing) ? existing : Generate(directory);
		var size = new FileInfo(path).Length;

		// 预热一次，把 JIT、类型加载与首次读取的页缓存从计时里拿掉。
		Warmup(path);

		var samples = new List<(double Milliseconds, long Bytes, long Allocated, int Gen2)>();
		SessionManager? opened = null;
		for (var round = 0; round < 5; round++)
		{
			var baseline = Settled();
			var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
			var gen2Before = GC.CollectionCount(2);
			var started = Stopwatch.GetTimestamp();
			opened = SessionManager.Open(path);
			var elapsed = Stopwatch.GetElapsedTime(started);
			var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
			var gen2 = GC.CollectionCount(2) - gen2Before;
			// 打开后的稳态：Retained 会让所有能回收的都回收，剩下的才是常驻。
			var retained = Settled() - baseline;
			samples.Add((elapsed.TotalMilliseconds, retained, allocated, gen2));
			if (round == 0)
			{
				Console.WriteLine($"entries={opened.EntryCount}; 条目数={opened.Entries.Count}");
			}

			// 下一轮前拆掉引用，否则上一份会话会被当成常驻算进基线。
			GC.KeepAlive(opened);
			opened = null;
		}

		samples.Sort(static (left, right) => left.Milliseconds.CompareTo(right.Milliseconds));
		var median = samples[samples.Count / 2];
		Console.WriteLine($"file={path}");
		Console.WriteLine($"file-size={size:N0} bytes ({size / 1024.0 / 1024.0:F2} MiB)");
		Console.WriteLine($"open-ms-median={median.Milliseconds:F1}; heap={median.Bytes:N0} bytes ({median.Bytes / 1024.0 / 1024.0:F2} MiB)");
		Console.WriteLine($"open-ms=[{string.Join(", ", samples.Select(static sample => sample.Milliseconds.ToString("F1")))}]");
		Console.WriteLine($"heap=[{string.Join(", ", samples.Select(static sample => (sample.Bytes / 1024.0 / 1024.0).ToString("F2")))}] MiB");
		Console.WriteLine($"alloc-per-open=[{string.Join(", ", samples.Select(static sample => (sample.Allocated / 1024.0 / 1024.0).ToString("F2")))}] MiB; gen2=[{string.Join(", ", samples.Select(static sample => sample.Gen2))}]");
		Console.WriteLine($"heap-ratio={median.Bytes / (double)size:F2}x");
		Console.WriteLine($"per-result={median.Bytes / (double)ToolResults:N0} bytes");
		return 0;
	}

	private static long Settled()
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		return GC.GetTotalMemory(forceFullCollection: true);
	}

	private static void Warmup(string path)
	{
		var manager = SessionManager.Open(path);
		GC.KeepAlive(manager.EntryCount);
		GC.KeepAlive(manager);
	}

	/// 生成一份普通对话形状的 v3 会话：用户提问、带工具调用的助手回复、50 KB 的工具结果。
	private static string Generate(string directory)
	{
		var manager = SessionManager.Create(directory, sessionDir: directory);
		var text = BuildResultText();
		for (var i = 0; i < ToolResults; i++)
		{
			if (i % 10 == 0)
			{
				manager.AppendMessage(new UserMessage { Content = MessageContent.FromText($"benchmark turn {i}") });
			}

			var callId = $"call-{i}";
			manager.AppendMessage(new AssistantMessage
			{
				Content = [new ToolCall { Id = callId, Name = "bash", Arguments = new System.Text.Json.Nodes.JsonObject { ["command"] = "ls" } }],
				StopReason = StopReason.ToolUse,
				Usage = new Usage { Input = 100, Output = 20, TotalTokens = 120 },
			});
			manager.AppendMessage(new ToolResultMessage
			{
				ToolCallId = callId,
				ToolName = "bash",
				Content = [new TextContent { Text = text }],
			});
		}

		return manager.SessionFile!;
	}

	private static string BuildResultText()
	{
		var line = "benchmark tool output line with some ASCII text 0123456789\n";
		var builder = new System.Text.StringBuilder(ResultBytes + line.Length);
		while (builder.Length < ResultBytes)
		{
			builder.Append(line);
		}

		return builder.ToString();
	}
}

/// 逐行解析的分配对比：当前 `SessionJson.ParseLine`（JsonNode）与 `JsonDocument` 下限。
/// 600 条 50 KiB 工具结果的 message 行，形状与大会话基准一致。
internal static class ParseBenchmarks
{
	public static int Run()
	{
		const int Lines = 600;
		const int TextChars = 50 * 1024;
		var body = new string('x', TextChars);
		var rows = new List<byte[]>(Lines);
		for (var index = 0; index < Lines; index++)
		{
			var entry = new SessionMessageEntry
			{
				Message = new ToolResultMessage
				{
					ToolCallId = "c" + index,
					ToolName = "bash",
					Content = [new TextContent { Text = body }],
					Timestamp = index,
				},
			};
			rows.Add(System.Text.Encoding.UTF8.GetBytes(SessionJson.Serialize(entry)));
		}

		Measure("SessionJson", rows, static row => SessionJson.ParseLine(row));
		Measure("JsonDocument", rows, static row =>
		{
			using var document = System.Text.Json.JsonDocument.Parse(row);
			var root = document.RootElement;
			_ = root.GetProperty("id").GetString();
			var message = root.GetProperty("message");
			_ = message.GetProperty("role").GetString();
			foreach (var block in message.GetProperty("content").EnumerateArray())
			{
				_ = block.GetProperty("text").GetString();
			}

			return 0;
		});
		return 0;
	}

	private static void Measure(string name, List<byte[]> rows, Func<byte[], object?> parse)
	{
		foreach (var row in rows)
		{
			parse(row);
		}

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var before = GC.GetAllocatedBytesForCurrentThread();
		var watch = Stopwatch.StartNew();
		object? sink = null;
		for (var pass = 0; pass < 3; pass++)
		{
			foreach (var row in rows)
			{
				sink = parse(row);
			}
		}

		watch.Stop();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Console.WriteLine($"{name}: {(watch.Elapsed.TotalMilliseconds / 3):F1} ms/pass, {allocated / 3:N0} bytes/pass (sink={sink?.GetHashCode() ?? 0})");
	}
}

/// 写回成本：把解析出来的条目重新序列化成 JSONL 行（会话追加与整份重写都走这里）。
/// 600 条 50 KiB 工具结果，正文含换行（真实工具输出的形状）。
internal static class WriteBenchmarks
{
	public static int Run()
	{
		const int Lines = 600;
		var body = string.Join('\n', Enumerable.Repeat("line of tool output", 2600));
		var entries = new List<PiWeft.CodingAgent.Session.SessionEntry>(Lines);
		for (var index = 0; index < Lines; index++)
		{
			var line = """{"type":"message","id":"e__I__","parentId":null,"timestamp":"t","message":{"role":"toolResult","toolCallId":"c","toolName":"bash","content":[{"type":"text","text":"__BODY__"}],"timestamp":1}}"""
				.Replace("__I__", index.ToString())
				.Replace("__BODY__", System.Text.Json.JsonEncodedText.Encode(body).ToString());
			entries.Add(PiWeft.CodingAgent.Session.SessionJson.ParseLine(line)!.Value.Entry!);
		}

		var buffer = new System.Buffers.ArrayBufferWriter<byte>(1 << 20);
		foreach (var entry in entries)
		{
			PiWeft.CodingAgent.Session.SessionJson.WriteEntryLine(buffer, entry);
			buffer.Clear();
		}

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var before = GC.GetAllocatedBytesForCurrentThread();
		var watch = Stopwatch.StartNew();
		for (var pass = 0; pass < 3; pass++)
		{
			foreach (var entry in entries)
			{
				PiWeft.CodingAgent.Session.SessionJson.WriteEntryLine(buffer, entry);
				buffer.Clear();
			}
		}

		watch.Stop();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Console.WriteLine($"WriteEntryLine: {(watch.Elapsed.TotalMilliseconds / 3):F1} ms/pass, {allocated / 3:N0} bytes/pass");
		return 0;
	}
}
