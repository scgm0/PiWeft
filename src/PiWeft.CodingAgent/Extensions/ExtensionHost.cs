using System.Text.Json.Nodes;
using System.Text.Json;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Interop;
using Jint.Runtime.Modules;
using PiWeft.Agent;

namespace PiWeft.CodingAgent.Extensions;

public sealed record ExtensionState
{
	required public ExtensionDescriptor Descriptor { get; init; }

	public List<string> Diagnostics { get; } = [];

	public bool Loaded { get; set; }

	internal ExtensionWorker? Worker { get; set; }

	internal Engine? Engine { get; set; }

	internal ExtensionRegistration Registration { get; } = new();

}

public sealed record ExtensionFlag(string Name, string Type, string Description, object? Default);

/// 一条扩展诊断：加载失败、处理器抛错、注册参数不合法等。
/// <see cref="Event"/> 是出错的事件名，加载期的问题为 <see langword="null"/>。
public sealed record ExtensionDiagnostic(string ExtensionPath, string? Event, string Message);

/// 进程内 JS 扩展宿主：发现 → 沙箱执行 → 收集注册项（工具、命令、事件钩子）→ 派发事件。
/// 沙箱与 codemode 同一套纪律：Jint 解释器不给扩展宿主能力（无 <c>fs</c>、<c>net</c>、<c>require</c>），
/// 唯一出口是显式注册的 <c>__pi*</c> 宿主函数，<c>pi</c> 对象由这些函数在 JS 侧组装，
/// 与 <c>CodeModePrelude</c> 同法。所有桥用 <see cref="ClrFunction"/> 注册，不经反射包装，
/// NativeAOT/裁剪下不产生 IL2026/IL2111。
/// 当前支持的扩展形态：
/// <list type="bullet">
/// <item><description><strong>CommonJS 脚本</strong>：<c>module.exports = function (pi) {...}</c>。</description></item>
/// <item><description><strong>ESM</strong>：<c>export default function (pi) {...}</c>，相对 import 与 <c>typebox</c>
/// 由 <see cref="ExtensionModules"/> 提供；模块加载根是发现目录。</description></item>
/// <item><description><strong>异步处理器</strong>：Promise 由 <c>UnwrapIfPromise</c> 驱动到结束，不把
/// <c>[object Promise]</c> 当结果交给模型。</description></item>
/// <item><description><strong>TypeScript 仍需构建期转译</strong>：发现到时逐条说明原因，不悄悄跳过。</description></item>
/// </list>
public sealed class ExtensionHost : IDisposable
{
	private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(10);

	/// 在 JS 侧组装 <c>pi</c>：每个方法都转调宿主函数，注册结果通过 <c>__piRegister*</c> 交回宿主。
	/// 用 <c>globalThis.pi</c>，不用 let/const：扩展文件与这段前缀同处一个脚本作用域。
	private const string Prelude = """
		globalThis.pi = (function () {
			function callable(value) { return typeof value === "function"; }
			function text(value) { return value === undefined || value === null ? "" : String(value); }
			// 命令定义有两种写法，都支持：
			//   pi.registerCommand("x", { description, handler })   ← pi 的文档形态
			//   pi.registerCommand("x", "描述", handler)             ← 位置参数形态
			//   pi.registerCommand("x", handler)                    ← 只有处理器
			// 只认第一种，第二种的 handler 会被当成「不是函数」，命令静默丢失。
			function commandDefinition(second, third) {
				if (callable(third)) { return { description: text(second), handler: third }; }
				if (callable(second)) { return { description: "", handler: second }; }
				return second === undefined || second === null ? {} : second;
			}
			var ui = {
				hasUI: __piHasUI === true,
				notify: function (message, kind) { __piNotify(text(message), callable(__piNotify) ? text(kind || "info") : "info"); },
				setStatus: function (key, value) { __piSetStatus(text(key), value === undefined || value === null ? "" : text(value)); },
				setWidget: function (key, value) { __piSetWidget(text(key), value === undefined || value === null ? "" : (typeof value === "string" ? value : text(value.text || ""))); },
				setTitle: function (title) { __piSetTitle(text(title)); },
				confirm: function (title, message) { return __piConfirm(text(title), message === undefined || message === null ? "" : text(message)); },
				input: function (title) { return __piInput(text(title)); },
				select: function (title, choices) {
					var list = Array.isArray(choices) ? choices.map(function (item) { return text(item); }) : [];
					return __piSelect(text(title), JSON.stringify(list));
				},
			};
			return Object.freeze({
				on: function (name, handler) {
					if (!callable(handler)) { __piDiagnose("pi.on(\"" + text(name) + "\") 的第二个参数不是函数。"); return; }
					__piOn(text(name), handler);
				},
				registerTool: function (definition) {
					if (!definition || typeof definition !== "object") { __piDiagnose("pi.registerTool(...) 需要一个定义对象。"); return; }
					if (!callable(definition.execute)) { __piDiagnose("工具 \"" + text(definition.name) + "\" 没有 execute 函数。"); return; }
					__piRegisterTool(
						text(definition.name),
						text(definition.label || definition.name),
						text(definition.description || ""),
						definition.parameters && typeof definition.parameters === "object" ? JSON.stringify(definition.parameters) : "{}",
						definition.execute,
						definition.constrainedSampling && typeof definition.constrainedSampling === "object" ? JSON.stringify(definition.constrainedSampling) : "",
						text(definition.promptSnippet || ""),
						Array.isArray(definition.promptGuidelines) ? JSON.stringify(definition.promptGuidelines) : "",
						definition.outputSchema && typeof definition.outputSchema === "object" ? JSON.stringify(definition.outputSchema) : "",
						text(definition.exposure || ""),
						definition.namespace && typeof definition.namespace === "object" ? JSON.stringify(definition.namespace) : "",
						text(definition.executionMode || ""));
				},
				registerPendingNamespace: function (definition) {
					if (!definition || typeof definition !== "object") { __piDiagnose("pi.registerPendingNamespace(...) 需要一个定义对象。"); return; }
					__piRegisterPendingNamespace(
						text(definition.name),
						Array.isArray(definition.aliases) ? JSON.stringify(definition.aliases) : "",
						text(definition.description || ""),
						text(definition.instructions || ""));
				},
				getPendingNamespaces: function () { return JSON.parse(__piGetPendingNamespaces()); },
				registerCommand: function (name, second, third) {
					var definition = commandDefinition(second, third);
					if (!callable(definition.handler)) { __piDiagnose("命令 \"" + text(name) + "\" 没有 handler 函数。"); return; }
					__piRegisterCommand(text(name), text(definition.description || ""), definition.handler);
				},
				registerFlag: function (name, definition) {
					var def = definition || {};
					var type = text(def.type || "boolean");
					var defaultBoolean = type === "boolean" && typeof def.default === "boolean" ? def.default : null;
					var defaultString = type === "string" && typeof def.default === "string" ? def.default : null;
					__piRegisterFlag(text(name), type, text(def.description || ""), defaultBoolean, defaultString);
				},
				getFlag: function (name) { return __piGetFlag(text(name)); },
				appendUsage: function (record) {
					if (!record || typeof record !== "object") { __piDiagnose("pi.appendUsage(...) 需要一个记录对象。"); return; }
					__piAppendUsage(JSON.stringify(record));
				},
				ui: Object.freeze(ui),
			});
		})();
		""";

