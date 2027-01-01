using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Platform;
using PiWeft.Ai;
using PiWeft.CodingAgent.Prompts;
using PiWeft.CodingAgent.Resources;
using PiWeft.CodingAgent.Security;
using PiWeft.CodingAgent.Settings;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class WelcomeSurfaceTests
{
	[Fact]
	public void EnterStartsWithTheDraft()
	{
		var surface = new WelcomeSurface();
		var submitted = new List<string>();
		surface.Submitted += submitted.Add;
		surface.Input.Text = "看一下这个项目";

		Press(surface.Input, new KeyEventArgs(Key.Enter, 0));

		Assert.Equal(new[] { "看一下这个项目" }, submitted);
	}

	[Fact]
	public void EmptyDraftDoesNothing()
	{
		var surface = new WelcomeSurface();
		var submitted = new List<string>();
		surface.Submitted += submitted.Add;

		Press(surface.Input, new KeyEventArgs(Key.Enter, 0));

		Assert.Empty(submitted);
	}

	[Fact]
	public void ShiftEnterLeavesTheKeyToTheTextBox()
	{
		var surface = new WelcomeSurface();
		var submitted = new List<string>();
		surface.Submitted += submitted.Add;
		surface.Input.Text = "第一行";

		var key = new KeyEventArgs(Key.Enter, 0, ModifierKeys.Shift);
		Press(surface.Input, key);

		Assert.Empty(submitted);
	}

	[Fact]
	public void StartButtonIsDisabledUntilThereIsText()
	{
		var surface = new WelcomeSurface();
		Assert.False(surface.StartButton.IsEnabled);

		surface.Input.Text = "补一组测试";
		Assert.True(surface.StartButton.IsEnabled);

		surface.Input.Text = "   ";
		Assert.False(surface.StartButton.IsEnabled);
	}

	[Fact]
	public void StartButtonSendsWhatEnterWould()
	{
		var surface = new WelcomeSurface();
		var submitted = new List<string>();
		surface.Submitted += submitted.Add;
		surface.Input.Text = "补一组测试";

		ImagePreviewTests.Click(surface.StartButton);

		Assert.Equal(new[] { "补一组测试" }, submitted);
	}

	[Fact]
	public void StarterChipsFillTheDraftWithoutSending()
	{
		var surface = new WelcomeSurface();
		var submitted = new List<string>();
		surface.Submitted += submitted.Add;

		var starter = Find<Button>(surface.View)
			.Single(button => ContentText(button) == Strings.StarterProjectLabel);
		ImagePreviewTests.Click(starter);

		Assert.Equal(Strings.StarterProjectPrompt, surface.Input.Text);
		Assert.Empty(submitted);
	}

	[Fact]
	public void TargetChipShowsTheDirectoryAndAsksForTheMenu()
	{
		var surface = new WelcomeSurface();
		var requested = 0;
		surface.TargetRequested += () => requested += 1;

		surface.SetTarget(Strings.SidebarTabChats, "/tmp/piweft-chat");
		ImagePreviewTests.Click(surface.TargetButton);

		Assert.Equal(1, requested);
		Assert.Contains(Find<TextBlock>(surface.View), text => text.Text == Strings.SidebarTabChats);
		Assert.Contains("/tmp/piweft-chat", HoverHints.Text(surface.TargetButton));
	}

	[Fact]
	public void DroppedFileBecomesAnAtReference()
	{
		var root = Path.Combine(Path.GetTempPath(), "piweft-welcome-drop-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			var path = Path.Combine(root, "note.txt");
			File.WriteAllText(path, "x");
			var surface = new WelcomeSurface();
			surface.SetTarget(Strings.SidebarTabChats, root);
			var data = new DataObject();
			data.SetStorageItems([path]);

			var args = Drop(surface, data);

			Assert.True(args.Accepted);
			Assert.Equal(" " + ComposerDrop.Reference(path) + " ", surface.Input.Text);
		}
		finally
		{
			TempDirectory.Delete(root);
		}
	}

	[Fact]
	public async Task DroppedImageWaitsInTheAttachmentBar()
	{
		var root = Path.Combine(Path.GetTempPath(), "piweft-welcome-image-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			var path = Path.Combine(root, "photo.png");
			File.WriteAllBytes(path, [1, 2, 3]);
			var surface = new WelcomeSurface();
			surface.SetTarget(Strings.SidebarTabChats, root);
			var data = new DataObject();
			data.SetStorageItems([path]);

			var args = Drop(surface, data);

			Assert.True(args.Accepted);
			await surface.PendingAttachmentLoad;

			Assert.Single(surface.PendingImages);
			Assert.Equal("image/png", surface.PendingImages[0].Content.MimeType);
			Assert.Contains(Find<TextBlock>(surface.View), text => text.Text == "photo.png");
		}
		finally
		{
			TempDirectory.Delete(root);
		}
	}

	[Fact]
	public void PromptTemplateTokensProjectToChipsAndDeleteAtomically()
	{
		var surface = new WelcomeSurface
		{
			ResourceProvider = () => new ResourceSnapshot
			{
				Templates =
				[
					new PromptTemplate { Name = "review", Content = string.Empty, FilePath = "/tmp/review.md" },
				],
			},
		};
		surface.SetTarget(Strings.SidebarTabChats, "/tmp");
		surface.Prefill("跑 /review 看看");
		ConversationPerformanceTests.Layout(surface.View, 960, 720);

		Assert.Equal(1, UserReferenceRichText.Count(surface.Input));
		var names = new HashSet<string>(StringComparer.Ordinal) { "review" };
		var command = Assert.IsType<UserCommandReference>(UserChips.Parse(surface.Input.Text, names)[0]);
		var line = surface.Input.VisibleTextLines.Single(row => row.LogicalLine.Offset == 0);
		Assert.Equal(command.End - command.Start,
			line.MapSourceOffsetToProjected(command.End) - line.MapSourceOffsetToProjected(command.Start));

		surface.Input.MoveCaret(command.End, false);
		Assert.True(UserReferenceRichText.TryHandleKey(surface.Input, new KeyEventArgs(Key.Backspace, 0)));
		Assert.DoesNotContain("/review", surface.Input.Text);
	}

	[Fact]
	public void FileReferencesProjectToChipsAndDeleteAtomically()
	{
		var surface = new WelcomeSurface();
		const string draft = "看 @\"src/App.cs\" 和 /skill:review";
		surface.Prefill(draft);
		ConversationPerformanceTests.Layout(surface.View, 960, 720);

		Assert.True(UserReferenceRichText.IsAttached(surface.Input));
		Assert.Equal(2, UserReferenceRichText.Count(surface.Input.Text));
		var file = Assert.IsType<UserFileReference>(UserChips.Parse(draft)[0]);
		var line = surface.Input.VisibleTextLines.Single(row => row.LogicalLine.Offset == 0);
		Assert.Equal(file.End - file.Start,
			line.MapSourceOffsetToProjected(file.End) - line.MapSourceOffsetToProjected(file.Start));

		// 与 composer 一样按整枚 chip 编辑：光标贴在右缘按 Backspace 删掉整段引用。
		surface.Input.MoveCaret(file.End, false);
		Assert.True(UserReferenceRichText.TryHandleKey(surface.Input, new KeyEventArgs(Key.Backspace, 0)));
		Assert.DoesNotContain("src/App.cs", surface.Input.Text);
		Assert.Equal(1, UserReferenceRichText.Count(surface.Input.Text));
	}

	[Fact]
	public void WelcomeDefaultThinkingFollowsPiMedium()
	{
		var model = new Model { Id = "m", Provider = "p", Reasoning = true };
		Assert.Equal(ThinkingLevels.Medium, MainWindow.ResolveInitialThinkingLevel(model, new CodingAgentSettings()));
		Assert.Equal(
			ThinkingLevels.High,
			MainWindow.ResolveInitialThinkingLevel(model, new CodingAgentSettings { DefaultThinkingLevel = ThinkingLevels.High }));
		Assert.Equal(
			ThinkingLevels.Off,
			MainWindow.ResolveInitialThinkingLevel(model with { Reasoning = false }, new CodingAgentSettings()));
	}

	// 用户拍过板的问题：模型表单只留了 4 档（off/low/high/max），启动弹层却显示所有档位；
	// 解析必须按模型自己的 thinkingLevelMap 夹紧，不能拿全局默认去假定所有档位都可用。
	[Fact]
	public void ThinkingDefaultsClampToTheModelMapOnStartAndModelSwitch()
	{
		var model = new Model
		{
			Id = "deepseek-v4.1-flash-eco-1214",
			Provider = "OpenDesign",
			Reasoning = true,
			ThinkingLevelMap = new Dictionary<string, string?> { ["minimal"] = null, ["medium"] = null, ["max"] = "max" },
		};
		var settings = new CodingAgentSettings
		{
			DefaultThinkingLevel = ThinkingLevels.Max,
			ModelThinkingLevels = new Dictionary<string, string> { ["OpenDesign/deepseek-v4.1-flash-eco-1214"] = ThinkingLevels.Max },
		};

		Assert.Equal(["off", "low", "high", "max"], ThinkingLevelResolver.GetSupported(model).ToArray());
		Assert.Equal(ThinkingLevels.Max, ThinkingDefaults.Resolve(model, settings));
		// 全局默认若落在被禁用的档位上，仍要夹到可用档。
		Assert.Equal(
			ThinkingLevels.Max,
			ThinkingDefaults.Resolve(model, settings with { DefaultThinkingLevel = ThinkingLevels.Max, ModelThinkingLevels = new Dictionary<string, string>() }));
		Assert.Equal(
			ThinkingLevels.Off,
			ThinkingDefaults.Resolve(model with { Reasoning = false }, settings));
	}

	[Fact]
	public void ThinkingDefaultsPreferPerModelThenGlobalThenCurrentOnModelSwitch()
	{
		var target = new Model
		{
			Id = "m",
			Provider = "p",
			Reasoning = true,
			ThinkingLevelMap = new Dictionary<string, string?> { ["max"] = "max" },
		};

		// 每模型默认优先。
		var settings = new CodingAgentSettings
		{
			DefaultThinkingLevel = ThinkingLevels.High,
			ModelThinkingLevels = new Dictionary<string, string> { ["p/m"] = ThinkingLevels.Max },
		};
		Assert.Equal(ThinkingLevels.Max, ThinkingDefaults.OnModelSwitch(target, settings, ThinkingLevels.Low));

		// 没有每模型默认时走全局默认。
		settings = settings with { ModelThinkingLevels = new Dictionary<string, string>() };
		Assert.Equal(ThinkingLevels.High, ThinkingDefaults.OnModelSwitch(target, settings, ThinkingLevels.Low));

		// 也没有全局默认时保留当前值（夹紧到目标可用档）。
		settings = new CodingAgentSettings();
		Assert.Equal(ThinkingLevels.Low, ThinkingDefaults.OnModelSwitch(target, settings, ThinkingLevels.Low));
		Assert.Equal(ThinkingLevels.Max, ThinkingDefaults.OnModelSwitch(target, settings, ThinkingLevels.XHigh));
	}

	[Fact]
	public void ToolbarShowsTheModelAndThinkingLikeTheSessionComposer()
	{
		var surface = new WelcomeSurface();
		var model = new Model { Id = "local-code", Provider = "local-openai", Name = "Local Code" };
		surface.SetModel(model, "high");

		Assert.Equal(model, surface.Model);
		Assert.Equal("high", surface.ThinkingLevel);
		Assert.Contains(Find<TextBlock>(surface.View), text => text.IsVisible && text.Text == "local-openai/Local Code");
		Assert.Contains(Find<TextBlock>(surface.View), text => text.IsVisible && text.Text == "· high");

		surface.SetModel(null, string.Empty);
		Assert.DoesNotContain(Find<TextBlock>(surface.View), text => text.Text == "local-openai/Local Code");
	}

	[Fact]
	public void ToolbarHasTheSessionComposerEntries()
	{
		var surface = new WelcomeSurface();
		var tips = Find<Button>(surface.View).Select(HoverHints.Text).ToArray();

		Assert.Contains(Strings.ComposerAddTitle, tips);
		Assert.Contains(Strings.QuickMessagesTitle, tips);
	}

	[Fact]
	public void SecurityButtonCarriesTheLevelForTheNextSession()
	{
		var surface = new WelcomeSurface();
		var level = ToolSecurity.Standard;
		surface.SetSecurity(SecurityConfig.Off, level, hasOverride: true);

		Assert.Contains(Find<Button>(surface.View), button =>
			HoverHints.Text(button) == Strings.SecurityOverrideHint(level.Name, level.Description));
	}

	[Fact]
	public void PlanModeRewritesThePlaceholderAndShowsTheChip()
	{
		var surface = new WelcomeSurface();
		surface.SetModeForTests(ComposerMode.Plan);

		Assert.Equal(ComposerMode.Plan, surface.Mode);
		Assert.Contains(Find<TextBlock>(surface.View), text => text.IsVisible && text.Text == Strings.ModePlan);
		Assert.Contains(Find<TextBlock>(surface.View),
			text => text.IsVisible && text.Text == Strings.ComposerPlaceholderFor(ComposerMode.Plan));

		surface.SetModeForTests(ComposerMode.Plan);
		Assert.Equal(ComposerMode.Normal, surface.Mode);
	}

	[Fact]
	public void SlashAndAtSuggestionsWorkOnTheStartSurface()
	{
		var root = Path.Combine(Path.GetTempPath(), "pi-welcome-suggest-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			File.WriteAllText(Path.Combine(root, "readme.md"), string.Empty);
			var surface = new WelcomeSurface
			{
				ResourceProvider = () => new ResourceSnapshot
				{
					Templates =
					[
						new PromptTemplate { Name = "review", Content = string.Empty, FilePath = "/tmp/review.md" },
					],
				},
			};
			surface.SetTarget(Strings.SidebarTabChats, root);
			var submitted = new List<string>();
			surface.Submitted += submitted.Add;

			surface.Prefill("/");
			Assert.True(surface.SuggestionPanelOpen);
			Assert.Contains(surface.SuggestionItemsForTests, item => item.Title == "/plan");
			Assert.Contains(surface.SuggestionItemsForTests, item => item.Title == "/review");

			surface.Prefill("/rev");
			Press(surface.Input, new KeyEventArgs(Key.Enter, 0, ModifierKeys.None));
			Assert.Equal("/review ", surface.Input.Text);
			Assert.False(surface.SuggestionPanelOpen);

			surface.Prefill("/plan");
			Assert.True(surface.SuggestionPanelOpen);
			Press(surface.Input, new KeyEventArgs(Key.Enter, 0, ModifierKeys.None));
			Assert.Equal(["/plan"], submitted);

			surface.Prefill("@read");
			Assert.True(surface.SuggestionPanelOpen);
			Press(surface.Input, new KeyEventArgs(Key.Tab, 0, ModifierKeys.None));
			Assert.Equal("@readme.md ", surface.Input.Text);
			Assert.False(surface.SuggestionPanelOpen);
		}
		finally
		{
			TempDirectory.Delete(root);
		}
	}

	[Fact]
	public void LongSkillDescriptionsKeepTheCommandTitleVisible()
	{
		var surface = new WelcomeSurface
		{
			ResourceProvider = () => new ResourceSnapshot
			{
				Skills =
				[
					new CodingAgent.Skills.Skill
					{
						Name = "mcp-setup",
						Description = "帮用户接入/配置 MCP（Model Context Protocol）服务。当用户说「帮我接 MCP」「连上某个服务的 MCP」「配置 Model Context Protocol」「加个工具服务器」「为什么 MCP 连不上」等时使用。按服务官方文档把配置写进 pi 的 mcp.json，并用 pi mcp list 验证连接，全程不破坏用户已有配置。",
						FilePath = "/tmp/mcp-setup/SKILL.md",
						BaseDirectory = "/tmp/mcp-setup",
					},
				],
			},
		};
		surface.SetTarget(Strings.SidebarTabChats, "/tmp");
		surface.Prefill("/skill");
		ConversationPerformanceTests.Layout(surface.View, 960, 720);

		var title = Find<TextBlock>(surface.View).Single(block => block.Text == "/skill:mcp-setup");
		var detail = Find<TextBlock>(surface.View).Single(block => block.Text.StartsWith("帮用户接入", StringComparison.Ordinal));

		Assert.True(title.Bounds.Width > 40, $"title width {title.Bounds.Width} collapsed under the long detail");
		Assert.True(detail.Bounds.Width <= title.Bounds.Width + 1,
			$"detail {detail.Bounds.Width} should not exceed the title width {title.Bounds.Width}");
		Assert.True(title.Bounds.Right <= detail.Bounds.Left + 1, "title and detail overlap");
	}

	[Fact]
	public void SkillSuggestionsAreNotCappedAtEight()
	{
		var skills = Enumerable.Range(1, 10)
			.Select(index => new CodingAgent.Skills.Skill
			{
				Name = $"skill-{index}",
				Description = $"description {index}",
				FilePath = $"/tmp/skill-{index}/SKILL.md",
				BaseDirectory = $"/tmp/skill-{index}",
			})
			.ToArray();
		var surface = new WelcomeSurface
		{
			ResourceProvider = () => new ResourceSnapshot { Skills = skills },
		};
		surface.SetTarget(Strings.SidebarTabChats, "/tmp");
		surface.Prefill("/skill");

		Assert.True(surface.SuggestionPanelOpen);
		Assert.Equal(10, surface.SuggestionItemsForTests.Count(item => item.Title.StartsWith("/skill:", StringComparison.Ordinal)));
	}

	[Fact]
	public async Task AttachmentChipOpensTheImagePreview()
	{
		var root = Path.Combine(Path.GetTempPath(), "pi-welcome-preview-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			var path = Path.Combine(root, "photo.png");
			File.WriteAllBytes(path, Convert.FromBase64String(
				"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j7XcAAAAASUVORK5CYII="));
			var surface = new WelcomeSurface();
			surface.SetTarget(Strings.SidebarTabChats, root);
			var window = new Window().Content(surface.View);
			var data = new DataObject();
			data.SetStorageItems([path]);
			var args = Drop(surface, data);
			Assert.True(args.Accepted);
			await surface.PendingAttachmentLoad;

			var preview = Find<Button>(surface.View).Single(button => HoverHints.Text(button) == Strings.ImagePreviewOpen);
			Assert.Contains(Find<Image>(preview), image => image.Source is not null);
			ImagePreviewTests.Click(preview);
			Assert.Equal(1, window.OverlayLayer.Count);
		}
		finally
		{
			TempDirectory.Delete(root);
		}
	}

	[Fact]
	public void LoadingAttachmentChipShowsTheFileNameAndReadingState()
	{
		var chip = ComposerAttachmentChips.Loading("/tmp/photo.png");

		Assert.Contains(Find<TextBlock>(chip), text =>
			text.Text.Contains("photo.png", StringComparison.Ordinal) &&
			text.Text.Contains(Strings.AttachmentReading, StringComparison.Ordinal));
	}

	[Fact]
	public void ColumnFollowsTheComposerWidthAndShrinksWithTheWindow()
	{
		var surface = new WelcomeSurface();
		ConversationPerformanceTests.Layout(surface.View, 1200, 760);
		var card = Find<Border>(surface.View).Single(border => border.StyleName == AppStyles.Composer);
		Assert.Equal(AppTheme.MessageMaxWidth + AppTheme.Space6, card.Bounds.Width, 1);

		ConversationPerformanceTests.Layout(surface.View, 600, 760);
		Assert.Equal(600, card.Bounds.Width, 1);
	}

	private static string? ContentText(Button button) =>
		button.Content is StackPanel panel
			? Find<TextBlock>(panel).Select(static block => block.Text)
				.FirstOrDefault(static text => !string.IsNullOrEmpty(text))
			: null;

	private static DragEventArgs Drop(WelcomeSurface surface, DataObject data)
	{
		var args = new DragEventArgs(data, new Point(1, 1), new Point(1, 1));
		typeof(UIElement).GetMethod("OnDrop", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(surface.View, [args]);
		return args;
	}

	private static void Press(UIElement element, KeyEventArgs args) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [args]);
}
