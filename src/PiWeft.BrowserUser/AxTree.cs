using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiWeft.BrowserUser;

/// <summary>
/// 把 <c>Accessibility.getFullAXTree</c> 的节点摊成给模型看的一棵树。
/// Chrome 已经算好角色、无障碍名与可见性，所以这里不做 DOM 遍历，也不注入页面脚本：
/// 隐藏节点在 AX 树里是 <c>ignored</c>，比"自己判断可见性"可靠。
/// </summary>
internal static class AxTree
{
	/// 只有结构、没有信息的角色：名字为空时它们只是包装层，压掉能省一大截 token。
	private static readonly HashSet<string> InteractiveRoles =
	[
		with(capacity: 24, comparer: StringComparer.Ordinal),
		"button", "link", "textbox", "searchbox", "checkbox", "radio", "combobox", "listbox",
		"option", "switch", "slider", "spinbutton", "menuitem", "menuitemcheckbox", "menuitemradio",
		"tab", "treeitem", "gridcell", "cell", "columnheader", "rowheader", "text", "image", "img",
	];

	/// 名字为空也要保留的角色：它们本身是被看的对象或需要提示的状态。
	/// 不带名字的 main/navigation/region 这类地标不在此列：它们只贡献缩进，不贡献信息。
	/// <remarks>
	/// 大小写照 CDP 的实际值：iframe 的 role 是 <c>Iframe</c>（浏览器内部角色，不是 ARIA 名），
	/// 写成小写会让整个 iframe 从快照里消失；其余走 ARIA 的小写名。
	/// </remarks>
	private static readonly HashSet<string> StructuralRoles =
	[
		with(capacity: 16, comparer: StringComparer.Ordinal),
		"dialog", "alert", "alertdialog", "status", "canvas", "Iframe", "frame", "video", "audio",
		"img", "image", "separator", "progressbar",
	];

	private static readonly HashSet<string> StateFlags =
	[
		with(capacity: 8, comparer: StringComparer.Ordinal),
		"disabled", "checked", "expanded", "selected", "required", "readonly", "pressed", "invalid",
	];

	/// <summary>从 <c>Accessibility.getFullAXTree</c> 的原始 UTF-8 字节渲染。</summary>
	public static AxRender Render(ReadOnlySpan<byte> payload, BrowserOptions options, AxTreeState? state = null)
	{
		// 节点数只能按字节估：一条 AX 节点 JSON 大致 150–400 字节。不预分配的话，
		// 5000 节点的页面要撑开字典五次，每次都重哈希一遍已有键。
		var estimate = Math.Clamp(payload.Length / 256, 16, 8_192);
		var nodes = new Dictionary<string, AxNode>(estimate, StringComparer.Ordinal);
		var order = new List<string>(estimate);
		if (payload.IsEmpty)
		{
			// 空树说明这个 target 上没有文档：上一份状态留着，下一次读会把整页判成未变。
			state?.Lines.Clear();
			state?.Refs.Clear();
			return new AxRender(
				string.Empty,
				new Dictionary<string, int>(StringComparer.Ordinal),
				0,
				false,
				Diff: state is not null);
		}

		// 直接流式读进 AxNode，不建 JsonNode。整页 AX 树有 3 MB 原始 JSON，DOM 化会吃掉十倍内存。
		var reader = new Utf8JsonReader(payload);
		if (reader.Read())
		{
			if (reader.TokenType == JsonTokenType.StartArray)
			{
				ReadNodes(ref reader, nodes, order);
			}
			else if (reader.TokenType == JsonTokenType.StartObject)
			{
				// 整条 result 是 {"nodes":[..]}；直接从字节切片读时顶层是对象而不是数组。
				while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
				{
					var isNodes = reader.ValueTextEquals("nodes"u8);
					reader.Read();
					if (isNodes && reader.TokenType == JsonTokenType.StartArray)
					{
						ReadNodes(ref reader, nodes, order);
					}
					else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
					{
						reader.Skip();
					}
				}
			}
		}

		var renderer = new Renderer(nodes, options, state);
		// 根 = 父节点不在树里的节点。ParentId 解析时已经拿到了，不用再从 childIds 反推。
		// 多个根各自带一个路径前缀，否则它们（以及它们的子孙）在没有 backendNodeId 时会共用键。
		var root = 0;
		foreach (var id in order)
		{
			if (nodes[id].ParentId is not { } parentId || !nodes.ContainsKey(parentId))
			{
				renderer.WalkRoot(id, root++);
			}
		}

		return renderer.Result();
	}

