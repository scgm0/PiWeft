using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Xunit;

namespace PiWeft.Desktop.Tests;

/// 共享空 ItemsView 是静态单例；控件订阅它会永久留住整棵已关闭标签的界面树。
[Collection("mewui-controls")]
public sealed class SharedEmptyItemsSourceTests
{
	[Fact]
	public void ControlsDoNotSubscribeToSharedEmptySources()
	{
		var treeEmpty = TreeItemsView.Empty;
		var treeChanged = EventField(treeEmpty.GetType(), "Changed");
		var treeSelection = EventField(treeEmpty.GetType(), "SelectionChanged");
		Assert.Null(treeChanged.GetValue(treeEmpty));
		Assert.Null(treeSelection.GetValue(treeEmpty));

		var tree = new TreeView();
		tree.ItemsSource = TreeItemsView.Create(Array.Empty<TreeViewNode>(), static node => node.Children);
		tree.ItemsSource = TreeItemsView.Empty;
		Assert.Null(treeChanged.GetValue(treeEmpty));
		Assert.Null(treeSelection.GetValue(treeEmpty));

		var itemsEmpty = ItemsView.Empty;
		var itemsChanged = EventField(itemsEmpty.GetType(), "Changed");
		var itemsSelection = EventField(itemsEmpty.GetType(), "SelectionChanged");
		Assert.Null(itemsChanged.GetValue(itemsEmpty));
		Assert.Null(itemsSelection.GetValue(itemsEmpty));

		var list = new ListBox();
		list.ItemsSource = ItemsView.Create(Array.Empty<string>());
		list.ItemsSource = ItemsView.EmptySelectable;
		Assert.Null(itemsChanged.GetValue(itemsEmpty));
		Assert.Null(itemsSelection.GetValue(itemsEmpty));
	}

	[UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "测试通过反射读取 MewUI 私有事件字段。")]
	private static FieldInfo EventField(Type type, string name) =>
		type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
		?? throw new InvalidOperationException($"{type.FullName}.{name} missing");
}
