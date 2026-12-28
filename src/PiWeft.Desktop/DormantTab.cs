using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// <summary>休眠标签页的轻壳：保留标题、位置和未发送的输入状态，会话与视图都已释放。</summary>
internal sealed class DormantTab
{
	public DormantTab(
		string path, string sessionId, string title, string cwd, SessionTab.HibernationState state,
		bool panelOpen, RightPanelSection panelSection)
	{
		Path = path;
		SessionId = sessionId;
		Title = title;
		Cwd = cwd;
		State = state;
		PanelOpen = panelOpen;
		PanelSection = panelSection;
		Placeholder = new Border();
	}

	/// 会话文件全路径，冷恢复按它重读。
	public string Path { get; }

	/// 会话 id，侧栏与关联会话仍能按它激活这个标签。
	public string SessionId { get; }

	/// 标签标题；休眠期间改名仍要同步到页签。
	public string Title { get; set; }

	/// 会话工作目录，用于项目标题与目录菜单。
	public string Cwd { get; }

	/// 草稿、附件、滚动位置与模型选择的快照。
	public SessionTab.HibernationState State { get; }

	/// 休眠前右侧面板是否展开，以及展开的分段。
	public bool PanelOpen { get; }

	public RightPanelSection PanelSection { get; }

	/// 占位内容：TabControl 要求每个页签都有内容，真正恢复前不安排会话视图。
	public UIElement Placeholder { get; }

	/// 冷恢复已启动；防止进度刷新反复触发同一次恢复。
	public bool Restoring { get; set; }
}