	/// <summary>从内存里的 JsonArray 渲染。测试与已经在手上的树走这条。</summary>
	public static AxRender FromJsonArray(JsonArray? rawNodes, BrowserOptions options, AxTreeState? state = null) =>
		Render(
			rawNodes is null ? ReadOnlySpan<byte>.Empty : Encoding.UTF8.GetBytes(rawNodes.ToJsonString()),
			options,
			state);

	private static void ReadNodes(ref Utf8JsonReader reader, Dictionary<string, AxNode> nodes, List<string> order)
	{
		while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
		{
			if (ParseNode(ref reader) is { } node)
			{
				nodes[node.Id] = node;
				order.Add(node.Id);
			}
		}
	}

	private static AxNode? ParseNode(ref Utf8JsonReader reader)
	{
		string? id = null;
		var ignored = false;
		string? role = null;
		string? name = null;
		string? description = null;
		string? value = null;
		string? parentId = null;
		int? backendNodeId = null;
		List<string>? children = null;
		HashSet<string>? states = null;

		while (reader.Read())
		{
			if (reader.TokenType == JsonTokenType.EndObject)
			{
				break;
			}

			if (reader.TokenType != JsonTokenType.PropertyName)
			{
				return null;
			}

			if (reader.ValueTextEquals("nodeId"u8))
			{
				reader.Read();
				id = ReadString(ref reader);
				continue;
			}

			if (reader.ValueTextEquals("ignored"u8))
			{
				reader.Read();
				ignored = reader.TokenType == JsonTokenType.True;
				continue;
			}

			if (reader.ValueTextEquals("role"u8))
			{
				reader.Read();
				role = ReadAxValue(ref reader);
				continue;
			}

			if (reader.ValueTextEquals("name"u8))
			{
				reader.Read();
				name = ReadAxValue(ref reader);
				continue;
			}

			if (reader.ValueTextEquals("description"u8))
			{
				reader.Read();
				description = ReadAxValue(ref reader);
				continue;
			}

			if (reader.ValueTextEquals("value"u8))
			{
				reader.Read();
				value = ReadAxValue(ref reader);
				continue;
			}

			if (reader.ValueTextEquals("parentId"u8))
			{
				reader.Read();
				parentId = ReadString(ref reader);
				continue;
			}

			if (reader.ValueTextEquals("backendDOMNodeId"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var backend))
				{
					backendNodeId = backend;
				}

				continue;
			}

			if (reader.ValueTextEquals("childIds"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.StartArray)
				{
					while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
					{
						if (ReadString(ref reader) is { } childId)
						{
							(children ??= []).Add(childId);
						}
					}
				}

				continue;
			}

			if (reader.ValueTextEquals("properties"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.StartArray)
				{
					while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
					{
						if (reader.TokenType == JsonTokenType.StartObject)
						{
							ReadProperty(ref reader, ref states);
						}
					}
				}

				continue;
			}

			reader.Read();
			if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
			{
				reader.Skip();
			}
		}

		if (string.IsNullOrEmpty(id))
		{
			return null;
		}