	private readonly List<ExtensionState> _states = [];
	private readonly Dictionary<string, object?> _flagValues = new(StringComparer.Ordinal);
	private IReadOnlyList<string> _unknownFlags = [];
	private readonly List<string> _flagErrors = [];
	private readonly IUiHost? _ui;
	private bool _disposed;

	public ExtensionHost(IUiHost? ui = null) => _ui = ui;

	private readonly List<ExtensionDiagnostic> _diagnostics = [];

	/// 按发生顺序累积的全部诊断。设置页按扩展显示自己的那份，RPC 与日志读这份。
	public IReadOnlyList<ExtensionDiagnostic> Diagnostics => _diagnostics;

	/// 运行期新诊断。加载期的诊断没有听众，由会话的 <c>TakeUnreportedExtensionDiagnostics</c> 补报。
	public event Action<ExtensionDiagnostic>? Reported;

	/// <c>pi.appendUsage()</c> 记录的用量：会话把它写成 usage 条目，计入成本统计，不进模型上下文。
	public event Action<ExtensionUsageRecord>? UsageAppended;

	// 扩展在 Load 期间（顶层代码）就可能调用 appendUsage，而会话订阅发生在 Load 之后。
	// 没订阅就先存着，Attach 时由 TakePendingUsage 取走。
	private readonly List<ExtensionUsageRecord> _pendingUsage = [];

	/// 取走订阅前记录的用量。
	public IReadOnlyList<ExtensionUsageRecord> TakePendingUsage()
	{
		if (_pendingUsage.Count == 0)
		{
			return [];
		}

		var pending = _pendingUsage.ToArray();
		_pendingUsage.Clear();
		return pending;
	}

	private void RaiseUsage(ExtensionUsageRecord record)
	{
		if (UsageAppended is { } handler)
		{
			handler(record);
			return;
		}

		_pendingUsage.Add(record);
	}

	private void Report(ExtensionState state, string message, string? @event = null)
	{
		// 同一条消息只记一次（每次 UI 调用都会报「没有宿主界面」），否则设置页会堆满重复行。
		if (state.Diagnostics.Contains(message))
		{
			return;
		}

		state.Diagnostics.Add(message);
		var diagnostic = new ExtensionDiagnostic(state.Descriptor.FilePath, @event, message);
		_diagnostics.Add(diagnostic);
		Reported?.Invoke(diagnostic);
	}

	public IReadOnlyList<ExtensionState> States => _states;

	public IReadOnlyList<AgentTool> Tools =>
		[.. _states.Where(static state => state.Loaded).SelectMany(state => state.Registration.Tools)];

	internal IReadOnlyList<ExtensionToolRegistration> ToolRegistrations =>
		[.. _states.Where(static state => state.Loaded).SelectMany(state => state.Registration.ToolRegistrations)];

	public IReadOnlyList<ExtensionPendingNamespace> PendingNamespaces =>
		[.. _states.Where(static state => state.Loaded).SelectMany(state => state.Registration.PendingNamespaces)];

	public IReadOnlyList<ExtensionCommand> Commands =>
		[.. _states.Where(static state => state.Loaded).SelectMany(state => state.Registration.Commands)];

	public IReadOnlyDictionary<string, ExtensionFlag> Flags => LoadedFlags();

	public IReadOnlyList<string> UnknownFlags => _unknownFlags;

	public IReadOnlyList<string> FlagErrors => _flagErrors;

	/// 把命令行里的未知 flag 分配给已注册的扩展 flag（pi 的 <c>flagValues</c> 同义）：
	/// boolean 一律视为 <c>true</c>，string 需要值；没有值的 string 记一条诊断。
	/// 返回没有对应扩展的 flag 名；拼写错误要报出来。
	public IReadOnlyList<string> ApplyFlagValues(IReadOnlyDictionary<string, string?> values)
	{
		_flagErrors.Clear();
		var flags = LoadedFlags();

		// 先回到各自的默认值：同一个宿主可能被 reload 复用。
		_flagValues.Clear();
		foreach (var (name, flag) in flags)
		{
			if (flag.Default is not null)
			{
				_flagValues[name] = flag.Default;
			}
		}

		var unknown = new List<string>();
		foreach (var (name, value) in values)
		{
			if (!flags.TryGetValue(name, out var flag))
			{
				unknown.Add(name);
				continue;
			}

			if (flag.Type == "string")
			{
				if (value is null)
				{
					_flagErrors.Add($"Extension flag \"--{name}\" requires a value");
				}
				else
				{
					_flagValues[name] = value;
				}

				continue;
			}

			_flagValues[name] = true;
		}

		_unknownFlags = unknown;
		return unknown;
	}

