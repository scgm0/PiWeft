using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Constraints;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace PiWeft.JavaScript;

/// 在受限的 Jint 解释器里运行模型写的 JavaScript。每次 <see cref="ExecuteAsync"/> 新建并丢弃引擎；
/// 脚本只能经 <see cref="CodeModeTool"/> 暴露的函数碰到宿主。工具结果不进 LLM 上下文，
/// 进上下文的只有脚本的输出与返回值。
public sealed class CodeModeSandbox
{
	private static readonly TimeSpan MaxEffectiveTimeout = TimeSpan.FromDays(1);

	private static readonly string PreludeSource = CodeModePrelude.Source
		.Replace("__MAX_STORE_VALUE_CHARS__", CodeModePrelude.MaxStoreValueChars.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
		.Replace("__MAX_STORE_TOTAL_CHARS__", CodeModePrelude.MaxStoreTotalChars.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
		.Replace("__IMAGE_OPTION_KEYS__", ImageOptionKeysJson(), StringComparison.Ordinal);

	private static string ImageOptionKeysJson()
	{
		// 键名都是简单标识符，手拼 JSON 数组即可：走 JsonSerializer 会触发 trim/AOT 警告。
		var builder = new System.Text.StringBuilder("[");
		for (var index = 0; index < CodeModePrelude.ImageOptionKeys.Length; index++)
		{
			if (index > 0) builder.Append(',');
			builder.Append('"').Append(CodeModePrelude.ImageOptionKeys[index]).Append('"');
		}

		return builder.Append(']').ToString();
	}

	private static readonly ResultLimits ConvertLimits = new()
	{
		MaxDepth = 256,
		MaxPropertyCount = 1_000_000,
		MaxStringLength = 64 * 1024 * 1024,
		MaxOutputCharacters = 128L * 1024 * 1024,
		MaxOutputBytes = 256L * 1024 * 1024,
	};

	private readonly CodeModeSandboxOptions _options;

	public CodeModeSandbox(CodeModeSandboxOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);
		_options = options;
	}

	public IReadOnlyList<CodeModeTool> Tools => _options.Tools;

	/// 运行一段脚本。脚本失败不会抛异常，而是通过 <see cref="CodeModeResult.Error"/> 报告。
	/// 解释器跑在独立的后台线程上（不占用调用线程与线程池），工具落定后脚本的续体也回到该线程。
	public async Task<CodeModeResult> ExecuteAsync(string code, CodeModeExecuteOptions? options = null)
	{
		ArgumentNullException.ThrowIfNull(code);
		options ??= new CodeModeExecuteOptions();

		var deadline = options.Timeout ?? _options.Timeout;
		if (deadline < TimeSpan.Zero && deadline != Timeout.InfiniteTimeSpan)
		{
			deadline = TimeSpan.Zero;
		}

		var wait = deadline == Timeout.InfiniteTimeSpan || deadline > WorkerWaitLimit
			? WorkerWaitLimit
			: deadline;
		var startedWaiting = Stopwatch.GetTimestamp();
		var maxWorkers = MaxWorkers();
		var admission = await ReserveWorkerAsync(wait, maxWorkers, options.CancellationToken).ConfigureAwait(false);
		var waited = Stopwatch.GetElapsedTime(startedWaiting);
		if (admission != WorkerAdmission.Admitted)
		{
			if (admission == WorkerAdmission.Aborted)
			{
				return NotStarted(new CodeModeError
				{
					Kind = CodeModeErrorKind.Aborted,
					Message = "Execution aborted while waiting for a codemode worker",
				});
			}

			return NotStarted(new CodeModeError
			{
				Kind = CodeModeErrorKind.Timeout,
				Message = deadline <= WorkerWaitLimit
					? $"Execution timed out after {(int)deadline.TotalMilliseconds} ms while waiting for a free codemode worker"
					: $"No codemode worker became free within {WorkerWaitLimit.TotalSeconds:0} seconds. All {maxWorkers} workers, shared by every session in this process, are held by other scripts. Retry after they finish.",
			});
		}

		if (deadline != Timeout.InfiniteTimeSpan)
		{
			var remaining = deadline - waited;
			if (remaining <= TimeSpan.Zero)
			{
				ReleaseWorker();
				return NotStarted(new CodeModeError
				{
					Kind = CodeModeErrorKind.Timeout,
					Message = $"Execution timed out after {(int)deadline.TotalMilliseconds} ms while waiting for a free codemode worker",
				});
			}

			options = options with { Timeout = remaining };
		}

		var worker = new CodeModeWorker();
		try
		{
			worker.Start(() =>
			{
				try
				{
					return ExecuteCore(worker, code, options);
				}
				finally
				{
					ReleaseWorker();
				}
			});
		}
		catch
		{
			ReleaseWorker();
			throw;
		}

		return await worker.Completion.ConfigureAwait(false);
	}

	private static CodeModeResult NotStarted(CodeModeError error) => new() { Ok = false, Error = error };

	private const int DefaultMaxWorkers = 2;

	/// pi 的 CODEMODE_WORKER_WAIT_MS：脚本排队等 worker 的上限，避免互相等待的脚本永久挂住。
	private static readonly TimeSpan WorkerWaitLimit = TimeSpan.FromSeconds(60);

	private static readonly Lock WorkerGate = new();

	/// 等待中的脚本，先到先得（pi 也按到达顺序分配）。
	private static readonly Queue<TaskCompletionSource<bool>> WorkerWaiters = new();

	private static int _activeWorkers;

	private enum WorkerAdmission
	{
		Admitted,
		Aborted,
		TimedOut,
	}

	private static int MaxWorkers()
	{
		var value = Environment.GetEnvironmentVariable("PI_CODEMODE_MAX_WORKERS");
		return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
			? parsed
			: DefaultMaxWorkers;
	}

	/// 排队等一个 worker 名额：取消/超时会把它标成已完成，Release 跳过这种过期条目。
	private static async Task<WorkerAdmission> ReserveWorkerAsync(
		TimeSpan wait,
		int maxWorkers,
		CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return WorkerAdmission.Aborted;
		}

		TaskCompletionSource<bool> waiter;
		lock (WorkerGate)
		{
			if (_activeWorkers < maxWorkers && WorkerWaiters.Count == 0)
			{
				_activeWorkers++;
				return WorkerAdmission.Admitted;
			}

			waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			WorkerWaiters.Enqueue(waiter);
		}

		using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var delay = Task.Delay(wait, timer.Token);
		var completed = await Task.WhenAny(waiter.Task, delay).ConfigureAwait(false);
		if (completed == waiter.Task && waiter.Task.Result)
		{
			timer.Cancel();
			return WorkerAdmission.Admitted;
		}

		timer.Cancel();

		// 与 Release 竞争：TrySetResult(false) 成功说明还在队列里；失败说明名额已经转交过来了。
		if (!waiter.TrySetResult(false))
		{
			return WorkerAdmission.Admitted;
		}

		return cancellationToken.IsCancellationRequested ? WorkerAdmission.Aborted : WorkerAdmission.TimedOut;
	}