		return new AxNode(id)
		{
			Ignored = ignored,
			Role = role ?? string.Empty,
			Name = name ?? string.Empty,
			Description = description ?? string.Empty,
			Value = value ?? string.Empty,
			ParentId = parentId,
			BackendNodeId = backendNodeId,
			Children = children,
			States = states,
		};
	}

	private static void ReadProperty(ref Utf8JsonReader reader, ref HashSet<string>? states)
	{
		string? name = null;
		var hasFlag = false;
		var flag = false;
		string? text = null;

		while (reader.Read())
		{
			if (reader.TokenType == JsonTokenType.EndObject)
			{
				break;
			}

			if (reader.TokenType != JsonTokenType.PropertyName)
			{
				continue;
			}

			if (reader.ValueTextEquals("name"u8))
			{
				reader.Read();
				name = ReadString(ref reader);
				continue;
			}

			if (reader.ValueTextEquals("value"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.StartObject)
				{
					ReadPropertyValue(ref reader, ref hasFlag, ref flag, ref text);
				}
				else if (reader.TokenType == JsonTokenType.StartArray)
				{
					reader.Skip();
				}

				continue;
			}

			reader.Read();
			if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
			{
				reader.Skip();
			}
		}

		if (name is null || !StateFlags.Contains(name))
		{
			return;
		}

		if (hasFlag)
		{
			(states ??= new HashSet<string>(StringComparer.Ordinal)).Add(FormatState(name, flag));
		}
		else if (text is { Length: > 0 })
		{
			(states ??= new HashSet<string>(StringComparer.Ordinal)).Add(FormatState(name, text));
		}
		else
		{
			(states ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
		}
	}

	// 属性值形如 {"type":"tristate","value":"mixed"} 或 {"type":"boolean","value":true}。
	private static void ReadPropertyValue(ref Utf8JsonReader reader, ref bool hasFlag, ref bool flag, ref string? text)
	{
		while (reader.Read())
		{
			if (reader.TokenType == JsonTokenType.EndObject)
			{
				break;
			}

			if (reader.TokenType != JsonTokenType.PropertyName)
			{
				continue;
			}

			var isValue = reader.ValueTextEquals("value"u8);
			reader.Read();
			if (isValue && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
			{
				hasFlag = true;
				flag = reader.TokenType == JsonTokenType.True;
			}
			else if (isValue && reader.TokenType == JsonTokenType.String)
			{
				text = ReadString(ref reader);
			}
			else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
			{
				reader.Skip();
			}
		}
	}

	private static string? ReadString(ref Utf8JsonReader reader) =>
		reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 } text ? text : null;

	// AX 属性是 {"type":..,"value":..,"valueSource":..}，只读内部的 value。
	private static string? ReadAxValue(ref Utf8JsonReader reader)
	{
		if (reader.TokenType == JsonTokenType.StartArray)
		{
			reader.Skip();
			return null;
		}

		if (reader.TokenType != JsonTokenType.StartObject)
		{
			return null;
		}

		string? text = null;
		while (reader.Read())
		{
			if (reader.TokenType == JsonTokenType.EndObject)
			{
				break;
			}

			if (reader.TokenType != JsonTokenType.PropertyName)
			{
				continue;
			}

			var isValue = reader.ValueTextEquals("value"u8);
			reader.Read();
			if (isValue && reader.TokenType == JsonTokenType.String)
			{
				text = ReadString(ref reader);
			}
			else if (isValue && reader.TokenType == JsonTokenType.Number)
			{
				// 数字输入框、滑块的值是 number 而不是字符串。
				text = reader.GetDouble().ToString(CultureInfo.InvariantCulture);
			}
			else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
			{
				reader.Skip();
			}
		}

		return text;
	}

	private static string FormatState(string name, bool flag) =>
		string.Concat(name, "=", flag ? "true" : "false");

	private static string FormatState(string name, string text) =>
		text.Length > 0 ? string.Concat(name, "=", text) : name;

	private static string Collapse(string text, int maxChars)
	{
		if (text.Length == 0)
		{
			return string.Empty;
		}

		// 整页快照里绝大多数名字既没有空白也没超长：原样返回，别为它建一个 StringBuilder。
		if (text.Length <= maxChars)
		{
			var clean = true;
			foreach (var character in text)
			{
				if (char.IsWhiteSpace(character))
				{
					clean = false;
					break;
				}
			}

			if (clean)
			{
				return text;
			}
		}

		var builder = new StringBuilder(Math.Min(text.Length, maxChars));
		var space = false;
		foreach (var character in text)
		{
			if (char.IsWhiteSpace(character))
			{
				space = builder.Length > 0;
				continue;
			}

			if (space)
			{
				builder.Append(' ');
				space = false;
			}

			if (builder.Length >= maxChars)
			{
				builder.Append('…');
				break;
			}

			builder.Append(character);
		}

		return builder.ToString();
	}

	private sealed class AxNode(string id)
	{
		public string Id { get; } = id;

		public bool Ignored { get; init; }

		public string Role { get; init; } = string.Empty;

		public string Name { get; init; } = string.Empty;

		public string Description { get; init; } = string.Empty;

		public string Value { get; init; } = string.Empty;

		public string? ParentId { get; init; }

		public int? BackendNodeId { get; set; }

		/// <summary>子节点 id；null 表示没有子节点，省掉一个空集合。</summary>
		public List<string>? Children { get; init; }

		/// <summary>勾选、展开这类状态；null 表示没有任何状态。</summary>
		public HashSet<string>? States { get; init; }
	}

	private sealed class Renderer(Dictionary<string, AxNode> nodes, BrowserOptions options, AxTreeState? state)
	{
		// 有上一份树时只输出变化的行：同一页面连读两次，48k 字符的表格会白烧一遍。
		private readonly bool _diff = state is { Lines.Count: > 0 };
		private readonly AxTreeState? _state = state;
		// diff 模式下的行缓冲：一行先拼成字符串比较，确认变了才写进正文。
		// 没有状态时（测试、直接调 Render）这三样都不建。
		private readonly StringBuilder? _line = state is null ? null : new StringBuilder(200);
		private readonly HashSet<AxKey>? _seen = state is null ? null : new HashSet<AxKey>(nodes.Count);
		// 结构路径只在节点没有 backendNodeId 时才要用：用一条共享 builder 维护，
		// 避免每个节点拼一次路径字符串。
		private readonly StringBuilder _path = new(64);
		private int _changed;
		private int _unchanged;

		// 按节点数估正文：一行几十个字符。上下都夹住，小页面不白占一大块，大页面少扩容几次。
		// 下限跟着配置走：maxSnapshotChars 可以低到 1000，Math.Clamp 在 min > max 时会抛。
		// 热读时正文通常接近空：按节点数预分配整页大小会白占一块。冷读才按节点数估。
		private readonly StringBuilder _text = new(
			state is { Lines.Count: > 0 } ? 1024 : Math.Min(Math.Max(nodes.Count * 24, 1024), options.MaxSnapshotChars));
		private readonly Dictionary<string, int> _refs = new(nodes.Count, StringComparer.Ordinal);
		// StaticText 判定要拿父节点的名字做比较，同一个父节点会被几十个子节点问一遍。
		private readonly Dictionary<string, string> _names = new(nodes.Count, StringComparer.Ordinal);
		private int _elements;
		// 渲染过的正文总量（含被 diff 省略的行）。截断判据必须量页面大小，不能量这次输出：
		// 连读一个超长页面时第二次正文是空的，用 _text.Length 会判成没截断。
		private int _renderedChars;
		private int _refIndex;
		private bool _truncated;

		private int MaxElements => options.MaxSnapshotElements;

		private int MaxChars => options.MaxSnapshotChars;

		public AxRender Result()
		{
			var removed = 0;
			if (_state is not null && !_truncated && _seen is not null)
			{
				// 截断的这次读只看到前半棵树，清状态会把后半截的活元素当成消失。
				// 消失的节点连编号一起丢掉：它回来时应拿新号，旧 ref 不再指向任何东西。
				// 先收集再删：字典键集合不能在遍历中改。
				List<AxKey>? stale = null;
				foreach (var key in _state.Lines.Keys)
				{
					if (!_seen.Contains(key))
					{
						(stale ??= []).Add(key);
					}
				}

				if (stale is not null)
				{
					removed = stale.Count;
					foreach (var key in stale)
					{
						_state.Lines.Remove(key);
						_state.Refs.Remove(key);
					}
				}
			}

			return new AxRender(
				_text.ToString(),
				_refs,
				_elements,
				_truncated,
				_changed,
				_unchanged,
				_diff,
				removed);
		}

		public void WalkRoot(string id, int root)
		{
			var start = _path.Length;
			_path.Append("/r").Append(root);
			Walk(id, 0);
			_path.Length = start;
		}

		public void Walk(string id, int depth)
		{
			if (_truncated || !nodes.TryGetValue(id, out var node))
			{
				return;
			}

			if (node.Ignored)
			{
				WalkChildren(node, depth);
				return;
			}

			var name = CollapsedName(node);
			var role = node.Role.Length == 0 ? "node" : node.Role;
			if (ShouldRender(node, role, name))
			{
				if (_elements >= MaxElements || _renderedChars >= MaxChars)
				{
					_truncated = true;
					return;
				}

				_elements++;
				AppendLine(node, role, name, depth);
				WalkChildren(node, depth + 1);
				return;
			}

			// 名字为空的包装层：子节点顶替它的层级，树保持扁平。
			WalkChildren(node, depth);
		}

		private void WalkChildren(AxNode node, int depth)
		{
			if (node.Children is not { } children)
			{
				return;
			}

			for (var index = 0; index < children.Count; index++)
			{
				var start = _path.Length;
				_path.Append('/').Append(index);
				Walk(children[index], depth);
				_path.Length = start;
				if (_truncated)
				{
					return;
				}
			}
		}

		private string CollapsedName(AxNode node)
		{
			if (_names.TryGetValue(node.Id, out var cached))
			{
				return cached;
			}

			var collapsed = Collapse(node.Name, options.MaxNameChars);
			_names[node.Id] = collapsed;
			return collapsed;
		}

		private bool ShouldRender(AxNode node, string role, string name)
		{
			if (name.Length > 0)
			{
				// StaticText 往往重复父节点的名字（按钮里的文字），只在自己的文本带来新信息时保留。
				if (role is "StaticText" or "text" && nodes.TryGetValue(node.ParentId ?? string.Empty, out var parent))
				{
					var parentName = CollapsedName(parent);
					if (parentName.Length > 0 && parentName == name)
					{
						return false;
					}
				}

				return true;
			}

			return InteractiveRoles.Contains(role) || StructuralRoles.Contains(role);
		}

		private void AppendLine(AxNode node, string role, string name, int depth)
		{
			// 有状态时整行先拼到缓冲里比较；没有状态（直接调 Render）时直接写正文。
			var target = _state is null ? _text : _line!;
			if (_state is not null)
			{
				target.Clear();
			}

			target.Append(' ', depth * 2).Append("- ").Append(role);
			if (name.Length > 0)
			{
				target.Append(" \"").Append(name).Append('"');
			}

			var value = Collapse(node.Value, options.MaxNameChars);
			if (value.Length > 0 && value != name)
			{
				target.Append(" = \"").Append(value).Append('"');
			}

			if (node.Description.Length > 0 && role is "button" or "link" or "textbox" or "img" or "image")
			{
				var description = Collapse(node.Description, options.MaxNameChars);
				if (description.Length > 0 && description != name)
				{
					target.Append(' ').Append('(').Append(description).Append(')');
				}
			}

			if (node.States is { Count: > 0 } states)
			{
				target.Append(" {").Append(string.Join(' ', states)).Append('}');
			}

			var key = default(AxKey);
			if (_state is not null)
			{
				key = Key(node);
				_seen?.Add(key);
			}

			if (node.BackendNodeId is { } backendNodeId)
			{
				// 编号按节点身份分配并跨读取保留：同一控件还是同一个号，旧 ref 照样能点。
				var reference = _state is null
					? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"e{++_refIndex}")
					: Reference(key);
				_refs[reference] = backendNodeId;
				target.Append(" [ref=").Append(reference).Append(']');
			}

			if (_state is null)
			{
				_changed++;
				_renderedChars += target.Length;
				target.Append('\n');
				return;
			}

			// 先用 builder 与上次那行比，未变就不物化：连读大页面时每行省一个字符串。
			if (_diff && _state.Lines.TryGetValue(key, out var known) && ContentEquals(target, known))
			{
				_renderedChars += target.Length + 1;
				_unchanged++;
				return;
			}

			var content = target.ToString();
			_renderedChars += content.Length + 1;
			// 首次读取也要记下来，下一次才知道哪些行没变。
			_state.Lines[key] = content;
			_changed++;
			_text.Append(content).Append('\n');
		}

		// StringBuilder 与上次的整行比较：GetChunks 逐段比，不先 ToString。
		private static bool ContentEquals(StringBuilder builder, string text)
		{
			if (builder.Length != text.Length)
			{
				return false;
			}

			var offset = 0;
			foreach (var chunk in builder.GetChunks())
			{
				if (!chunk.Span.SequenceEqual(text.AsSpan(offset, chunk.Length)))
				{
					return false;
				}

				offset += chunk.Length;
			}

			return true;
		}

		/// <summary>
		/// 节点身份：<c>backendNodeId</c> 跨快照稳定，优先用它；没有的（AX 树自己生成的容器）
		/// 退回树里的结构路径——AX 自己的 <c>nodeId</c> 每次 <c>getFullAXTree</c> 都会重新编号，不能当键。
		/// </summary>
		private AxKey Key(AxNode node) => node.BackendNodeId is { } backendNodeId
			? new AxKey(backendNodeId, null)
			: new AxKey(0, _path.ToString());

		private string Reference(AxKey key)
		{
			if (!_state!.Refs.TryGetValue(key, out var number))
			{
				number = _state.Next++;
				_state.Refs[key] = number;
			}

			return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"e{number}");
		}

	}
}

