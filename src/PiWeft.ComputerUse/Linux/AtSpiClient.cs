using Tmds.DBus.Protocol;

namespace PiWeft.ComputerUse.Linux;

/// <summary>一个可操作的元素。Ref 只在本次快照里有效。</summary>
internal sealed record AtSpiNode(
	string Bus,
	string Path,
	string App,
	int Depth,
	string Role,
	string Name,
	AtSpiRect Bounds,
	bool CanAct,
	bool Focused,
	bool Active);

/// <summary>屏幕坐标系里的矩形。</summary>
internal readonly record struct AtSpiRect(int X, int Y, int Width, int Height)
{
	public bool IsVisible => Width > 0 && Height > 0;
}

/// <summary>一次快照：扁平节点列表按树的先序排列。</summary>
internal sealed record AtSpiSnapshot(IReadOnlyList<AtSpiNode> Nodes, int AppCount, bool Truncated);

/// <summary>快照的上限。桌面树可能有几千个节点，全拿回来既慢又没用。</summary>
internal sealed record AtSpiLimits
{
	/// <summary>输出节点的上限。</summary>
	public int MaxNodes { get; init; } = 800;

	/// <summary>相对应用根的遍历深度上限。</summary>
	public int MaxDepth { get; init; } = 12;

	/// <summary>
	/// 单个应用最多输出多少节点。一个文件网格能轻松吃掉整份预算，
	/// 让其余二十几个应用一个都看不见，所以按应用封顶。
	/// </summary>
	public int PerAppNodes { get; init; } = 200;

	/// <summary>整棵树花在这上面的时间上限，超了就返回已经拿到的部分。</summary>
	public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(6);
}

/// <summary>
/// AT-SPI2 客户端：读无障碍树、按节点触发动作、给输入框写文字。
/// 走 accessibility bus（不是会话总线），关掉无障碍时先把它打开——否则多数应用根本不注册树。
/// 这是 Linux 上唯一拿到「这里是按钮、那里是输入框」的途径，Wayland 下的像素截图替代不了。
/// </summary>
internal sealed partial class AtSpiClient : IDisposable
{
	private const string A11yBusDest = "org.a11y.Bus";
	private const string A11yBusPath = "/org/a11y/bus";
	private const string A11yBusInterface = "org.a11y.Bus";
	private const string StatusInterface = "org.a11y.Status";
	private const string RegistryDest = "org.a11y.atspi.Registry";
	private const string RootPath = "/org/a11y/atspi/accessible/root";
	private const string Accessible = "org.a11y.atspi.Accessible";
	private const string Component = "org.a11y.atspi.Component";
	private const string ActionInterface = "org.a11y.atspi.Action";
	private const string EditableText = "org.a11y.atspi.EditableText";
	private const string Value = "org.a11y.atspi.Value";
	private const string Properties = "org.freedesktop.DBus.Properties";
	private const int CoordScreen = 0;
	// GetState 返回的是位集合，位号等于 AtspiStateType 的枚举值（INVALID=0 不占位）。
	// 写成 12/25/30 而不是「序号减一」：减一得到的是 FOCUSABLE/SENSITIVE，会让整棵树都标成 focused。
	private const int StateActive = 1;
	private const int StateDefunct = 6;
	private const int StateFocused = 12;
	private const int StateShowing = 25;
	private const int StateVisible = 30;
	/// <summary>
	/// 写方法参数的回调。<c>MessageWriter</c> 是 struct，经普通委托参数传进去只会拿到副本，
	/// 参数写进副本等于没写：消息头声明了签名却缺参数，总线按非法消息直接断开连接。
	/// 所以这里必须传 ref。
	/// </summary>
	private delegate void ArgumentWriter(ref MessageWriter writer);

	// 正常一次 AT-SPI 调用几十毫秒。给太长只会让卡住的应用把整把会话锁占住，
	// 期间截图也跟着排队。
	private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(3);
	private readonly DBusConnection _connection;
	private int _disposed;

	private AtSpiClient(DBusConnection connection) => _connection = connection;

