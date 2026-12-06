using System.Diagnostics;
using System.Text.Json.Nodes;

namespace PiWeft.BrowserUser;

/// <summary>
/// <c>browser_act</c> 的动作执行：ref 定位、命中预检、输入注入。
/// 与快照共用 <c>_gate</c>：动作和读页面不能交错，否则 ref 与布局对不上。
/// </summary>
public sealed partial class BrowserSession
{
	/// <summary>命中预检：点击点上最上层的元素必须在目标内部，否则说明它被盖住了。</summary>
	private const string CoverageCheck = """
		function (x, y) {
			var el = document.elementFromPoint(x, y);
			if (!el) return { ok: false, hit: '这里的空白区域' };
			if (el === this || this.contains(el)) return { ok: true, hit: '' };
			var name = el.tagName.toLowerCase();
			if (el.id) name += '#' + el.id;
			var text = (el.textContent || '').trim().slice(0, 40);
			return { ok: false, hit: name + (text ? ' "' + text + '"' : '') };
		}
		""";

	private const string FocusCheck = """
		function () {
			if (document.activeElement === this) return true;
			var root = this.getRootNode && this.getRootNode();
			return !!root && root.activeElement === this;
		}
		""";

	private const string ReadValue = """
		function () {
			return typeof this.value === 'string' ? this.value.slice(0, 200) : null;
		}
		""";

	/// <summary>选中输入框里的全部内容。input/textarea 走 select()，contenteditable 走 Range；
	/// 用这个而不是 Ctrl+A：macOS 上全选是 Cmd+A，快捷键不跨平台。</summary>
	private const string SelectAll = """
		function () {
			if (typeof this.select === 'function') {
				this.select();
				return true;
			}
			var doc = this.ownerDocument;
			var selection = doc && doc.getSelection();
			if (!selection) return false;
			var range = doc.createRange();
			range.selectNodeContents(this);
			selection.removeAllRanges();
			selection.addRange(range);
			return true;
		}
		""";

	private const string SelectOption = """
		function (wanted) {
			var tag = (this.tagName || '').toLowerCase();
			if (tag !== 'select') return { ok: false, error: '这不是下拉框（' + tag + '）。' };
			var options = Array.prototype.slice.call(this.options);
			var match = null;
			for (var i = 0; i < options.length; i++) {
				var option = options[i];
				if (option.value === wanted || (option.textContent || '').trim() === wanted) {
					match = option;
					break;
				}
			}
			if (!match) {
				var names = options.slice(0, 10).map(function (o) { return (o.textContent || '').trim(); }).join(' | ');
				return { ok: false, error: '没有这一项。可选：' + names };
			}
			this.value = match.value;
			this.dispatchEvent(new Event('input', { bubbles: true }));
			this.dispatchEvent(new Event('change', { bubbles: true }));
			return { ok: true, value: this.value, label: (match.textContent || '').trim() };
		}
		""";

	/// <summary>wait 的判定：给了 selector 就等它出现，给了 text 就等页面含这段文字，
	/// 两个都给就都要满足。文档还没解析完不算等到。</summary>
	// 元素的滚动位置。内层容器滚动时 window.scrollX/Y 恒为 0。
	private const string ScrollPosition = "function () { return { x: this.scrollLeft || 0, y: this.scrollTop || 0 }; }";

	private const string WaitCheck = """
		function (selector, text) {
			if (selector && !document.querySelector(selector)) return false;
			if (text) {
				// textContent 而不是 innerText：后者依赖布局，headless 刚插进去的节点可能还读不到。
				var body = document.body;
				if (!body || (body.textContent || '').indexOf(text) < 0) return false;
			}
			return true;
		}
		""";

	public async Task<BrowserActionResult> ActAsync(BrowserActionRequest action, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// actionTimeoutMs 是所有动作的总预算：CDP 卡住时不能把整轮对话拖死。
			// 多给 1 秒：wait 自己会把条件轮询到这个上限，外层要先于它放手。
			using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			budget.CancelAfter(TimeSpan.FromMilliseconds(_options.ActionTimeoutMs + 1_000));
			var stopwatch = Stopwatch.StartNew();
			try
			{
				return await RunActionAsync(action, stopwatch, budget.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				throw new BrowserException(
					$"动作超时（{_options.ActionTimeoutMs / 1000d:0.#} 秒）：页面可能卡住了。换一个目标，或把 settings.browser.actionTimeoutMs 调大。");
			}
		}
		finally
		{
			_gate.Release();
		}
	}

