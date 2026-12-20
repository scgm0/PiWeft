using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.ContextFold;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

/// 会话统计是锚在入口上方的窗口内浮层：无后端时不能挂层，但内容仍要更新，
/// 也不能借挂层把卡片挂回窗口树。
[Collection("mewui-controls")]
public sealed class SessionStatisticsPanelTests
{
	[Fact]
	public void CardIsThePopupSurface()
	{
		using var panel = new SessionStatisticsPanel(static () => { });

		var card = Assert.IsType<Border>(panel.View);
		Assert.Equal(AppStyles.PopupCard, card.StyleName);
		Assert.False(panel.IsOpen);
	}

	[Fact]
	public void ActiveTabTakesFocusAfterSwitchingViews()
	{
		using var panel = new SessionStatisticsPanel(static () => { });
		var window = new Window();
		window.OverlayLayer.Add(panel.View);
		panel.Update(new SessionStatisticsDisplay(new SessionStatistics(), 128_000, 1_000_000, 5), false);
		var overview = Find<Button>(panel.View).Single(button =>
			button.Content is StackPanel content && Find<TextBlock>(content).Any(text => text.Text == Strings.StatisticsOverview));
		var details = Find<Button>(panel.View).Single(button =>
			button.Content is StackPanel content && Find<TextBlock>(content).Any(text => text.Text == Strings.StatisticsDetails));

		panel.FocusActiveTab();
		Assert.True(overview.IsFocused);
		Assert.False(details.IsFocused);

		panel.ShowDetails();
		panel.FocusActiveTab();
		Assert.True(details.IsFocused);
		Assert.False(overview.IsFocused);

		window.OverlayLayer.Remove(panel.View);
	}

	[Fact]
	public void FoldRowShowsBlockCountAndLastRequestShrink()
	{
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			Fold = new FoldStatus(ActiveBlocks: 2, TotalBlocks: 3, TokensCompressed: 50_000, RawTokens: 12_000, ViewTokens: 4_000, Compressions: 3),
		};

