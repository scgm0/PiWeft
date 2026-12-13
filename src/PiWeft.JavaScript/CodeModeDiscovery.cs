using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiWeft.JavaScript;

/// 脚本可以按名字点到的命名空间。<see cref="Pending"/> 表示它的工具可能还没到
/// （MCP 服务器仍在连接）：还没有任何工具时在清单里标成 connecting，按名字的调用会等它。
public sealed record CodeModeNamespace
{
	public required string Name { get; init; }

	public IReadOnlyList<string>? Aliases { get; init; }

	public string? Description { get; init; }

	public string? Instructions { get; init; }

	public bool Pending { get; init; }
}

/// 工具发现：移植自 pi 的 <c>codemode/discovery.ts</c>。<c>api(...)</c> 回答 API 与检索，
/// <c>searchTools()</c>/<c>describeTool()</c>/<c>describeNamespace()</c> 继续为旧脚本工作。
/// 工具清单本身不再塞进工具描述，而是系统提示里的 <c>codemode</c> 章节。
public static partial class CodeModeDiscovery
{
	// api()/searchTools() 常在同一脚本里查多次：按工具对象缓存分词结果，脚本结束后随工具一起回收。
	private static readonly ConditionalWeakTable<CodeModeTool, CodeModeSearch.IndexedDocument> SearchIndex = new();

	/// <c>searchTools()</c> 未给 limit 时的结果数。
	public const int DefaultSearchLimit = 8;

	/// <c>api()</c> 检索未给 limit 时的结果数。
	public const int ApiSearchLimit = 6;

	/// 裸名字（<c>get_me</c>）最多列出这么多候选。
	public const int MaxNameMatches = 5;

	/// 检索结果超过这个数后其余只给一行。
	public const int FullSearchHits = 2;

	/// 一个命名空间的签名超过这么多字符时改成工具名索引。
	public const int NamespaceBudget = 6000;

	/// 检索命中的描述不超过这么多字符时整段显示。
	public const int HitDescriptionChars = 600;

	/// 命名空间说明超过这么多字符时留给 describeNamespace()。
	public const int InstructionsChars = 400;

	/// 等一个仍在连接的命名空间的上限：与 pi 的 PENDING_WAIT_MS 一致。
	public static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(60);

	internal const string PendingNote = "connecting: its tools are not listed yet; a call to one by name waits for it";

	[GeneratedRegex(@"^(?:[^.\n]|\.(?=\S))*\.?", RegexOptions.CultureInvariant)]
	private static partial Regex FirstSentencePattern();

	private enum Detail
	{
		Summary,
		Hit,
		Full,
	}

	/// 模型写名字的方式：小写，<c>.</c> 与 <c>/</c> 当 <c>__</c>，其余非法标识符字符当 <c>_</c>，
	/// 去掉开头的 <c>mcp__</c>。<c>GitHub</c>、<c>mcp__github</c> 与 <c>github</c> 是同一个名字。
	public static string LooseName(string name)
	{
		ArgumentNullException.ThrowIfNull(name);
		var expanded = name.Trim().Replace(".", "__", StringComparison.Ordinal).Replace("/", "__", StringComparison.Ordinal);
		var identifier = CodeModeIdentifier.ToIdentifier(expanded).ToLowerInvariant();
		return identifier.StartsWith("mcp__", StringComparison.Ordinal) ? identifier["mcp__".Length..] : identifier;
	}

	/// 预脚本里成员比较的口径：小写、去标点。<c>Delete-File</c> 与 <c>deleteFile</c> 相等。
	public static string ComparableName(string name) =>
		string.Concat(name.ToLowerInvariant().Where(static c => char.IsAsciiLetterOrDigit(c)));