	/// 交出名额：优先转交给队首 waiter；没有 waiter 才真正减计数。
	private static void ReleaseWorker()
	{
		lock (WorkerGate)
		{
			while (WorkerWaiters.Count > 0)
			{
				var next = WorkerWaiters.Dequeue();
				if (next.TrySetResult(true))
				{
					// 名额直接转交，_activeWorkers 保持不变。
					return;
				}
			}

			_activeWorkers--;
			if (_activeWorkers < 0)
			{
				_activeWorkers = 0;
			}
		}
	}

	private CodeModeResult ExecuteCore(CodeModeWorker worker, string code, CodeModeExecuteOptions options)
	{
		var output = new OutputCollector(_options.MaxOutputChars, _options.MaxOutputItems);
		var calls = new List<CallRecord>();
		var toolsByName = new Dictionary<string, CodeModeTool>(StringComparer.Ordinal);
		var toolsByIdentifier = new Dictionary<string, CodeModeTool>(StringComparer.Ordinal);
		foreach (var tool in _options.Tools)
		{
			toolsByName.TryAdd(tool.Name, tool);
			toolsByIdentifier.TryAdd(CodeModeIdentifier.ToIdentifier(tool.Name), tool);
		}

		// 工具集与 pending 命名空间在执行期间可能变化（MCP 后台连接）：每次按需取快照。
		IReadOnlyList<CodeModeTool> CurrentTools() => _options.ToolsProvider?.Invoke() ?? _options.Tools;

		IReadOnlyList<CodeModeNamespace> CurrentPending() =>
			_options.PendingNamespacesProvider?.Invoke() ?? _options.PendingNamespaces;

		CodeModeTool? ResolveTool(string name)
		{
			if (toolsByName.TryGetValue(name, out var snapshot)) return snapshot;
			if (toolsByIdentifier.TryGetValue(CodeModeIdentifier.ToIdentifier(name), out snapshot)) return snapshot;
			return CodeModeDiscovery.FindToolNamed(CurrentTools(), name);
		}

		static string? RestOf(string name, string alias)
		{
			if (name.StartsWith($"{alias}__", StringComparison.Ordinal)) return name[(alias.Length + 2)..];
			var identifier = CodeModeIdentifier.ToIdentifier(alias);
			return name.StartsWith($"{identifier}__", StringComparison.Ordinal) ? name[(identifier.Length + 2)..] : null;
		}

		// pending 命名空间里的工具：脚本写 `tools.mcp__docs.search` 或 `tools.docs.search`，
		// 命名空间之后的部分按名字（大小写/标点不敏感）匹配已到的工具。
		CodeModeTool? ResolvePendingTool(string name, CodeModeNamespace pending)
		{
			foreach (var alias in new[] { pending.Name }.Concat(pending.Aliases ?? []))
			{
				if (RestOf(name, alias) is not { } rest) continue;
				var candidates = CurrentTools()
					.Where(tool => string.Equals(tool.Namespace, pending.Name, StringComparison.Ordinal))
					.ToList();
				var exact = candidates.FirstOrDefault(tool =>
					string.Equals(tool.Name, rest, StringComparison.Ordinal) ||
					string.Equals(RestOf(tool.Name, pending.Name), rest, StringComparison.Ordinal));
				if (exact is not null) return exact;
				// 比较命名空间之后的那一段，不含 <c>mcp__docs__</c> 前缀：成员写错大小写/标点时也要解析到。
				var wanted = CodeModeDiscovery.ComparableName(rest);
				var close = candidates
					.Where(tool => CodeModeDiscovery.ComparableName(RestOf(tool.Name, pending.Name) ?? tool.Name) == wanted)
					.Take(2)
					.ToList();
				if (close.Count == 1) return close[0];
			}

			return null;
		}



		var timeout = options.Timeout ?? _options.Timeout;
		// Jint 只接受 (0, TimeSpan.MaxValue) 内的时限：无限的与过小的值都夹到可用区间。
		var effectiveTimeout = timeout == Timeout.InfiniteTimeSpan || timeout > MaxEffectiveTimeout
			? MaxEffectiveTimeout
			: timeout < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : timeout;

		using var deadline = new CancellationTokenSource();
		if (timeout != Timeout.InfiniteTimeSpan)
		{
			deadline.CancelAfter(effectiveTimeout);
		}

		using var linked = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken, deadline.Token);
		var token = linked.Token;
		string? outputLimitError = null;

