using System.Buffers;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;
namespace PiWeft.SessionBenchmarks;

/// 含图像的会话基准。稳态堆几乎全由图像载荷的内存表示决定：
/// base64 常驻 UTF-16 是原始字节的 8/3，原始字节常驻是 1×。
/// 写回与请求体则各有一条临时分配路径，单独量。
internal static class ImageSessionBenchmarks
{
	private const int ImageCount = 12;
	private const int ImageBytes = 1024 * 1024;

	public static int Run(string? existing)
	{
		var directory = Path.Combine(Path.GetTempPath(), "piweft-session-bench");
		Directory.CreateDirectory(directory);
		var path = existing is { Length: > 0 } && File.Exists(existing) ? existing : Generate(directory);
		var size = new FileInfo(path).Length;

		// 预热一次：JIT、类型加载与页缓存不进样本。
		var warm = SessionManager.Open(path);
		GC.KeepAlive(warm.Entries.Count);
		GC.KeepAlive(warm);
		warm = null;

		var open = new List<(double Milliseconds, long Retained, long Allocated)>();
		SessionManager? opened = null;
		for (var round = 0; round < 5; round++)
		{
			var baseline = Settled();
			var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
			var started = Stopwatch.GetTimestamp();
			opened = SessionManager.Open(path);
			var elapsed = Stopwatch.GetElapsedTime(started);
			var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
			open.Add((elapsed.TotalMilliseconds, Settled() - baseline, allocated));
			GC.KeepAlive(opened);
			opened = null;
		}

		open.Sort(static (left, right) => left.Milliseconds.CompareTo(right.Milliseconds));
		var median = open[open.Count / 2];
		Console.WriteLine($"file={path}");
		Console.WriteLine($"file-size={size:N0} bytes ({MiB(size)} MiB), images={ImageCount}x{ImageBytes / 1024} KiB");
		Console.WriteLine($"open-ms-median={median.Milliseconds:F1}; heap={median.Retained:N0} bytes ({MiB(median.Retained)} MiB)");
		Console.WriteLine($"heap=[{string.Join(", ", open.Select(static sample => MiB(sample.Retained).ToString("F2")))}] MiB");
		Console.WriteLine($"alloc-per-open=[{string.Join(", ", open.Select(static sample => MiB(sample.Allocated).ToString("F2")))}] MiB");
		Console.WriteLine($"heap-ratio={median.Retained / (double)size:F2}x");

		MeasureWrite(path);
		MeasureRequestBody(path);
		return 0;
	}

	private static void MeasureWrite(string path)
	{
		var manager = SessionManager.Open(path);
		var buffer = new ArrayBufferWriter<byte>(4 << 20);

		Write(manager, buffer);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var before = GC.GetTotalAllocatedBytes(precise: true);
		var watch = Stopwatch.StartNew();
		var bytes = Write(manager, buffer);
		watch.Stop();
		var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
		Console.WriteLine($"write: {watch.Elapsed.TotalMilliseconds:F1} ms, {MiB(allocated):F2} MiB allocated, {MiB(bytes):F2} MiB out, images={ImageBlocks(manager).Count()}");
	}

	private static long Write(SessionManager manager, ArrayBufferWriter<byte> buffer)
	{
		buffer.Clear();
		foreach (var entry in manager.Entries)
		{
			SessionJson.WriteEntryLine(buffer, entry);
		}

		return buffer.WrittenCount;
	}

	private static void MeasureRequestBody(string path)
	{
		var manager = SessionManager.Open(path);
		var blocks = ImageBlocks(manager).ToList();
		MeasureOne("request-data-string", blocks, static (writer, block) => writer.WriteString("data", block.Data));
		MeasureOne("request-data-bytes", blocks, static (writer, block) =>
		{
			if (block.TryGetBytes(out var bytes)) writer.WriteBase64String("data", bytes.Span);
			else writer.WriteString("data", block.Data);
		});
	}

	private static readonly JsonWriterOptions WriterOptions = new()
	{
		Indented = false,
		SkipValidation = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	private static void MeasureOne(string name, List<ImageContent> blocks, Action<Utf8JsonWriter, ImageContent> write)
	{
		var buffer = new ArrayBufferWriter<byte>(20 << 20);
		for (var pass = 0; pass < 3; pass++)
		{
			using var writer = new Utf8JsonWriter(buffer, WriterOptions);
			writer.WriteStartArray();
			foreach (var block in blocks)
			{
				writer.WriteStartObject();
				write(writer, block);
				writer.WriteEndObject();
			}
			writer.WriteEndArray();
		}

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var before = GC.GetTotalAllocatedBytes(precise: true);
		var watch = Stopwatch.StartNew();
		for (var pass = 0; pass < 3; pass++)
		{
			buffer.Clear();
			using var writer = new Utf8JsonWriter(buffer, WriterOptions);
			writer.WriteStartArray();
			foreach (var block in blocks)
			{
				writer.WriteStartObject();
				write(writer, block);
				writer.WriteEndObject();
			}
			writer.WriteEndArray();
		}

		watch.Stop();
		var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
		Console.WriteLine($"{name}: {watch.Elapsed.TotalMilliseconds / 3:F1} ms/body, {MiB(allocated / 3):F2} MiB allocated, images={blocks.Count}");
	}

	private static IEnumerable<ImageContent> ImageBlocks(SessionManager manager)
	{
		foreach (var entry in manager.Entries.OfType<SessionMessageEntry>())
		{
			if (entry.Message is not UserMessage { Content.Blocks: { Count: > 0 } blocks })
			{
				continue;
			}

			foreach (var block in blocks)
			{
				if (block is ImageContent image)
				{
					yield return image;
				}
			}
		}
	}

	private static string Generate(string directory)
	{
		var manager = SessionManager.Create(directory, sessionDir: directory);
		var randomBytes = new byte[ImageBytes];
		var random = new Random(42);
		random.NextBytes(randomBytes);
		var data = Convert.ToBase64String(randomBytes);

		for (var index = 0; index < ImageCount; index++)
		{
			manager.AppendMessage(new UserMessage
			{
				Content = MessageContent.FromBlocks([
					new TextContent { Text = $"look at screenshot {index}" },
					new ImageContent { Data = data, MimeType = "image/png" },
				]),
			});
			manager.AppendMessage(new AssistantMessage
			{
				Content = [new TextContent { Text = "I see the screenshot." }],
				StopReason = StopReason.Stop,
				Usage = new Usage { Input = 100, Output = 20, TotalTokens = 120 },
			});
		}

		return manager.SessionFile!;
	}

	private static long Settled()
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		return GC.GetTotalMemory(forceFullCollection: true);
	}

	private static double MiB(long bytes) => bytes / 1024.0 / 1024.0;
}
