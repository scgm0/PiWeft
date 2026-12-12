using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ModelPickerTests
{
	static ModelPickerTests() => typeof(Program).GetMethod("RegisterPlatform", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);

	private static Model Model(string id, string provider = "fixture") =>
		new() { Id = id, Name = "Display " + id, Provider = provider, Api = "openai-completions" };

	[Fact]
	public void SearchCoversAllModelsAndPickingKeepsTheProviderIdentity()
	{
		var models = Enumerable.Range(0, 40).Select(index => Model($"model-{index:D2}")).ToArray();
		var other = Model("model-39", "other");
		Model? selected = null;
		var picker = new ModelPicker(() => [.. models, other], () => models[0], model => selected = model);
		var window = new Window();
		picker.Show(window);
		var query = Find<TextBox>(picker.View).Single();
		query.Text = "other model-39";
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == Strings.ModelResultCount(1, 41));
		Key(query, Aprillz.MewUI.Key.Enter);
		Assert.Same(other, selected);
		Assert.False(picker.IsOpen);
		Assert.Equal(0, window.OverlayLayer.Count);
	}

	[Fact]
	public void RefreshRechecksAvailabilityAndDoesNotForceTheCurrentModelIntoAnEmptyList()
	{
		IReadOnlyList<Model> models = [Model("current")];
		var picker = new ModelPicker(() => models, () => Model("current"), _ => throw new InvalidOperationException());
		var window = new Window();
		picker.Show(window);
		models = [];
		ImagePreviewTests.Click(Find<Button>(picker.View).Single(button => HoverHints.Text(button) == Strings.RefreshModels));
		Assert.Contains(Find<TextBlock>(picker.View), block => block.IsVisible && block.Text == Strings.ModelNoneAvailable);
		Key(Find<TextBox>(picker.View).Single(), Aprillz.MewUI.Key.Enter);
		Assert.True(picker.IsOpen);
		picker.Hide();
	}

	[Fact]
	public void SetSourceRefreshesAnOpenPickerForAuthenticatedModels()
	{
		IReadOnlyList<Model> models = [Model("before")];
		var picker = new ModelPicker(() => models, () => models[0], _ => { });
		var window = new Window();
		picker.Show(window);
		IReadOnlyList<Model> authenticated = [Model("after", "oauth-provider")];
		picker.SetSource(() => authenticated);
		Find<TextBox>(picker.View).Single().Text = "oauth-provider";
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == Strings.ModelResultCount(1, 1));
		picker.Hide();
	}

	[Fact]
	public void RefreshButtonAsksTheHostToRereadTheCatalog()
	{
		// 刷新不能只重读环境缓存：宿主回调会先清缓存再重读盘上的 models.json。
		IReadOnlyList<Model> models = [Model("before")];
		IReadOnlyList<Model> onDisk = [.. models, Model("added")];
		var reloads = 0;
		var picker = new ModelPicker(() => models, () => models[0], _ => { });
		picker.SetReloadSource(() => { reloads++; return onDisk; });
		var window = new Window();
		picker.Show(window);
		ImagePreviewTests.Click(Find<Button>(picker.View).Single(button => HoverHints.Text(button) == Strings.RefreshModels));
		Assert.Equal(1, reloads);
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == Strings.ModelResultCount(2, 2));
		picker.Hide();
	}

	[Fact]
	public void RefreshKeepsTheOldCatalogWhenTheHostCannotReread()
	{
		var model = Model("before");
		var picker = new ModelPicker(() => [model], () => model, _ => { });
		picker.SetReloadSource(() => null);
		var window = new Window();
		picker.Show(window);
		ImagePreviewTests.Click(Find<Button>(picker.View).Single(button => HoverHints.Text(button) == Strings.RefreshModels));
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == Strings.ModelResultCount(1, 1));
		picker.Hide();
	}

	[Fact]
	public void SourceSwapAppliesWhenThePickerIsReopened()
	{
		// 在设置里保存 models.json 时弹层是关着的：下次打开不能还读旧目录。
		IReadOnlyList<Model> models = [Model("before")];
		var picker = new ModelPicker(() => models, () => models[0], _ => { });
		var window = new Window();
		picker.Show(window);
		picker.CloseInstantly();
		IReadOnlyList<Model> updated = [.. models, Model("added")];
		picker.SetSource(() => updated);
		picker.Show(window);
		Find<TextBox>(picker.View).Single().Text = "added";
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == Strings.ModelResultCount(1, 2));
		picker.Hide();
	}

	[Fact]
	public void ModelPickerClosesWithEscape()
	{
		// 面板互斥替换由 PaletteOverlayTests.OpeningAnotherPaletteClosesThePreviousWindowOverlay 覆盖；
		// 这里只保留 Escape 关闭模型面板自身的语义。
		var model = Model("current");
		var picker = new ModelPicker(() => [model], () => model, _ => { });
		var window = new Window();
		picker.Show(window);
		Key(picker.View, Aprillz.MewUI.Key.Escape);
		Assert.False(picker.IsOpen);
		Assert.Null(picker.View.Parent);
		Assert.Equal(0, window.OverlayLayer.Count);
	}

	[Fact]
	public void GroupedRowsAreVirtualizedAndTheRealizedModelButtonPicksItsBoundModel()
	{
		var models = Enumerable.Range(0, 1000).Select(index => Model($"model-{index:D4}")).ToArray();
		Model? selected = null;
		var picker = new ModelPicker(() => models, () => models[0], model => selected = model);
		var window = new Window();
		picker.Show(window);
		picker.View.Measure(new Size(900, 700));
		picker.View.Arrange(new Rect(0, 0, 900, 700));
		var rows = Find<Button>(picker.View).Where(button => button.Tag is TreeViewNode { Tag: PiWeft.Ai.Model }).ToArray();
		Assert.NotEmpty(rows);
		Assert.True(rows.Length < 30, $"Realized {rows.Length} rows for a 360 px viewport");
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == "fixture");
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == "1000 " + Strings.ModelsCountUnit);
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == "fixture/Display model-0000");
		Assert.Contains(Find<Image>(picker.View), image => Equals(image.Tag, ModelPicker.CurrentCheckTag) && image.IsVisible);
		var chosen = Assert.IsType<Model>(((TreeViewNode)rows[0].Tag!).Tag);
		ImagePreviewTests.Click(rows[0]);
		Assert.Same(chosen, selected);
		Assert.False(picker.IsOpen);
	}

	[Fact]
	public void SearchingAfterScrollingStartsAtTheFirstResult()
	{
		var models = Enumerable.Range(0, 1000).Select(index => Model($"model-{index:D4}")).ToArray();
		var picker = new ModelPicker(() => models, () => models[0], _ => { });
		var window = new Window();
		picker.Show(window);
		picker.View.Measure(new Size(900, 700));
		picker.View.Arrange(new Rect(0, 0, 900, 700));
		var tree = Find<TreeView>(picker.View).Single();
		var scroll = Find<ScrollViewer>(tree).First();
		scroll.SetScrollOffsets(0, 900);
		picker.View.Measure(new Size(900, 700));
		picker.View.Arrange(new Rect(0, 0, 900, 700));
		Assert.True(scroll.VerticalOffset > 0);

		Find<TextBox>(picker.View).Single().Text = "model-0999";
		picker.View.Measure(new Size(900, 700));
		picker.View.Arrange(new Rect(0, 0, 900, 700));
		Assert.Equal(0, scroll.VerticalOffset, 1);
		picker.Hide();
	}

	[Fact]
	public void ModelPanelFitsNarrowWindows()
	{
		var model = Model("current");
		var picker = new ModelPicker(() => [model], () => model, _ => { });
		var window = new Window();
		picker.Show(window);
		picker.View.Measure(new Size(420, 700));
		picker.View.Arrange(new Rect(0, 0, 420, 700));
		var query = Find<TextBox>(picker.View).Single();
		Assert.True(query.ActualWidth > 200);
		Assert.True(query.ActualWidth < 420);
		picker.Hide();
	}

	[Fact]
	public void OpeningAndSearchingUseOneCatalogSnapshotUntilExplicitRefresh()
	{
		var calls = 0;
		var model = Model("current");
		var picker = new ModelPicker(() => { calls++; return [model, model]; }, () => model, _ => { });
		var window = new Window();
		picker.Show(window);
		var query = Find<TextBox>(picker.View).Single();
		query.Text = "Display";
		query.Text = "fixture";
		picker.Show(window);
		Assert.Equal(1, calls);
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == Strings.ModelResultCount(1, 1));
		picker.Hide();
		picker.Show(window);
		Assert.Equal(2, calls);
		picker.Hide();
	}

	[Fact]
	public void SearchIgnoresSeparatorsBetweenModelIdWords()
	{
		var model = Model("gpt-4o");
		Assert.True(ModelPicker.Matches(model, "gpt4o"));
		Assert.True(ModelPicker.Matches(model, "gpt 4o"));
		Assert.True(ModelPicker.Matches(model, "fixture"));
		Assert.False(ModelPicker.Matches(model, "gpt5"));
	}

	[Fact]
	public void SearchAlsoMatchesContextWindowAndCapabilityWords()
	{
		var model = Model("current") with { ContextWindow = 128_000, Input = ["text", "image"], Reasoning = true };

		// 能力文案也在快照的搜索文本里：不用记得模型 id 也能挑出来。
		Assert.True(ModelPicker.Matches(model, "图片"));
		Assert.True(ModelPicker.Matches(model, "推理"));
		Assert.True(ModelPicker.Matches(model, "128k"));
	}

	[Fact]
	public void FilteringByProviderKeepsEveryModelOfThatGroup()
	{
		var models = new[] { Model("alpha"), Model("beta"), Model("gamma", "other") };
		var picker = new ModelPicker(() => models, () => models[0], _ => { });
		var window = new Window();
		picker.Show(window);
		picker.View.Measure(new Size(900, 700));
		picker.View.Arrange(new Rect(0, 0, 900, 700));

		var query = Find<TextBox>(picker.View).Single();
		query.Text = "fixture";
		picker.View.Measure(new Size(900, 700));
		picker.View.Arrange(new Rect(0, 0, 900, 700));

		// 供应商名在快照的搜索文本里：命中后整组都在，另一个供应商不出现。
		Assert.Contains(Find<TextBlock>(picker.View), block => block.Text == "2 " + Strings.ModelsCountUnit);
		Assert.DoesNotContain(Find<TextBlock>(picker.View), block => block.Text == "other");
		picker.Hide();
	}

	private static void Key(UIElement element, Aprillz.MewUI.Key key) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(element, [new KeyEventArgs(key, 0)]);
}
