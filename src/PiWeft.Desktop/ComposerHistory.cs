using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Text;

namespace PiWeft.Desktop;

/// 输入框历史召回的位置判断：只有光标在当前视觉首行或末行时才把 ↑/↓ 让给历史。
internal static class ComposerHistory
{
	public static bool IsCaretOnVisualEdge(MultiLineTextBox box, bool top)
	{
		int length = box.Text.Length;
		int caret = Math.Clamp(box.CaretPosition, 0, length);
		if (top && caret == 0) return true;
		if (!top && caret == length) return true;

		TextLineLayout? layout = box.GetLineLayout(caret);
		if (layout is null)
		{
			var document = box.Document;
			var line = document.GetLineByOffset(caret);
			return top ? line.LineNumber == 0 : line.LineNumber == document.LineCount - 1;
		}

		int offset = layout.LogicalLine.Offset;
		int relative = caret - offset;
		int row = 0;
		int count = layout.VisualLines.Count;
		for (int index = count - 1; index >= 0; index--)
		{
			VisualTextLine visual = layout.VisualLines[index];
			if (relative >= visual.LogicalStart &&
				relative <= visual.LogicalStart + Math.Max(0, visual.LogicalLength))
			{
				row = index;
				break;
			}
		}

		if (top)
		{
			return row == 0 && offset == 0;
		}
		return row == count - 1 && offset + layout.LogicalLine.Length >= length;
	}
}
