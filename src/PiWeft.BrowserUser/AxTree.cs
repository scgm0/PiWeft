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
	private static readonly HashSet<string> InteractiveRoles = new(StringComparer.Ordinal)
	{
		"button", "link", "textbox", "searchbox", "checkbox", "radio", "combobox", "listbox",
		"option", "switch", "slider", "spinbutton", "menuitem", "menuitemcheckbox", "menuitemradio",
		"tab", "treeitem", "gridcell", "cell", "columnheader", "rowheader", "text", "image", "img",
	};

	/// 名字为空也要保留的角色：它们本身是被看的对象或需要提示的状态。
	/// 不带名字的 main/navigation/region 这类地标不在此列：它们只贡献缩进，不贡献信息。
	/// <remarks>
	/// 大小写照 CDP 的实际值：iframe 的 role 是 <c>Iframe</c>（浏览器内部角色，不是 ARIA 名），
	/// 写成小写会让整个 iframe 从快照里消失；其余走 ARIA 的小写名。
	/// </remarks>
	private static readonly HashSet<string> StructuralRoles = new(StringComparer.Ordinal)
	{
		"dialog", "alert", "alertdialog", "status", "canvas", "Iframe", "frame", "video", "audio",
		"img", "image", "separator", "progressbar",
	};

	private static readonly HashSet<string> StateFlags = new(StringComparer.Ordinal)
	{
		"disabled", "checked", "expanded", "selected", "required", "readonly", "pressed", "invalid",
	};

	/// <summary>从 <c>Accessibility.getFullAXTree</c> 的原始 UTF-8 字节渲染。</summary>
	public static AxRender Render(ReadOnlySpan<byte> payload, BrowserOptions options)
	{
		var nodes = new Dictionary<string, AxNode>(StringComparer.Ordinal);
		var order = new List<string>();
		if (payload.IsEmpty)
		{
			return new AxRender(string.Empty, new Dictionary<string, int>(StringComparer.Ordinal), 0, false);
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

		var renderer = new Renderer(nodes, options);
		// 根 = 父节点不在树里的节点。ParentId 解析时已经拿到了，不用再从 childIds 反推。
		foreach (var id in order)
		{
			if (nodes[id].ParentId is not { } parentId || !nodes.ContainsKey(parentId))
			{
				renderer.Walk(id, 0);
			}
		}

		return renderer.Result();
	}

	/// <summary>从内存里的 JsonArray 渲染。测试与已经在手上的树走这条。</summary>
	public static AxRender FromJsonArray(JsonArray? rawNodes, BrowserOptions options) =>
		Render(
			rawNodes is null ? ReadOnlySpan<byte>.Empty : Encoding.UTF8.GetBytes(rawNodes.ToJsonString()),
			options);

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

	private sealed class Renderer(Dictionary<string, AxNode> nodes, BrowserOptions options)
	{
		// 按节点数估正文：一行几十个字符。上下都夹住，小页面不白占一大块，大页面少扩容几次。
		// 下限跟着配置走：maxSnapshotChars 可以低到 1000，Math.Clamp 在 min > max 时会抛。
		private readonly StringBuilder _text = new(
			Math.Min(Math.Max(nodes.Count * 24, 1024), options.MaxSnapshotChars));
		private readonly Dictionary<string, int> _refs = new(nodes.Count, StringComparer.Ordinal);
		// StaticText 判定要拿父节点的名字做比较，同一个父节点会被几十个子节点问一遍。
		private readonly Dictionary<string, string> _names = new(nodes.Count, StringComparer.Ordinal);
		private int _elements;
		private int _refIndex;
		private bool _truncated;

		private int MaxElements => options.MaxSnapshotElements;

		private int MaxChars => options.MaxSnapshotChars;

		public AxRender Result() => new(_text.ToString(), _refs, _elements, _truncated);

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
				if (_elements >= MaxElements || _text.Length >= MaxChars)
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

			foreach (var child in children)
			{
				Walk(child, depth);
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
			_text.Append(' ', depth * 2).Append("- ").Append(role);
			if (name.Length > 0)
			{
				_text.Append(" \"").Append(name).Append('"');
			}

			var value = Collapse(node.Value, options.MaxNameChars);
			if (value.Length > 0 && value != name)
			{
				_text.Append(" = \"").Append(value).Append('"');
			}

			if (node.Description.Length > 0 && role is "button" or "link" or "textbox" or "img" or "image")
			{
				var description = Collapse(node.Description, options.MaxNameChars);
				if (description.Length > 0 && description != name)
				{
					_text.Append(" (").Append(description).Append(')');
				}
			}

			if (node.States is { Count: > 0 } states)
			{
				_text.Append(" {").Append(string.Join(' ', states)).Append('}');
			}

			if (node.BackendNodeId is { } backendNodeId)
			{
				var reference = string.Create(
					System.Globalization.CultureInfo.InvariantCulture, $"e{++_refIndex}");
				_refs[reference] = backendNodeId;
				_text.Append(" [ref=").Append(reference).Append(']');
			}

			_text.Append('\n');
		}
	}
}

/// <summary>一次渲染的结果：文本、ref 表、渲染了多少个节点、有没有被预算截断。</summary>
internal sealed record AxRender(string Text, IReadOnlyDictionary<string, int> Refs, int ElementCount, bool Truncated);