	/// <summary>没有 accessibility bus 时返回 null：工具退回纯截图，不报错。</summary>
	public static async Task<AtSpiClient?> TryCreateAsync(CancellationToken cancellationToken)
	{
		if (DBusAddress.Session is not { Length: > 0 } sessionAddress)
		{
			return null;
		}

		var session = new DBusConnection(sessionAddress);
		DBusConnection? connection = null;
		var transferred = false;
		try
		{
			await session.ConnectAsync().ConfigureAwait(false);
			// 先把无障碍打开再问地址：at-spi 的 launcher 在关闭状态下可能连 bus_0 都没起，
			// 这时 GetAddress 会直接被对端断开。
			await EnsureEnabledAsync(session, cancellationToken).ConfigureAwait(false);

			var address = await CallAsync<string>(
				session, A11yBusDest, A11yBusPath, A11yBusInterface, "GetAddress", null, null,
				static (Message message, object? _) => message.GetBodyReader().ReadString(),
				cancellationToken).ConfigureAwait(false);
			if (string.IsNullOrEmpty(address))
			{
				return null;
			}

			connection = new DBusConnection(address);
			await connection.ConnectAsync().ConfigureAwait(false);
			var client = new AtSpiClient(connection);
			transferred = true;
			return client;
		}
		catch (Exception exception) when (exception is DBusErrorReplyException or DBusConnectionException or IOException or TimeoutException or OperationCanceledException)
		{
			return null;
		}
		finally
		{
			session.Dispose();
			if (!transferred) connection?.Dispose();
		}
	}

	/// <summary>整棵桌面树的先序快照。</summary>
	public async Task<AtSpiSnapshot> SnapshotAsync(AtSpiLimits limits, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		budget.CancelAfter(limits.Budget);
		var nodes = new List<AtSpiNode>(limits.MaxNodes);
		var truncated = false;
		(String Bus, String Path)[] apps;
		try
		{
			apps = await ChildrenAsync(RegistryDest, RootPath, budget.Token).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is OperationCanceledException or TimeoutException or DBusErrorReplyException or DBusConnectionException)
		{
			return new AtSpiSnapshot(nodes, 0, true);
		}

		try
		{
			// 两个应用可能叫同一个名字（同名进程、或都拿不到名字）：加序号，
			// 否则树里合并成一组，AppCount 却报两个，模型没法区分。
			var appLabels = new Dictionary<string, int>(StringComparer.Ordinal);
			foreach (var (bus, path) in apps)
			{
				var label = await AppNameAsync(bus, path, budget.Token).ConfigureAwait(false);
				var seen = appLabels.TryGetValue(label, out var count) ? count + 1 : 1;
				appLabels[label] = seen;
				var app = seen > 1 ? $"{label} ({seen})" : label;
				var appCap = Math.Min(limits.MaxNodes, nodes.Count + Math.Max(1, limits.PerAppNodes));
				var (complete, budgetLeft) = await WalkAsync(
					bus, path, app, 0, false, nodes, limits, appCap, budget.Token).ConfigureAwait(false);
				if (!complete)
				{
					truncated = true;
				}

				if (!budgetLeft)
				{
					truncated = true;
					break;
				}
			}
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			// 6 秒预算用完：已经抓到的节点照样返回，但要标成截断，
			// 否则模型会以为那就是整棵桌面树。
			truncated = true;
		}

		return new AtSpiSnapshot(nodes, apps.Length, truncated);
	}

	/// <summary>点一下：走 AT-SPI 的 Action，比坐标更准——它不需要元素此刻在最上层。</summary>
	public async Task<bool> InvokeAsync(AtSpiNode node, CancellationToken cancellationToken) =>
		await CallAsync<bool>(
			_connection, node.Bus, node.Path, ActionInterface, "DoAction", "i",
			(ref MessageWriter writer) => writer.WriteInt32(0),
			static (Message message, object? _) => message.GetBodyReader().ReadBool(),
			cancellationToken).ConfigureAwait(false);

	/// <summary>给滑块、微调框、进度这类带数值的元素设值。</summary>
	public async Task<bool> SetValueAsync(AtSpiNode node, double value, CancellationToken cancellationToken)
	{
		try
		{
			await CallAsync<object?>(
				_connection, node.Bus, node.Path, Value, "Set", "d",
				(ref MessageWriter writer) => writer.WriteDouble(value),
				static (Message message, object? _) => null,
				cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (Exception exception) when (IsRecoverable(exception))
		{
			// 预算到期或调用方取消不能当成「这棵子树本来就是空的」：统一抛取消异常，让上层标截断。
			cancellationToken.ThrowIfCancellationRequested();

			return false;
		}
	}

	/// <summary>整段替换输入框内容；清空就是写空串。</summary>
	public async Task<bool> SetTextAsync(AtSpiNode node, string text, CancellationToken cancellationToken) =>
		await CallAsync<bool>(
			_connection, node.Bus, node.Path, EditableText, "SetTextContents", "s",
			(ref MessageWriter writer) => writer.WriteString(text),
			static (Message message, object? _) => message.GetBodyReader().ReadBool(),
			cancellationToken).ConfigureAwait(false);

	/// <summary>把焦点给对方，键盘事件才会落到它身上。</summary>
	public async Task GrabFocusAsync(AtSpiNode node, CancellationToken cancellationToken) =>
		await CallAsync<bool>(
			_connection, node.Bus, node.Path, Component, "GrabFocus", null, null,
			static (Message message, object? _) => message.GetBodyReader().ReadBool(),
			cancellationToken).ConfigureAwait(false);

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 0)
		{
			_connection.Dispose();
		}
	}