		var engineOptions = CreateEngineOptions(effectiveTimeout);
		// 时限与外部取消通过 OperationDeadlineConstraint 在脚本检查点直接生效；
		// 之前 C# 侧只在每轮泵之间 ThrowIfCancellationRequested，同步 while(true) 要等 5 分钟。
		var operationDeadline = new OperationDeadlineConstraint();
		engineOptions.AddConstraint(operationDeadline);
		using var engine = new Engine(engineOptions);
		operationDeadline.Begin(effectiveTimeout, token);
		string? finishedJson = null;
		var pendingCalls = 0;
		// 工具落定会先 Post 续体再走 finally 减计数：worker 可能恰好在 finally 之前
		// 看到计数仍大于 0 并睡下，信号已被 Drain 消费。减计数后主动唤醒，避免漏掉下一轮 ProcessTasks。
		void SettlePendingCall()
		{
			Interlocked.Decrement(ref pendingCalls);
			worker.Wake();
		}
		// 宿主桥一律用 ClrFunction 注册：回调存成 JsCallDelegate 字段，调用时直接执行，
		// 不经 DelegateWrapper 的反射包装（Delegate.CreateDelegate / DynamicInvoke），
		// NativeAOT 与裁剪分析不会报 IL2026/IL2111。参数在回调里显式转换；
		// prelude 已校验类型，非字符串参数会以异常暴露。
		engine.SetValue("__cmFinish", new ClrFunction(engine, "__cmFinish", (thisArg, args) =>
		{
			finishedJson = args.At(0).AsString();
			return JsValue.Undefined;
		}));

		engine.SetValue("__cmOutput", new ClrFunction(engine, "__cmOutput", (thisArg, args) =>
		{
			var mime = args.At(2);
			var mimeType = mime.IsUndefined() || mime.IsNull() ? null : mime.AsString();
			if (output.TryAdd(args.At(0).AsString(), args.At(1).AsString(), mimeType)) return JsValue.Undefined;

			// 超出输出预算后脚本整体失败：即使它 catch 了这里抛出的错误，结果也会被覆盖。
			outputLimitError = output.LimitMessage;
			throw new InvalidOperationException(output.LimitMessage!);
		}));

		engine.SetValue("__cmCall", new ClrFunction(engine, "__cmCall", (thisArg, args) =>
		{
			var manual = engine.Tasks.RegisterPromise();
			var name = args.At(0).AsString();
			var argumentsJson = args.At(1).AsString();
			if (ResolveTool(name) is { } tool)
			{
				var call = new CallRecord(tool.Name);
				calls.Add(call);
				Interlocked.Increment(ref pendingCalls);
				_ = InvokeToolAsync(tool, argumentsJson, call, manual, token, worker, SettlePendingCall);
				return manual.Promise;
			}

			var pending = CodeModeDiscovery.PendingNamespaceOf(name, CurrentPending());
			if (pending is null)
			{
				manual.Reject($"Tool \"{name}\" is not available in this script");
				return manual.Promise;
			}

			// 命名空间里的工具还没到：等它连上再调用，脚本的其余部分照常推进。
			var pendingCall = new CallRecord(name);
			calls.Add(pendingCall);
			Interlocked.Increment(ref pendingCalls);
			_ = CallPendingToolAsync(name, argumentsJson, pending, pendingCall, manual);
			return manual.Promise;
		}));

		async Task CallPendingToolAsync(
			string name,
			string argumentsJson,
			CodeModeNamespace pending,
			CallRecord call,
			Jint.Native.Promise.ManualPromise manual)
		{
			var startedAt = Stopwatch.GetTimestamp();
			var handedOff = false;
			using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
			wait.CancelAfter(CodeModeDiscovery.PendingWait);
			try
			{
				while (!wait.IsCancellationRequested)
				{
					if (ResolvePendingTool(name, pending) is { } tool)
					{
						handedOff = true;
						await InvokeToolAsync(
							tool,
							argumentsJson,
							call,
							manual,
							token,
							worker,
							SettlePendingCall).ConfigureAwait(false);
						return;
					}

					await Task.Delay(100, wait.Token).ConfigureAwait(false);
				}

				call.Status = CodeModeCallStatus.Error;
				worker.Post(() => TrySettle(() => manual.Reject(
					$"Namespace \"{pending.Name}\" did not connect in {CodeModeDiscovery.PendingWait.TotalSeconds:0} seconds")));
			}
			catch (OperationCanceledException)
			{
				call.Status = CodeModeCallStatus.Cancelled;
				if (!token.IsCancellationRequested)
				{
					worker.Post(() => TrySettle(() => manual.Reject(
						$"Namespace \"{pending.Name}\" did not connect in {CodeModeDiscovery.PendingWait.TotalSeconds:0} seconds")));
				}
			}
			catch (Exception ex)
			{
				call.Status = CodeModeCallStatus.Error;
				var message = ex.Message;
				worker.Post(() => TrySettle(() => manual.Reject(message)));
			}
			finally
			{
				call.DurationMs += Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
				if (!handedOff)
				{
					SettlePendingCall();
				}
			}
		}

		async Task WaitForNamespacesAsync(IReadOnlyList<CodeModeNamespace> named)
		{
			foreach (var pending in named)
			{
				if (!pending.Pending) continue;
				using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
				wait.CancelAfter(CodeModeDiscovery.PendingWait);
				try
				{
					while (CurrentTools().All(tool => !string.Equals(tool.Namespace, pending.Name, StringComparison.Ordinal)))
					{
						await Task.Delay(100, wait.Token).ConfigureAwait(false);
					}
				}
				catch (OperationCanceledException)
				{
					// 脚本整体被取消时由外层结束；只是等不到就按现有工具回答。
				}
			}
		}