		var row = display.Rows().Single(candidate => candidate.Label == Strings.StatisticsFold);
		Assert.Equal("2/3 · 12K→4K", row.Value);
		Assert.Contains(display.OverviewRows(), candidate => candidate.Label == Strings.StatisticsFold);
	}

	[Fact]
	public void FoldDetailsListBlocksButTheOverviewStaysOneLine()
	{
		var block = new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Topic = "parser",
			Summary = "summary text",
			Active = true,
			StartRef = "m00001",
			EndRef = "m00010",
			CompressedTokens = 5_000,
		};
		block.EffectiveMessageIds.AddRange(["m00001", "m00010"]);
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			Fold = new FoldStatus(1, 1, 5_000, 12_000, 4_000, 1, Blocks: [block]),
		};

		var row = display.Rows().Single(candidate => candidate.Label.Contains("b1", StringComparison.Ordinal));
		Assert.Contains("T1", row.Label, StringComparison.Ordinal);
		Assert.Contains("parser", row.Label, StringComparison.Ordinal);
		Assert.Contains("active", row.Value, StringComparison.Ordinal);
		Assert.Contains("5K→3", row.Value, StringComparison.Ordinal);
		Assert.DoesNotContain(display.OverviewRows(), candidate => candidate.Label.Contains("b1", StringComparison.Ordinal));
	}

	[Fact]
	public void FoldBlockRowsExposeADecompressAction()
	{
		var clicked = string.Empty;
		using var panel = new SessionStatisticsPanel(static () => { }, decompressBlock: id => clicked = id);
		var block = new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Topic = "parser",
			Summary = "summary text",
			Active = true,
			StartRef = "m00001",
			EndRef = "m00010",
			CompressedTokens = 5_000,
		};
		block.EffectiveMessageIds.AddRange(["m00001", "m00010"]);
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			Fold = new FoldStatus(1, 1, 5_000, 12_000, 4_000, 1, Blocks: [block]),
		};

		panel.ShowDetails();
		panel.Update(display, false);
		var action = Assert.Single(panel.BlockActions);
		ImagePreviewTests.Click(action);
		Assert.Equal("b1", clicked);

		panel.Update(display, true);
		Assert.False(action.IsEnabled);
	}

	[Fact]
	public void FoldBlockRowsExposeARollbackActionWhenAPreviousSummaryExists()
	{
		var rolledBack = string.Empty;
		using var panel = new SessionStatisticsPanel(static () => { }, decompressBlock: _ => { }, rollbackBlock: id => rolledBack = id);
		var block = new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Topic = "parser",
			Summary = "new summary",
			PreviousSummary = "old summary",
			Active = true,
			StartRef = "m00001",
			EndRef = "m00010",
			CompressedTokens = 5_000,
		};
		block.EffectiveMessageIds.AddRange(["m00001", "m00010"]);
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			Fold = new FoldStatus(1, 1, 5_000, 12_000, 4_000, 1, Blocks: [block]),
		};

		panel.ShowDetails();
		panel.Update(display, false);
		Assert.Equal(2, panel.BlockActions.Count);
		ImagePreviewTests.Click(panel.BlockActions[0]);
		Assert.Equal("b1", rolledBack);
	}

	[Fact]
	public void FoldDecisionAndCacheRowsAppearOnlyInDetails()
	{
		var block = new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Topic = "parser",
			Summary = "summary text",
			Active = true,
			StartRef = "m00001",
			EndRef = "m00010",
			CompressedTokens = 5_000,
		};
		block.EffectiveMessageIds.AddRange(["m00001", "m00010"]);
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			Fold = new FoldStatus(1, 1, 5_000, 12_000, 4_000, 1, Blocks: [block], PrefixRewriteTokens: 8_000, LastCacheReadTokens: 3_000, LastCacheWriteTokens: 500),
			FoldAvailable = true,
			FoldDecisionReason = "growth 900 >= floor 500",
		};

		var rows = display.Rows();
		var decision = rows.Single(row => row.Label == Strings.StatisticsFoldDecision);
		Assert.Equal("growth 900 >= floor 500", decision.Value);
		var cache = rows.Single(row => row.Label == Strings.StatisticsFoldCache);
		Assert.Equal("重写 8K · 读 3K / 写 500", cache.Value);
		Assert.DoesNotContain(display.OverviewRows(), row => row.Label == Strings.StatisticsFoldDecision);
		Assert.DoesNotContain(display.OverviewRows(), row => row.Label == Strings.StatisticsFoldCache);
	}

	[Fact]
	public void FoldBlockRowsExposeRetireAndRestoreActions()
	{
		var retired = string.Empty;
		var restored = string.Empty;
		using var panel = new SessionStatisticsPanel(
			static () => { },
			decompressBlock: _ => { },
			retireBlock: id => retired = id,
			restoreBlock: id => restored = id);
		var active = new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Topic = "active",
			Summary = "summary",
			Active = true,
			StartRef = "m00001",
			EndRef = "m00010",
			CompressedTokens = 1_000,
		};
		active.EffectiveMessageIds.AddRange(["m00001", "m00010"]);
		var retiredBlock = new FoldBlock
		{
			BlockId = "b2",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Topic = "retired",
			Summary = "summary",
			Active = true,
			Retired = true,
			StartRef = "m00011",
			EndRef = "m00020",
			CompressedTokens = 1_000,
		};
		retiredBlock.EffectiveMessageIds.AddRange(["m00011", "m00020"]);
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			Fold = new FoldStatus(2, 2, 2_000, 12_000, 4_000, 2, RetiredBlocks: 1, Blocks: [active, retiredBlock]),
		};

		panel.ShowDetails();
		panel.Update(display, false);
		Assert.Equal(4, panel.BlockActions.Count);
		ImagePreviewTests.Click(panel.BlockActions[0]);
		Assert.Equal("b1", retired);
		ImagePreviewTests.Click(panel.BlockActions[2]);
		Assert.Equal("b2", restored);
	}

	[Fact]
	public void FoldDetailsMakesTheHundredBlockCapExplicit()
	{
		var blocks = Enumerable.Range(1, 101).Select(index => new FoldBlock
		{
			BlockId = $"b{index}",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Topic = $"topic {index}",
			Summary = "summary",
			Active = true,
			StartRef = "m00001",
			EndRef = "m00002",
			CompressedTokens = 1_000,
		}).ToList();
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			Fold = new FoldStatus(101, 101, 101_000, 12_000, 4_000, 1, Blocks: blocks),
		};

		var row = display.Rows().Single(candidate => candidate.Label == Strings.StatisticsFoldMore);
		Assert.Equal("另有 1 块未列出", row.Value);
		Assert.DoesNotContain(display.OverviewRows(), candidate => candidate.Label == Strings.StatisticsFoldMore);
	}

	[Fact]
	public void FoldRowShowsUnfoldedBeforeTheFirstBlock()
	{
		var display = new SessionStatisticsDisplay(new SessionStatistics(), 4_000, 200_000, 3)
		{
			FoldAvailable = true,
		};

		var row = display.Rows().Single(candidate => candidate.Label == Strings.StatisticsFold);
		Assert.Equal(Strings.StatisticsFoldNone, row.Value);
		Assert.Contains(display.OverviewRows(), candidate => candidate.Label == Strings.StatisticsFold);
	}

	[Fact]
	public void FoldRowAppearingLaterRebuildsTheRows()
	{
		using var panel = new SessionStatisticsPanel(static () => { });
		panel.Update(new SessionStatisticsDisplay(new SessionStatistics(), 128_000, 1_000_000, 2), false);
		panel.Update(new SessionStatisticsDisplay(new SessionStatistics(), 128_000, 1_000_000, 2)
		{
			Fold = new FoldStatus(1, 2, 10_000, 20_000, 5_000, 1),
		}, false);

		Assert.Contains(Find<TextBlock>(panel.View), text => text.Text == Strings.StatisticsFold);
		Assert.Contains(Find<TextBlock>(panel.View), text => text.Text == "1/2 · 20K→5K");
	}

	[Fact]
	public void FoldActionAppearsOnlyWhenTheExtensionIsOn()
	{
		var folded = 0;
		using var panel = new SessionStatisticsPanel(static () => { }, () => folded++);
		panel.Update(new SessionStatisticsDisplay(new SessionStatistics(), 128_000, 1_000_000, 2), false);
		var fold = Find<Button>(panel.View).Single(button =>
			Find<TextBlock>(button).Any(text => text.Text == Strings.StatisticsFoldAction));
		Assert.False(fold.IsVisible);

		panel.Update(new SessionStatisticsDisplay(new SessionStatistics(), 128_000, 1_000_000, 2)
		{
			FoldAvailable = true,
			Fold = new FoldStatus(1, 1, 10_000, 20_000, 5_000, 1),
		}, false);

		Assert.True(fold.IsVisible);
		ImagePreviewTests.Click(fold);
		Assert.Equal(1, folded);
	}

	[Fact]
	public void PlacementKeepsTheCardAboveTheTriggerAndInsideTheWindow()
	{
		var (margin, maxHeight) = SessionStatisticsPanel.Placement(
			new Rect(700, 500, 40, 20),
			new Size(800, 600),
			new Thickness(8, 48, 8, 12),
			new Thickness(8, 4, 8, 12));

		// 卡片容器右缘贴锚点右缘，再从浮层可见区的右缘让出落影的一圈。
		Assert.Equal((800 - 8) - (740 + 8), margin.Right);
		// 卡片底边停在锚点上方 6，容器下缘再从可见区底边让出落影。
		Assert.Equal((600 - 12) - (500 - 6 + 12), margin.Bottom);
		// 卡片只能长到标题栏下方：锚点上方的空间扣掉让位量与落影上下两圈。
		Assert.Equal(500 - 6 - 48 - 4 + 16, maxHeight);
	}

	[Fact]
	public void ReportTextIncludesTheVisibleRows()
	{
		using var panel = new SessionStatisticsPanel(static () => { });
		panel.Update(new SessionStatisticsDisplay(new SessionStatistics { Input = 1_234 }, 128_000, 1_000_000, 2), false);

		var report = panel.ReportText();

		Assert.Contains(Strings.SessionStatistics, report, StringComparison.Ordinal);
		Assert.Contains(Strings.StatisticsInputOutput, report, StringComparison.Ordinal);
		Assert.Contains("1.2K / 0", report, StringComparison.Ordinal);
	}

	[Fact]
	public void CardWidthFitsANarrowWindow()
	{
		var inset = new Thickness(8, 48, 8, 12);
		var shadow = new Thickness(8, 4, 8, 12);

		Assert.Equal(420, SessionStatisticsPanel.CardWidthFor(new Size(800, 600), inset, shadow));
		Assert.Equal(268, SessionStatisticsPanel.CardWidthFor(new Size(300, 600), inset, shadow));
	}

	[Fact]
	public void ShowWithoutABackendUpdatesContentWithoutOpeningThePopup()
	{
		using var panel = new SessionStatisticsPanel(static () => { });
		var owner = new Border();
		var window = new Window().Content(owner);

		panel.Show(owner, new SessionStatisticsDisplay(new SessionStatistics { Input = 1_234 }, 128_000, 1_000_000, 2), false);

		Assert.False(panel.IsOpen);
		Assert.Null(panel.View.Parent);
		Assert.Equal(0, window.OverlayLayer.Count);
		Assert.Contains(Find<TextBlock>(panel.View), text => text.Text == "1.2K / 0");
	}
}