	/// 工具与待连接命名空间合成的完整命名空间表；同名时工具提供的说明优先，pending 标记取并集。
	public static IReadOnlyList<CodeModeNamespace> Namespaces(
		IReadOnlyList<CodeModeTool> tools,
		IReadOnlyList<CodeModeNamespace>? pending = null)
	{
		var byName = new Dictionary<string, CodeModeNamespace>(StringComparer.Ordinal);
		var order = new List<string>();
		foreach (var tool in tools)
		{
			if (tool.Namespace is not { Length: > 0 } name)
			{
				continue;
			}

			if (!byName.TryGetValue(name, out var existing))
			{
				byName[name] = new CodeModeNamespace
				{
					Name = name,
					Aliases = tool.NamespaceAliases,
					Description = tool.NamespaceDescription,
					Instructions = tool.NamespaceInstructions,
				};
				order.Add(name);
			}
			else
			{
				byName[name] = existing with
				{
					Aliases = MergeAliases(existing.Aliases, tool.NamespaceAliases),
					Description = existing.Description ?? tool.NamespaceDescription,
					Instructions = existing.Instructions ?? tool.NamespaceInstructions,
				};
			}
		}

		if (pending is not null)
		{
			foreach (var entry in pending)
			{
				if (byName.TryGetValue(entry.Name, out var existing))
				{
					byName[entry.Name] = existing with
					{
						Aliases = MergeAliases(existing.Aliases, entry.Aliases),
						Description = existing.Description ?? entry.Description,
						Instructions = existing.Instructions ?? entry.Instructions,
						Pending = existing.Pending || entry.Pending,
					};
				}
				else
				{
					byName[entry.Name] = entry;
					order.Add(entry.Name);
				}
			}
		}

		return [.. order.OrderBy(static name => name, StringComparer.Ordinal).Select(name => byName[name])];
	}