	private static string? ReadString(System.Text.Json.Nodes.JsonObject record, string name) =>
		record[name] is System.Text.Json.Nodes.JsonValue value &&
		value.TryGetValue<string>(out var text) && text.Length > 0
			? text
			: null;

	private Dictionary<string, ExtensionFlag> LoadedFlags()
	{
		var flags = new Dictionary<string, ExtensionFlag>(StringComparer.Ordinal);
		foreach (var state in _states)
		{
			if (!state.Loaded)
			{
				continue;
			}

			foreach (var flag in state.Registration.Flags)
			{
				flags[flag.Name] = flag;
			}
		}

		return flags;
	}

	public IReadOnlyList<string> UnsupportedEvents =>
		[.. _states.SelectMany(state => state.Registration.UnsupportedEvents)];

	public bool ListensTo(string @event)
	{
		if (_disposed)
		{
			return false;
		}

		foreach (var state in _states)
		{
			if (state.Loaded && state.Registration.HasHandlers(@event))
			{
				return true;
			}
		}

		return false;
	}

	public void Load(
		string cwd,
		bool trusted = true,
		string? agentDir = null,
		IReadOnlyList<string>? explicitPaths = null,
		bool includeDiscovered = true,
		ExtensionRules? rules = null)
	{
		if (_disposed)
		{
			return;
		}

		foreach (var descriptor in ExtensionDescriptor.Discover(cwd, trusted, agentDir, explicitPaths, includeDiscovered, rules))
		{
			// 停用的扩展不执行；发现结果仍保留给设置页画开关。
			if (!descriptor.Enabled)
			{
				continue;
			}

			Load(descriptor);
		}
	}

	public ExtensionState Load(ExtensionDescriptor descriptor)
	{
		var state = new ExtensionState { Descriptor = descriptor };
		_states.Add(state);

		if (!descriptor.Enabled)
		{
			Report(state, "扩展已在 settings.extensions 中停用。");
			return state;
		}

		if (descriptor.Builtin)
		{
			// pi 的 builtin:<name>（codemode / tool-search / mcp / llama）在本端口是原生实现，
			// 没有可执行的脚本。接受这个参数，但如实说明它不会注册第二份。
			state.Loaded = true;
			return state;
		}

		if (!descriptor.Supported)
		{
			Report(state, descriptor.UnsupportedReason ?? "不支持的扩展文件");
			return state;
		}

		string source;
		try
		{
			source = File.ReadAllText(descriptor.FilePath);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			Report(state, $"读取扩展失败：{exception.Message}");
			return state;
		}

		// ESM 走 Jint 的模块加载器，加载根就是发现目录：相对 import 与 node_modules 都不能逃出去。
		var esm = IsEsm(descriptor, source);

		var worker = new ExtensionWorker(Path.GetFileNameWithoutExtension(descriptor.FilePath));
		state.Worker = worker;

		try
		{
			// 注册期在扩展线程上跑完：引擎此后只被这个线程碰（事件与工具调用由宿主投递进来）。
			worker.RunAsync(() =>
			{
				Register(state, source, descriptor, esm);
				return true;
			}, InvokeTimeout).GetAwaiter().GetResult();
			state.Loaded = true;
		}
		catch (Exception exception) when (exception is TimeoutException or ObjectDisposedException
			or InvalidOperationException or NotSupportedException or Jint.Runtime.JavaScriptException)
		{
			Report(state, Describe(exception));
		}

		if (!state.Loaded)
		{
			DisposeState(state);
		}

		return state;
	}

	/// 把事件派发给所有监听它的扩展，返回合并后的 payload（扩展可就地改写字段）。
	/// 单个扩展抛错只记在它自己的诊断里，不影响其它扩展与本次工具调用。
	public JsonObject Dispatch(string @event, JsonObject payload)
	{
		if (_disposed)
		{
			return payload;
		}

		// 同一个 payload 只序列化一次：每个扩展各转一遍，长请求体就按扩展数翻倍。
		string? json = null;
		JsonObject? jsonSource = null;
		foreach (var state in _states)
		{
			if (!state.Loaded || !state.Registration.HasHandlers(@event))
			{
				continue;
			}

			var worker = state.Worker!;
			if (!ReferenceEquals(jsonSource, payload))
			{
				jsonSource = payload;
				json = payload.ToJsonString();
			}

			var jsonForEvent = json!;
			try
			{
				if (worker.OnWorkerThread)
				{
					InvokeEvent(state, @event, jsonForEvent);
				}
				else
				{
					worker.RunAsync<bool>(() => { InvokeEvent(state, @event, jsonForEvent); return true; }, InvokeTimeout).GetAwaiter().GetResult();
				}

				// 处理器可能就地改写了 payload；JS 侧留了一份，按同样事件名取回来。
				var updated = state.Worker!.OnWorkerThread
					? LatestPayload(state, @event)
					: state.Worker.RunAsync(() => LatestPayload(state, @event), InvokeTimeout).GetAwaiter().GetResult();
				// 处理器没改 payload 时最新 JSON 与发出的完全一致，跳过整包解析；
				// 请求体可能几十 MB，每个监听扩展都会走一次这里。
				if (updated.Length > 0 && !string.Equals(updated, jsonForEvent, StringComparison.Ordinal) &&
					JsonNode.Parse(updated) is JsonObject parsed)
				{
					payload = parsed;
				}
			}
			catch (Exception exception) when (exception is TimeoutException or ObjectDisposedException
				or InvalidOperationException or NotSupportedException or Jint.Runtime.JavaScriptException or AggregateException)
			{
				Report(state, $"{@event} 处理器失败：{Describe(exception)}", @event);
			}
		}

		return payload;
	}