/// <summary>一次渲染的结果：文本、ref 表、渲染了多少个节点、有没有被预算截断。</summary>
internal sealed record AxRender(
	string Text,
	IReadOnlyDictionary<string, int> Refs,
	int ElementCount,
	bool Truncated,
	int Changed = 0,
	int Unchanged = 0,
	bool Diff = false,
	int Removed = 0);

/// <summary>
/// 上一份浏览器快照：行内容与元素编号。需要跨读取保持 ref 稳定和 diff 时才会建。
/// </summary>
/// <remarks>页面导航后整棵树换了身份，调用方应丢弃这个状态。</remarks>
internal sealed class AxTreeState
{
	/// <summary>节点身份到上次那一行的内容。</summary>
	public Dictionary<AxKey, string> Lines { get; } = new();

	/// <summary>节点身份到 ref 编号。</summary>
	public Dictionary<AxKey, int> Refs { get; } = new();

	/// <summary>下一个待分配的编号。</summary>
	public int Next { get; set; } = 1;
}

/// <summary>
/// 节点身份：<c>backendNodeId</c> 跨快照稳定，优先用它；没有的（AX 树自己生成的容器）
/// 退回树里的结构路径。用值类型当键，有 id 的节点就不必为每次快照拼一个字符串。
/// </summary>
internal readonly record struct AxKey(int BackendNodeId, string? Path);