	private static IReadOnlyList<string>? MergeAliases(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
	{
		if (left is null) return right;
		if (right is null) return left;
		return [.. left.Concat(right).Distinct(StringComparer.Ordinal)];
	}

	/// 名字命中的命名空间（名字或别名，按 loose 比较）。
	public static IReadOnlyList<CodeModeNamespace> FindNamespaces(
		IReadOnlyList<CodeModeNamespace> namespaces,
		string name)
	{
		var wanted = LooseName(name);
		return [.. namespaces.Where(entry =>
			AliasesOf(entry).Any(alias => LooseName(alias) == wanted))];
	}

	private static IEnumerable<string> AliasesOf(CodeModeNamespace entry)
	{
		yield return entry.Name;
		if (entry.Aliases is not { Count: > 0 } aliases)
		{
			yield break;
		}

		foreach (var alias in aliases)
		{
			yield return alias;
		}
	}

	/// 名字命中的工具：完整名（任意写法），其次命名空间加裸名（<c>billing.list</c> 指 <c>list</c>），
	/// 最后按 <c>__&lt;name&gt;</c> 后缀匹配，最多 <see cref="MaxNameMatches"/> 个。
	public static IReadOnlyList<CodeModeTool> FindTools(IReadOnlyList<CodeModeTool> tools, string name)
	{
		var wanted = LooseName(name);
		var named = tools.Where(tool => LooseName(tool.Name) == wanted).ToList();
		if (named.Count > 0) return named;

		var prefixed = tools.Where(tool =>
			tool.Namespace is { Length: > 0 } ns &&
			wanted == $"{LooseName(ns)}__{LooseName(tool.Name)}").ToList();
		if (prefixed.Count > 0) return prefixed;

		return [.. tools.Where(tool => LooseName(tool.Name).EndsWith($"__{wanted}", StringComparison.Ordinal)).Take(MaxNameMatches)];
	}

	/// 命名空间下的工具。
	public static IReadOnlyList<CodeModeTool> ToolsOf(IReadOnlyList<CodeModeTool> tools, CodeModeNamespace entry) =>
		[.. tools.Where(tool => string.Equals(tool.Namespace, entry.Name, StringComparison.Ordinal))];

	/// 是否仍在连接：命名空间标了 pending，且它的工具一个都还没到。
	public static bool IsConnecting(IReadOnlyList<CodeModeTool> tools, CodeModeNamespace entry) =>
		entry.Pending && ToolsOf(tools, entry).Count == 0;

	/// 检索：BM25 语料与 <c>searchTools()</c> 共用；限定时省略命名空间正文，否则每个候选都命中它。
	public static IReadOnlyList<CodeModeTool> Search(
		IReadOnlyList<CodeModeTool> tools,
		IReadOnlyList<CodeModeNamespace> namespaces,
		string query,
		int limit,
		IReadOnlyList<CodeModeNamespace>? within = null)
	{
		if (limit <= 0 || string.IsNullOrWhiteSpace(query)) return [];
		var pool = within is null
			? tools
			: [.. tools.Where(tool => within.Any(entry => string.Equals(entry.Name, tool.Namespace, StringComparison.Ordinal)))];
		if (pool.Count == 0) return [];

		var documents = new List<CodeModeSearch.IndexedDocument>(pool.Count);
		foreach (var tool in pool)
		{
			string? namespaceText = null;
			if (within is null && tool.Namespace is { Length: > 0 } nsName)
			{
				var entry = namespaces.FirstOrDefault(candidate => string.Equals(candidate.Name, nsName, StringComparison.Ordinal));
				if (entry is not null)
				{
					namespaceText = string.Join(
						" ",
						new[] { entry.Name, entry.Description, entry.Instructions }
							.Where(static part => !string.IsNullOrWhiteSpace(part)));
				}
			}

			// within 检索故意不带命名空间正文，不能复用全局索引。
			if (within is null)
			{
				documents.Add(SearchIndex.GetValue(tool, _ => CodeModeSearch.Index(
					CodeModeSearch.CreateToolSearchDocument(
						tool.Name,
						tool.SearchDescription ?? tool.Description,
						tool.InputSchema,
						namespaceText: namespaceText))));
			}
			else
			{
				documents.Add(CodeModeSearch.Index(CodeModeSearch.CreateToolSearchDocument(
					tool.Name,
					tool.SearchDescription ?? tool.Description,
					tool.InputSchema)));
			}
		}

		// 排名只返回名字；重名取池中先出现的那一个。
		var byName = new Dictionary<string, CodeModeTool>(StringComparer.Ordinal);
		foreach (var tool in pool) byName.TryAdd(tool.Name, tool);
		return [.. CodeModeSearch.Rank(query, documents, limit).Select(name => byName[name])];
	}

	/// <summary>
	/// 系统提示的 <c>codemode</c> 章节：先列无命名空间的工具，再按名字列命名空间，每个一行说明；
	/// 声明按预算轮流放入，<paramref name="inline"/> 里的工具不看预算（mode=only 时它们不声明给模型）。
	/// 没有工具也没有命名空间时返回 <see langword="null"/>。
	/// </summary>
	public static string? Section(
		IReadOnlyList<CodeModeTool> tools,
		IReadOnlyList<CodeModeNamespace> pendingNamespaces,
		int budgetTokens,
		IReadOnlySet<string>? inline = null)
	{
		var namespaces = Namespaces(tools, pendingNamespaces);
		if (tools.Count == 0 && namespaces.Count == 0) return null;
		inline ??= new HashSet<string>(StringComparer.Ordinal);

		var ungrouped = new List<SectionEntry>();
		var groups = namespaces.ToDictionary(static entry => entry.Name, static _ => new List<SectionEntry>(), StringComparer.Ordinal);
		// 预算为 0 时只有 inline 工具会贴声明：其余工具不渲染 schema，省掉整份目录的序列化。
		var renderAll = budgetTokens > 0;
		foreach (var tool in tools)
		{
			var identifier = CodeModeIdentifier.ToIdentifier(tool.Name);
			var text = renderAll || inline.Contains(tool.Name) ? RenderEntry(tool, identifier) : null;
			var entry = new SectionEntry(tool.Name, text, text is null ? int.MaxValue : (text.Length + 3) / 4);
			if (tool.Namespace is { Length: > 0 } name && groups.TryGetValue(name, out var group))
			{
				group.Add(entry);
			}
			else
			{
				ungrouped.Add(entry);
			}
		}

		HashSet<string> shown;
		if (budgetTokens <= 0)
		{
			// 预算为 0/负数时除 inline 外谁也放不下；跳过分组筛选，省掉每组的过滤列表。
			shown = new HashSet<string>(inline, StringComparer.Ordinal);
		}
		else
		{
			var budgeted = new List<List<SectionEntry>> { ungrouped };
			budgeted.AddRange(groups.Values);
			shown = SelectDeclarations(
				budgeted.Select(entries => entries.Where(entry => !inline.Contains(entry.Name)).ToList()),
				budgetTokens);
			foreach (var name in inline) shown.Add(name);
		}

		var lines = new List<string>();
		void AppendDeclarations(IReadOnlyList<SectionEntry> entries)
		{
			foreach (var entry in entries)
			{
				if (shown.Contains(entry.Name) && entry.Text is { } text) lines.Add($"\n{text}\n");
			}
		}

		AppendDeclarations(ungrouped);
		var unlisted = ungrouped.Where(entry => !shown.Contains(entry.Name)).Select(static entry => CodeModeIdentifier.ToIdentifier(entry.Name)).ToList();
		if (unlisted.Count > 0) lines.Add($"Tools scripts can call: {string.Join(", ", unlisted)}");
		if (namespaces.Count > 0)
		{
			lines.Add("Namespaces of tools scripts can call; a namespace is not a tool, api(\"<namespace>\") shows its tools:");
		}

		var heads = namespaces
			.Select(entry => IsConnecting(tools, entry) ? $"{entry.Name} ({PendingNote})" : entry.Name)
			.ToList();
		var headChars = heads.Sum(static head => head.Length + 3);
		var perLine = Math.Max(0, (4096 - headChars) / Math.Max(namespaces.Count, 1) - 2);
		for (var index = 0; index < namespaces.Count; index++)
		{
			var entry = namespaces[index];
			var whole = string.Join(' ', (entry.Description ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
			var summary = whole.Length <= perLine ? whole : perLine > 1 ? $"{whole[..(perLine - 1)].TrimEnd()}…" : string.Empty;
			lines.Add($"- {heads[index]}{(summary.Length > 0 ? $": {summary}" : string.Empty)}");
			if (groups.TryGetValue(entry.Name, out var group)) AppendDeclarations(group);
		}

		return string.Join("\n", lines);
	}

	private static string RenderEntry(CodeModeTool tool, string identifier)
	{
		var heading = identifier == tool.Name
			? $"### `{identifier}`"
			: $"### `{identifier}` (`{tool.Name}`)";
		return $"{heading}\n{CodeModeDeclarations.RenderSample(tool).Trim()}";
	}

	private sealed record SectionEntry(string Name, string? Text, int Cost);

	/// 每轮让各组放入最便宜且放得下的工具，放不下的组本轮退出；与 pi 的 selectDeclarations 同形。
	private static HashSet<string> SelectDeclarations(IEnumerable<List<SectionEntry>> groups, int budget)
	{
		var queues = groups.Select(entries => new Queue<SectionEntry>(entries.OrderBy(static entry => entry.Cost))).ToList();
		var shown = new HashSet<string>(StringComparer.Ordinal);
		var remaining = budget;
		var active = queues.Where(static queue => queue.Count > 0).ToList();
		while (active.Count > 0)
		{
			var next = new List<Queue<SectionEntry>>();
			foreach (var queue in active)
			{
				var entry = queue.Peek();
				if (entry.Cost > remaining) continue;
				remaining -= entry.Cost;
				shown.Add(entry.Name);
				queue.Dequeue();
				if (queue.Count > 0) next.Add(queue);
			}

			active = next;
		}

		return shown;
	}

	/// 回答一次 <c>api(...)</c>。参数可以是命名空间、工具名、<c>{ query, namespace?, limit? }</c>
	/// 或 <c>{ namespace }</c>；没有对应名字的字符串当成检索。
	public static string Answer(
		IReadOnlyList<CodeModeTool> tools,
		IReadOnlyList<CodeModeNamespace> pendingNamespaces,
		JsonArray args)
	{
		var namespaces = Namespaces(tools, pendingNamespaces);
		var answer = new AnswerBuilder(tools, namespaces);
		foreach (var argument in args)
		{
			if (argument is JsonObject options)
			{
				var query = options["query"] is JsonValue queryNode && queryNode.TryGetValue<string>(out var text)
					? text.Trim()
					: string.Empty;
				var namespaceName = options["namespace"] is JsonValue namespaceNode &&
					namespaceNode.TryGetValue<string>(out var name) && name.Length > 0
					? name
					: null;
				var limit = options["limit"] is JsonValue limitNode &&
					limitNode.TryGetValue<double>(out var number) && number > 0
					? (int)Math.Ceiling(number)
					: ApiSearchLimit;
				if (query.Length > 0)
				{
					answer.Search(query, namespaceName, limit);
				}
				else if (namespaceName is not null)
				{
					answer.Namespace(namespaceName);
				}
				else
				{
					answer.Line("// api() takes tool and namespace names, { query, namespace?, limit? } and { namespace }");
				}

				continue;
			}

			var raw = argument is JsonValue scalar && scalar.TryGetValue<string>(out var value)
				? value
				: argument?.ToJsonString() ?? "null";
			var named = FindNamespaces(namespaces, raw);
			if (named.Count > 0)
			{
				foreach (var entry in named) answer.NamespaceView(entry);
				continue;
			}

			var found = FindTools(tools, raw);
			if (found.Count > 0)
			{
				answer.Tools(found);
			}
			else
			{
				answer.Line($"// no namespace or tool named \"{raw}\"; searching instead");
				answer.Search(raw, null, ApiSearchLimit);
			}
		}

		return answer.Text();
	}

	/// 一次发现调用点名的命名空间，供宿主等待其中仍在连接的：<c>api("blender")</c>、
	/// <c>api("blender.render")</c>、<c>describeTool("mcp__blender__render")</c>，
	/// 以及 <c>searchTools(q, { namespace })</c>。跨命名空间的检索不等待。
	public static IReadOnlyList<CodeModeNamespace> NamedNamespaces(
		IReadOnlyList<CodeModeNamespace> namespaces,
		string global,
		JsonArray args)
	{
		var named = new List<CodeModeNamespace>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		void ByName(JsonNode? node)
		{
			if (node is not JsonValue value || !value.TryGetValue<string>(out var raw)) return;
			var wanted = LooseName(raw);
			foreach (var entry in namespaces)
			{
				foreach (var alias in AliasesOf(entry))
				{
					var loose = LooseName(alias);
					if ((wanted == loose || wanted.StartsWith($"{loose}__", StringComparison.Ordinal)) && seen.Add(entry.Name))
					{
						named.Add(entry);
					}
				}
			}
		}

		switch (global)
		{
			case "api":
				foreach (var argument in args)
				{
					if (argument is JsonObject options) ByName(options["namespace"]);
					else ByName(argument);
				}

				break;
			case "searchTools":
				if (args.Count > 1 && args[1] is JsonObject searchOptions) ByName(searchOptions["namespace"]);
				break;
			default:
				if (args.Count > 0) ByName(args[0]);
				break;
		}

		return named;
	}

	/// 一次调用名所属的 pending 命名空间：命中的最长前缀（后跟 <c>__</c>），名字或别名均可。
	public static CodeModeNamespace? PendingNamespaceOf(string name, IReadOnlyList<CodeModeNamespace> pending)
	{
		CodeModeNamespace? found = null;
		var longest = -1;
		foreach (var entry in pending)
		{
			if (!entry.Pending) continue;
			foreach (var alias in AliasesOf(entry))
			{
				var identifier = CodeModeIdentifier.ToIdentifier(alias);
				var length = name.StartsWith($"{alias}__", StringComparison.Ordinal)
					? alias.Length
					: name.StartsWith($"{identifier}__", StringComparison.Ordinal) ? identifier.Length : -1;
				if (length > longest)
				{
					longest = length;
					found = entry;
				}
			}
		}

		return found;
	}

	/// 名字对应的工具：精确名优先，其次唯一一个 comparable 相等的名字。
	public static CodeModeTool? FindToolNamed(IReadOnlyList<CodeModeTool> tools, string name)
	{
		var exact = tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));
		if (exact is not null) return exact;
		var wanted = ComparableName(name);
		var close = tools.Where(tool => ComparableName(tool.Name) == wanted).Take(2).ToList();
		return close.Count == 1 ? close[0] : null;
	}

	private sealed class AnswerBuilder(IReadOnlyList<CodeModeTool> tools, IReadOnlyList<CodeModeNamespace> namespaces)
	{
		private readonly List<string> _blocks = [];
		private readonly HashSet<string> _headers = new(StringComparer.Ordinal);

		public void Line(string text) => _blocks.Add(text);

		public void Namespace(string name)
		{
			var found = FindNamespaces(namespaces, name);
			if (found.Count == 0) Line($"// no namespace named \"{name}\"");
			foreach (var entry in found) NamespaceView(entry);
		}

		/// 命名空间：放得下就整段文档，其次摘要，最后只给工具名索引。
		public void NamespaceView(CodeModeNamespace entry)
		{
			if (Fitting(entry, Detail.Full) || Fitting(entry, Detail.Summary)) return;
			var own = ToolsOf(tools, entry);
			var header = Header(entry);
			var prefix = $"{entry.Name}__";
			var names = own.Select(tool => tool.Name.StartsWith(prefix, StringComparison.Ordinal)
				? tool.Name[prefix.Length..]
				: tool.Name).ToList();
			var called = own.All(tool => tool.Name.StartsWith(prefix, StringComparison.Ordinal))
				? $", called as tools.{CodeModeIdentifier.ToIdentifier(prefix)}<name>(args)"
				: string.Empty;
			var examples = string.Join(
				", ",
				names.Take(2).Select(static name => $"\"{name}\""));
			_blocks.Add(string.Join(
				"\n",
				new[]
				{
					header,
					$"// {own.Count} tools{called}. Signatures, several names at once: api({examples}); " +
						$"search: api({{ query: \"what you want to do\", namespace: \"{entry.Name}\" }}).",
					string.Join(", ", names),
				}.Where(static line => line.Length > 0)));
			_headers.Add(entry.Name);
		}

		/// 在预算内加入这个命名空间的工具签名；是否成功。
		private bool Fitting(CodeModeNamespace entry, Detail detail)
		{
			var shown = _headers.Contains(entry.Name);
			var text = string.Join(
				"\n",
				new[] { Header(entry) }
					.Concat(ToolsOf(tools, entry).Select(tool => Signature(tool, detail)))
					.Where(static line => line.Length > 0));
			if (text.Length > NamespaceBudget)
			{
				if (!shown) _headers.Remove(entry.Name);
				return false;
			}

			_blocks.Add(text);
			return true;
		}

		/// 点名要的工具：完整文档，放在命名空间标题下面。
		public void Tools(IReadOnlyList<CodeModeTool> found)
		{
			_blocks.Add(string.Join(
				"\n",
				found.Select(tool =>
				{
					var header = Header(tool.Namespace is null ? null : FindNamespace(tool.Namespace));
					return string.Join(
						"\n",
						new[] { header, Signature(tool, Detail.Full) }.Where(static line => line.Length > 0));
				})));
		}

		private CodeModeNamespace? FindNamespace(string? name) =>
			name is null ? null : namespaces.FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.Ordinal));