	private async Task<BrowserActionResult> RunActionAsync(
		BrowserActionRequest action,
		Stopwatch stopwatch,
		CancellationToken cancellationToken)
	{
		var (cdp, sessionId) = await EnsureAsync(cancellationToken).ConfigureAwait(false);
		var beforeUrl = _url;
		if (beforeUrl is null)
		{
			beforeUrl = ToUri((await ReadLocationAsync(cdp, sessionId, cancellationToken).ConfigureAwait(false)).Url);
			_url = beforeUrl;
		}

		double x = 0;
		double y = 0;
		double scrollX = 0;
		double scrollY = 0;
		string? value = null;
		string? label = null;
		var settled = false;
		switch (action.Kind)
		{
			case BrowserActionKind.Click:
			{
				var (backendNodeId, px, py) = await ResolvePointAsync(cdp, sessionId, action.Ref, cancellationToken).ConfigureAwait(false);
				(x, y) = (px, py);
				await ThrowIfCoveredAsync(cdp, sessionId, backendNodeId, action.Ref!.Trim(), x, y, cancellationToken).ConfigureAwait(false);
				await DispatchPointerAsync(cdp, sessionId, press: true, x, y, cancellationToken).ConfigureAwait(false);
				break;
			}

			case BrowserActionKind.Hover:
			{
				var (_, px, py) = await ResolvePointAsync(cdp, sessionId, action.Ref, cancellationToken).ConfigureAwait(false);
				(x, y) = (px, py);
				await DispatchPointerAsync(cdp, sessionId, press: false, x, y, cancellationToken).ConfigureAwait(false);
				break;
			}

			case BrowserActionKind.Type:
			{
				var backendNodeId = ResolveRef(action.Ref);
				(x, y) = await LocateAsync(cdp, sessionId, backendNodeId, action.Ref!.Trim(), cancellationToken).ConfigureAwait(false);
				value = await TypeAsync(
					cdp, sessionId, backendNodeId, action.Ref!.Trim(),
					action.Text ?? string.Empty, action.ClearFirst, cancellationToken).ConfigureAwait(false);
				break;
			}

			case BrowserActionKind.PressKey:
				if (string.IsNullOrWhiteSpace(action.Key))
				{
					throw new BrowserException("action=press_key 需要 key，例如 Enter 或 Control+A。");
				}

				await PressKeyAsync(cdp, sessionId, action.Key, cancellationToken).ConfigureAwait(false);
				break;

			case BrowserActionKind.SelectOption:
			{
				var backendNodeId = ResolveRef(action.Ref);
				var wanted = action.Text?.Trim() ?? string.Empty;
				if (wanted.Length == 0)
				{
					throw new BrowserException("action=select_option 需要 text：选项的可见文字或 value。");
				}

				(x, y) = await LocateAsync(cdp, sessionId, backendNodeId, action.Ref!.Trim(), cancellationToken).ConfigureAwait(false);
				var objectId = await ResolveObjectAsync(cdp, sessionId, backendNodeId, cancellationToken).ConfigureAwait(false)
					?? throw new BrowserException($"ref {action.Ref} 取不到对象，先重新 snapshot。");
				var outcome = await CallAsync(
					cdp, sessionId, objectId, SelectOption,
					Args(new JsonObject { ["value"] = wanted }),
					cancellationToken).ConfigureAwait(false);
				if (outcome is not JsonObject selected || !Bool(selected["ok"]))
				{
					var reason = outcome is JsonObject failed ? ReadString(failed["error"]) : null;
					throw new BrowserException($"选中 {action.Ref} 的「{wanted}」失败：{reason ?? "没有返回结果"}");
				}

				value = ReadString(selected["value"]);
				label = ReadString(selected["label"]);
				break;
			}

			case BrowserActionKind.Scroll:
			{
				if (action.Ref is { Length: > 0 })
				{
					var (_, px, py) = await ResolvePointAsync(cdp, sessionId, action.Ref, cancellationToken).ConfigureAwait(false);
					(x, y) = (px, py);
				}
				else
				{
					// 没有 ref 就在视口中心滚：贴着边缘时滚轮事件可能落到旁边的容器上。
					x = _options.ViewportWidth / 2d;
					y = _options.ViewportHeight / 2d;
				}

				await DispatchWheelAsync(cdp, sessionId, x, y, action.DeltaX, action.DeltaY, cancellationToken).ConfigureAwait(false);
				// 滚轮是异步处理的：不等一拍就读，拿到的是滚动前的位置。
				await Task.Delay(150, cancellationToken).ConfigureAwait(false);
				// 滚完读位置：模型据此判断滚够了没有，别靠猜。滚的是内层容器时 window 恒为 0，
				// 有 ref 就回读元素自身的 scrollLeft/scrollTop。
				var position = action.Ref is { Length: > 0 } refName && await ResolveObjectAsync(cdp, sessionId, ResolveRef(refName), cancellationToken).ConfigureAwait(false) is { } objectId
					? await CallAsync(cdp, sessionId, objectId, ScrollPosition, Args(), cancellationToken).ConfigureAwait(false)
					: await EvaluateAsync(cdp, sessionId, "({ x: window.scrollX, y: window.scrollY })", cancellationToken).ConfigureAwait(false);
				if (position is JsonObject point)
				{
					scrollX = Number(point["x"]);
					scrollY = Number(point["y"]);
				}

				break;
			}

			case BrowserActionKind.Wait:
			{
				var outcome = await WaitAsync(cdp, sessionId, action, cancellationToken).ConfigureAwait(false);
				settled = outcome;
				x = 0;
				y = 0;
				break;
			}

			default:
				throw new BrowserException($"未知动作：{action.Kind}。");
		}

		// 点击可能触发导航。200ms 足够让单页应用先改地址，再决定要不要等 load：
		// 普通点击只多花这 200ms，不用每次都赌一个固定超时。
		if (action.Kind is not BrowserActionKind.Wait)
		{
			await Task.Delay(200, cancellationToken).ConfigureAwait(false);
		}

		var after = await ReadLocationAsync(cdp, sessionId, cancellationToken).ConfigureAwait(false);
		var afterUrl = ToUri(after.Url);
		_url = afterUrl;
		// Uri 的 == 忽略尾斜杠与 fragment：SPA 改 hash 不算导航，页面没换，ref 也还有效。
		var navigated = afterUrl != beforeUrl;
		if (navigated)
		{
			// 先作废旧编号：新文档里它们可能指向别的节点，等页面加载完再清就晚了一步。
			// 快照状态一起丢：旧文档的行拿去 diff，新页结构相似就会被判成「未变」。
			_refs = new Dictionary<string, int>(StringComparer.Ordinal);
			_axState = null;
			await WaitForLoadAsync(cdp, sessionId, cancellationToken).ConfigureAwait(false);
			after = await ReadLocationAsync(cdp, sessionId, cancellationToken).ConfigureAwait(false);
			afterUrl = ToUri(after.Url);
			_url = afterUrl;
		}

		return new BrowserActionResult
		{
			Kind = action.Kind,
			Ref = action.Ref?.Trim(),
			X = x,
			Y = y,
			Url = afterUrl,
			Title = after.Title,
			Navigated = navigated,
			Value = value,
			Label = label,
			ScrollX = scrollX,
			ScrollY = scrollY,
			Settled = settled,
			ElapsedMs = stopwatch.Elapsed.TotalMilliseconds,
		};
	}

