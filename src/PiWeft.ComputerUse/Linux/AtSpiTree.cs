using System.Text;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// 把 AT-SPI 节点列表渲染成树文本。格式对齐浏览器快照：
/// 一个元素一行，带名字的元素给 <c>[ref=e12]</c>，能点的元素后面跟屏幕坐标。
/// </summary>
internal static class AtSpiTree
{
	public static ComputerTree Render(AtSpiSnapshot snapshot, int maxChars)
	{
		var limit = Math.Max(1_000, maxChars);
		var text = new StringBuilder(Math.Min(limit, 8_192));
		var elements = new List<ComputerElement>();
		var truncated = false;
		string? currentApp = null;
		// 被过滤掉的中间层没有输出行，直接用节点深度当缩进会出现 2 → 8 的跳格。
		// 这里只记已输出节点的深度，每行的缩进就是它在可见树里的层级。
		var depths = new List<int>();

		foreach (var node in snapshot.Nodes)
		{
			if (!string.Equals(currentApp, node.App, StringComparison.Ordinal))
			{
				currentApp = node.App;
				if (!Append($"# {(node.App.Length > 0 ? node.App : "(unnamed application)")}"))
				{
					break;
				}
			}

			while (depths.Count > 0 && depths[^1] >= node.Depth)
			{
				depths.RemoveAt(depths.Count - 1);
			}

			var line = new StringBuilder();
			line.Append(' ', Math.Min(depths.Count, 24) * 2);
			depths.Add(node.Depth);
			line.Append("- ").Append(node.Role.Length > 0 ? node.Role : "unknown");
			if (node.Name.Length > 0)
			{
				line.Append(" \"").Append(node.Name).Append('"');
			}

			if (node.CanAct)
			{
				var reference = $"e{elements.Count + 1}";
				elements.Add(new ComputerElement
				{
					Ref = reference,
					Role = node.Role,
					Name = node.Name,
					X = node.Bounds.X,
					Y = node.Bounds.Y,
					Width = node.Bounds.Width,
					Height = node.Bounds.Height,
				});
				line.Append(" [ref=").Append(reference).Append(']');
				if (node.Active)
				{
					line.Append(" {active}");
				}

				if (node.Focused)
				{
					// 焦点在哪决定 key 与 type 落到谁身上，模型不用再猜。
					line.Append(" {focused}");
				}
				// 坐标是给 ref 点的兜底：无障碍动作失败时还能按坐标点。
				if (node.Bounds.IsVisible)
				{
					line.Append(" (").Append(node.Bounds.X).Append(", ").Append(node.Bounds.Y)
						.Append(' ').Append(node.Bounds.Width).Append('x').Append(node.Bounds.Height).Append(')');
				}
			}

			if (!Append(line.ToString()))
			{
				break;
			}
		}

		return new ComputerTree
		{
			Text = text.ToString().TrimEnd(),
			Elements = elements,
			AppCount = snapshot.AppCount,
			Truncated = truncated || snapshot.Truncated,
		};

		bool Append(string line)
		{
			if (text.Length + line.Length + 1 > limit)
			{
				truncated = true;
				return false;
			}

			text.Append(line).Append('\n');
			return true;
		}
	}
}
