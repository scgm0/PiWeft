using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Json;

namespace PiWeft.CodingAgent.Session;

/// 读写 pi 的会话文件格式（JSONL，第 3 版）。全部手写，保证整条链路
/// 不使用反射，满足 NativeAOT 要求。
public static class SessionJson
{
	private static readonly JsonWriterOptions WriterOptions = new()
	{
		Indented = false,
		SkipValidation = true,

		// pi 用 JS 的 JSON.stringify 写会话文件，它不转义 <、>、& 与 '。
		// 保持一致才能让文件逐字节可比、也更容易阅读。
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	// 逐条落盘的热路径：writer 构造会分配内部缓冲与状态，按线程复用；
	// 调用结束后 Reset 到空停靠缓冲，避免线程长期攥着上一次的大会话缓冲。
	[ThreadStatic] private static Utf8JsonWriter? _lineWriter;
	[ThreadStatic] private static ArrayBufferWriter<byte>? _lineWriterPark;
	[ThreadStatic] private static bool _lineWriterInUse;
	[ThreadStatic] private static ArrayBufferWriter<byte>? _serializeBuffer;
	[ThreadStatic] private static bool _serializeBufferInUse;

	// 落盘热路径的线程缓冲保留上限：大条目用完就换回小缓冲，不把上一次大会话的容量长期钉在线程上。
	private const int MaxRetainedSerializeBuffer = 64 * 1024;

	public static string Serialize(SessionHeader header)
	{
		var buffer = RentSerializeBuffer(256, out var pooled);
		try
		{
			var writer = RentLineWriter(buffer, out var rented);
			try
			{
				WriteHeader(writer, header);
				writer.Flush();
			}
			finally
			{
				ParkLineWriter(writer, rented);
			}

			return Encoding.UTF8.GetString(buffer.WrittenSpan);
		}
		finally
		{
			ReturnSerializeBuffer(buffer, pooled);
		}
	}

	public static string Serialize(SessionEntry entry)
	{
		var buffer = RentSerializeBuffer(512, out var pooled);
		try
		{
			var writer = RentLineWriter(buffer, out var rented);
			try
			{
				WriteEntry(writer, entry);
				writer.Flush();
			}
			finally
			{
				ParkLineWriter(writer, rented);
			}

			return Encoding.UTF8.GetString(buffer.WrittenSpan);
		}
		finally
		{
			ReturnSerializeBuffer(buffer, pooled);
		}
	}

	/// <summary>把单个会话条目写成 JSON 对象，供 RPC 与扩展事件直接复用。</summary>
	public static JsonObject SerializeEntryNode(SessionEntry entry)
	{
		var buffer = RentSerializeBuffer(512, out var pooled);
		try
		{
			var writer = RentLineWriter(buffer, out var rented);
			try
			{
				WriteEntry(writer, entry);
				writer.Flush();
			}
			finally
			{
				ParkLineWriter(writer, rented);
			}

			return JsonNode.Parse(buffer.WrittenSpan) as JsonObject ?? new JsonObject();
		}
		finally
		{
			ReturnSerializeBuffer(buffer, pooled);
		}
	}

	private static ArrayBufferWriter<byte> RentSerializeBuffer(int capacity, out bool pooled)
	{
		if (_serializeBufferInUse)
		{
			pooled = false;
			return new ArrayBufferWriter<byte>(capacity);
		}

		// 首次调用也得把缓冲挂回线程静态字段，否则每次 Serialize 都新建一份，复用从未生效。
		_serializeBufferInUse = true;
		pooled = true;
		_serializeBuffer ??= new ArrayBufferWriter<byte>(capacity);
		_serializeBuffer.Clear();
		return _serializeBuffer;
	}

	private static void ReturnSerializeBuffer(ArrayBufferWriter<byte> buffer, bool pooled)
	{
		if (!pooled)
		{
			return;
		}

		_serializeBufferInUse = false;
		if (buffer.Capacity > MaxRetainedSerializeBuffer)
		{
			// 大缓冲直接交给 GC，换一个小缓冲，避免线程长期攥着几十 MB。
			_serializeBuffer = new ArrayBufferWriter<byte>(512);
		}
		else
		{
			buffer.Clear();
			_serializeBuffer = buffer;
		}
	}

	public static void WriteHeaderLine(IBufferWriter<byte> buffer, SessionHeader header)
	{
		var writer = RentLineWriter(buffer, out var rented);
		try
		{
			WriteHeader(writer, header);
			writer.Flush();
		}
		finally
		{
			ParkLineWriter(writer, rented);
		}

		var newline = buffer.GetSpan(1);
		newline[0] = (byte)'\n';
		buffer.Advance(1);
	}

	/// Writes one JSONL line (entry + newline) into a reusable buffer. Persist paths can hand the
	/// UTF-8 bytes straight to <c>File.AppendAllBytes</c> instead of allocating a string and
	/// encoding it again.
	public static void WriteEntryLine(IBufferWriter<byte> buffer, SessionEntry entry)
	{
		var writer = RentLineWriter(buffer, out var rented);
		try
		{
			WriteEntry(writer, entry);
			writer.Flush();
		}
		finally
		{
			ParkLineWriter(writer, rented);
		}

		// A top-level WriteRawValue after the object makes Utf8JsonWriter treat the values as a
		// comma-separated sequence; append the JSONL newline to the buffer directly instead.
		var newline = buffer.GetSpan(1);
		newline[0] = (byte)'\n';
		buffer.Advance(1);
	}

	private static Utf8JsonWriter RentLineWriter(IBufferWriter<byte> buffer, out bool rented)
	{
		if (_lineWriterInUse)
		{
			// 同线程重入（例如自定义条目在写回过程中再次触发序列化）：另建 writer，别复用正在写的那个。
			rented = false;
			return new Utf8JsonWriter(buffer, WriterOptions);
		}

		rented = true;
		_lineWriterInUse = true;
		var writer = _lineWriter;
		if (writer is null)
		{
			_lineWriterPark ??= new ArrayBufferWriter<byte>(16);
			writer = new Utf8JsonWriter(_lineWriterPark, WriterOptions);
			_lineWriter = writer;
		}

		writer.Reset(buffer);
		return writer;
	}

	private static void ParkLineWriter(Utf8JsonWriter writer, bool rented)
	{
		if (!rented)
		{
			writer.Dispose();
			return;
		}

		writer.Reset(_lineWriterPark!);
		_lineWriterInUse = false;
	}

	public static void WriteHeader(Utf8JsonWriter writer, SessionHeader header)
	{
		writer.WriteStartObject();
		writer.WriteString("type", "session");
		writer.WriteNumber("version", header.Version);
		writer.WriteString("id", header.Id);
		writer.WriteString("timestamp", header.Timestamp);
		writer.WriteString("cwd", header.Cwd);
		if (header.ParentSession is { Length: > 0 } parent)
		{
			writer.WriteString("parentSession", parent);
		}

		if (header.Origin is { Length: > 0 } origin)
		{
			writer.WriteString("origin", origin);
		}

		PiJsonValue.WriteExtras(writer, header.Extra);
		writer.WriteEndObject();
	}

	public static void WriteEntry(Utf8JsonWriter writer, SessionEntry entry)
	{
		if (entry is UnknownSessionEntry { Raw: { } unknownRaw })
		{
			// 未知类型的行整体原样输出：拆开重写会改变它的语义（见 UnknownSessionEntry）。
			unknownRaw.WriteTo(writer);
			return;
		}

		writer.WriteStartObject();
		writer.WriteString("type", entry.Type);
		writer.WriteString("id", entry.Id);
		if (entry.ParentId is null)
		{
			writer.WriteNull("parentId");
		}
		else
		{
			writer.WriteString("parentId", entry.ParentId);
		}

		writer.WriteString("timestamp", entry.Timestamp);

		switch (entry)
		{
			case SessionMessageEntry message:
				writer.WritePropertyName("message");
				MessageJsonConverter.WriteMessage(writer, message.Message);
				break;

			case ModelChangeEntry modelChange:
				writer.WriteString("provider", modelChange.Provider);
				writer.WriteString("modelId", modelChange.ModelId);
				break;

			case ThinkingLevelChangeEntry thinking:
				writer.WriteString("thinkingLevel", thinking.ThinkingLevel);
				break;

			case UsageEntry usage:
				writer.WriteString("kind", usage.Kind);
				writer.WriteString("provider", usage.Provider);
				writer.WriteString("model", usage.Model);
				writer.WritePropertyName("usage");
				PiJsonValue.WriteUsage(writer, usage.Usage);
				PiJsonValue.WriteOptional(writer, "note", usage.Note);
				break;

			case CompactionEntry compaction:
				writer.WriteString("summary", compaction.Summary);
				writer.WriteString("firstKeptEntryId", compaction.FirstKeptEntryId);
				writer.WriteNumber("tokensBefore", compaction.TokensBefore);
				WriteOptionalNode(writer, "details", compaction.Details);
				WriteOptionalUsage(writer, compaction.Usage);
				WriteOptionalBool(writer, "fromHook", compaction.FromHook);
				if (compaction.SystemMessage is { } checkpoint)
				{
					writer.WritePropertyName("systemMessage");
					MessageJsonConverter.WriteMessage(writer, checkpoint);
				}

				break;

			case BranchSummaryEntry branch:
				writer.WriteString("fromId", branch.FromId);
				writer.WriteString("summary", branch.Summary);
				WriteOptionalNode(writer, "details", branch.Details);
				WriteOptionalUsage(writer, branch.Usage);
				WriteOptionalBool(writer, "fromHook", branch.FromHook);
				break;

			case CustomEntry custom:
				writer.WriteString("customType", custom.CustomType);
				WriteOptionalNode(writer, "data", custom.DataForWrite());
				break;

			case CustomMessageEntry customMessage:
				writer.WriteString("customType", customMessage.CustomType);
				writer.WritePropertyName("content");
				PiJsonValue.WriteMessageContent(writer, customMessage.Content);
				WriteOptionalNode(writer, "details", customMessage.Details);
				writer.WriteBoolean("display", customMessage.Display);
				break;

			case ContextEditEntry edit:
				writer.WriteString("targetId", edit.TargetId);
				writer.WritePropertyName("replacement");
				if (edit.Replacement is { } replacement)
				{
					writer.WriteStartObject();
					writer.WritePropertyName("content");
					PiJsonValue.WriteMessageContent(writer, replacement);
					writer.WriteEndObject();
				}
				else
				{
					writer.WriteNullValue();
				}

				break;

			case LabelEntry label:
				writer.WriteString("targetId", label.TargetId);
				PiJsonValue.WriteOptional(writer, "label", label.Label);
				break;

			case DeletedEntry deleted:
				// pi/PiDeck 的墓碑形状：id/parentId 原样保留，只多一个原条目 id 与截断原因。
				writer.WriteString("originalEntryId", deleted.OriginalEntryId);
				PiJsonValue.WriteOptional(writer, "reason", deleted.Reason);
				break;

			case SessionInfoEntry info:
				PiJsonValue.WriteOptional(writer, "name", info.Name);
				break;
		}

		PiJsonValue.WriteExtras(writer, entry.Extra);
		writer.WriteEndObject();
	}

	public static SessionLine? ParseLine(string line)
	{
		if (string.IsNullOrWhiteSpace(line))
		{
			return null;
		}

		return ParseNode(JsonNode.Parse(line));
	}

	/// 直接从 UTF-8 字节解析一行。走 <see cref="SessionJsonReader"/>：不建 JsonNode 树，
	/// 大文本块直接接管 UTF-8 字节。30 MiB 会话打开时的分配从 ~125 MiB 降到 ~35 MiB。
	public static SessionLine? ParseLine(ReadOnlySpan<byte> utf8Line) => SessionJsonReader.Parse(utf8Line);

	/// 与 span 版同义，读取循环传行缓冲的 memory 时用这个重载。
	public static SessionLine? ParseLine(ReadOnlyMemory<byte> utf8Line) => SessionJsonReader.Parse(utf8Line);

	/// 带行来源的解析：图片块据此从会话文件按偏移延迟读取，不在条目里常驻字节。
	internal static SessionLine? ParseLine(ReadOnlyMemory<byte> utf8Line, SessionLineOrigin origin) =>
		SessionJsonReader.Parse(utf8Line, origin);

	private static SessionLine? ParseNode(JsonNode? node) => node is JsonObject obj ? ParseObject(obj) : null;

	/// 把 UTF-16 正文编成 UTF-8，并校验没有孤立代理项（编码后变成 U+FFFD 就不是同一段文字）。
	/// 会话解析的两条路径共用：转义文本只能先解成字符串，再决定要不要延迟存储。
	internal static bool TryEncodeUtf8(string text, out byte[] utf8)
	{
		var bytes = GC.AllocateUninitializedArray<byte>(System.Text.Encoding.UTF8.GetByteCount(text));
		if (System.Text.Unicode.Utf8.FromUtf16(text, bytes, out _, out var written, replaceInvalidSequences: false) != System.Buffers.OperationStatus.Done)
		{
			utf8 = [];
			return false;
		}

		utf8 = written == bytes.Length ? bytes : bytes[..written];
		return true;
	}

	internal static bool IsWhiteSpace(ReadOnlySpan<byte> line)
	{
		foreach (var value in line)
		{
			if (value is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
			{
				return false;
			}
		}

		return true;
	}

	public static SessionLine? ParseObject(JsonObject obj)
	{
		var type = PiJsonValue.Str(obj, "type");
		return type switch
		{
			"session" => ParseHeader(obj),
			null => null,
			_ => ParseEntry(obj, type),
		};
	}

	public static SessionHeader ParseHeader(JsonObject obj) => new()
	{
		Version = (int)(PiJsonValue.Long(obj, "version") ?? 1),
		Id = PiJsonValue.Str(obj, "id") ?? string.Empty,
		Timestamp = PiJsonValue.Str(obj, "timestamp") ?? string.Empty,
		Cwd = PiJsonValue.Str(obj, "cwd") ?? string.Empty,
		ParentSession = PiJsonValue.Str(obj, "parentSession"),
		// origin 曾被排进 Extra 却没人读回来：写得出、读不回，重写一次就把子代理来源丢了。
		Origin = PiJsonValue.Str(obj, "origin"),
		Extra = PiJsonValue.ReadExtras(obj, "type", "version", "id", "timestamp", "cwd", "parentSession", "origin"),
	};

	public static SessionEntry ParseEntry(JsonObject obj, string type)
	{
		var id = PiJsonValue.Str(obj, "id") ?? string.Empty;
		var parentId = PiJsonValue.Str(obj, "parentId");
		var timestamp = PiJsonValue.Str(obj, "timestamp") ?? string.Empty;

		SessionEntry entry = type switch
		{
			"message" => new SessionMessageEntry
			{
				Message = obj["message"] is JsonObject message
					? MessageJsonConverter.ReadMessage(message)
					: new UserMessage { Content = MessageContent.Empty, Timestamp = 0 },
			},
			"model_change" => new ModelChangeEntry
			{
				Provider = PiJsonValue.Str(obj, "provider") ?? string.Empty,
				ModelId = PiJsonValue.Str(obj, "modelId") ?? string.Empty,
			},
			"thinking_level_change" => new ThinkingLevelChangeEntry
			{
				ThinkingLevel = PiJsonValue.Str(obj, "thinkingLevel") ?? ThinkingLevels.Off,
			},
			"usage" => new UsageEntry
			{
				Kind = PiJsonValue.Str(obj, "kind") ?? string.Empty,
				Provider = PiJsonValue.Str(obj, "provider") ?? string.Empty,
				Model = PiJsonValue.Str(obj, "model") ?? string.Empty,
				Usage = PiJsonValue.ReadUsage(PiJsonValue.Object(obj, "usage")),
				Note = PiJsonValue.Str(obj, "note"),
			},
			"compaction" => new CompactionEntry
			{
				Summary = PiJsonValue.Str(obj, "summary") ?? string.Empty,
				FirstKeptEntryId = PiJsonValue.Str(obj, "firstKeptEntryId") ?? string.Empty,
				TokensBefore = PiJsonValue.Long(obj, "tokensBefore") ?? 0,
				Details = obj.TryGetPropertyValue("details", out var details) ? details : null,
				Usage = PiJsonValue.Object(obj, "usage") is { } compactionUsage
					? PiJsonValue.ReadUsage(compactionUsage)
					: null,
				FromHook = PiJsonValue.Bool(obj, "fromHook"),
				SystemMessage = PiJsonValue.Object(obj, "systemMessage") is { } checkpoint
					? MessageJsonConverter.ReadMessage(checkpoint) as SystemMessage
					: null,
			},
			"branch_summary" => new BranchSummaryEntry
			{
				FromId = PiJsonValue.Str(obj, "fromId") ?? string.Empty,
				Summary = PiJsonValue.Str(obj, "summary") ?? string.Empty,
				Details = obj.TryGetPropertyValue("details", out var branchDetails) ? branchDetails : null,
				Usage = PiJsonValue.Object(obj, "usage") is { } branchUsage
					? PiJsonValue.ReadUsage(branchUsage)
					: null,
				FromHook = PiJsonValue.Bool(obj, "fromHook"),
			},
			"custom" => new CustomEntry
			{
				CustomType = PiJsonValue.Str(obj, "customType") ?? string.Empty,
				Data = obj.TryGetPropertyValue("data", out var data) ? data : null,
			},
			"custom_message" => new CustomMessageEntry
			{
				CustomType = PiJsonValue.Str(obj, "customType") ?? string.Empty,
				Content = PiJsonValue.ReadMessageContent(obj.TryGetPropertyValue("content", out var content) ? content : null),
				Details = obj.TryGetPropertyValue("details", out var customDetails) ? customDetails : null,
				Display = PiJsonValue.Bool(obj, "display") ?? true,
			},
			"context_edit" => new ContextEditEntry
			{
				TargetId = PiJsonValue.Str(obj, "targetId") ?? string.Empty,
				Replacement = PiJsonValue.Object(obj, "replacement") is { } replacement
					? (MessageContent?)PiJsonValue.ReadMessageContent(
						replacement.TryGetPropertyValue("content", out var replacementContent) ? replacementContent : null)
					: null,
			},
			"label" => new LabelEntry
			{
				TargetId = PiJsonValue.Str(obj, "targetId") ?? string.Empty,
				Label = PiJsonValue.Str(obj, "label"),
			},
			"deleted" => new DeletedEntry
			{
				OriginalEntryId = PiJsonValue.Str(obj, "originalEntryId") ?? id,
				Reason = PiJsonValue.Str(obj, "reason"),
			},
			"session_info" => new SessionInfoEntry
			{
				Name = PiJsonValue.Str(obj, "name"),
			},
			_ => new UnknownSessionEntry { Raw = (JsonObject)obj.DeepClone() },
		};

		// 未知类型已经把整行放进 Raw，不再重复收集未知字段（写回时也整行输出）。
		return entry is UnknownSessionEntry
			? entry with { Id = id, ParentId = parentId, Timestamp = timestamp }
			: entry with { Id = id, ParentId = parentId, Timestamp = timestamp, Extra = PiJsonValue.ReadExtras(obj, KnownKeys(type)) };
	}

	// 每种条目类型自己消费的顶层字段名单。名单外的进 SessionEntry.Extra。
	// 新增字段时必须同步这里，否则该字段会在重写时被当成未知字段重复输出。
	internal static readonly string[] BaseKeys = ["type", "id", "parentId", "timestamp"];

	internal static readonly string[] MessageKeys = [.. BaseKeys, "message"];

	internal static readonly string[] ModelChangeKeys = [.. BaseKeys, "provider", "modelId"];

	internal static readonly string[] ThinkingLevelKeys = [.. BaseKeys, "thinkingLevel"];

	internal static readonly string[] UsageKeys = [.. BaseKeys, "kind", "provider", "model", "usage", "note"];

	internal static readonly string[] CompactionKeys =
		[.. BaseKeys, "summary", "firstKeptEntryId", "tokensBefore", "details", "usage", "fromHook", "systemMessage"];

	internal static readonly string[] BranchSummaryKeys = [.. BaseKeys, "fromId", "summary", "details", "usage", "fromHook"];

	internal static readonly string[] CustomKeys = [.. BaseKeys, "customType", "data"];

	internal static readonly string[] CustomMessageKeys = [.. BaseKeys, "customType", "content", "details", "display"];

	internal static readonly string[] ContextEditKeys = [.. BaseKeys, "targetId", "replacement"];

	internal static readonly string[] LabelKeys = [.. BaseKeys, "targetId", "label"];

	internal static readonly string[] DeletedKeys = [.. BaseKeys, "originalEntryId", "reason"];

	internal static readonly string[] SessionInfoKeys = [.. BaseKeys, "name"];

	internal static string[] KnownKeys(string type) => type switch
	{
		"message" => MessageKeys,
		"model_change" => ModelChangeKeys,
		"thinking_level_change" => ThinkingLevelKeys,
		"usage" => UsageKeys,
		"compaction" => CompactionKeys,
		"branch_summary" => BranchSummaryKeys,
		"custom" => CustomKeys,
		"custom_message" => CustomMessageKeys,
		"context_edit" => ContextEditKeys,
		"label" => LabelKeys,
		"deleted" => DeletedKeys,
		"session_info" => SessionInfoKeys,
		_ => [],
	};

	private static void WriteOptionalNode(Utf8JsonWriter writer, string name, JsonNode? node)
	{
		if (node is null)
		{
			return;
		}

		writer.WritePropertyName(name);
		node.WriteTo(writer);
	}

	private static void WriteOptionalUsage(Utf8JsonWriter writer, Usage? usage)
	{
		if (usage is null)
		{
			return;
		}

		writer.WritePropertyName("usage");
		PiJsonValue.WriteUsage(writer, usage);
	}

	private static void WriteOptionalBool(Utf8JsonWriter writer, string name, bool? value)
	{
		if (value is not null)
		{
			writer.WriteBoolean(name, value.Value);
		}
	}
}