	// 等文档加载完用 readyState 轮询，不用 Page.loadEventFired：事件在动作之后才注册，
	// 快页面早就发完了，只能白等满一个动作预算（实测每次导航型点击 20 秒）。
	private async Task WaitForLoadAsync(CdpConnection cdp, string sessionId, CancellationToken cancellationToken)
	{
		var budget = _options.ActionTimeoutMs;
		var watch = Stopwatch.StartNew();
		while (watch.ElapsedMilliseconds < budget)
		{
			var ready = await EvaluateAsync(cdp, sessionId, "document.readyState === 'complete'", cancellationToken)
				.ConfigureAwait(false);
			if (ready is JsonValue value && value.TryGetValue<bool>(out var complete) && complete)
			{
				return;
			}

			await Task.Delay(100, cancellationToken).ConfigureAwait(false);
		}
	}

	/// <summary>轮询等待条件成立，最长 <c>timeoutMs</c> 或动作预算。</summary>
	private async Task<bool> WaitAsync(
		CdpConnection cdp,
		string sessionId,
		BrowserActionRequest action,
		CancellationToken cancellationToken)
	{
		var selector = string.IsNullOrWhiteSpace(action.Selector) ? null : action.Selector.Trim();
		var text = string.IsNullOrWhiteSpace(action.Text) ? null : action.Text;
		if (selector is null && text is null)
		{
			throw new BrowserException("action=wait 需要 selector 或 text：等什么。");
		}

		var budget = _options.ActionTimeoutMs;
		var limit = Math.Min(Math.Max(action.TimeoutMs ?? budget, Math.Min(100, budget)), budget);
		// 参数走 JSON 字面量：选择器里带引号、反斜杠也不会拼坏脚本。
		var expression =
			$"({WaitCheck})({Literal(selector)}, {Literal(text)})";
		var elapsed = Stopwatch.StartNew();
		while (true)
		{
			var verdict = await EvaluateAsync(cdp, sessionId, expression, cancellationToken).ConfigureAwait(false);
			if (Bool(verdict))
			{
				return true;
			}

			if (elapsed.ElapsedMilliseconds >= limit)
			{
				return false;
			}

			await Task.Delay(100, cancellationToken).ConfigureAwait(false);
		}
	}