		// 发现类宿主调用是异步的：等 pending 命名空间时脚本其余 Promise 仍能推进。
		// 返回值全是字符串或 null；ManualPromise 在引擎线程上转换 CLR 值，不必先包 JsValue。
		void RunDiscoveryAsync(Func<Task<string?>> work, Jint.Native.Promise.ManualPromise manual)
		{
			Interlocked.Increment(ref pendingCalls);
			_ = Task.Run(async () =>
			{
				try
				{
					var value = await work().ConfigureAwait(false);
					worker.Post(() => TrySettle(() =>
					{
						if (value is null) manual.Resolve(JsValue.Undefined);
						else manual.Resolve(value);
					}));
				}
				catch (OperationCanceledException)
				{
					if (!token.IsCancellationRequested)
					{
						worker.Post(() => TrySettle(() => manual.Reject("The discovery call was cancelled")));
					}
				}
				catch (Exception ex)
				{
					var message = ex.Message;
					worker.Post(() => TrySettle(() => manual.Reject(message)));
				}
				finally
				{
					SettlePendingCall();
				}
			});
		}
		var modelCalls = new List<ModelCallRecord>();
		var modelSlots = new SemaphoreSlim(4);
		var modelUsageGate = new Lock();
		long inputTokens = 0, outputTokens = 0, totalTokens = 0;
		double modelCost = 0;
		var generatedImages = 0;

		engine.SetValue("__cmModelCall", new ClrFunction(engine, "__cmModelCall", (thisArg, args) =>
		{
			var manual = engine.Tasks.RegisterPromise();
			var operation = args.At(0).AsString();
			if (_options.ModelCall is not { } modelCall)
			{
				manual.Reject($"{operation} is not available in this script");
				return manual.Promise;
			}

			var record = new ModelCallRecord
			{
				Name = operation == "classify" ? "models.classify" : "models.generateImages",
				Model = $"{args.At(1).AsString()}/{args.At(2).AsString()}",
			};
			lock (modelCalls) modelCalls.Add(record);
			Interlocked.Increment(ref pendingCalls);
			// 第五个参数是生图的 options（aspectRatio / size）；不是每次都传。
			var optionsJson = args.Length > 4 && args.At(4).IsString() ? args.At(4).AsString() : null;
			_ = InvokeModelAsync(
				modelCall,
				operation,
				args.At(1).AsString(),
				args.At(2).AsString(),
				args.At(3).AsString(),
				optionsJson,
				record,
				manual,
				token);
			return manual.Promise;
		}));

		async Task InvokeModelAsync(
			Func<CodeModeModelCall, CancellationToken, Task<CodeModeModelCallResult>> modelCall,
			string operation,
			string provider,
			string id,
			string contextJson,
			string? optionsJson,
			ModelCallRecord record,
			Jint.Native.Promise.ManualPromise manual,
			CancellationToken cancellationToken)
		{
			var startedAt = Stopwatch.GetTimestamp();
			try
			{
				await modelSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
				try
				{
					var context = ParseContextJson(contextJson);
					var result = await modelCall(new CodeModeModelCall
					{
						Operation = operation,
						Provider = provider,
						Id = id,
						Context = context,
						Options = optionsJson is null ? null : ParseContextJson(optionsJson),
					}, cancellationToken).ConfigureAwait(false);

					record.Status = result.Status;
					record.Cost = result.Cost;
					record.Error = result.Error;
					lock (modelUsageGate)
					{
						inputTokens += result.InputTokens;
						outputTokens += result.OutputTokens;
						totalTokens += result.TotalTokens;
						modelCost += result.Cost;
					}

					if (result.GeneratedImages > 0) Interlocked.Add(ref generatedImages, result.GeneratedImages);

					var json = result.Output?.ToJsonString() ?? "null";
					worker.Post(() => TrySettle(() => manual.Resolve(json)));
				}
				finally
				{
					modelSlots.Release();
				}
			}
			catch (OperationCanceledException)
			{
				record.Status = "cancelled";
				if (!cancellationToken.IsCancellationRequested)
				{
					worker.Post(() => TrySettle(() => manual.Reject("The model call was cancelled")));
				}
			}
			catch (Exception ex)
			{
				record.Status = "error";
				record.Error = ex.Message;
				var message = ex.Message;
				worker.Post(() => TrySettle(() => manual.Reject(message)));
			}
			finally
			{
				record.DurationMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
				SettlePendingCall();
			}
		}

		(List<CodeModeModelCallRecord> Calls, long Input, long Output, long Total, double Cost, int Images) SnapshotModels()
		{
			List<CodeModeModelCallRecord> snapshot;
			lock (modelCalls)
			{
				foreach (var call in modelCalls)
				{
					if (call.Status == "running") call.Status = "cancelled";
				}

				snapshot = [.. modelCalls.Select(static call => call.ToRecord())];
			}

			lock (modelUsageGate)
			{
				return (snapshot, inputTokens, outputTokens, totalTokens, modelCost, Volatile.Read(ref generatedImages));
			}
		}

		engine.SetValue("__cmApi", new ClrFunction(engine, "__cmApi", (thisArg, args) =>
		{
			var manual = engine.Tasks.RegisterPromise();
			var argumentsJson = args.At(0).AsString();
			RunDiscoveryAsync(async () =>
			{
				var arguments = JsonNode.Parse(argumentsJson) as JsonArray ?? [];
				var namespaces = CodeModeDiscovery.Namespaces(CurrentTools(), CurrentPending());
				await WaitForNamespacesAsync(CodeModeDiscovery.NamedNamespaces(namespaces, "api", arguments)).ConfigureAwait(false);
				return CodeModeDiscovery.Answer(CurrentTools(), CurrentPending(), arguments);
			}, manual);
			return manual.Promise;
		}));

		engine.SetValue("__cmSearch", new ClrFunction(engine, "__cmSearch", (thisArg, args) =>
		{
			var manual = engine.Tasks.RegisterPromise();
			var query = args.At(0).AsString();
			var limit = ClampSearchLimit(args.At(1).AsNumber());
			var namespaceName = OptionalString(args.At(2));
			RunDiscoveryAsync(async () =>
			{
				var tools = CurrentTools();
				var namespaces = CodeModeDiscovery.Namespaces(tools, CurrentPending());
				IReadOnlyList<CodeModeNamespace>? within = null;
				if (!string.IsNullOrEmpty(namespaceName))
				{
					within = CodeModeDiscovery.FindNamespaces(namespaces, namespaceName);
					if (within.Count == 0) return "[]";
					var searchArgs = new JsonArray
					{
						(JsonNode?)JsonValue.Create(query),
						(JsonNode?)new JsonObject { ["namespace"] = namespaceName },
					};
					await WaitForNamespacesAsync(CodeModeDiscovery.NamedNamespaces(namespaces, "searchTools", searchArgs)).ConfigureAwait(false);
					tools = CurrentTools();
				}

				var found = CodeModeDiscovery.Search(tools, namespaces, query, limit, within);
				var matches = new JsonArray();
				foreach (var tool in found)
				{
					matches.Add((JsonNode)new JsonObject
					{
						["name"] = CodeModeIdentifier.ToIdentifier(tool.Name),
						["description"] = CodeModeDeclarations.RenderSample(tool),
					});
				}

				return matches.ToJsonString();
			}, manual);
			return manual.Promise;
		}));

