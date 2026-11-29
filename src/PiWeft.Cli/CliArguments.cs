namespace PiWeft.Cli;

public enum CliMode
{
	Text,

	Json,

	Rpc,
}

public sealed record CliArguments
{
	public CliMode Mode { get; init; } = CliMode.Text;

	public bool Print { get; init; }

	public string? Provider { get; init; }

	public string? Model { get; init; }

	public string? ApiKey { get; init; }

	public string? ThinkingLevel { get; init; }

	public string? SystemPrompt { get; init; }

	public List<string> AppendSystemPrompt { get; init; } = [];

	public bool Continue { get; init; }

	public bool Resume { get; init; }

	public string? Session { get; init; }

	public string? SessionId { get; init; }

	public string? Fork { get; init; }

	public string? SessionDir { get; init; }

	/// <c>--agent-dir</c>：命令行形式的 <c>PI_CODING_AGENT_DIR</c>（pi 1.7.0）。
	public string? AgentDir { get; init; }

	public bool NoSession { get; init; }

	public string? SessionName { get; init; }

	public List<string> Prompts { get; init; } = [];

	public List<string> FileArgs { get; init; } = [];

	public List<string> Tools { get; init; } = [];

	public List<string> ExcludeTools { get; init; } = [];

	public List<string> Models { get; init; } = [];

	public string? Export { get; init; }

	/// <c>--safe</c>：导出时脱敏（凭据、路径、思考与工具输出）。
	public bool Safe { get; init; }

	public bool? ProjectTrustOverride { get; init; }

	public bool NoBuiltinTools { get; init; }

	public bool NoTools { get; init; }

	public bool NoContextFiles { get; init; }

	public bool NoMcp { get; init; }

	public bool NoSkills { get; init; }

	public bool NoPromptTemplates { get; init; }

	public bool NoThemes { get; init; }

	public List<string> Skills { get; init; } = [];

	public List<string> PromptTemplates { get; init; } = [];

	public List<string> Themes { get; init; } = [];

	public List<string> Extensions { get; init; } = [];

	public bool NoExtensions { get; init; }

	/// 本端口不认识的 <c>--flag</c>（pi 会把它们交给扩展的 <c>pi.registerFlag</c>）。
	/// 解析规则与 pi 一致：<c>--flag=value</c> 取等号后的值；<c>--flag value</c> 在下一个参数
	/// 不以 <c>-</c>/<c>@</c> 开头时消费它；否则视为布尔。
	public Dictionary<string, string?> UnknownFlags { get; init; } = new(StringComparer.Ordinal);

	public bool ListModels { get; init; }

	public string? ListModelsSearch { get; init; }

	public bool ShowHelp { get; init; }

	public bool ShowVersion { get; init; }

	public bool Verbose { get; init; }

	public bool Offline { get; init; }

	/// 为兼容而接受但本端口不实现的选项名（<c>-e</c>、<c>--theme</c> 等）。
	/// 调用方据此向用户提示「该开关不会生效」，避免静默降级。
	public List<string> AcceptedCompatFlags { get; init; } = [];