	/// <summary>
	/// 遍历一个应用的子树。返回「本应用是否走完」与「还有没有全局预算」：
	/// 前者为 false 只是这个应用被逐应用上限截断，其余应用照常看。
	/// </summary>
	private async Task<(bool Complete, bool BudgetLeft)> WalkAsync(
		string bus,
		string path,
		string app,
		int depth,
		bool activeContext,
		List<AtSpiNode> nodes,
		AtSpiLimits limits,
		int appCap,
		CancellationToken cancellationToken)
	{
		if (nodes.Count >= limits.MaxNodes)
		{
			return (false, false);
		}

		if (nodes.Count >= appCap)
		{
			return (false, true);
		}

		// 四次调用互不依赖，一起发：桌面树的成本全在跨进程往返上，
		// 串行跑一个 800 节点的树要两秒多，并发后压到一次往返的量级。
		// 每个调用各自降级，少一个接口不该让整棵子树消失。
		var childrenTask = SafeChildrenAsync(bus, path, cancellationToken);
		var roleTask = SafeRoleAsync(bus, path, cancellationToken);
		var nameTask = SafeNameAsync(bus, path, cancellationToken);
		var stateTask = StateAsync(bus, path, cancellationToken);
		// Extents 也先发出去：它对被过滤掉的节点是白花，但省掉的是每个节点第二轮往返，
		// 桌面树的成本全在往返延迟上。
		var extentsTask = SafeExtentsAsync(bus, path, cancellationToken);
		try
		{
			var children = await childrenTask.ConfigureAwait(false);
			var role = await roleTask.ConfigureAwait(false);
			var name = await nameTask.ConfigureAwait(false);

			// 窗口从应用根下面开始算「有名字的容器」，应用根自己不出行。
			if (depth > 0 && (name.Length > 0 || IsInteresting(role)))
			{
				// 桌面树里一半以上是滚出视口或折叠起来的元素，全写进去只会淹没能点的那些。
				var (shown, focused, active) = await stateTask.ConfigureAwait(false);
				var activeWindow = active && IsWindowRole(role);
				if (shown)
				{
					var bounds = await extentsTask.ConfigureAwait(false);

					// 后台窗口里的控件也可能带 FOCUSED 位（Qt 尤其常见），只有活动窗口里的焦点才算数。
					nodes.Add(new AtSpiNode(
						bus, path, app, depth, role, name, bounds,
						HasActionRole(role),
						Focused: focused && (activeContext || activeWindow),
						Active: activeWindow));
					if (nodes.Count >= limits.MaxNodes)
					{
						return (false, false);
					}

					if (nodes.Count >= appCap)
					{
						return (false, true);
					}
				}

				if (activeWindow)
				{
					activeContext = true;
				}
			}

			if (depth >= limits.MaxDepth)
			{
				return (true, true);
			}

			var complete = true;
			foreach (var (childBus, childPath) in children)
			{
				var (childComplete, budgetLeft) = await WalkAsync(
					childBus, childPath, app, depth + 1, activeContext, nodes, limits, appCap, cancellationToken).ConfigureAwait(false);
				if (!budgetLeft)
				{
					return (false, false);
				}

				if (!childComplete)
				{
					complete = false;
				}
			}

			return (complete, true);
		}
		finally
		{
			// 被过滤掉的节点不等这些结果；提前异常退出时其余任务也仍在跑。
			ObserveFault(childrenTask);
			ObserveFault(roleTask);
			ObserveFault(nameTask);
			ObserveFault(stateTask);
			ObserveFault(extentsTask);
		}
	}

