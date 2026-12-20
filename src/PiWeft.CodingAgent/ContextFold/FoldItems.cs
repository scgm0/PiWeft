using PiWeft.Ai;
using PiWeft.CodingAgent.Compaction;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>把投影消息转换成折叠层可寻址的条目。</summary>
public static class FoldItems
{
	public const string CompressToolName = "compress";

	public const string DecompressToolName = "decompress";

	public const string SearchToolName = "search_context";

	public const string StatusToolName = "acp_status";

	private const string PinnedSyntheticKey = "$synthetic:head";

	/// <summary>
	/// 消息与条目 id 一一对齐。系统提示是宿主注入的，没有条目 id，也不参与压缩。
	/// <paramref name="cache"/> 按条目 id 复用上一个修订的条目：历史消息的 token 估算与
	/// 工具参数序列化不必每轮重做，只有新消息与投影变了消息才会重建。
	/// </summary>
	public static List<FoldItem> Build(
		IReadOnlyList<Message> messages,
		IReadOnlyList<string?> entryIds,
		FoldRefMap refs,
		Dictionary<string, FoldItem>? cache = null,
		HashSet<string>? seenScratch = null)
	{
		var syntheticKeys = 0;
		return Build(messages, entryIds, refs, cache, seenScratch, ref syntheticKeys);
	}

	/// <summary>引擎路径：跟踪宿主合成条目的缓存数，避免每轮为回收而整表扫描。</summary>
	internal static List<FoldItem> Build(
		IReadOnlyList<Message> messages,
		IReadOnlyList<string?> entryIds,
		FoldRefMap refs,
		Dictionary<string, FoldItem>? cache,
		HashSet<string>? seenScratch,
		ref int syntheticCacheKeys)
	{
		var items = new List<FoldItem>(messages.Count);
		HashSet<string>? seen = null;
		if (cache is not null)
		{
			seen = seenScratch ?? [with(messages.Count, StringComparer.Ordinal)];
			seen.Clear();
		}
		for (var index = 0; index < messages.Count; index++)
		{
			var message = messages[index];
			var entryId = index < entryIds.Count ? entryIds[index] : null;
			var id = entryId ?? "$synthetic:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
			// 系统提示没有条目 id，但它的 token 估算要序列化整份工具声明；头部按固定键缓存，
			// 其它合成消息按消息身份缓存，位置变化或旧动态消息离场后参与回收。
			// CompactionEntry 会投影出系统检查点与摘要两条消息且共用 entry id，检查点加后缀避免互相覆盖缓存槽。
			var isPinnedSynthetic = entryId is null && index == 0;
			var cacheKey = entryId is not null
				? message is SystemMessage ? entryId + "\u001fcheckpoint" : entryId
				: isPinnedSynthetic
					? PinnedSyntheticKey
					: "$synthetic:msg:" + RuntimeHelpers.GetHashCode(message).ToString(System.Globalization.CultureInfo.InvariantCulture);
			var reference = refs.RefOf(entryId);

			if (cache is not null)
			{
				// 缓存命中率接近 100%：按引用取到槽位，命中就原地更新，不再查第二次。
				ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(cache, cacheKey);
				if (!Unsafe.IsNullRef(ref slot) && ReferenceEquals(slot.Message, message))
				{
					// 条目位置会随分支/压缩变化；正文、类型与 token 只跟消息本体走。
					slot.Index = index;
					slot.Ref = reference;
					items.Add(slot);
					if (!isPinnedSynthetic)
					{
						seen!.Add(cacheKey);
					}

					continue;
				}
			}

			var item = new FoldItem
			{
				Id = id,
				Ref = reference,
				Message = message,
				Kind = KindOf(message),
				ToolName = message is ToolResultMessage result ? result.ToolName : null,
				ToolCallId = message is ToolResultMessage toolResult ? toolResult.ToolCallId : null,
				ToolCallIds = ToolCallIdsOf(message),
				Tokens = ContextTokens.EstimateTokens(message),
				Index = index,
				IsAuthoredUser = message is UserMessage { IsUserAuthored: true },
				IsCompressTool = IsCompressExchange(message),
				IsCheckpoint = IsCheckpointMessage(message),
			};
			items.Add(item);
			if (cache is not null)
			{
				// 上面已经查过一次；这里只写不查，别再哈希一遍。
				CollectionsMarshal.GetValueRefOrAddDefault(cache, cacheKey, out var existed) = item;
				if (isPinnedSynthetic)
				{
					if (!existed)
					{
						syntheticCacheKeys++;
					}
				}
				else
				{
					seen!.Add(cacheKey);
				}
			}
		}

		if (cache is not null && cache.Count - syntheticCacheKeys != seen!.Count)
		{
			// 分支切换/压缩会让一批条目离开投影；只在这种情况下回收，常规追加不付扫描成本。
			var stale = new List<string>();
			foreach (var key in cache.Keys)
			{
				// 宿主头部提示词只在 Transform 视图里出现，Snapshot 看不到它；
				// 不能因为这一轮没出现就丢掉它的缓存（否则每轮都重新序列化工具声明）。
				if (!string.Equals(key, PinnedSyntheticKey, StringComparison.Ordinal) && !seen!.Contains(key))
				{
					stale.Add(key);
				}
			}

			foreach (var key in stale)
			{
				cache.Remove(key);
			}
		}

		return items;
	}

