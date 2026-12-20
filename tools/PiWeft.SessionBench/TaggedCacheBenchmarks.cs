using System.Diagnostics;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;

namespace PiWeft.SessionBenchmarks;

/// 上下文折叠的 ACP 标签缓存基准：小消息、大消息与混合消息的稳态堆和每轮分配。
internal static class TaggedCacheBenchmarks
{
	public static int Run()
	{
		Measure("small 400x300", users: 200, smallChars: 300);
		Measure("large 200x8K", users: 100, smallChars: 8_000);
		Measure("mixed 200x300 + 20x16K", users: 100, smallChars: 300, largePairs: 10, largeChars: 16_000);
		return 0;
	}

	private static void Measure(string name, int users, int smallChars, int largePairs = 0, int largeChars = 0)
	{
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var filler = new string('x', Math.Max(smallChars, largeChars));
		for (var index = 0; index < users; index++)
		{
			manager.AppendMessage(new UserMessage
			{
				Content = MessageContent.FromText(index.ToString() + smallChars.ToString() + filler[..smallChars]),
			});
			manager.AppendMessage(new AssistantMessage
			{
				Content = [new TextContent { Text = "a" + index.ToString() + smallChars.ToString() + filler[..smallChars] }],
				StopReason = StopReason.Stop,
			});
			if (index < largePairs)
			{
				manager.AppendMessage(new UserMessage
				{
					Content = MessageContent.FromText("L" + index.ToString() + largeChars.ToString() + filler[..largeChars]),
				});
				manager.AppendMessage(new AssistantMessage
				{
					Content = [new TextContent { Text = "A" + index.ToString() + largeChars.ToString() + filler[..largeChars] }],
					StopReason = StopReason.Stop,
				});
			}
		}

		var config = new FoldConfig { ModelContextLimit = 100_000_000, TiersEnabled = false };
		var engine = new FoldEngine(() => manager, () => config);
		var messages = manager.BuildProjectedMessages();
		var ids = manager.BuildProjectedMessageIds();
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var baseline = GC.GetTotalMemory(forceFullCollection: true);
		FirstTransform(engine, messages, ids);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var retained = GC.GetTotalMemory(forceFullCollection: true) - baseline;

		for (var index = 0; index < 3; index++)
		{
			_ = Render(engine, messages, ids);
		}

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		var allocated = GC.GetAllocatedBytesForCurrentThread();
		var watch = Stopwatch.StartNew();
		const int Iterations = 20;
		long renderedCount = 0;
		for (var index = 0; index < Iterations; index++)
		{
			renderedCount += Render(engine, messages, ids);
		}

		watch.Stop();
		var perTurn = (GC.GetAllocatedBytesForCurrentThread() - allocated) / Iterations;
		Console.WriteLine(
			$"{name}: messages={messages.Count}; retained={retained:N0} bytes ({retained / 1024.0:F1} KiB); " +
			$"transform={watch.Elapsed.TotalMilliseconds / Iterations:F2} ms; alloc/turn={perTurn:N0} bytes; sink={renderedCount}");
	}

	private static void FirstTransform(FoldEngine engine, IReadOnlyList<Message> messages, IReadOnlyList<string?> ids) =>
		_ = engine.Transform(messages, ids, out _);

	private static int Render(FoldEngine engine, IReadOnlyList<Message> messages, IReadOnlyList<string?> ids) =>
		engine.Transform(messages, ids, out _).Count;
}