	private async Task<(String Bus, String Path)[]> ChildrenAsync(string bus, string path, CancellationToken cancellationToken) =>
		await CallAsync<(String Bus, String Path)[]>(
			_connection, bus, path, Accessible, "GetChildren", null, null,
			static (Message message, object? _) =>
			{
				var reader = message.GetBodyReader();
				var end = reader.ReadArrayStart(DBusType.Struct);
				var items = new List<(string, string)>();
				while (reader.HasNext(end))
				{
					reader.AlignStruct();
					items.Add((reader.ReadString(), reader.ReadObjectPathAsString()));
				}

				return items.ToArray();
			},
			cancellationToken).ConfigureAwait(false);

	private async Task<string> RoleAsync(string bus, string path, CancellationToken cancellationToken) =>
		await CallAsync<string>(
			_connection, bus, path, Accessible, "GetRoleName", null, null,
			static (Message message, object? _) => message.GetBodyReader().ReadString(),
			cancellationToken).ConfigureAwait(false);

	/// <summary>
	/// 名字走单属性 <c>Get</c> 而不是 <c>GetAll</c>：Qt 的 AT-SPI 桥对 <c>GetAll</c> 回
	/// <c>UnknownInterface</c>，实测 gdbus 直接调也一样，只有 <c>Get</c> 能用。
	/// </summary>
	private async Task<string> NameAsync(string bus, string path, CancellationToken cancellationToken) =>
		await CallAsync<string>(
			_connection, bus, path, Properties, "Get", "ss",
			(ref MessageWriter writer) =>
			{
				writer.WriteString(Accessible);
				writer.WriteString("Name");
			},
			static (Message message, object? _) => message.GetBodyReader().ReadVariantValue().GetString(),
			cancellationToken).ConfigureAwait(false);