	private int ResolveRef(string? reference)
	{
		var name = reference?.Trim() ?? string.Empty;
		if (name.Length == 0)
		{
			throw new BrowserException("这个动作需要 ref：先 snapshot，用元素后面的 [ref=eN]。");
		}

		if (!_refs.TryGetValue(name, out var backendNodeId))
		{
			throw new BrowserException($"ref {name} 不在当前快照里：页面可能已经变了，重新 snapshot 再试。");
		}

		return backendNodeId;
	}

	private async Task<(int BackendNodeId, double X, double Y)> ResolvePointAsync(
		CdpConnection cdp,
		string sessionId,
		string? reference,
		CancellationToken cancellationToken)
	{
		var backendNodeId = ResolveRef(reference);
		var (x, y) = await LocateAsync(cdp, sessionId, backendNodeId, reference!.Trim(), cancellationToken).ConfigureAwait(false);
		return (backendNodeId, x, y);
	}

	/// <summary>元素中心点，视口 CSS 像素。在视口外会先滚进来。</summary>
	private static async Task<(double X, double Y)> LocateAsync(
		CdpConnection cdp,
		string sessionId,
		int backendNodeId,
		string name,
		CancellationToken cancellationToken)
	{
		try
		{
			await cdp.SendAsync(
				"DOM.scrollIntoViewIfNeeded",
				new JsonObject { ["backendNodeId"] = backendNodeId },
				sessionId,
				cancellationToken).ConfigureAwait(false);
		}
		catch (BrowserException)
		{
			// 节点已经不在文档里：下面的 getContentQuads 会给出一致的结论。
		}

		// 滚动是异步生效的，紧接着取坐标会拿到滚动前的位置。
		await Task.Delay(50, cancellationToken).ConfigureAwait(false);

		JsonObject quads;
		try
		{
			quads = await cdp.SendAsync(
				"DOM.getContentQuads",
				new JsonObject { ["backendNodeId"] = backendNodeId },
				sessionId,
				cancellationToken).ConfigureAwait(false);
		}
		catch (BrowserException)
		{
			throw new BrowserException($"ref {name} 现在没有可见区域（被移除、隐藏，或整块在视口外）。重新 snapshot 再试。");
		}

		if (quads["quads"] is not JsonArray list || list.Count == 0 || list[0] is not JsonArray quad || quad.Count < 8)
		{
			throw new BrowserException($"ref {name} 没有可见区域，点不到。重新 snapshot 再试。");
		}

		double x = 0;
		double y = 0;
		for (var index = 0; index < 8; index += 2)
		{
			x += Number(quad[index]);
			y += Number(quad[index + 1]);
		}

		return (x / 4, y / 4);
	}