	/// <summary>所有条目的 token 合计；请求路径上不跑 LINQ。</summary>
	public static long SumTokens(IReadOnlyList<FoldItem> items)
	{
		long total = 0;
		for (var index = 0; index < items.Count; index++)
		{
			total += items[index].Tokens;
		}

		return total;
	}

	/// <summary>消息在折叠层里的类型。</summary>
	public static FoldKind KindOf(Message message) => message switch
	{
		SystemMessage => FoldKind.System,
		ToolResultMessage => FoldKind.ToolResult,
		AssistantMessage assistant => assistant.Content.Any(static block => block is TextContent)
			? FoldKind.Text
			: assistant.Content.Any(static block => block is ThinkingContent)
				? FoldKind.Reasoning
				: FoldKind.Text,
		_ => FoldKind.Text,
	};

	/// <summary>assistant 消息携带的工具调用 id。</summary>
	public static IReadOnlyList<string> ToolCallIdsOf(Message message)
	{
		if (message is not AssistantMessage assistant)
		{
			return [];
		}

		List<string>? ids = null;
		foreach (var block in assistant.Content)
		{
			if (block is ToolCall { Id.Length: > 0 } call)
			{
				(ids ??= []).Add(call.Id);
			}
		}

		return ids ?? (IReadOnlyList<string>)[];
	}

	private static bool IsCompressExchange(Message message) => message switch
	{
		ToolResultMessage result => string.Equals(result.ToolName, CompressToolName, StringComparison.OrdinalIgnoreCase),
		AssistantMessage assistant => assistant.Content.Any(static block =>
			block is ToolCall call && string.Equals(call.Name, CompressToolName, StringComparison.OrdinalIgnoreCase)),
		_ => false,
	};

	/// <summary>
	/// 宿主自己的检查点与注入的系统消息不是可折叠内容：前者是历史摘要，
	/// 后者可能在声明工具。两个都原样保留。
	/// </summary>
	public static bool IsCheckpointMessage(Message message)
	{
		if (message is SystemMessage)
		{
			return true;
		}

		// 只有 UserMessage 会携带宿主摘要（compaction / branch_summary 的投影）；
		// 别为工具结果解码整段正文来判断前缀。
		if (message is not UserMessage)
		{
			return false;
		}

		return FoldText.StartsWithText(message, CodingMessages.CompactionSummaryPrefix) ||
			FoldText.StartsWithText(message, CodingMessages.BranchSummaryPrefix);
	}
}