		engine.SetValue("__cmDescribeNamespace", new ClrFunction(engine, "__cmDescribeNamespace", (thisArg, args) =>
		{
			var manual = engine.Tasks.RegisterPromise();
			var name = args.At(0).AsString();
			RunDiscoveryAsync(async () =>
			{
				var tools = CurrentTools();
				var namespaces = CodeModeDiscovery.Namespaces(tools, CurrentPending());
				await WaitForNamespacesAsync(CodeModeDiscovery.NamedNamespaces(
					namespaces,
					"describeNamespace",
					new JsonArray { (JsonNode?)JsonValue.Create(name) })).ConfigureAwait(false);
				tools = CurrentTools();
				namespaces = CodeModeDiscovery.Namespaces(tools, CurrentPending());
				var found = CodeModeDiscovery.FindNamespaces(namespaces, name);
				if (found.Count == 0) return null;

				var entry = found[0];
				var payload = new JsonObject { ["name"] = entry.Name };
				if (entry.Aliases is { Count: > 0 } aliases)
				{
					var aliasArray = new JsonArray();
					foreach (var alias in aliases) aliasArray.Add((JsonNode?)JsonValue.Create(alias));
					payload["aliases"] = aliasArray;
				}

				if (!string.IsNullOrWhiteSpace(entry.Description)) payload["description"] = entry.Description;
				if (!string.IsNullOrWhiteSpace(entry.Instructions)) payload["instructions"] = entry.Instructions;
				if (CodeModeDiscovery.IsConnecting(tools, entry)) payload["pending"] = true;

				var listed = new JsonArray();
				foreach (var tool in CodeModeDiscovery.ToolsOf(tools, entry))
				{
					listed.Add((JsonNode?)JsonValue.Create(CodeModeIdentifier.ToIdentifier(tool.Name)));
				}

				payload["tools"] = listed;
				return payload.ToJsonString();
			}, manual);
			return manual.Promise;
		}));

		engine.SetValue("__cmDescribe", new ClrFunction(engine, "__cmDescribe", (thisArg, args) =>
		{
			var manual = engine.Tasks.RegisterPromise();
			var name = args.At(0).AsString();
			RunDiscoveryAsync(async () =>
			{
				var tools = CurrentTools();
				var namespaces = CodeModeDiscovery.Namespaces(tools, CurrentPending());
				await WaitForNamespacesAsync(CodeModeDiscovery.NamedNamespaces(
					namespaces,
					"describeTool",
					new JsonArray { (JsonNode?)JsonValue.Create(name) })).ConfigureAwait(false);
				tools = CurrentTools();
				var found = CodeModeDiscovery.FindTools(tools, name);
				var tool = found.Count > 0 ? found[0] : CodeModeDiscovery.FindToolNamed(tools, name);
				return tool is null ? null : CodeModeDeclarations.RenderSample(tool);
			}, manual);
			return manual.Promise;
		}));

		engine.SetValue("__cmModels", new ClrFunction(engine, "__cmModels", (thisArg, args) =>
		{
			var operation = args.At(0).AsString();
			var provider = OptionalString(args.At(2));
			var id = OptionalString(args.At(3));
			var query = new CodeModeModelsRequest
			{
				Operation = operation switch
				{
					"list" => CodeModeModelOperation.List,
					"available" => CodeModeModelOperation.Available,
					"get" => CodeModeModelOperation.Get,
					_ => throw new ArgumentException($"Unknown models operation \"{operation}\""),
				},
				Type = OptionalString(args.At(1)) ?? string.Empty,
				Provider = string.IsNullOrEmpty(provider) ? null : provider,
				Id = string.IsNullOrEmpty(id) ? null : id,
			};

			var models = _options.Models
				?? throw new InvalidOperationException("models.* is not available in this script");
			var result = models(query);
			return result is null ? JsValue.Undefined : result.ToJsonString();
		}));