	private static async Task ThrowIfCoveredAsync(
		CdpConnection cdp,
		string sessionId,
		int backendNodeId,
		string name,
		double x,
		double y,
		CancellationToken cancellationToken)
	{
		var objectId = await ResolveObjectAsync(cdp, sessionId, backendNodeId, cancellationToken).ConfigureAwait(false);
		if (objectId is null)
		{
			// 拿不到对象就没法预检。坐标已经确认过在视口里，照常点。
			return;
		}

		var verdict = await CallAsync(
			cdp, sessionId, objectId, CoverageCheck,
			Args(new JsonObject { ["value"] = x }, new JsonObject { ["value"] = y }),
			cancellationToken).ConfigureAwait(false);
		if (verdict is JsonObject outcome && Bool(outcome["ok"]))
		{
			return;
		}

		var hit = verdict is JsonObject covered ? ReadString(covered["hit"]) : null;
		throw new BrowserException(
			$"ref {name} 被 {hit ?? "别的元素"} 盖住，点下去打不到它。先 snapshot 看看当前页面。");
	}

	private static async Task<string?> TypeAsync(
		CdpConnection cdp,
		string sessionId,
		int backendNodeId,
		string name,
		string text,
		bool clearFirst,
		CancellationToken cancellationToken)
	{
		try
		{
			await cdp.SendAsync(
				"DOM.focus",
				new JsonObject { ["backendNodeId"] = backendNodeId },
				sessionId,
				cancellationToken).ConfigureAwait(false);
		}
		catch (BrowserException)
		{
			throw new BrowserException($"ref {name} 不能聚焦（不是输入框或按钮）。");
		}

		var objectId = await ResolveObjectAsync(cdp, sessionId, backendNodeId, cancellationToken).ConfigureAwait(false);
		if (objectId is not null)
		{
			var focused = await CallAsync(cdp, sessionId, objectId, FocusCheck, [], cancellationToken).ConfigureAwait(false);
			if (!Bool(focused))
			{
				throw new BrowserException($"ref {name} 没有拿到焦点（不可编辑，或被别的元素占着）。");
			}
		}

		if (clearFirst)
		{
			var selected = objectId is null
				? false
				: Bool(await CallAsync(cdp, sessionId, objectId, SelectAll, [], cancellationToken).ConfigureAwait(false));
			if (!selected)
			{
				await PressKeyAsync(cdp, sessionId, "Control+A", cancellationToken).ConfigureAwait(false);
			}

			await PressKeyAsync(cdp, sessionId, "Backspace", cancellationToken).ConfigureAwait(false);
		}

		if (text.Length > 0)
		{
			// insertText 触发一次 input 事件，React/Vue 这类受控组件能收到。
			// 它不发 keydown，所以靠按键触发的自动补全不会弹：这是有意的，逐字符注入慢一个数量级。
			await cdp.SendAsync(
				"Input.insertText",
				new JsonObject { ["text"] = text },
				sessionId,
				cancellationToken).ConfigureAwait(false);
		}

		if (objectId is null)
		{
			return null;
		}

		var value = await CallAsync(cdp, sessionId, objectId, ReadValue, [], cancellationToken).ConfigureAwait(false);
		return ReadString(value);
	}

	private static async Task PressKeyAsync(
		CdpConnection cdp,
		string sessionId,
		string combination,
		CancellationToken cancellationToken)
	{
		var (modifiers, key, code, keyCode, text) = ParseKey(combination);

		// 每次事件都新开对象：SendAsync 会把参数挂进消息里，复用同一个节点会撞上「已有父节点」。
		var down = new JsonObject
		{
			// 带 text 时用 keyDown，浏览器会把它当字符输入；否则 rawKeyDown 不插字符。
			["type"] = text is null ? "rawKeyDown" : "keyDown",
			["modifiers"] = modifiers,
			["key"] = key,
			["code"] = code,
			["windowsVirtualKeyCode"] = keyCode,
			["nativeVirtualKeyCode"] = keyCode,
		};
		if (text is not null)
		{
			down["text"] = text;
		}

		await cdp.SendAsync("Input.dispatchKeyEvent", down, sessionId, cancellationToken).ConfigureAwait(false);

		await cdp.SendAsync(
			"Input.dispatchKeyEvent",
			new JsonObject
			{
				["type"] = "keyUp",
				["modifiers"] = modifiers,
				["key"] = key,
				["code"] = code,
				["windowsVirtualKeyCode"] = keyCode,
				["nativeVirtualKeyCode"] = keyCode,
			},
			sessionId,
			cancellationToken).ConfigureAwait(false);
	}

