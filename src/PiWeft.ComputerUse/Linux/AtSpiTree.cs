using System.Text;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// 把 AT-SPI 节点列表渲染成树文本。格式对齐浏览器快照：
/// 一个元素一行，带名字的元素给 <c>[ref=e12]</c>，能点的元素后面跟坐标。
/// </summary>
internal static class AtSpiTree
{
	/// <summary>编号表的上限，超过就清掉这次没出现的键。</summary>
	private const int RefCapacity = 4_000;

	/// <summary>
	/// 渲染成文本。
	/// </summary>
	/// <param name="snapshot">一次抓到的节点列表。</param>
	/// <param name="maxChars">文本上限，超了截断。</param>
	/// <param name="scale">
	/// AT-SPI 报的是屏幕物理像素，而点击坐标按「模型看到的那张截图」解释。
	/// 截图被缩过时两者差一个比例，这里必须跟着缩，否则树里的坐标抄下来就点偏。
	/// </param>
	/// <param name="state">
	/// 上一次渲染的结果。给了就只输出变化的行，未变化的行省略；
	/// 元素编号跨多次读取保持稳定，模型可以用上一份快照里的 ref。
	/// 首次读取时传 null。
	/// </param>
	public static ComputerTree Render(AtSpiSnapshot snapshot, int maxChars, double scale = 1, AtSpiTreeState? state = null)
	{
		var limit = Math.Max(1_000, maxChars);
		var text = new StringBuilder(Math.Min(limit, 48_000));
		var elements = new List<ComputerElement>();
		var truncated = false;
		string? currentApp = null;
		// 被过滤掉的中间层没有输出行，直接用节点深度当缩进会出现 2 → 8 的跳格。
		// 这里只记已输出节点的深度，每行的缩进就是它在可见树里的层级。
		var depths = new List<int>();
		var line = new StringBuilder(160);
		// 有上一份树时只输出变化行：桌面反复读同一屏，全量重发能把历史撑爆。
		var diff = state is { Lines.Count: > 0 };
		var changed = 0;
		var unchanged = 0;
		var seen = new HashSet<string>(StringComparer.Ordinal);


		foreach (var node in snapshot.Nodes)
		{
			var key = string.Concat(node.Bus, "|", node.Path);
			seen.Add(key);

			var appHeader = !string.Equals(currentApp, node.App, StringComparison.Ordinal);
			if (appHeader)
			{
				currentApp = node.App;
				depths.Clear();
			}

			while (depths.Count > 0 && depths[^1] >= node.Depth)
			{
				depths.RemoveAt(depths.Count - 1);
			}

			line.Clear();
			var indent = depths.Count;
			depths.Add(node.Depth);
			line.Append("- ").Append(node.Role.Length > 0 ? node.Role : "unknown");
			if (node.Name.Length > 0)
			{
				line.Append(" \"").Append(node.Name).Append('"');
			}

			if (node.Active)
			{
				line.Append(" {active}");
			}

			if (node.Focused)
			{
				// 焦点在哪决定 key 与 type 落到谁身上，模型不用再猜。
				line.Append(" {focused}");
			}

			// 行内容（不含缩进与 ref）就是「有没有变」的比较对象：窗口挪动也算变，
			// 否则模型手里会留着一份过期的坐标。
			var content = line.ToString();

			if (node.CanAct)
			{
				var reference = state is null ? $"e{elements.Count + 1}" : Reference(key, state);
				line.Append(" [ref=").Append(reference).Append(']');
				// 坐标是给 ref 点的兜底：无障碍动作失败时还能按坐标点。
				if (node.Bounds.IsVisible)
				{
					line.Append(" (").Append(Scale(node.Bounds.X)).Append(", ").Append(Scale(node.Bounds.Y))
						.Append(' ').Append(Scale(node.Bounds.Width)).Append('x').Append(Scale(node.Bounds.Height)).Append(')');
				}

				// 未变的行不写进文本，但元素要留着：模型手里可能还有上一份快照里的 ref。
				if (diff && state!.Lines.TryGetValue(key, out var known) && known == content)
				{
					state.Lines[key] = content;
					unchanged++;
					elements.Add(Element(reference, node));
					continue;
				}

				if (appHeader && !AppendText($"# {(node.App.Length > 0 ? node.App : "(unnamed application)")}"))
				{
					break;
				}

				line.Insert(0, new string(' ', Math.Min(indent, 24) * 2));
				// 先确认这行塞得下再加元素：否则最后一个 ref 进了列表却没进文本，
				// 模型数出来的编号和实际列表错开一位。
				if (!AppendLine(line))
				{
					break;
				}

				// 首次渲染也要记下来：下一次读取才知道哪些行没变。
				if (state is not null)
				{
					state.Lines[key] = content;
				}

				changed++;
				elements.Add(Element(reference, node));
				continue;
			}

			if (diff && state!.Lines.TryGetValue(key, out var knownRow) && knownRow == content)
			{
				state.Lines[key] = content;
				unchanged++;
				continue;
			}

			if (appHeader && !AppendText($"# {(node.App.Length > 0 ? node.App : "(unnamed application)")}"))
			{
				break;
			}

			line.Insert(0, new string(' ', Math.Min(indent, 24) * 2));
			if (!AppendLine(line))
			{
				break;
			}

			if (state is not null)
			{
				state.Lines[key] = content;
			}

			changed++;
		}

		if (state is not null)
		{
			// 这次没出现的键要从「上一次的行」里清掉，否则下次回来会被当成没变。
			foreach (var stale in state.Lines.Keys.Where(key => !seen.Contains(key)).ToArray())
			{
				state.Lines.Remove(stale);
			}

			// 编号表只增不减，长会话里见过的控件会一直累加。超过上限时丢掉这次没出现的，
			// 那几个控件下次重现会拿新编号，代价只是多一次「已失效」提示。
			if (state.Refs.Count > RefCapacity)
			{
				foreach (var stale in state.Refs.Keys.Where(key => !seen.Contains(key)).ToArray())
				{
					state.Refs.Remove(stale);
				}
			}
		}

		return new ComputerTree
		{
			Text = text.Length > 0 ? text.ToString(0, text.Length - 1) : string.Empty,
			Elements = elements,
			AppCount = snapshot.AppCount,
			Truncated = truncated || snapshot.Truncated,
			Changed = changed,
			Unchanged = unchanged,
			Diff = diff,
		};

		int Scale(int value) => scale == 1 ? value : (int)Math.Round(value * scale);

		ComputerElement Element(string reference, AtSpiNode node) => new()
		{
			Ref = reference,
			Role = node.Role,
			Name = node.Name,
			X = Scale(node.Bounds.X),
			Y = Scale(node.Bounds.Y),
			Width = Scale(node.Bounds.Width),
			Height = Scale(node.Bounds.Height),
		};

		bool AppendText(string content)
		{
			if (text.Length + content.Length + 1 > limit)
			{
				truncated = true;
				return false;
			}

			text.Append(content).Append('\n');
			return true;
		}

		bool AppendLine(StringBuilder content)
		{
			if (text.Length + content.Length + 1 > limit)
			{
				truncated = true;
				return false;
			}

			text.Append(content).Append('\n');
			return true;
		}
	}

	/// <summary>同一控件跨多次读取保留同一个编号；新出现的才分配新号。</summary>
	private static string Reference(string key, AtSpiTreeState state)
	{
		if (!state.Refs.TryGetValue(key, out var number))
		{
			number = state.Next++;
			state.Refs[key] = number;
		}

		return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"e{number}");
	}
}

/// <summary>
/// 上一次渲染的结果：行内容与元素编号。需要跨读取保持 ref 稳定和 diff 时才会建。
/// </summary>
internal sealed class AtSpiTreeState
{
	/// <summary>稳定键（bus + path）到上次那一行的内容。值不含缩进与 ref 编号。</summary>
	public Dictionary<string, string> Lines { get; } = new(StringComparer.Ordinal);

	/// <summary>稳定键到 ref 编号。</summary>
	public Dictionary<string, int> Refs { get; } = new(StringComparer.Ordinal);

	/// <summary>下一个待分配的编号。</summary>
	public int Next { get; set; } = 1;
}