		try
		{
			engine.SetValue("__cmToolsJson", BuildToolsJson());
			engine.SetValue("__cmStoreJson", BuildStoreJson(options.Store));
			engine.SetValue("__cmPendingJson", BuildPendingJson());
			var runtime = engine.Evaluate(PreludeSource + "(__cmToolsJson, __cmStoreJson, __cmPendingJson)", "codemode-prelude.js");
			engine.SetValue("__cmRuntime", runtime);

			// 包装前缀与脚本首行同一行，行号与输入完全一致（与 pi 相同）。
			// 用 async 箭头，不用 async function：箭头没有自己的 arguments 绑定，
			// Jint 不会在含 eval 的函数里走 argumentsList.ToArray()，那条路在 NativeAOT 下会
			// 撞上 Jint 的泛型接口分派缺陷（RhpCidResolve 直接 FailFast）。
			var scriptFn = engine.Evaluate("(async () => {" + code + "\n})", "codemode.js");
			engine.SetValue("__cmScriptFn", scriptFn);

			// 不用 EvaluateAsync：它在每个 await 之后把续体交给线程池。这里只启动 async 函数，
			// worker 线程自己泵引擎的任务队列，脚本全部代码都在同一线程执行。
			// Execute 丢弃顶层完成值（Jint 5 的路径不再收集它），这里不需要返回值。
			engine.Execute("__cmRuntime.run(__cmScriptFn)", "codemode.js");
			// 取消（时限/调用方中止）时唤醒等待中的 worker：无需 1ms 轮询。
			using (token.Register(static state => ((CodeModeWorker)state!).Wake(), worker))
			{
				while (finishedJson is null)
				{
					token.ThrowIfCancellationRequested();
					worker.Drain();
					engine.Tasks.ProcessTasks();
					if (finishedJson is not null) break;

					// 没有挂起的工具/落定/定时任务：这个 Promise 永远不会落定（与 pi 的 stalled 检测一致）。
					if (Volatile.Read(ref pendingCalls) == 0
						&& !worker.HasPendingWork
						&& engine.Tasks.TimeUntilNextScheduledWork is null)
					{
						throw new CodeModeStalledException(
							"The script is waiting on a promise that can never settle: no tool call is pending, and timers do not exist here.");
					}

					worker.WaitForWork(Timeout.InfiniteTimeSpan);
				}
			}

			var result = ParseResult(finishedJson, calls, outputLimitError);
			var models = SnapshotModels();
			return result with
			{
				Output = output.Items,
				ModelCalls = models.Calls,
				InputTokens = models.Input,
				OutputTokens = models.Output,
				TotalTokens = models.Total,
				Cost = models.Cost,
				GeneratedImages = models.Images,
			};
		}
		catch (Exception ex)
		{
			var error = MapException(ex, deadline.Token, options.CancellationToken, outputLimitError);
			var models = SnapshotModels();
			return new CodeModeResult
			{
				Ok = false,
				Error = error,
				Output = output.Items,
				Calls = SnapshotCalls(calls),
				ModelCalls = models.Calls,
				InputTokens = models.Input,
				OutputTokens = models.Output,
				TotalTokens = models.Total,
				Cost = models.Cost,
				GeneratedImages = models.Images,
			};
		}
		finally
		{
			operationDeadline.End();
			// 脚本结束时仍未完成的调用一律取消（与 pi 的 "cancelled" 语义一致）。
			linked.Cancel();
		}
	}

	private sealed class CodeModeStalledException(string message) : Exception(message);

	private sealed class ModelCallRecord
	{
		public required string Name { get; init; }

		public required string Model { get; init; }

		public string Status { get; set; } = "running";

		public double DurationMs { get; set; }

		public double? Cost { get; set; }

		public string? Error { get; set; }

		public CodeModeModelCallRecord ToRecord() => new()
		{
			Name = Name,
			Model = Model,
			Status = Status,
			DurationMs = DurationMs,
			Cost = Cost,
			Error = Error,
		};
	}

	private static JsonNode? ParseContextJson(string json)
	{
		if (string.IsNullOrEmpty(json) || json == "undefined" || json == "null") return null;
		return JsonNode.Parse(json);
	}

	/// 命名空间匹配：名称或别名，按原名或脚本标识符形式比较
	/// （<c>dev-radius</c> 与 <c>dev_radius</c> 等价）。
	private static bool NamespaceMatches(string? namespaceName, IReadOnlyList<string>? aliases, string query)
	{
		if (namespaceName is not null && NamespaceNameMatches(namespaceName, query)) return true;
		if (aliases is null) return false;
		foreach (var alias in aliases)
		{
			if (NamespaceNameMatches(alias, query)) return true;
		}

		return false;
	}

	private static bool NamespaceNameMatches(string value, string query) =>
		string.Equals(value, query, StringComparison.Ordinal)
		|| string.Equals(
			CodeModeIdentifier.ToIdentifier(value),
			CodeModeIdentifier.ToIdentifier(query),
			StringComparison.Ordinal);

	private static string? OptionalString(JsValue value) =>
		value.IsUndefined() || value.IsNull() ? null : value.AsString();

	/// Jint 的数字是 double，超大值直接强转 int 会溢出成负数，排名器会当成「无结果」。
	private static int ClampSearchLimit(double value)
	{
		if (double.IsNaN(value) || value <= 0) return 0;
		return value >= int.MaxValue ? int.MaxValue : (int)value;
	}

	private sealed record SearchDocument(
		string RawName,
		CodeModeSearch.ToolSearchDocument Document,
		CodeModeSearch.IndexedDocument Indexed,
		string? Namespace,
		IReadOnlyList<string>? NamespaceAliases);

	/// 与 <c>ForUntrustedCode</c> 相同的资源预算，但不启用它的「不可变配置快照」：那个配置会永久
	/// 关闭 eval/new Function，而 pi 的 QuickJS 允许它们。这里改成手动搭建：不注册 CLR 暴露、
	/// 模块加载或调试器，只关闭包装对象的反射/写入口，再加上同样的时限、语句与内存约束。
	/// eval 生成的源码同样受 MaxSourceLength/MaxNodeCount 与语句预算约束。
	private Options CreateEngineOptions(TimeSpan timeout)
	{
		var options = new Options
		{
			Strict = false,
			ResultLimits = ConvertLimits,
		};

		options.LimitExecutionTime(timeout);
		options.LimitStatements(_options.MaxStatements);
		options.LimitMemory(_options.MemoryLimitBytes);

		options.Constraints.MaxRecursionDepth = 128;
		options.Constraints.MaxArraySize = 1_000_000;
		options.Constraints.RegexTimeout = TimeSpan.FromSeconds(1);
		// PromiseTimeout 必须大于 0；脚本等待工具的时间由整体时限覆盖。
		options.Constraints.PromiseTimeout = timeout;
		options.Constraints.StackOverflowGuard = true;

		options.Parsing.MaxSourceLength = _options.MaxSourceLength;
		options.Parsing.MaxNodeCount = 250_000;

		options.Host.StringCompilationAllowed = true;

		options.Interop.AllowGetType = false;
		options.Interop.AllowSystemReflection = false;
		options.Interop.AllowWrite = false;
		options.Interop.AllowOperatorOverloading = false;
		return options;
	}

	private string BuildToolsJson()
	{
		var array = new JsonArray();
		foreach (var tool in _options.Tools)
		{
			var item = new JsonObject
			{
				["name"] = tool.Name,
				["jsName"] = CodeModeIdentifier.ToIdentifier(tool.Name),
				// Description 已经是完整样例（由工具工厂渲染一次），ALL_TOOLS 与 describeTool() 直接用。
				["description"] = tool.Description,
			};
			if (tool.Namespace is { Length: > 0 } space)
			{
				item["namespace"] = space;
				if (tool.NamespaceAliases is { Count: > 0 } aliases)
				{
					var list = new JsonArray();
					foreach (var alias in aliases) list.Add((JsonNode?)JsonValue.Create(alias));
					item["aliases"] = list;
				}
			}

			array.Add((JsonNode)item);
		}

		return array.ToJsonString();
	}

	private string BuildPendingJson()
	{
		var array = new JsonArray();
		foreach (var entry in _options.PendingNamespacesProvider?.Invoke() ?? _options.PendingNamespaces)
		{
			var item = new JsonObject { ["name"] = entry.Name };
			if (entry.Aliases is { Count: > 0 } aliases)
			{
				var aliasArray = new JsonArray();
				foreach (var alias in aliases) aliasArray.Add((JsonNode?)JsonValue.Create(alias));
				item["aliases"] = aliasArray;
			}

			array.Add((JsonNode)item);
		}

		return array.ToJsonString();
	}

	private static string BuildStoreJson(IReadOnlyDictionary<string, JsonNode?> store)
	{
		var values = new JsonObject();
		foreach (var (key, value) in store)
		{
			// store() 读到的必须是 JSON 文本，与脚本里的 store(key, value) 一致。
			values[key] = value?.ToJsonString() ?? "null";
		}

		return values.ToJsonString();
	}

	private static async Task InvokeToolAsync(
		CodeModeTool tool,
		string argumentsJson,
		CallRecord call,
		Jint.Native.Promise.ManualPromise manual,
		CancellationToken cancellationToken,
		CodeModeWorker worker,
		Action onSettled)
	{
		var startedAt = Stopwatch.GetTimestamp();
		try
		{
			var arguments = ParseArguments(argumentsJson);
			var value = await tool.Execute(arguments, cancellationToken).ConfigureAwait(false);
			call.Status = CodeModeCallStatus.Ok;
			// 落定回到 worker 线程，脚本的续体才与解释器同线程；引擎可能已销毁，失败不再抛出。
			var text = value is null ? "null" : value.ToJsonString();
			worker.Post(() => TrySettle(() => manual.Resolve(text)));
		}
		catch (OperationCanceledException)
		{
			call.Status = CodeModeCallStatus.Cancelled;
			// 整体取消时不落定：pump 循环会先看到 token，结果按 timeout/aborted 报告。
			if (!cancellationToken.IsCancellationRequested)
			{
				worker.Post(() => TrySettle(() => manual.Reject("The tool call was cancelled")));
			}
		}
		catch (Exception ex)
		{
			call.Status = CodeModeCallStatus.Error;
			var message = ex.Message;
			worker.Post(() => TrySettle(() => manual.Reject(message)));
		}
		finally
		{
			call.DurationMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
			onSettled();
		}
	}

	private static void TrySettle(Action settle)
	{
		try
		{
			settle();
		}
		catch (Exception)
		{
			// 引擎已释放或调用已被取消：这次落定没有接收方。
		}
	}

	private static JsonNode? ParseArguments(string argumentsJson)
	{
		if (string.IsNullOrEmpty(argumentsJson) || argumentsJson == "undefined") return null;
		try
		{
			return JsonNode.Parse(argumentsJson);
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static CodeModeResult ParseResult(
		string raw,
		List<CallRecord> calls,
		string? outputLimitError)
	{
		JsonObject? payload;
		try
		{
			payload = JsonNode.Parse(raw) as JsonObject;
		}
		catch (JsonException ex)
		{
			return Failure(new CodeModeError
			{
				Kind = CodeModeErrorKind.Sandbox,
				Message = $"The sandbox returned an unreadable result: {ex.Message}",
			}, calls);
		}

		var snapshot = SnapshotCalls(calls);
		if (outputLimitError is not null)
		{
			return new CodeModeResult
			{
				Ok = false,
				Error = new CodeModeError { Kind = CodeModeErrorKind.Script, Name = "RangeError", Message = outputLimitError },
				Calls = snapshot,
			};
		}

		if (payload?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var succeeded) && succeeded)
		{
			var valueJson = payload["valueJson"]?.GetValue<string>();
			return new CodeModeResult
			{
				Ok = true,
				Value = string.IsNullOrEmpty(valueJson) ? null : JsonNode.Parse(valueJson),
				Calls = snapshot,
				StoreWrites = ParseWrites(payload["writesJson"]?.GetValue<string>()),
			};
		}

		var error = ParseScriptError(payload?["errorJson"]?.GetValue<string>());
		return new CodeModeResult { Ok = false, Error = error, Calls = snapshot };
	}

	private static CodeModeError ParseScriptError(string? errorJson)
	{
		if (string.IsNullOrEmpty(errorJson))
		{
			return new CodeModeError { Kind = CodeModeErrorKind.Sandbox, Message = "The script failed without an error" };
		}

		try
		{
			var obj = JsonNode.Parse(errorJson) as JsonObject;
			return new CodeModeError
			{
				Kind = CodeModeErrorKind.Script,
				Name = obj?["name"]?.GetValue<string>() ?? "Error",
				Message = obj?["message"]?.GetValue<string>() ?? "The script failed",
				Stack = obj?["stack"]?.GetValue<string>(),
			};
		}
		catch (JsonException)
		{
			return new CodeModeError { Kind = CodeModeErrorKind.Script, Message = errorJson };
		}
	}

	private static CodeModeStoreWrites ParseWrites(string? writesJson)
	{
		if (string.IsNullOrEmpty(writesJson)) return CodeModeStoreWrites.Empty;

		var set = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
		var delete = new List<string>();
		try
		{
			if (JsonNode.Parse(writesJson) is not JsonArray entries) return CodeModeStoreWrites.Empty;
			foreach (var entry in entries)
			{
				if (entry is not JsonArray pair || pair.Count == 0) continue;
				var key = pair[0]?.GetValue<string>();
				if (key is null) continue;
				if (pair.Count == 1)
				{
					delete.Add(key);
					continue;
				}

				// 写入值是 JSON 文本，还原成节点。
				var json = pair[1]?.GetValue<string>();
				set[key] = string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json);
			}
		}
		catch (JsonException)
		{
			return CodeModeStoreWrites.Empty;
		}

		return new CodeModeStoreWrites { Set = set, Delete = delete };
	}

	private static IReadOnlyList<CodeModeCall> SnapshotCalls(List<CallRecord> calls) =>
		[.. calls.Select(call => new CodeModeCall
		{
			Name = call.Name,
			Status = call.Status,
			DurationMs = call.DurationMs,
		})];

	private static CodeModeResult Failure(CodeModeError error, List<CallRecord> calls) =>
		new() { Ok = false, Error = error, Calls = SnapshotCalls(calls) };

	private static CodeModeError MapException(
		Exception exception,
		CancellationToken deadlineToken,
		CancellationToken callerToken,
		string? outputLimitError)
	{
		if (outputLimitError is not null)
		{
			return new CodeModeError { Kind = CodeModeErrorKind.Script, Name = "RangeError", Message = outputLimitError };
		}

		if (callerToken.IsCancellationRequested)
		{
			return new CodeModeError { Kind = CodeModeErrorKind.Aborted, Message = "The script was aborted" };
		}

		if (deadlineToken.IsCancellationRequested)
		{
			return new CodeModeError { Kind = CodeModeErrorKind.Timeout, Message = "The script timed out" };
		}

		return exception switch
		{
			JavaScriptException js => new CodeModeError
			{
				Kind = CodeModeErrorKind.Script,
				Name = "Error",
				Message = js.Message,
				Stack = js.JavaScriptStackTrace,
			},
			StatementsCountOverflowException => new CodeModeError
			{
				Kind = CodeModeErrorKind.Timeout,
				Message = "The script exceeded the statement limit",
			},
			RecursionDepthOverflowException => new CodeModeError
			{
				Kind = CodeModeErrorKind.Script,
				Name = "RangeError",
				Message = "Maximum call stack size exceeded",
			},
			MemoryLimitExceededException => new CodeModeError
			{
				Kind = CodeModeErrorKind.Script,
				Name = "InternalError",
				Message = "out of memory",
			},
			CodeModeStalledException stalled => new CodeModeError
			{
				Kind = CodeModeErrorKind.Script,
				Name = "Error",
				Message = stalled.Message,
			},
			TimeoutException or ExecutionCanceledException or OperationCanceledException => new CodeModeError
			{
				Kind = CodeModeErrorKind.Timeout,
				Message = "The script timed out",
			},
			_ => new CodeModeError
			{
				Kind = CodeModeErrorKind.Sandbox,
				Message = $"{exception.GetType().Name}: {exception.Message}",
			},
		};
	}

	/// 承载一次执行的后台线程。同步解释、宿主回调与工具落定都在这个线程上排队执行，
	/// 调用方只等待 <see cref="Completion"/>；线程不取自线程池，避免 CPU 密集脚本饿死线程池。
	private sealed class CodeModeWorker
	{
		private readonly ConcurrentQueue<Action> _queue = new();
		// 托管信号量：不占内核句柄，也不需要随执行结束释放。
		private readonly SemaphoreSlim _signal = new(0);
		private readonly TaskCompletionSource<CodeModeResult> _completion =
			new(TaskCreationOptions.RunContinuationsAsynchronously);

		public Task<CodeModeResult> Completion => _completion.Task;

		public void Start(Func<CodeModeResult> body)
		{
			var thread = new Thread(() =>
			{
				try
				{
					_completion.TrySetResult(body());
				}
				catch (Exception ex)
				{
					_completion.TrySetException(ex);
				}
			})
			{
				IsBackground = true,
				Name = "piweft-codemode",
			};
			thread.Start();
		}

		public void Post(Action action)
		{
			_queue.Enqueue(action);
			ReleaseSignal();
		}

		public void Wake() => ReleaseSignal();

		private void ReleaseSignal()
		{
			try
			{
				_signal.Release();
			}
			catch (SemaphoreFullException)
			{
				// 已有足够唤醒信号在排队。
			}
		}

		public bool HasPendingWork => !_queue.IsEmpty;

		public void WaitForWork(TimeSpan timeout) => _signal.Wait(timeout);

		public void Drain()
		{
			while (_queue.TryDequeue(out var action)) action();
		}
	}

	private sealed class CallRecord(string name)
	{
		public string Name { get; } = name;

		public CodeModeCallStatus Status { get; set; } = CodeModeCallStatus.Cancelled;

		public double DurationMs { get; set; }
	}

	private sealed class OutputCollector(long maxChars, int maxItems)
	{
		private readonly List<CodeModeOutputItem> _items = [];
		private long _chars;

		public IReadOnlyList<CodeModeOutputItem> Items => _items;

		public string? LimitMessage { get; private set; }

		public bool TryAdd(string kind, string text, string? mimeType)
		{
			if (LimitMessage is not null) return false;

			_chars += text.Length;
			if (_chars > maxChars || _items.Count >= maxItems)
			{
				LimitMessage =
					$"script output exceeded the limit of {maxChars} characters or {maxItems} text(), image(), and console calls. " +
					"Print a summary instead, or write large data to a file with a tool.";
				return false;
			}

			_items.Add(kind == "image"
				? new CodeModeImageItem { Data = text, MimeType = mimeType ?? "image/png" }
				: new CodeModeTextItem { Text = text, Console = kind == "console" });
			return true;
		}
	}
}
