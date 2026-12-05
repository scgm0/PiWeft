using System.Text;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// 把 AT-SPI 节点列表渲染成树文本。格式对齐浏览器快照：
/// 一个元素一行，带名字的元素给 <c>[ref=e12]</c>，能点的元素后面跟坐标。
/// </summary>
internal static class AtSpiTree
{
	/// <summary>
	/// 渲染成文本。
	/// </summary>
	/// <param name="snapshot">一次抓到的节点列表。</param>
	/// <param name="maxChars">文本上限，超了截断。</param>
	/// <param name="scale">
	/// AT-SPI 报的是屏幕物理像素，而点击坐标按「模型看到的那张截图」解释。
	/// 截图被缩过时两者差一个比例，这里必须跟着缩，否则树里的坐标抄下来就点偏。
	/// </param>
	public static ComputerTree Render(AtSpiSnapshot snapshot, int maxChars, double scale = 1)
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


		foreach (var node in snapshot.Nodes)
		{
			if (!string.Equals(currentApp, node.App, StringComparison.Ordinal))
			{
				currentApp = node.App;
				depths.Clear();
				if (!AppendText($"# {(node.App.Length > 0 ? node.App : "(unnamed application)")}"))
				{
					break;
				}
			}

			while (depths.Count > 0 && depths[^1] >= node.Depth)
			{
				depths.RemoveAt(depths.Count - 1);
			}

			line.Clear();
			line.Append(' ', Math.Min(depths.Count, 24) * 2);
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

			if (node.CanAct)
			{
				var reference = new StringBuilder(8).Append('e').Append(elements.Count + 1).ToString();
				line.Append(" [ref=").Append(reference).Append(']');
				// 坐标是给 ref 点的兜底：无障碍动作失败时还能按坐标点。
				if (node.Bounds.IsVisible)
				{
					line.Append(" (").Append(Scale(node.Bounds.X)).Append(", ").Append(Scale(node.Bounds.Y))
						.Append(' ').Append(Scale(node.Bounds.Width)).Append('x').Append(Scale(node.Bounds.Height)).Append(')');
				}

				// 先确认这行塞得下再加元素：否则最后一个 ref 进了列表却没进文本，
				// 模型数出来的编号和实际列表错开一位。
				if (!AppendLine(line))
				{
					break;
				}

				elements.Add(new ComputerElement
				{
					Ref = reference,
					Role = node.Role,
					Name = node.Name,
					X = Scale(node.Bounds.X),
					Y = Scale(node.Bounds.Y),
					Width = Scale(node.Bounds.Width),
					Height = Scale(node.Bounds.Height),
				});
				continue;
			}

			if (!AppendLine(line))
			{
				break;
			}
		}

		return new ComputerTree
		{
			Text = text.Length > 0 ? text.ToString(0, text.Length - 1) : string.Empty,
			Elements = elements,
			AppCount = snapshot.AppCount,
			Truncated = truncated || snapshot.Truncated,
		};

		int Scale(int value) => scale == 1 ? value : (int)Math.Round(value * scale);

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
}
