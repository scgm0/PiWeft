using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Markdown;

namespace PiWeft.Desktop;

public sealed partial class SessionTab
{
	internal void PreparePrimarySmoke()
	{
		_composer.Text = "before after";
		var viewer = Find<MarkdownView>(_messages).Last();
		viewer.SelectAll();
		Console.WriteLine("primary-source:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(viewer.SelectedText)));
		// 脚本在这个点按下并 Ctrl+A：MewUI 只把用户手势的选区写入 PRIMARY，
		// 程序化 SelectAll 不带输入时间戳，X11 selection owner 不会接受。
		var markdownPoint = new Point(viewer.Bounds.X + 12, viewer.Bounds.Y + 12);
		Console.WriteLine($"primary-markdown:{markdownPoint.X:0},{markdownPoint.Y:0}");
		var point = _composer.GetCharRectInWindow(7);
		Console.WriteLine($"primary-point:{point.X:0},{point.Y + point.Height / 2:0}");
	}

	internal void ReportConversationSmoke()
	{
		Console.WriteLine($"timeline: viewport={_scroll.ViewportWidth:0}x{_scroll.ViewportHeight:0}, offset={_scroll.VerticalOffset:0}/{SmoothScroll.For(_scroll).MaxVerticalOffset:0}, bounds={_scroll.Bounds}, presenter={_scroll.Content?.Bounds}");
		var last = _chat.Entries().LastOrDefault();
		var visible = last is not { Role: ChatRole.Assistant, Text.Length: > 0 } ||
			Find<MarkdownView>(_messages).Any(markdown => markdown.Source == last.Text &&
				markdown.Bounds.Bottom > _scroll.Bounds.Top && markdown.Bounds.Top < _scroll.Bounds.Bottom);
		Console.WriteLine($"timeline latest visible: {visible}");
	}

	internal void ReportPrimarySmoke() => Console.WriteLine("primary-draft:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(_composer.Text)));

	private static IEnumerable<T> Find<T>(Element root) where T : Element
	{
		if (root is T match) yield return match;
		if (root is not IVisualTreeHost host) yield break;
		var children = new List<Element>();
		host.VisitChildren(child => { children.Add(child); return true; });
		foreach (var child in children)
			foreach (var found in Find<T>(child)) yield return found;
	}
}