		/// 最佳匹配：前几个给签名，其余一行。命名空间小到能整段给出时，直接给整段文档。
		public void Search(string query, string? namespaceName, int limit)
		{
			IReadOnlyList<CodeModeNamespace>? within = null;
			if (namespaceName is not null)
			{
				within = FindNamespaces(namespaces, namespaceName);
				if (within.Count > 0)
				{
					var probe = new AnswerBuilder(tools, namespaces);
					if (within.All(entry => probe.Fitting(entry, Detail.Full)))
					{
						foreach (var entry in within) Fitting(entry, Detail.Full);
						return;
					}
				}
			}

			var where = namespaceName is null ? string.Empty : $" in {namespaceName}";
			IReadOnlyList<CodeModeTool> found = within is { Count: 0 }
				? []
				: CodeModeDiscovery.Search(tools, namespaces, query, limit, within);
			if (found.Count == 0)
			{
				Line(within is { Count: 0 }
					? $"// no namespace named \"{namespaceName}\""
					: $"// nothing matches \"{query}\"{where}");
				if (within is not { Count: 0 }) Unsearched(within);
				return;
			}

			var lines = new List<string> { $"// best matches for \"{query}\"{where}" };
			for (var index = 0; index < found.Count; index++)
			{
				var tool = found[index];
				if (index < FullSearchHits)
				{
					var header = Header(tool.Namespace is null ? null : FindNamespace(tool.Namespace));
					if (header.Length > 0) lines.Add(header);
					lines.Add(Signature(tool, Detail.Hit));
				}
				else
				{
					lines.Add(Brief(tool));
				}
			}

			if (found.Count > FullSearchHits) lines.Add("// full signatures: api(\"<name>\")");
			_blocks.Add(string.Join("\n", lines));
			Unsearched(within);
		}

