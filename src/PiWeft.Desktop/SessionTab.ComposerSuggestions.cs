namespace PiWeft.Desktop;

public sealed partial class SessionTab
{
	private readonly ComposerSuggestionPanel _commandBar = new();
	private ComposerSuggestionsController _composerSuggestions = null!;

	private IReadOnlyList<ComposerSuggestion>? _suggestionCommandCache;
	private IReadOnlyList<PiWeft.CodingAgent.Prompts.PromptTemplate>? _suggestionTemplates;
	private IReadOnlyList<PiWeft.CodingAgent.Skills.Skill>? _suggestionSkills;

	internal bool SuggestionPanelOpen => _composerSuggestions?.IsOpen == true;

	internal IReadOnlyList<ComposerSuggestion> SuggestionItemsForTests =>
		_composerSuggestions?.Items ?? [];

	internal int SuggestionSelectedIndexForTests => _composerSuggestions?.SelectedIndex ?? -1;

	internal void RefreshSuggestionsForTests() => _composerSuggestions?.RefreshForTests();

	private void RefreshCommandBar() => _composerSuggestions?.Refresh();

	/// 命令目录在模板或技能快照变化时重建，逐键过滤只跑 SearchText 匹配。
	private IReadOnlyList<ComposerSuggestion> SuggestionCommandCatalog()
	{
		var templates = Session.PromptTemplates;
		var skills = Session.DiscoveredSkills;
		if (_suggestionCommandCache is { } cached &&
			ReferenceEquals(templates, _suggestionTemplates) &&
			ReferenceEquals(skills, _suggestionSkills))
		{
			return cached;
		}

		_suggestionTemplates = templates;
		_suggestionSkills = skills;
		var items = new List<ComposerSuggestion>(
			ComposerCommandCatalog.SystemCommands.Length + templates.Count + skills.Count);
		foreach (var (name, description) in ComposerCommandCatalog.SystemCommands)
		{
			items.Add(ComposerCommandCatalog.Build(name, description));
		}

		foreach (var template in templates)
		{
			items.Add(ComposerCommandCatalog.Build(template.Name, string.Empty));
		}

		foreach (var skill in skills)
		{
			items.Add(ComposerCommandCatalog.Build($"skill:{skill.Name}", skill.Description));
		}

		_suggestionCommandCache = items;
		return items;
	}
}
