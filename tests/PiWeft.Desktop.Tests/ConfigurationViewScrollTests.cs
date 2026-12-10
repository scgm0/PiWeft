using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ConfigurationViewScrollTests
{
	[Fact]
	public async Task FetchAndSaveKeepScrollAnchorAndExpanderState()
	{
		var root = Path.Combine(Path.GetTempPath(), "scroll-probe-" + Guid.NewGuid().ToString("N"));
		var agent = Path.Combine(root, "agent");
		var cwd = Path.Combine(root, "project");
		var store = new ConfigurationStore(agent, cwd);
		var providers = string.Join(',', Enumerable.Range(0, 8).Select(i =>
			$"\"p{i}\":{{\"baseUrl\":\"https://api.example.com\",\"api\":\"openai-completions\",\"models\":[{{\"id\":\"m{i}\"}}]}}"));
		store.Save(store.Read(ConfigFile.Models), "{\"providers\":{" + providers + "}}");
		var view = new ConfigurationView(agent, cwd, _ => { });
		await view.OpenAsync(ConfigFile.Models);
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		var scroll = Find<ScrollViewer>(view.View).First();
		var expanders = Find<Expander>(view.View).ToList();
		Assert.Equal(8, expanders.Count);

		// 收起 p0，把 p1 滚到视口顶部，模拟用户正看着后面的供应商。
		expanders[0].IsExpanded = false;
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		scroll.SetScrollOffsets(0, Math.Max(0, view.ProviderTopForSmoke("p1") - 20));
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		var beforeY = view.ProviderTopForSmoke("p1");
		Assert.InRange(beforeY, 15, 25);

		view.ShowRemoteModelsForSmoke("p0", [new RemoteModelInfo { Id = "new", Name = "New" }]);
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		view.RestoreScrollAfterLayoutForSmoke();
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		var afterExpanders = Find<Expander>(view.View).ToList();
		var afterY = view.ProviderTopForSmoke("p1");
		Assert.False(afterExpanders[0].IsExpanded);
		Assert.InRange(Math.Abs(afterY - beforeY), 0, 1.5);
		Assert.True(scroll.VerticalOffset > 0);

		var chip = Find<Button>(view.View).Single(button => AutomationProperties.GetName(button) == "new");
		ImagePreviewTests.Click(chip);
		ImagePreviewTests.Click(Find<Button>(view.View).Single(button => AutomationProperties.GetName(button) == Strings.ConfigFetchSaveSelected));
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		view.RestoreScrollAfterLayoutForSmoke();
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		var savedExpanders = Find<Expander>(view.View).ToList();
		var savedY = view.ProviderTopForSmoke("p1");
		Assert.False(savedExpanders[0].IsExpanded);
		Assert.InRange(Math.Abs(savedY - beforeY), 0, 1.5);

		// 取消草稿/重读同一份配置也不该把折叠状态重置。
		view.Discard();
		ConversationPerformanceTests.Layout(view.View, 640, 360);
		Assert.False(Find<Expander>(view.View).First().IsExpanded);
		Directory.Delete(root, true);
	}
}