	internal static (int Modifiers, string Key, string Code, int KeyCode, string? Text) ParseKey(string combination)
	{
		var modifiers = 0;
		var rest = combination.Trim();
		// 从左往右剥修饰键：Control+Shift+A 拆成 Control、Shift 与 A。
		while (true)
		{
			var separator = rest.IndexOf('+', StringComparison.Ordinal);
			if (separator <= 0 || separator == rest.Length - 1)
			{
				break;
			}

			var bit = Modifier(rest[..separator]);
			if (bit == 0)
			{
				break;
			}

			modifiers |= bit;
			rest = rest[(separator + 1)..].Trim();
		}

		if (rest.Length == 0)
		{
			throw new BrowserException($"不认识的按键：{combination}。");
		}

		switch (rest.ToUpperInvariant())
		{
			case "ENTER" or "RETURN":
				// Chrome 靠 text 里的回车判定隐式表单提交；不带它就是一次无人理会的 keydown。
				return (modifiers, "Enter", "Enter", 13, "\r");
			case "TAB":
				return (modifiers, "Tab", "Tab", 9, null);
			case "ESCAPE" or "ESC":
				return (modifiers, "Escape", "Escape", 27, null);
			case "BACKSPACE":
				return (modifiers, "Backspace", "Backspace", 8, null);
			case "DELETE":
				return (modifiers, "Delete", "Delete", 46, null);
			case "ARROWUP" or "UP":
				return (modifiers, "ArrowUp", "ArrowUp", 38, null);
			case "ARROWDOWN" or "DOWN":
				return (modifiers, "ArrowDown", "ArrowDown", 40, null);
			case "ARROWLEFT" or "LEFT":
				return (modifiers, "ArrowLeft", "ArrowLeft", 37, null);
			case "ARROWRIGHT" or "RIGHT":
				return (modifiers, "ArrowRight", "ArrowRight", 39, null);
			case "HOME":
				return (modifiers, "Home", "Home", 36, null);
			case "END":
				return (modifiers, "End", "End", 35, null);
			case "PAGEUP":
				return (modifiers, "PageUp", "PageUp", 33, null);
			case "PAGEDOWN":
				return (modifiers, "PageDown", "PageDown", 34, null);
			case "SPACE":
				return (modifiers, " ", "Space", 32, Plain(modifiers) ? " " : null);
		}

		if (rest.Length is 2 or 3 && (rest[0] is 'f' or 'F') &&
			int.TryParse(rest[1..], out var function) && function is >= 1 and <= 12)
		{
			var code = "F" + function;
			return (modifiers, code, code, 111 + function, null);
		}

		if (rest.Length == 1 && char.IsLetter(rest[0]))
		{
			var upper = char.ToUpperInvariant(rest[0]);
			return (modifiers, rest, "Key" + upper, upper, Plain(modifiers) ? rest : null);
		}

		if (rest.Length == 1 && char.IsDigit(rest[0]))
		{
			return (modifiers, rest, "Digit" + rest, rest[0], Plain(modifiers) ? rest : null);
		}

		throw new BrowserException($"不认识的按键：{combination}。");
	}

	private static int Modifier(string name) => name.Trim().ToUpperInvariant() switch
	{
		"CTRL" or "CONTROL" => 2,
		"ALT" or "OPTION" => 1,
		"SHIFT" => 8,
		"META" or "CMD" or "COMMAND" or "SUPER" => 4,
		_ => 0,
	};

	/// <summary>Ctrl/Alt/Meta 按下时按键只做组合键，不产生字符。</summary>
	private static bool Plain(int modifiers) => (modifiers & (1 | 2 | 4)) == 0;