	private async Task<string> AppNameAsync(string bus, string path, CancellationToken cancellationToken)
	{
		try
		{
			return await NameAsync(bus, path, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (IsRecoverable(exception))
		{
			// 预算到期或调用方取消不能当成「这棵子树本来就是空的」：统一抛取消异常，让上层标截断。
			cancellationToken.ThrowIfCancellationRequested();

			return string.Empty;
		}
	}

	private async Task<(String Bus, String Path)[]> SafeChildrenAsync(string bus, string path, CancellationToken cancellationToken)
	{
		try
		{
			return await ChildrenAsync(bus, path, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (IsRecoverable(exception))
		{
			// 预算到期或调用方取消不能当成「这棵子树本来就是空的」：统一抛取消异常，让上层标截断。
			cancellationToken.ThrowIfCancellationRequested();

			return [];
		}
	}

	private async Task<string> SafeRoleAsync(string bus, string path, CancellationToken cancellationToken)
	{
		try
		{
			return await RoleAsync(bus, path, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (IsRecoverable(exception))
		{
			// 预算到期或调用方取消不能当成「这棵子树本来就是空的」：统一抛取消异常，让上层标截断。
			cancellationToken.ThrowIfCancellationRequested();

			return string.Empty;
		}
	}

	private async Task<string> SafeNameAsync(string bus, string path, CancellationToken cancellationToken)
	{
		try
		{
			return await NameAsync(bus, path, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (IsRecoverable(exception))
		{
			// 预算到期或调用方取消不能当成「这棵子树本来就是空的」：统一抛取消异常，让上层标截断。
			cancellationToken.ThrowIfCancellationRequested();

			return string.Empty;
		}
	}

	private async Task<(bool Shown, bool Focused, bool Active)> StateAsync(string bus, string path, CancellationToken cancellationToken)
	{
		try
		{
			var states = await CallAsync<uint[]>(
				_connection, bus, path, Accessible, "GetState", null, null,
				static (Message message, object? _) => message.GetBodyReader().ReadArrayOfUInt32(),
				cancellationToken).ConfigureAwait(false);
			var live = !Has(states, StateDefunct);
			return (
				live && (Has(states, StateShowing) || Has(states, StateVisible)),
				live && Has(states, StateFocused),
				live && Has(states, StateActive));
		}
		catch (Exception exception) when (IsRecoverable(exception))
		{
			// 预算到期或调用方取消不能当成「这棵子树本来就是空的」：统一抛取消异常，让上层标截断。
			cancellationToken.ThrowIfCancellationRequested();

			// 拿不到状态时宁可输出：漏掉一个能点的按钮比多写一行更糟。
			return (true, false, false);
		}
	}

	private static bool Has(uint[] states, int bit)
	{
		var index = bit / 32;
		return index < states.Length && (states[index] & (1u << (bit % 32))) != 0;
	}

	private async Task<AtSpiRect> SafeExtentsAsync(string bus, string path, CancellationToken cancellationToken)
	{
		try
		{
			return await CallAsync<AtSpiRect>(
				_connection, bus, path, Component, "GetExtents", "u",
				(ref MessageWriter writer) => writer.WriteUInt32(CoordScreen),
				static (Message message, object? _) =>
				{
					var reader = message.GetBodyReader();
					reader.AlignStruct();
					var x = (int)reader.ReadInt32();
					var y = (int)reader.ReadInt32();
					var width = (int)reader.ReadInt32();
					var height = (int)reader.ReadInt32();
					return new AtSpiRect(x, y, width, height);
				},
				cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (IsRecoverable(exception))
		{
			// 预算到期或调用方取消不能当成「这棵子树本来就是空的」：统一抛取消异常，让上层标截断。
			cancellationToken.ThrowIfCancellationRequested();

			return default;
		}
	}

	private static bool IsRecoverable(Exception exception) =>
		exception is OperationCanceledException or TimeoutException or DBusErrorReplyException or DBusConnectionException;

	/// <summary>空名字的容器多数只是分组，行里留着只会淹没有用的元素。</summary>
	private static bool IsInteresting(string role) => role switch
	{
		"" => false,
		"filler" => false,
		"panel" => false,
		"section" => false,
		"redundant object" => false,
		"unknown" => false,
		_ => true,
	};

	private static bool IsWindowRole(string role) => role is "frame" or "window" or "dialog" or "alert";

	private static bool HasActionRole(string role) => role switch
	{
		"push button" or "button" or "toggle button" or "check box" or "radio button"
			or "menu item" or "check menu item" or "radio menu item" or "link" or "entry"
			or "combo box" or "list item" or "tab" or "page tab" or "slider"
			// 不要收 "text"：正文里的每一段都是 text 角色，收进来会让 ref 全是不可点的静态文字。
			or "spin button" or "tree item" or "table cell" => true,
		_ => false,
	};

	private static async Task EnsureEnabledAsync(DBusConnection session, CancellationToken cancellationToken)
	{
		var enabled = await CallAsync<bool>(
			session, A11yBusDest, A11yBusPath, Properties, "Get", "ss",
			(ref MessageWriter writer) =>
			{
				writer.WriteString(StatusInterface);
				writer.WriteString("IsEnabled");
			},
			static (Message message, object? _) => message.GetBodyReader().ReadVariantValue().GetBool(),
			cancellationToken).ConfigureAwait(false);
		if (enabled)
		{
			return;
		}

		await CallAsync<object?>(
			session, A11yBusDest, A11yBusPath, Properties, "Set", "ssv",
			(ref MessageWriter writer) =>
			{
				writer.WriteString(StatusInterface);
				writer.WriteString("IsEnabled");
				writer.WriteVariantBool(true);
			},
			static (Message message, object? _) => null,
			cancellationToken).ConfigureAwait(false);
		// 应用是收到状态变化之后才注册的，等一轮事件循环再走。
		await Task.Delay(300, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<T> CallAsync<T>(
		DBusConnection connection,
		string destination,
		string path,
		string @interface,
		string member,
		string? signature,
		ArgumentWriter? writeArguments,
		MessageValueReader<T> reader,
		CancellationToken cancellationToken)
	{
		MessageBuffer call;
		var writer = connection.GetMessageWriter();
		try
		{
			writer.WriteMethodCallHeader(destination, path, @interface, member, signature, MessageFlags.None);
			writeArguments?.Invoke(ref writer);
			call = writer.CreateMessage();
		}
		finally
		{
			writer.Dispose();
		}

		// 单个应用卡住不该把整次快照拖到预算耗尽：每次调用各自超时。
		// 超时抛 TimeoutException，抓树时按可恢复处理跳过这个节点；
		// 动作类方法自己把它转成 ComputerException，让模型看到原因。
		var pending = connection.CallMethodAsync(call, reader, null);
		try
		{
			return await pending.WaitAsync(CallTimeout, cancellationToken).ConfigureAwait(false);
		}
		catch
		{
			// WaitAsync 超时或取消后底层调用仍在跑，迟到的失败必须有人观察。
			ObserveFault(pending);
			throw;
		}
	}

	private static void ObserveFault(Task task)
	{
		if (task.IsFaulted)
		{
			_ = task.Exception;
			return;
		}

		if (task.IsCompleted)
		{
			return;
		}

		_ = task.ContinueWith(
			static completed => _ = completed.Exception,
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);
	}
}