		/// 检索够不到的、仍在连接的命名空间。
		private void Unsearched(IReadOnlyList<CodeModeNamespace>? within)
		{
			var connecting = (within ?? namespaces)
				.Where(entry => IsConnecting(tools, entry))
				.Select(static entry => entry.Name)
				.ToList();
			if (connecting.Count == 0) return;
			Line($"// not searched, still connecting: {string.Join(", ", connecting)}; look again in a later script, or call a tool by name");
		}

		/// 第一次提到命名空间时给 `// <name>` 与它的说明；超长说明留给 describeNamespace()。
		private string Header(CodeModeNamespace? entry)
		{
			if (entry is null || _headers.Contains(entry.Name)) return string.Empty;
			_headers.Add(entry.Name);
			var title = IsConnecting(tools, entry) ? $"// {entry.Name} ({PendingNote})" : $"// {entry.Name}";
			var text = entry.Instructions?.Trim();
			if (string.IsNullOrEmpty(text)) text = entry.Description?.Trim();
			if (string.IsNullOrEmpty(text)) return title;
			text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
			if (text.Length > InstructionsChars) return $"{title} (instructions: describeNamespace(\"{entry.Name}\"))";
			return $"{title}\n// {Comment(text)}";
		}

		public string Text() => string.Join("\n\n", _blocks);
	}

	/// 一个工具在 api() 里的样子：描述变成注释，然后 `tools.<id>(args: T): Promise<R>;`。
	private static string Signature(CodeModeTool tool, Detail detail)
	{
		var description = tool.Description?.Trim() ?? string.Empty;
		var first = FirstSentence(description);
		var whole = detail == Detail.Full || (detail == Detail.Hit && description.Length <= HitDescriptionChars);
		var lines = whole
			? description.Split('\n').Select(static line => line.Trim()).Where(static line => line.Length > 0)
			: [first.Length < description.Length ? $"{first} …" : first];
		var input = tool.InputSchema is null ? "unknown" : CodeModeDeclarations.SchemaToType(tool.InputSchema);
		var output = CodeModeDeclarations.RenderOutputType(tool.OutputSchema);
		var text = new StringBuilder();
		foreach (var line in lines) text.Append("// ").AppendLine(Comment(line));
		text.Append("tools.").Append(CodeModeIdentifier.ToIdentifier(tool.Name))
			.Append("(args: ").Append(input).Append("): Promise<").Append(output).Append(">;");
		return text.ToString();
	}

	/// 检索的后排结果：`name(a, b?) — 第一句`。
	private static string Brief(CodeModeTool tool)
	{
		var required = new HashSet<string>(StringComparer.Ordinal);
		var properties = new List<string>();
		if (tool.InputSchema is JsonObject schema)
		{
			if (schema["required"] is JsonArray names)
			{
				foreach (var name in names)
				{
					if (name is JsonValue value && value.TryGetValue<string>(out var text)) required.Add(text);
				}
			}

			if (schema["properties"] is JsonObject propertiesNode)
			{
				foreach (var (name, _) in propertiesNode) properties.Add(name);
			}
		}

		var parameters = string.Join(", ", properties.Select(name => required.Contains(name) ? name : $"{name}?"));
		return $"{CodeModeIdentifier.ToIdentifier(tool.Name)}({parameters}) — {FirstSentence(tool.Description?.Trim() ?? string.Empty)}";
	}

	/// 第一句：第一个后面跟空白的句点，或者第一行；"e.g." 不会截断。
	internal static string FirstSentence(string text)
	{
		if (string.IsNullOrWhiteSpace(text)) return string.Empty;
		var match = FirstSentencePattern().Match(text);
		return match.Success ? match.Value.Trim() : text;
	}

	/// 放得进注释的文字。
	private static string Comment(string text) => text.Replace("*/", "*\\/", StringComparison.Ordinal);
}