	private static async Task DispatchPointerAsync(
		CdpConnection cdp,
		string sessionId,
		bool press,
		double x,
		double y,
		CancellationToken cancellationToken)
	{
		await cdp.SendAsync(
			"Input.dispatchMouseEvent",
			new JsonObject
			{
				["type"] = "mouseMoved",
				["x"] = x,
				["y"] = y,
				["button"] = "none",
				["buttons"] = 0,
			},
			sessionId,
			cancellationToken).ConfigureAwait(false);

		if (!press)
		{
			return;
		}

		await cdp.SendAsync(
			"Input.dispatchMouseEvent",
			new JsonObject
			{
				["type"] = "mousePressed",
				["x"] = x,
				["y"] = y,
				["button"] = "left",
				["buttons"] = 1,
				["clickCount"] = 1,
			},
			sessionId,
			cancellationToken).ConfigureAwait(false);

		await cdp.SendAsync(
			"Input.dispatchMouseEvent",
			new JsonObject
			{
				["type"] = "mouseReleased",
				["x"] = x,
				["y"] = y,
				["button"] = "left",
				["buttons"] = 0,
				["clickCount"] = 1,
			},
			sessionId,
			cancellationToken).ConfigureAwait(false);
	}

	private static async Task DispatchWheelAsync(
		CdpConnection cdp,
		string sessionId,
		double x,
		double y,
		double deltaX,
		double deltaY,
		CancellationToken cancellationToken)
	{
		await cdp.SendAsync(
			"Input.dispatchMouseEvent",
			new JsonObject
			{
				["type"] = "mouseWheel",
				["x"] = x,
				["y"] = y,
				["deltaX"] = deltaX,
				["deltaY"] = deltaY,
			},
			sessionId,
			cancellationToken).ConfigureAwait(false);
	}

	private static async Task<string?> ResolveObjectAsync(
		CdpConnection cdp,
		string sessionId,
		int backendNodeId,
		CancellationToken cancellationToken)
	{
		var resolved = await cdp.SendAsync(
			"DOM.resolveNode",
			new JsonObject { ["backendNodeId"] = backendNodeId },
			sessionId,
			cancellationToken).ConfigureAwait(false);
		return resolved["object"] is JsonObject target && ReadString(target["objectId"]) is { Length: > 0 } objectId
			? objectId
			: null;
	}

	// 用 new JsonArray(...) 而不是集合表达式：集合表达式会落到 JsonArray.Add<T>(T)，
	// 那是 Trim/AOT 分析器标注过的重载（要把任意 T 包成 JsonValue 需要反射）。这里元素已经是 JsonNode。
	private static JsonArray Args(params JsonNode?[] items) => new(items);

	private static async Task<JsonNode?> CallAsync(
		CdpConnection cdp,
		string sessionId,
		string objectId,
		string functionDeclaration,
		JsonArray arguments,
		CancellationToken cancellationToken)
	{
		var result = await cdp.SendAsync(
			"Runtime.callFunctionOn",
			new JsonObject
			{
				["objectId"] = objectId,
				["functionDeclaration"] = functionDeclaration,
				["arguments"] = arguments,
				["returnByValue"] = true,
			},
			sessionId,
			cancellationToken).ConfigureAwait(false);
		return ReadScriptResult(result);
	}

	private static async Task<JsonNode?> EvaluateAsync(
		CdpConnection cdp,
		string sessionId,
		string expression,
		CancellationToken cancellationToken)
	{
		var result = await cdp.SendAsync(
			"Runtime.evaluate",
			new JsonObject
			{
				["expression"] = expression,
				["returnByValue"] = true,
				["awaitPromise"] = true,
			},
			sessionId,
			cancellationToken).ConfigureAwait(false);
		return ReadScriptResult(result);
	}

	// 把页面里的异常原样报出来：静默返回 undefined 会变成「条件一直不成立」，查起来很费劲。
	private static JsonNode? ReadScriptResult(JsonObject result)
	{
		if (result["exceptionDetails"] is JsonObject details)
		{
			var description = details["exception"] is JsonObject error ? ReadString(error["description"]) : null;
			throw new BrowserException($"页面脚本执行失败：{description ?? ReadString(details["text"]) ?? "未知错误"}");
		}

		return result["result"] is JsonObject payload ? payload["value"] : null;
	}

	private static string Literal(string? value) =>
		value is null ? "null" : JsonValue.Create(value)!.ToJsonString();

	private static double Number(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<double>(out var number) ? number : 0;


	private static bool Bool(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
