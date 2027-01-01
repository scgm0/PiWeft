using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.Desktop.Tests;

/// 标签页冷休眠：只卸载空闲且没有在途工作的标签，草稿、附件与模型选择随壳保留。
[Collection("mewui-controls")]
public sealed class HibernateTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-hibernate-" + Guid.NewGuid().ToString("N")[..8]);

	public HibernateTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private SessionTab Tab(string modelId = "test-model")
	{
		var model = FakeStreams.Model(modelId);
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "done"),
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
		});
		return new SessionTab(session, [model], "休眠测试");
	}

	[Fact]
	public void IdleTabCanHibernateButRunningModeAndSearchBlockIt()
	{
		using var tab = Tab();
		Assert.True(tab.CanHibernate);

		tab.Session.SetGoal("把构建修到全绿");
		Assert.False(tab.CanHibernate);
		tab.Session.PauseGoal();
		Assert.True(tab.CanHibernate);

		tab.ToggleSearchFromSmoke();
		Assert.False(tab.CanHibernate);
		tab.ToggleSearchFromSmoke();
		Assert.True(tab.CanHibernate);
	}

	[Fact]
	public async Task HibernationStateKeepsDraftAttachmentsAndModelSelection()
	{
		using var tab = Tab();
		tab.SetComposerTextForTests("保留草稿\n第二行");
		var photo = Path.Combine(_root, "photo.png");
		File.WriteAllBytes(photo, Convert.FromBase64String(
			"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
		await tab.AddFilesAsync([photo]);

		var otherModel = FakeStreams.Model("other-model");
		tab.Session.SetModel(otherModel);
		tab.Session.SetThinkingLevel("high");

		var state = tab.CaptureHibernationState();
		Assert.Equal("保留草稿\n第二行", state.Draft);
		Assert.Single(state.Attachments);
		Assert.Equal(otherModel.Id, state.Model.Id);
		Assert.Equal("high", state.ThinkingLevel);
		Assert.True(state.Following);

		using var restored = Tab();
		restored.RestoreHibernationState(state);
		Assert.Equal("保留草稿\n第二行", restored.ComposerText);
		Assert.Equal(otherModel.Id, restored.Session.Model.Id);
		Assert.Equal("high", restored.Session.ThinkingLevel);
		var roundTrip = restored.CaptureHibernationState();
		Assert.Equal(state.Draft, roundTrip.Draft);
		Assert.Single(roundTrip.Attachments);
		Assert.Equal(photo, roundTrip.Attachments[0].Path);
		Assert.Equal(state.Attachments[0].Content.Data, roundTrip.Attachments[0].Content.Data);
	}

	[Fact]
	public void HibernationRestoreResolvesTheSnapshotModelThroughTheCurrentRegistry()
	{
		using var tab = Tab();
		var frozen = FakeStreams.Model("other-model") with { ThinkingLevelMap = new Dictionary<string, string?> { ["max"] = "max" } };
		tab.Session.SetModel(frozen);
		tab.Session.SetThinkingLevel("max");
		var state = tab.CaptureHibernationState();

		// 休眠期间设置里把该模型的档位表改了：恢复时应拿到新的 map，而不是快照里的旧实例。
		var refreshed = frozen with { ThinkingLevelMap = new Dictionary<string, string?> { ["minimal"] = null, ["medium"] = null, ["max"] = "max" } };
		var registry = new ModelRegistry();
		registry.Add(refreshed);

		using var restored = Tab();
		restored.ModelResolver = model => registry.Get(model.Provider, model.Id) ?? model;
		restored.RestoreHibernationState(state);
		Assert.Same(refreshed, restored.Session.Model);
		Assert.Equal(["off", "low", "high", "max"], ThinkingLevelResolver.GetSupported(restored.Session.Model).ToArray());
		Assert.Equal("max", restored.Session.ThinkingLevel);
	}

	[Fact]
	public void ApplyThinkingDefaultFollowsTheSavedSettings()
	{
		using var tab = Tab();
		tab.ApplyThinkingDefault(new PiWeft.CodingAgent.Settings.CodingAgentSettings { DefaultThinkingLevel = ThinkingLevels.High });
		Assert.Equal(ThinkingLevels.High, tab.Session.ThinkingLevel);

		// 思考档没有每模型默认且全局也没设时回到 Medium，而不是留住上一次的值。
		tab.ApplyThinkingDefault(new PiWeft.CodingAgent.Settings.CodingAgentSettings());
		Assert.Equal(ThinkingLevels.Medium, tab.Session.ThinkingLevel);
	}

	[Fact]
	public void ModelRegistryRefreshUpdatesTheModelButKeepsTheChosenLevelUnlessSettingsChanged()
	{
		using var tab = Tab();
		tab.Session.SetThinkingLevel(ThinkingLevels.Low);
		var registry = new ModelRegistry();
		var updated = FakeStreams.Model("test-model") with
		{
			ThinkingLevelMap = new Dictionary<string, string?> { ["max"] = "max" },
		};
		registry.Add(updated);

		// 认证或目录刷新（followDefault: false）：换模型引用、按新档位表夹紧，不按默认档位覆盖。
		tab.SyncModelFromRegistry(registry, new PiWeft.CodingAgent.Settings.CodingAgentSettings { DefaultThinkingLevel = ThinkingLevels.Max }, followDefault: false);
		Assert.Same(updated, tab.Session.Model);
		Assert.Equal(ThinkingLevels.Low, tab.Session.ThinkingLevel);

		// settings.json 改了（followDefault: true）：按新默认重解析。
		tab.SyncModelFromRegistry(registry, new PiWeft.CodingAgent.Settings.CodingAgentSettings { DefaultThinkingLevel = ThinkingLevels.Max }, followDefault: true);
		Assert.Equal(ThinkingLevels.Max, tab.Session.ThinkingLevel);
	}

	[Fact]
	public void HibernationStateRestoresPlanAndGoalModes()
	{
		using var planTab = Tab();
		planTab.SelectModeForTests(ComposerMode.Plan);
		Assert.True(planTab.CanHibernate);
		var planState = planTab.CaptureHibernationState();
		Assert.Equal(ComposerMode.Plan, planState.Mode);

		using var restoredPlan = Tab();
		restoredPlan.RestoreHibernationState(planState);
		Assert.Equal(ComposerMode.Plan, restoredPlan.Mode);
		Assert.True(restoredPlan.Session.PlanModeEnabled);

		using var goalTab = Tab();
		goalTab.SelectModeForTests(ComposerMode.Goal);
		var goalState = goalTab.CaptureHibernationState();
		Assert.Equal(ComposerMode.Goal, goalState.Mode);

		using var restoredGoal = Tab();
		restoredGoal.RestoreHibernationState(goalState);
		Assert.Equal(ComposerMode.Goal, restoredGoal.Mode);
		Assert.False(restoredGoal.Session.Goal.Running);
	}

	[Fact]
	public async Task DeactivatingTabRefreshesLastActiveTick()
	{
		using var tab = Tab();
		tab.SetActive(true);
		var activated = tab.LastActiveTick;
		await Task.Delay(30);
		tab.SetActive(false);
		Assert.True(tab.LastActiveTick > activated);
	}

	[Fact]
	public void DormantTabStillShowsItsTitleInTheTabStrip()
	{
		var state = new SessionTab.HibernationState(
			string.Empty, 0, [], true, default, FakeStreams.Model(), "off", false);
		var dormant = new DormantTab("/tmp/session.jsonl", "id-1", "已休眠的会话", "/tmp", state, false, RightPanelSection.Files);

		Assert.Equal("已休眠的会话", MainWindow.EntryTitle(dormant));
		Assert.Equal("已休眠的会话", MainWindow.EntryTooltip(dormant));
		Assert.Null(MainWindow.EntryStatus(dormant));
		UiLifetime.Release(dormant.Placeholder);
	}
}