	public static (CliArguments? Arguments, string? Error) Parse(IReadOnlyList<string> argv)
	{
		var result = new CliArguments();
		var index = 0;
		var onlyPrompts = false;

		string? NextValue(string flag)
		{
			if (index + 1 >= argv.Count)
			{
				throw new CliParseException($"Missing value for {flag}");
			}

			index++;
			return argv[index];
		}

		try
		{
			for (; index < argv.Count; index++)
			{
				var argument = argv[index];
				if (onlyPrompts || !argument.StartsWith('-') || argument == "-")
				{
					// 单独的 @file 是附件参数，不是提示词；<c>@</c> 自身仍当作普通输入。
					if (argument.Length > 1 && argument[0] == '@')
					{
						result.FileArgs.Add(argument[1..]);
					}
					else
					{
						result.Prompts.Add(argument);
					}

					continue;
				}

				if (argument == "--")
				{
					onlyPrompts = true;
					continue;
				}

				// 支持 --flag=value 写法。
				string flag = argument;
				string? inlineValue = null;
				var equals = argument.IndexOf('=');
				if (equals > 2)
				{
					flag = argument[..equals];
					inlineValue = argument[(equals + 1)..];
				}

				string Value() => inlineValue ?? NextValue(flag) ?? string.Empty;

				switch (flag)
				{
					case "-h" or "--help":
						result = result with { ShowHelp = true };
						break;
					case "-v" or "--version":
						result = result with { ShowVersion = true };
						break;
					case "--provider":
						result = result with { Provider = Value() };
						break;
					case "--model":
						result = result with { Model = Value() };
						break;
					case "--api-key":
						result = result with { ApiKey = Value() };
						break;
					case "--system-prompt":
						result = result with { SystemPrompt = Value() };
						break;
					case "--append-system-prompt":
						result = result with { AppendSystemPrompt = [.. result.AppendSystemPrompt, Value()] };
						break;
					case "--mode":
					{
						var mode = Value();
						if (mode is not ("text" or "json" or "rpc"))
						{
							return (null, $"Unknown mode '{mode}'. Expected text, json or rpc.");
						}

						result = result with
						{
							Mode = mode switch { "json" => CliMode.Json, "rpc" => CliMode.Rpc, _ => CliMode.Text },
						};
						break;
					}

					case "-p" or "--print":
						result = result with { Print = true };
						break;
					case "-c" or "--continue":
						result = result with { Continue = true };
						break;
					case "-r" or "--resume":
						result = result with { Resume = true };
						break;
					case "--session":
						result = result with { Session = Value(), Resume = true };
						break;
					case "--session-id":
						result = result with { SessionId = Value() };
						break;
					case "--fork":
						result = result with { Fork = Value() };
						break;
					case "--session-dir":
						result = result with { SessionDir = Value() };
						break;
					case "--agent-dir":
						result = result with { AgentDir = Value() };
						break;
					case "--no-session":
						result = result with { NoSession = true };
						break;
					case "-n" or "--name":
						result = result with { SessionName = Value() };
						break;
					case "--thinking":
						result = result with { ThinkingLevel = Value() };
						break;
					case "-t" or "--tools":
						result = result with { Tools = [.. result.Tools, .. SplitList(Value())] };
						break;
					case "-xt" or "--exclude-tools":
						result = result with { ExcludeTools = [.. result.ExcludeTools, .. SplitList(Value())] };
						break;
					case "-nt" or "--no-tools":
						result = result with { NoTools = true };
						break;
					case "-nbt" or "--no-builtin-tools":
						result = result with { NoBuiltinTools = true };
						break;
					case "-nc" or "--no-context-files":
						result = result with { NoContextFiles = true };
						break;
					case "-ns" or "--no-skills":
						result = result with { NoSkills = true };
						break;
					case "-np" or "--no-prompt-templates":
						result = result with { NoPromptTemplates = true };
						break;
					case "--list-models":
					{
						// 同时支持 `--list-models gpt` 与 `--list-models=gpt`；只认后者的下一个参数会丢掉内联值。
						var search = inlineValue
							?? (index + 1 < argv.Count && !argv[index + 1].StartsWith('-') ? NextValue(flag) : null);
						result = result with { ListModels = true, ListModelsSearch = search };
						break;
					}

					case "--models":
						result = result with { Models = [.. result.Models, .. SplitList(Value())] };
						break;

					case "--export":
						result = result with { Export = Value() };
						break;

					case "--safe":
						result = result with { Safe = true };
						break;

					case "-a" or "--approve":
						result = result with { ProjectTrustOverride = true };
						break;

					case "-na" or "--no-approve":
						result = result with { ProjectTrustOverride = false };
						break;

					case "--verbose":
						result = result with { Verbose = true };
						break;
					case "--no-mcp":
						result = result with { NoMcp = true };
						break;
					case "--offline":
						result = result with { Offline = true };
						break;

					case "--skill":
						result = result with { Skills = [.. result.Skills, Value()] };
						break;
					case "--prompt-template":
						result = result with { PromptTemplates = [.. result.PromptTemplates, Value()] };
						break;
					case "--theme":
						result = result with { Themes = [.. result.Themes, Value()] };
						break;
					case "-e" or "--extension":
						result = result with { Extensions = [.. result.Extensions, Value()] };
						break;
					case "-ne" or "--no-extensions":
						result = result with { NoExtensions = true };
						break;
					case "--no-themes":
						result = result with { NoThemes = true };
						break;

					// 为兼容性而接受；对应功能不在本端口范围内（保留参数以免破坏 PiDeck 启动）。
					case "--use-theme" or "--tui-mode" or "--autocomplete-max-visible":
						result.AcceptedCompatFlags.Add(flag);
						if (inlineValue is null)
						{
							NextValue(flag); // 消费掉该值，避免它被当成提示词
						}

						break;

					default:
						if (!flag.StartsWith("--", StringComparison.Ordinal))
						{
							return (null, $"Unknown option '{flag}'. Run with 'pi --help'.");
						}

						// pi 把未知的长选项留给扩展注册的 flag；这里原样收下，由会话交给扩展宿主判定。
						var unknownName = flag[2..];
						if (unknownName.Length == 0)
						{
							return (null, "Unknown option '--'. Run with 'pi --help'.");
						}

						string? unknownValue = inlineValue;
						if (unknownValue is null && index + 1 < argv.Count)
						{
							var next = argv[index + 1];
							if (next.Length > 0 && next[0] != '-' && next[0] != '@')
							{
								index++;
								unknownValue = next;
							}
						}

						result.UnknownFlags[unknownName] = unknownValue;
						break;
				}
			}
		}
		catch (CliParseException ex)
		{
			return (null, ex.Message);
		}

		return (SplitModelThinkingSuffix(result), null);
	}