	private static string LatestPayload(ExtensionState state, string @event) =>
		state.Engine!.Invoke("piweftLatest", @event).AsString();

	private void InvokeEvent(ExtensionState state, string @event, string json)
	{
		// 用 Invoke(全局函数名, object[])：这个版本的 Jint 没有 JsValue.From/Create，
		// 字符串参数由 Invoke 自己转换。
		var result = state.Engine!.Invoke("piweftCallHandler", @event, json);
		AwaitScriptResult(result, $"{@event} 处理器", state);
	}

	internal Task<string> InvokeToolByNameAsync(ExtensionState state, string toolName, string argumentsJson)
	{
		var worker = state.Worker ?? throw new ObjectDisposedException(nameof(ExtensionHost));
		if (worker.OnWorkerThread)
		{
			return Task.FromResult(InvokeToolOnWorker(state, toolName, argumentsJson));
		}

		return worker.RunAsync(() => InvokeToolOnWorker(state, toolName, argumentsJson), InvokeTimeout);
	}

	private string InvokeToolOnWorker(ExtensionState state, string toolName, string argumentsJson)
	{
		var engine = state.Engine!;
		var result = engine.Invoke("piweftTool", toolName, argumentsJson);
		AwaitScriptResult(result, $"工具 {toolName}", state);
		return engine.Invoke("piweftToolResult").AsString();
	}

	/// 执行已注册的扩展命令；名字不存在返回 <see langword="false" />。
	/// prompt 路径要与 pi 一样把扩展命令当「已处理」，不能当普通消息发给模型。
	public bool TryRunCommand(string name, string argument)
	{
		if (_disposed)
		{
			return false;
		}

		foreach (var state in _states)
		{
			var command = state.Registration.Commands.FirstOrDefault(candidate =>
				string.Equals(candidate.Name, name, StringComparison.Ordinal));
			if (command is null || state.Worker is not { } worker)
			{
				continue;
			}

			try
			{
				if (worker.OnWorkerThread)
				{
					command.Invoke(argument);
				}
				else
				{
					worker.RunAsync<bool>(() => { command.Invoke(argument); return true; }, InvokeTimeout).GetAwaiter().GetResult();
				}
			}
			catch (Exception exception) when (exception is TimeoutException or ObjectDisposedException
				or InvalidOperationException or Jint.Runtime.JavaScriptException or AggregateException)
			{
				Report(state, $"命令 {name} 失败：{Describe(exception)}", "command");
			}

			return true;
		}

		return false;
	}

	/// 异步版命令入口：桌面发送路径用，避免扩展卡死时在 UI 线程同步等满 InvokeTimeout。
	public async Task<bool> TryRunCommandAsync(string name, string argument)
	{
		if (_disposed)
		{
			return false;
		}

		foreach (var state in _states)
		{
			var command = state.Registration.Commands.FirstOrDefault(candidate =>
				string.Equals(candidate.Name, name, StringComparison.Ordinal));
			if (command is null || state.Worker is not { } worker)
			{
				continue;
			}

			try
			{
				if (worker.OnWorkerThread)
				{
					command.Invoke(argument);
				}
				else
				{
					await worker.RunAsync<bool>(() => { command.Invoke(argument); return true; }, InvokeTimeout)
						.ConfigureAwait(false);
				}
			}
			catch (Exception exception) when (exception is TimeoutException or ObjectDisposedException
				or InvalidOperationException or Jint.Runtime.JavaScriptException or AggregateException)
			{
				Report(state, $"命令 {name} 失败：{Describe(exception)}", "command");
			}

			return true;
		}

		return false;
	}

	public void RunCommand(string name, string argument) => TryRunCommand(name, argument);