	/// pi 允许在 <c>--model</c> 里用 <c>provider/id:level</c> 顺带指定思考级别
	///（<c>off</c>、<c>minimal</c>…<c>max</c>）。显式 <c>--thinking</c> 优先于后缀。
	/// 解析在全部参数处理完后进行，因此 <c>--thinking</c> 与 <c>--model</c> 的先后顺序不影响结果。
	private static CliArguments SplitModelThinkingSuffix(CliArguments arguments)
	{
		if (arguments.Model is not { Length: > 0 } model)
		{
			return arguments;
		}

		var colon = model.LastIndexOf(':');
		if (colon <= 0 || colon == model.Length - 1)
		{
			return arguments;
		}

		var level = model[(colon + 1)..];
		if (!PiWeft.Ai.ThinkingLevels.Model.Contains(level, StringComparer.Ordinal))
		{
			return arguments;
		}

		return arguments with
		{
			Model = model[..colon],
			ThinkingLevel = arguments.ThinkingLevel ?? level,
		};
	}

	public static string HelpText => """
		pi - AI coding assistant with read, bash, edit, write tools

		Usage:
		  pi [options] [--] [@files...] [messages...]

		Commands:
		  login [provider]              Sign in to an OAuth provider (default: openai-codex)
		  logout [provider]             Remove stored OAuth credentials
		  auth check                    Show stored OAuth credentials
		  auth print-bearer-token       Print a valid access token (refreshing when needed)
		  install/list/remove/update     Manage pi packages (npm, git, or local paths)
		  mcp list|add|remove|login|logout  Manage MCP servers and their OAuth tokens

		Options:
		  --provider <name>              Provider to search for --model (requires --model)
		  --model <pattern>              Model pattern or ID (supports "provider/id")
		  --api-key <key>                API key (defaults to env vars)
		  --system-prompt <text>         System prompt override
		  --append-system-prompt <text>  Append text to the system prompt (repeatable)
		  --mode <mode>                  Output mode: text (default), json, or rpc
		  --print, -p                    Non-interactive mode: process prompt and exit
		  --continue, -c                 Continue previous session
		  --resume, -r                   Select a session to resume
		  --session <path|id>            Use specific session file or partial UUID
		  --session-id <id>              Use exact project session ID, creating it if missing
		  --fork <path|id>               Fork a session file or partial UUID into a new session
		  --session-dir <dir>            Directory for session storage and lookup
		  --agent-dir <dir>              Agent config directory (same as PI_CODING_AGENT_DIR)
		  --no-session                   Don't save session (ephemeral)
		  --name, -n <name>              Set session display name
		  --thinking <level>             Set thinking level: off, minimal, low, medium, high, xhigh, max
		  --tools, -t <tools>            Comma-separated allowlist of tool names
		  --exclude-tools, -xt <tools>   Comma-separated denylist of tool names
		  --no-tools, -nt                Disable all tools
		  --no-builtin-tools, -nbt       Disable built-in tools
		  --no-context-files, -nc        Disable AGENTS.md and CLAUDE.md discovery
		  -a, --approve                  Trust the current project for this run
		  -na, --no-approve              Do not trust the current project for this run
		  --no-skills, -ns               Disable skills discovery
		  --no-prompt-templates, -np     Disable prompt template discovery
		  --skill <path>                 Load an explicit skill file or directory (repeatable)
		  --prompt-template <path>       Load an explicit prompt template (repeatable)
		  --theme <path>                 Load an explicit theme file or directory (repeatable)
		  -e, --extension <source>       Load an extension file, directory, builtin:<name>, npm:<pkg> or git:<repo> (repeatable)
		  -ne, --no-extensions           Disable extension discovery (explicit -e paths still load)
		  --no-themes                    Disable theme discovery
		  --models <patterns>            Comma-separated model patterns for Ctrl+P cycling
		  --export <session> [output]    Export a session file to HTML and exit
		  --safe                         Redact credentials, paths, thinking and tool output in exports
		  --list-models [search]         List available models
		  --verbose                      Force verbose startup
		  --offline                      Accepted for compatibility (no effect in this port)
		  --version, -v                  Print the version
		  --help, -h                     Show this help

		Accepted for pi/PiDeck compatibility but not implemented in this port:
		  --use-theme, --tui-mode, --autocomplete-max-visible.
		These flags are consumed so PiDeck can launch the binary; they do not enable a full-screen
		TUI. Extensions are supported (JavaScript only, see -e); custom pi themes are read by the
		desktop app from the themes directory. MCP is supported separately (see --no-mcp).
		""";

	private static IEnumerable<string> SplitList(string value) =>
		value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	private sealed class CliParseException(string message) : Exception(message);
}