	private void Register(ExtensionState state, string source, ExtensionDescriptor descriptor, bool esm)
	{
		var options = new Options();
		if (esm)
		{
			var basePath = descriptor.BasePath
				?? Path.GetDirectoryName(descriptor.FilePath)
				?? Directory.GetCurrentDirectory();
			options.UseModules(new NodeStyleModuleLoader(basePath, new NodeModuleLoaderOptions
			{
				ExtensionProbing = true,
			}));
		}

		var engine = new Engine(options);
		state.Engine = engine;
		var registration = state.Registration;

		engine.SetValue("__piHasUI", _ui is { HasUi: true });
		engine.SetValue("__piDiagnose", new ClrFunction(engine, "__piDiagnose", (thisObject, args) =>
		{
			Report(state, args.At(0).AsString());
			return JsValue.Undefined;
		}));

		engine.SetValue("__piOn", new ClrFunction(engine, "__piOn", (thisObject, args) =>
		{
			var @event = args.At(0).AsString();
			// 处理器函数留在 JS 侧（C# 无法跨线程持有可调用的 JS 函数），
			// C# 这边只记「谁监听什么事件」，用来决定要不要构造 payload。
			registration.NoteListener(@event);
			if (!registration.Supported(@event))
			{
				Report(state, 
					$"pi.on(\"{@event}\")：当前宿主不派发这个事件，处理器不会被调用。可派发：{string.Join(", ", ExtensionRegistration.SupportedEvents)}。");
				return JsValue.Undefined;
			}

			engine.Invoke("piweftOn", @event);
			engine.Invoke("piweftStoreHandler", @event, args.At(1));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piRegisterTool", new ClrFunction(engine, "__piRegisterTool", (thisObject, args) =>
		{
			var name = args.At(0).AsString();
			if (name.Length == 0)
			{
				Report(state, "pi.registerTool：缺少 name。");
				return JsValue.Undefined;
			}

			var label = args.At(1).AsString();
			var description = args.At(2).AsString();
			var parameters = ParseObject(args.At(3).AsString());
			// 扩展也能像内置工具一样声明受约束采样；解析失败按「没声明」处理，不阻断注册。
			var constrained = ParseConstrainedSampling(args.At(5).AsString());
			var promptSnippet = args.At(6).AsString();
			var promptGuidelines = ParseStringArray(args.At(7).AsString());
			var outputSchema = ParseNullableObject(args.At(8).AsString());
			var exposure = NormalizeExposure(args.At(9).AsString());
			var namespaceObject = ParseNullableObject(args.At(10).AsString());
			var executionMode = ParseExecutionMode(args.At(11).AsString());

			// execute 函数留在 JS 侧按名字取（C# 不跨线程持有 JS 函数）。
			engine.Invoke("piweftStoreTool", name, args.At(4));
			var tool = new AgentTool
			{
				Name = name,
				Label = label.Length > 0 ? label : name,
				Description = description,
				Parameters = parameters,
				ConstrainedSampling = constrained,
				OutputSchema = outputSchema,
				Exposure = exposure,
				Namespace = namespaceObject?["name"]?.GetValue<string>() is { Length: > 0 } namespaceName ? namespaceName : null,
				NamespaceAliases = ParseStringArrayNode(namespaceObject?["aliases"]),
				NamespaceDescription = namespaceObject?["description"]?.GetValue<string>(),
				NamespaceInstructions = namespaceObject?["instructions"]?.GetValue<string>(),
				ExecutionMode = executionMode,
				Execute = invocation =>
				{
					// 代理线程把调用投到扩展线程上执行：Jint 引擎不是线程安全的。
					var json = InvokeToolByNameAsync(state, name, invocation.Arguments.ToJsonString())
						.WaitAsync(InvokeTimeout)
						.GetAwaiter()
						.GetResult();
					return Task.FromResult(ToToolResult(json));
				},
			};
			registration.AddTool(new ExtensionToolRegistration(
				tool,
				promptSnippet.Length > 0 ? promptSnippet : null,
				promptGuidelines));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piRegisterPendingNamespace", new ClrFunction(engine, "__piRegisterPendingNamespace", (thisObject, args) =>
		{
			var name = args.At(0).AsString().Trim();
			if (name.Length == 0)
			{
				Report(state, "pi.registerPendingNamespace：缺少 name。");
				return JsValue.Undefined;
			}

			registration.AddPendingNamespace(new ExtensionPendingNamespace(
				name,
				ParseStringArray(args.At(1).AsString()),
				OptionalString(args.At(2)),
				OptionalString(args.At(3))));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piGetPendingNamespaces", new ClrFunction(engine, "__piGetPendingNamespaces", (thisObject, args) =>
		{
			var array = new JsonArray();
			foreach (var pending in _states.Where(static state => state.Loaded).SelectMany(static state => state.Registration.PendingNamespaces))
			{
				var entry = new JsonObject { ["name"] = pending.Name };
				if (pending.Aliases is { Count: > 0 } aliases)
				{
					entry["aliases"] = new JsonArray([.. aliases.Select(static alias => (JsonNode?)JsonValue.Create(alias))]);
				}

				if (!string.IsNullOrEmpty(pending.Description)) entry["description"] = pending.Description;
				if (!string.IsNullOrEmpty(pending.Instructions)) entry["instructions"] = pending.Instructions;
				array.Add((JsonNode)entry);
			}

			return array.ToJsonString();
		}));

		engine.SetValue("__piRegisterCommand", new ClrFunction(engine, "__piRegisterCommand", (thisObject, args) =>
		{
			var name = args.At(0).AsString();
			var description = args.At(1).AsString();
			// 处理器函数留在 JS 侧：C# 只记名字与描述，执行时按名字回调。
			engine.Invoke("piweftCommand", name, args.At(2));
			registration.AddCommand(new ExtensionCommand(name, description, argument =>
			{
				var result = engine.Invoke("piweftCallCommand", name, argument);
				AwaitScriptResult(result, $"命令 {name}", state);
			}, state.Descriptor.FilePath));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piRegisterFlag", new ClrFunction(engine, "__piRegisterFlag", (thisObject, args) =>
		{
			var name = args.At(0).AsString();
			if (name.Length == 0)
			{
				Report(state, "pi.registerFlag：缺少 name。");
				return JsValue.Undefined;
			}

			var type = args.At(1).AsString();
			if (type is not ("boolean" or "string"))
			{
				Report(state, $"pi.registerFlag(\"{name}\")：type 只能是 boolean 或 string。");
				return JsValue.Undefined;
			}

			object? defaultValue = null;
			if (type == "boolean" && !args.At(3).IsNull() && !args.At(3).IsUndefined())
			{
				defaultValue = args.At(3).AsBoolean();
			}
			else if (type == "string" && !args.At(4).IsNull() && !args.At(4).IsUndefined())
			{
				defaultValue = args.At(4).AsString();
			}

			registration.AddFlag(new ExtensionFlag(name, type, args.At(2).AsString(), defaultValue));
			if (defaultValue is not null)
			{
				_flagValues[name] = defaultValue;
			}

			return JsValue.Undefined;
		}));

		engine.SetValue("__piAppendUsage", new ClrFunction(engine, "__piAppendUsage", (thisObject, args) =>
		{
			var raw = args.At(0).AsString();
			try
			{
				if (System.Text.Json.Nodes.JsonNode.Parse(raw) is not System.Text.Json.Nodes.JsonObject record)
				{
					Report(state, "pi.appendUsage(...) 的记录必须是 JSON 对象。");
					return JsValue.Undefined;
				}

				var usage = PiWeft.Ai.Json.PiJsonValue.ReadUsage(
					record["usage"] as System.Text.Json.Nodes.JsonObject);
				RaiseUsage(new ExtensionUsageRecord(
					Kind: ReadString(record, "kind") ?? string.Empty,
					Provider: ReadString(record, "provider") ?? string.Empty,
					Model: ReadString(record, "model") ?? string.Empty,
					Usage: usage,
					Note: ReadString(record, "note")));
			}
			catch (System.Text.Json.JsonException)
			{
				Report(state, "pi.appendUsage(...) 的记录不是合法 JSON。");
			}

			return JsValue.Undefined;
		}));

		engine.SetValue("__piGetFlag", new ClrFunction(engine, "__piGetFlag", (thisObject, args) =>
		{
			var name = args.At(0).AsString();
			return _flagValues.TryGetValue(name, out var value)
				? value switch
				{
					bool boolean => (JsValue)boolean,
					string text => text,
					_ => JsValue.Undefined,
				}
				: JsValue.Undefined;
		}));

		InstallUi(engine, state);

		// 处理器与命令函数留在 JS 侧的注册表里，宿主只通过下面这几个 JS 函数调它们。
		engine.Evaluate(HandlerRegistry);
		engine.Evaluate(Prelude);

		if (esm)
		{
			ImportEsmExtension(engine, descriptor, state);
			return;
		}

		engine.Evaluate(source);

		// 脚本形态下约定 module.exports；用户代码可能改写 module.exports（整体赋值）或
		// module.exports.default，两种都认。入口自身可以是 async，返回的 Promise 同样驱动到结束。
		var entry = engine.Evaluate("""
			(function () {
				var exported = (typeof module === "object" && module) ? module.exports : undefined;
				if (exported && exported.default) { exported = exported.default; }
				else if (exported === globalThis.exports && typeof globalThis.exports === "object" && Object.keys(globalThis.exports).length) {
					exported = globalThis.exports.default || globalThis.exports;
				}
				if (typeof exported === "function") { return exported(globalThis.pi); }
				if (exported !== undefined && exported !== null && typeof exported === "object") {
					// 也支持 { default: fn } 之外的对象形态：有 handler 字段就用它
					__piDiagnose("扩展导出的不是函数：应为 module.exports = function (pi) { ... }。");
				}
				return undefined;
			})();
			""");
		AwaitScriptResult(entry, "扩展入口", state);
	}

	private const string HandlerRegistry = """
		// 扩展可以写 `module.exports = function (pi) {...}`（CJS）或 `export default function (pi) {...}`（ESM）；
		// CJS 路径要这两个全局名字，否则扩展第一行就 "module is not defined"。
		globalThis.module = { exports: {} };
		globalThis.exports = module.exports;
		globalThis.piweftHandlers = Object.create(null);
		globalThis.piweftCommands = Object.create(null);
		globalThis.piweftPending = { event: "", result: "" };
		globalThis.piweftOn = function (name) {
			if (!piweftHandlers[name]) { piweftHandlers[name] = []; }
		};
		globalThis.piweftStoreHandler = function (name, handler) { piweftOn(name); piweftHandlers[name].push(handler); };
		// 返回值可能是 Promise：返回给宿主，由 C# 侧 UnwrapIfPromise 驱动到结束。
		globalThis.piweftCallHandler = function (name, payloadJson) {
			var list = piweftHandlers[name] || [];
			var payload = JSON.parse(payloadJson);
			var index = 0;

			// before_provider_request 的返回值按 pi 的语义替换整份请求体；其余事件合并进 payload。
			var replacesPayload = name === "before_provider_request";
			function merge(outcome) {
				if (outcome && typeof outcome === "object" && !Array.isArray(outcome)) {
					if (replacesPayload) { payload.payload = outcome; return; }
					// pi 的处理器以返回对象表达结果；宿主读不回 JS 引用，合并到 payload 再回传。
					for (var key in outcome) { payload[key] = outcome[key]; }
				}
			}

			function step() {
				while (index < list.length) {
					var outcome = list[index++](payload);
					if (outcome && typeof outcome.then === "function") {
						return outcome.then(
							function (value) { merge(value); return step(); },
							function (error) {
								__piDiagnose(name + " 处理器失败：" + String(error && error.message || error));
								return step();
							});
					}
					merge(outcome);
				}
				// 宿主读不回 JS 对象的引用，改过的字段必须显式回传。
				piweftPending.event = name;
				piweftPending.result = JSON.stringify(payload);
				return undefined;
			}

			return step();
		};
		globalThis.piweftLatest = function (name) {
			return piweftPending.event === name ? piweftPending.result : "";
		};
		globalThis.piweftCommand = function (name, handler) { piweftCommands[name] = handler; };
		globalThis.piweftCallCommand = function (name, argument) {
			var handler = piweftCommands[name];
			if (!handler) {
				__piDiagnose("命令 \"" + name + "\" 没有已注册的处理器。");
				return undefined;
			}
			var outcome = handler(argument);
			if (outcome && typeof outcome.then === "function") {
				return outcome.then(undefined, function (error) {
					__piDiagnose("命令 \"" + name + "\" 失败：" + String(error && error.message || error));
				});
			}
			return undefined;
		};
		globalThis.piweftTools = Object.create(null);
		globalThis.piweftStoreTool = function (name, handler) { piweftTools[name] = handler; };
		globalThis.piweftTool = function (name, argumentsJson) {
			var tool = piweftTools[name];
			if (!tool) { piweftTool.last = { isError: true, error: "未注册的工具 " + name }; return undefined; }
			var outcome = tool(JSON.parse(argumentsJson));
			if (outcome && typeof outcome.then === "function") {
				return outcome.then(
					function (value) { piweftTool.last = value; },
					function (error) { piweftTool.last = { isError: true, error: String(error && error.message || error) }; });
			}
			piweftTool.last = outcome;
			return undefined;
		};
		globalThis.piweftToolResult = function () {
			var value = piweftTool.last;
			piweftTool.last = JSON.stringify({ text: "工具没有返回值" });
			return typeof value === "string" ? JSON.stringify({ text: value }) : JSON.stringify(value === undefined ? {} : value);
		};
		""";

	private void InstallUi(Engine engine, ExtensionState state)
	{
		var host = _ui;

		string? Ask(Func<IUiHost, CancellationToken, Task<string?>> ask)
		{
			if (host is not { HasUi: true })
			{
				Report(state, "当前环境没有宿主界面，交互调用按取消处理。");
				return null;
			}

			using var timeout = new CancellationTokenSource(InvokeTimeout);
			try
			{
				return ask(host, timeout.Token).WaitAsync(InvokeTimeout).GetAwaiter().GetResult();
			}
			catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
			{
				Report(state, "交互调用超时，按取消处理。");
				return null;
			}
		}

		bool? AskBool(Func<IUiHost, CancellationToken, Task<bool?>> ask)
		{
			if (host is not { HasUi: true })
			{
				Report(state, "当前环境没有宿主界面，交互调用按取消处理。");
				return null;
			}

			using var timeout = new CancellationTokenSource(InvokeTimeout);
			try
			{
				return ask(host, timeout.Token).WaitAsync(InvokeTimeout).GetAwaiter().GetResult();
			}
			catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
			{
				Report(state, "交互调用超时，按取消处理。");
				return null;
			}
		}

		// 接收已判过空的 host：调用方因此不必写 host! 去骗过可空分析。
		void Fire(Action<IUiHost> action)
		{
			if (host is not { HasUi: true })
			{
				Report(state, "当前环境没有宿主界面。");
				return;
			}

			action(host);
		}

		engine.SetValue("__piNotify", new ClrFunction(engine, "__piNotify", (thisObject, args) =>
		{
			Fire(ui => ui.Notify(new UiNotifyRequest(args.At(0).AsString(), args.At(1).AsString())));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piSetStatus", new ClrFunction(engine, "__piSetStatus", (thisObject, args) =>
		{
			var key = args.At(0).AsString();
			var text = args.At(1).AsString();
			Fire(ui => ui.SetStatus(new UiStatusRequest(key, text.Length == 0 ? null : text)));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piSetWidget", new ClrFunction(engine, "__piSetWidget", (thisObject, args) =>
		{
			var key = args.At(0).AsString();
			var text = args.At(1).AsString();
			IReadOnlyList<string>? lines = text.Length == 0
				? null
				: [.. text.Split('\n').Select(static line => line.TrimEnd('\r'))];
			Fire(ui => ui.SetWidget(new UiWidgetRequest(key, lines, null)));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piSetTitle", new ClrFunction(engine, "__piSetTitle", (thisObject, args) =>
		{
			Fire(ui => ui.SetTitle(new UiTitleRequest(args.At(0).AsString())));
			return JsValue.Undefined;
		}));

		engine.SetValue("__piConfirm", new ClrFunction(engine, "__piConfirm", (thisObject, args) =>
		{
			var title = args.At(0).AsString();
			var message = args.At(1).AsString();
			// ConfirmAsync 是 bool?；JsValue 有 bool 的隐式转换，null（宿主不支持/取消）单独映射成 JS 的 null。
			bool? answer = AskBool((h, token) => h.ConfirmAsync(new UiConfirmRequest(title, message.Length == 0 ? null : message, null), token));
			return answer is null ? JsValue.Null : (JsValue)answer.Value;
		}));

		engine.SetValue("__piInput", new ClrFunction(engine, "__piInput", (thisObject, args) =>
		{
			var title = args.At(0).AsString();
			var answer = Ask((h, token) => h.InputAsync(new UiInputRequest(title, null), token));
			return answer is null ? JsValue.Null : (JsValue)answer;
		}));

		engine.SetValue("__piSelect", new ClrFunction(engine, "__piSelect", (thisObject, args) =>
		{
			var title = args.At(0).AsString();
			var options = ParseStringArray(args.At(1).AsString());
			var answer = Ask((h, token) => h.SelectAsync(new UiSelectRequest(title, options, null), token));
			return answer is null ? JsValue.Null : (JsValue)answer;
		}));
	}

	/// 把扩展返回的 Promise 驱动到结束。Jint 的 <c>UnwrapIfPromise</c> 会在超时或拒绝时抛异常；
	/// 超时按宿主预算处理，拒绝按扩展自己的诊断处理，两者都不能拖垮宿主。
	private void AwaitScriptResult(JsValue value, string what, ExtensionState state)
	{
		if (!value.IsPromise())
		{
			return;
		}

		try
		{
			value.UnwrapIfPromise(InvokeTimeout);
		}
		catch (Exception exception) when (exception is PromiseRejectedException or JavaScriptException
			or TimeoutException or InvalidOperationException)
		{
			Report(state, $"{what} 失败：{Describe(exception)}");
		}
	}

	private void ImportEsmExtension(Engine engine, ExtensionDescriptor descriptor, ExtensionState state)
	{
		var specifier = "./" + Path.GetFileName(descriptor.FilePath);
		JsValue module;
		try
		{
			ExtensionModules.Register(engine);
			module = engine.Modules.Import(specifier);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException)
		{
			throw new InvalidOperationException($"ESM 扩展加载失败：{exception.Message}", exception);
		}

		var exported = module.AsObject().Get("default");
		if (!exported.IsCallable())
		{
			throw new InvalidOperationException("ESM 扩展没有默认导出函数：应写 export default function (pi) { ... }。");
		}

		AwaitScriptResult(engine.Invoke(exported, engine.GetValue("pi")), "扩展入口", state);
	}

	/// 扩展给的数组可能混着非字符串（`aliases: ["a", 1]`）：只收字符串，不因为一个坏项让整个扩展加载失败。
	private static IReadOnlyList<string> ParseStringArrayNode(JsonNode? node)
	{
		if (node is not JsonArray array)
		{
			return [];
		}

		var values = new List<string>(array.Count);
		foreach (var item in array)
		{
			if (item is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0)
			{
				values.Add(text);
			}
		}

		return values;
	}

	private static string? OptionalString(JsValue value) =>
		value.IsUndefined() || value.IsNull() ? null : value.AsString();

	private static IReadOnlyList<string> ParseStringArray(string json)
	{
		if (json.Length == 0)
		{
			return [];
		}

		try
		{
			if (JsonNode.Parse(json) is not JsonArray array)
			{
				return [];
			}

			var values = new List<string>(array.Count);
			foreach (var node in array)
			{
				values.Add(node is JsonValue value && value.TryGetValue<string>(out var text)
					? text
					: node?.ToJsonString() ?? string.Empty);
			}

			return values;
		}
		catch (JsonException)
		{
			return [];
		}
	}

	private static JsonObject? ParseNullableObject(string json)
	{
		if (json.Length == 0)
		{
			return null;
		}

		try
		{
			return JsonNode.Parse(json) as JsonObject;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static string NormalizeExposure(string value) => value switch
	{
		ToolExposure.Codemode => ToolExposure.Codemode,
		ToolExposure.Deferred => ToolExposure.Deferred,
		ToolExposure.Hidden => ToolExposure.Hidden,
		ToolExposure.ModelOnly => ToolExposure.ModelOnly,
		_ => ToolExposure.Direct,
	};

	private static ToolExecutionMode? ParseExecutionMode(string value) => value switch
	{
		"sequential" => ToolExecutionMode.Sequential,
		"parallel" => ToolExecutionMode.Parallel,
		_ => null,
	};

	private static JsonObject ParseObject(string json)
	{
		try
		{
			return JsonNode.Parse(json) as JsonObject ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
		}
		catch (JsonException)
		{
			return new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
		}
	}

	/// 扩展工具的 <c>constrainedSampling</c>：只接受 pi 认得的两种形状
	/// （<c>json_schema</c> 与 <c>grammar</c>），其余按「没声明」处理。
	private static JsonNode? ParseConstrainedSampling(string json)
	{
		if (json.Length == 0)
		{
			return null;
		}

		try
		{
			if (JsonNode.Parse(json) is not JsonObject config ||
				config["type"] is not JsonValue typeValue ||
				!typeValue.TryGetValue<string>(out var type) ||
				(type != PiWeft.Ai.ConstrainedSampling.JsonSchemaType && type != PiWeft.Ai.ConstrainedSampling.GrammarType))
			{
				return null;
			}

			return config;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static AgentToolResult ToToolResult(string json)
	{
		JsonNode? node;
		try
		{
			node = JsonNode.Parse(json);
		}
		catch (JsonException)
		{
			return AgentToolResult.Error("扩展工具返回了不合法的结果");
		}

		if (node is JsonValue scalar && scalar.TryGetValue<string>(out var plain))
		{
			return AgentToolResult.Text(plain);
		}

		if (node is not JsonObject obj)
		{
			return AgentToolResult.Text(string.Empty);
		}

		if (IsError(obj, out var error))
		{
			return AgentToolResult.Error(error);
		}

		if (obj["text"] is JsonValue text && text.TryGetValue<string>(out var value))
		{
			return AgentToolResult.Text(value);
		}

		if (obj["content"] is JsonArray content)
		{
			var builder = new System.Text.StringBuilder();
			foreach (var block in content)
			{
				if (block is JsonValue item && item.TryGetValue<string>(out var itemText))
				{
					builder.Append(itemText);
				}
				else if (block?["text"] is JsonValue part && part.TryGetValue<string>(out var partText))
				{
					builder.Append(partText);
				}
			}

			return AgentToolResult.Text(builder.ToString());
		}

		return AgentToolResult.Text(obj.ToJsonString());
	}

	private static bool IsError(JsonObject obj, out string message)
	{
		message = "扩展工具返回错误";
		var flagged = obj["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
		if (!flagged && obj["error"] is null)
		{
			return false;
		}

		if (obj["error"] is JsonValue error && error.TryGetValue<string>(out var text))
		{
			message = text;
			return true;
		}

		if (obj["content"] is JsonArray { Count: > 0 } content
			&& content[0] is JsonValue first && first.TryGetValue<string>(out var firstText))
		{
			message = firstText;
		}

		return true;
	}

	private static bool IsEsm(ExtensionDescriptor descriptor, string source)
	{
		var extension = Path.GetExtension(descriptor.FilePath);
		if (string.Equals(extension, ".mjs", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		if (string.Equals(extension, ".cjs", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		return HasModuleSyntax(source);
	}

	private static bool HasModuleSyntax(string source)
	{
		foreach (var raw in source.Split('\n'))
		{
			var line = raw.TrimStart();
			if (line.StartsWith("import ", StringComparison.Ordinal)
				|| line.StartsWith("import{", StringComparison.Ordinal)
				|| line.StartsWith("export ", StringComparison.Ordinal)
				|| line.StartsWith("export{", StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	private static string Describe(Exception exception) =>
		exception switch
		{
			TimeoutException => "超时：扩展在一次调用里没有返回（已跳过，会话继续）。",
			Jint.Runtime.JavaScriptException script => script.Message,
			ObjectDisposedException => "扩展已释放。",
			AggregateException aggregate when aggregate.InnerException is not null => Describe(aggregate.InnerException),
			_ => exception.Message,
		};

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		foreach (var state in _states)
		{
			DisposeState(state);
		}
	}

	private static void DisposeState(ExtensionState state)
	{
		state.Worker?.Dispose();
		state.Worker = null;
		state.Engine?.Dispose();
		state.Engine = null;
	}
}
