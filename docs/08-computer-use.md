# 桌面操作（builtin:computer-user）

`computer_read` 读桌面（无障碍树或截图），`computer_act` 点、拖、打字、按键、滚动。默认关闭，打开方式：

```sh
pi -e builtin:computer-user
```

或在设置页「扩展」里打开 `computer`。工具分成两个是因为计划模式按工具名放行：计划只能看屏幕，不能动鼠标。

## 为什么不调外部程序

现有方案基本都在调子进程：`xdotool` 只有 X11；`ydotool`/`wtype` 要常驻 daemon；`kwin-mcp` 是 Python + PyGObject；`computer-use-linux` 是 Rust 二进制 + npm 包装。PiWeft 的 NativeAOT 单文件分发装不了这些，也没法保证它们跟随系统更新。这里全部落到系统接口：P/Invoke 调 Xlib、Win32、Quartz，`/dev/uinput` 用 ioctl 读写，Wayland 截图走 D-Bus 找 xdg-desktop-portal。

唯一新增的依赖是 `Tmds.DBus.Protocol`，用于和 portal 通话；版本跟随 `external/MewUI` 已选的 0.94.2，没有引入第二个 D-Bus 实现。

## 平台矩阵

| 平台 | 截图 | 输入 | 需要的权限 |
| --- | --- | --- | --- |
| Linux · X11 | `XGetImage` 抓 root 窗口 | `XTEST`（libXtst） | 无 |
| Linux · Wayland | portal `Screenshot`，返回临时 PNG | `/dev/uinput` 虚拟设备 | `/dev/uinput` 可写（通常在 `input` 组）；首次截图 portal 可能弹一次授权 |
| Windows | `BitBlt` 抓虚拟桌面 | `SendInput` | 无（目标进程权限更高时会被 UIPI 拒） |
| macOS | `CGWindowListCreateImage` 抓所有显示器 | `CGEvent` | 屏幕录制、辅助功能 |

会话层按环境挑后端：有 `WAYLAND_DISPLAY` 就用 Wayland，否则看 `DISPLAY` 用 X11，再否则 Windows/macOS。都没有时工具直接报「没有可用的桌面后端」。

元素树（`snapshot`）只有 Linux 有，另外两个平台退回截图。

Wayland 下不走 X11 路径：XWayland 的 root 窗口只包含 XWayland 应用，原生 Wayland 窗口截出来是空白，模型会以为屏幕是空的。

## 元素树（Linux）

`computer_read` 默认 `action=snapshot`，返回无障碍树，一行一个元素：

```
# dolphin
- frame "tools — Dolphin"
  - layered pane "位置视图"
    - push button "关闭(C)" [ref=e1]
    - combo box "通配符模式" [ref=e7]
    - list "MVL"
      - list item "Export" [ref=e9] (276, -149 183x181)
```

两个应用同名（同名进程，或者都拿不到名字）时头里加序号：`# dolphin`、`# dolphin (2)`。不加的话它们会被合并成一组，而 `applications` 计数仍是两个。

带 `[ref=eN]` 的是能操作的元素，后面的括号是它的屏幕坐标，`{active}` 是当前活动窗口，`{focused}` 是键盘焦点所在的控件。`computer_act` 的 `click` 与 `type` 收 ref：走 AT-SPI 的 `Action.DoAction` 与 `EditableText.SetTextContents`，不依赖元素此刻在最上层，也不会因为坐标换算点偏一格。

树从 accessibility bus 读（`org.a11y.atspi.Registry` 的根往下）。无障碍关着时先把它打开，否则多数应用根本不注册树。几个实现细节：

- **名字用单属性 `Get`，不用 `GetAll`。** Qt 的 AT-SPI 桥对 `GetAll` 回 `UnknownInterface`，gdbus 直接调也一样；`Get` 正常。
- **每个节点的三次调用分开降级。** 一个应用缺某个接口不该让整棵子树消失，尤其 `GetChildren` 失败会连子节点都没有。
- **只看看得见的。** 每个候选节点查一次 `GetState`，`SHOWING` 与 `VISIBLE` 都没有的不出行——桌面树里一半以上是滚出视口或折叠起来的元素。
- **焦点只在活动窗口里算。** 后台窗口里的控件也常带 `FOCUSED` 位（Qt 尤其明显），只认活动窗口子树里的那个，否则整份树都是 `{focused}`。
- **预算**：800 个节点、每应用 200 个、48k 字符、6 秒。按应用封顶是因为一个文件网格能吃掉整份预算，让其余窗口一个都看不见。实测 25 个应用里 301 个 ref、21k 字符，抓树 774 ms，渲染 2 ms。成本几乎全在跨进程往返，所以每节点的五条查询（子节点、角色、名字、状态、范围）一起发出去，各自降级。
- **跨进程**：节点分散在各应用的连接上，所有调用都是 D-Bus 往返。同一个节点的四条查询并发发出，否则一棵 800 节点的树要两秒多。

### 连续两次读只回变化

桌面反复看同一屏时，第二次起只输出变化的行，头里报 `N changed, M unchanged since the last read`：

```
# 3 application(s), 285 element(s) with refs, 2 changed, 283 unchanged since the last read
(1 element(s) from the last read are gone)
Rows that did not change are left out: a control that is not listed either did not change or is gone.
# konsole
  - text "…"
```

消失的控件单独报一行。它的 `ref` 在消失期间点不到（元素表里已经没有它），但编号不销毁：同一路径的控件回来时还是原来那个号。

没消失、只是没变的那批，`ref` 照旧能用：编号按节点的 `bus + path` 分配并跨读取保留，新出现的才拿新号。元素列表里保留全部可操作元素，包括这轮没输出的那些，所以 `computer_act` 用旧编号照样定位得到。

有三处细节：

- **整行参与比较，坐标也算。** 窗口被拖动后模型手里的旧坐标会点偏，这一行必须重新给出来。桌子静止时 diff 依然全免；拖动一次就整屏重发一遍，这是正确性换来的代价。
- **行内容按 `role`、`name`、`{active}`、`{focused}`、`[ref]`、坐标比对。** 控件文字变了、焦点移了、窗口切了、编号变了，都会重新给出那一行。
- **省略标题行时，第一个变化行会把 `# 应用名` 带回来。** 窗口的 frame 行通常不变，若只输出按钮行，模型会把它算到上一个应用名下。

实测：25 个应用、285 个元素、17,292 字符的桌面，静止时再读一次输出 **0 字符**，标 285 行未变（真机 KDE 会话）。动画时钟、光标这类每帧都变的东西会让对应行持续出现，这属于正常——它们确实变了。

编号表超过 4000 项时清掉这轮没出现的键，否则长会话会一直累加。

Windows 与 macOS 没有接入无障碍 API（UIA / AXUIElement），`snapshot` 在那里退回截图并说明原因。

## 坐标

坐标是**截图里的像素**，永远是模型看到的那张图的坐标。图片被缩放时由会话层换算回屏幕像素，模型不用乘比例：让它自己乘，忘一次就点偏十几个控件。

三条硬规则：

- 没有截图就不许动坐标。`computer_act` 在 `_shownWidth` 还是 0 时直接拒绝，提示先 `computer_read`。
- 越界只报错不夹取。夹回边界会静默点到旁边的控件，比报错更糟。
- 缩放发生在截图之后、编码之前（`ComputerOptions.MaxLongEdge`，取 1600 与模型 `inputLimits.images.resize` 的较小值）；`Images.AutoResize` 关掉时也照做，因为这一步决定模型看到多大的图。缩一次就够，缩两次只会让文字更糊。
- 放大图不改变坐标基准。`screenshot ref=e5` 只把那张图裁小，`computer_act` 的坐标仍是整屏像素；工具结果里写明这一点，否则模型会拿放大图里的相对坐标去点。
- 树的坐标跟着截图缩。AT-SPI 报的是屏幕物理像素，截图缩到 1600 后两者差一个比例，所以渲染树时按 `_shownWidth / _screenWidth` 一起缩，模型抄下来的数字直接能用。
- 只有树快照也能动坐标。`snapshot` 之后会话用树里最大的右下角当屏幕上界，不逼模型先截一张图；树的坐标本来就是屏幕像素，直通。
- 模型最终看到的尺寸说了算。图交给模型前 pipeline 还会按模型上限缩一次，缩完的宽高回写会话（`AdjustViewSize`），坐标按那张图换算。

## 配置

八个数都有默认值，最常改的是截图长边。写进 `settings.json` 的 `computer` 块，或改「设置 → Agent 设置 → 桌面操作」：

| 键 | 默认 | 范围 | 作用 |
| --- | --- | --- | --- |
| `maxLongEdge` | 1600 | 320–7680 | 截图长边；实际还与模型 `inputLimits.images.resize` 取小 |
| `settleMs` | 120 | 0–5000 | 动作之后等界面稳定的毫秒数 |
| `screenshotMaxPngBytes` | 524288 | 16384–67108864 | PNG 超过这个字节数就改发 JPEG |
| `screenshotQuality` | 90 | 1–100 | 回退到 JPEG 时的质量 |
| `actionTimeoutMs` | 20000 | 500–600000 | 单次动作的总预算 |
| `treeMaxNodes` | 800 | 1–100000 | 无障碍树最多输出多少节点 |
| `treeMaxDepth` | 12 | 1–64 | 树相对应用根最多往下走几层 |
| `treePerAppNodes` | 200 | 1–100000 | 单个应用最多输出多少节点 |
| `treeMaxChars` | 48000 | 1000–1000000 | 树文本的字符上限 |
| `treeBudgetMs` | 6000 | 1000–60000 | 抓整棵树的时间上限 |

读侧越界夹到范围内、非正数当没配；写侧只保留偏离默认的键，等于默认就在文件里删掉。项目层逐键覆盖全局层。

小图用 PNG，超过 `screenshotMaxPngBytes` 才改发 JPEG：文本界面两者体积相当且 PNG 无损，但游戏画面、照片、视频帧按 PNG 存能到 JPEG 的六七倍。一次会话里十几张这样的图会叠进同一个请求体，网关按字节数卡上限（实测 20,005,269 > 16,777,216 被拒），截图就再也发不出去。一轮里 12 张 1600×900 的游戏截图，PNG 合计 18.5 MiB base64，换成 JPEG q90 后约 10.9 MiB；把 `maxLongEdge` 降到 1200 还能再减一半。

`settings.images.maxRequestBytes` 还有一层兜底：一次请求里图片 base64 合计超过 8 MiB 时，从最旧的开始把原图写进 `<agentDir>/attachments/`，上下文换成 `(image omitted: saved to <路径>)`。截图不再需要靠少发几张来腾空间。

## 动作

| action | 参数 | 行为 |
| --- | --- | --- |
| `screenshot` | 无，或 `ref` | 整屏截图；带 `ref` 就裁到那个元素，用来细看一个窗口、按钮或一段文字 |
| `click` | `ref`，或 `x` `y` `button` `clicks` | 有 ref 走无障碍动作；否则先移动再按下抬起，`clicks` 最多 3 次 |
| `move` | `x` `y` | 只移动指针 |
| `drag` | `x` `y` `toX` `toY` | 按下后按 10 步插值移动到终点再抬起 |
| `type` | `ref` 或裸 `text` | 有 ref 用 `SetTextContents` 整段替换；否则发给当前焦点控件 |
| `set_value` | `ref` `value` | 滑块、微调框、进度这类带 `Value` 接口的元素直接设值 |
| `key` | `key` | 单键或组合键，如 `Enter`、`Ctrl+S` |
| `scroll` | `deltaY` | 正数向下，按 100 像素一格折算 |

`computer_act` 默认动作后**不**截图；传 `screenshot=true` 才多返回一张图。多数流程是「看 → 动一次 → 再看」，自动截图会让每步都多一份图片成本。

带 `ref` 的动作先直接调元素的默认动作，失败才给焦点重试。多数控件不需要前台焦点，先抢焦点会把用户正在用的窗口切走。坐标动作没有这层保护：它打到指针下面的窗口，可能不是你想要的那个。

`type` 在 Wayland 走剪贴板时会先记下原来的文本，粘完 200 毫秒再写回去。借了用户的剪贴板就得还；原内容是图片之类非文本时读回来是空串，这种情况不还原，免得把图片顶掉。多数流程是「看 → 动一次 → 再看」，自动截图会让每步都多一份图片成本。

## 各平台的坑

**uinput 的鼠标按钮要单独开 keybit。** 普通键码在 256 以下，鼠标按钮是 272–274（`BTN_LEFT` 起）。按钮位没打开时，内核的 `input_get_disposition` 会把整个 `EV_KEY` 丢掉：光标能动，永远按不下。

**Wayland 下打中文要过剪贴板。** `/dev/uinput` 只能发键码，发不了字符，所以 `type` 遇到非 ASCII（或换行、制表）时改成「写剪贴板 + Ctrl+V」。写剪贴板走 KDE 的 `org.kde.klipper.klipper.setClipboardContents`，纯 D-Bus 调用，不开子进程。GNOME 没有这个接口，那时报错让用户装 wl-clipboard，而不是静默失败。粘完要等 60 毫秒让剪贴板落地，紧接着发 Ctrl+V 会读到旧内容；之后还要等 200 毫秒让目标应用把数据取走，才轮到把原来的剪贴板内容写回去。

**portal 截图是文件。** portal 把 PNG 写到临时目录再把 `file://` 递回来，读完就删。授权被拒时 portal 回错误码 1 或 2，工具把它翻译成中文。`interactive=false`：模型点不了「允许」，弹窗只会卡到超时。

**X11 的键码依赖键盘布局。** ASCII 字符经 `XKeysymToKeycode` 查当前布局，查不到就报错。非 ASCII 走临时键位：找一个 level 0 与 level 1 都为空的键码，用 `XChangeKeyboardMapping` 映射成 `0x01000000 | 码点` 的 Unicode keysym，发一次键再恢复。改 keymap 会广播 `MappingNotify`，映射与恢复都在同一把锁里做完。XWayland 下这只对 X11 应用有效，原生 Wayland 应用走的是自己的键盘状态。

**Windows 的 Unicode 输入必须带 `KEYEVENTF_UNICODE`。** 只填 `wScan` 时 `SendInput` 把它当硬件扫描码解释，打字变成乱码或什么都不发生，工具却照样回「Typed」。滚轮方向也要翻：`mouseData` 为正表示向前滚，契约里正数是向下。`GetDIBits` 要求位图不在任何 DC 里，取像素前先把原对象选回去。

**Windows 多显示器按虚拟桌面坐标。** 绝对移动带 `MOUSEEVENTF_VIRTUALDESK`，坐标原点在虚拟桌面左上角，可能是负数。文本走 `KEYEVENTF_UNICODE`，不依赖键盘布局，中文可以打。

**macOS 截图按「点」算，不按物理像素。** `CGGetActiveDisplayList` + `CGDisplayBounds` 算出所有显示器的并集，用这个矩形配 `kCGWindowImageNominalResolution` 截图：图像一像素等于一点，正好等于 `CGEvent` 的坐标单位。用 `BestResolution` 会拿到 Retina 的物理像素，模型量出的坐标当点发出去会缩到左上四分之一。副屏在主屏左边时并集原点是负的，事件坐标加上这个原点才是全局坐标，回读光标时再减回来。

**macOS 注入前先查权限。** `CGPreflightScreenCaptureAccess()` 管截图，`AXIsProcessTrusted()` 管注入。没有辅助功能权限时 `CGEventCreate*` 照样成功、`CGEventPost` 静默丢弃，只有预检能把这件事说清楚。`CFRelease(NULL)` 会直接崩，错误路径上别踩。双击要设 `kCGMouseEventClickState`，否则 Finder 只当两次独立单击；`type` 按 rune 发整个代理对，拆成两个码元会得到两个半字符。

## 验证状态

- 无障碍树在本机实测：25 个应用、518 个 ref、Dolphin 的文件网格与按钮都带名字与坐标。

- Linux X11 与 Linux Wayland 都在本机实测：截图尺寸正确、`XTEST` 与 uinput 移动指针后回读位置一致。
- 缩放换算实测：1920x1080 屏缩到 1600x900，动作给 (800, 400) 落到屏幕 (960, 480)，与 `xdotool` 回读一致。
- Wayland 打中文真机验证过：真实 KDE 会话里写剪贴板、uinput 发 Ctrl+V，Tk 输入框收到「中文粘贴测试」。这条测试会往桌面注入按键，默认跳过，设 `PI_COMPUTER_PASTE_TEST=1` 才跑。
- 像素转换实测：1920×1080 逐点转 RGBA，字节重排快路径 9.2 ms，掩码解码路径 101 ms。两条路径都有单测，大端与 RGB565 也覆盖。
- Windows 与 macOS 的代码只保证编译通过，**没有在真机上跑过**。P/Invoke 签名与结构布局是对着官方文档写的，第一次实机运行时最可能出问题的地方是会崩或返回 0，而不是悄悄错位。

## 与 deepseek-harness cua 的对照

`packages/experimental/cua`（含 `cua-macos`、`cua-windows` 两个原生提供者）是目前读到最完整的一份实现，比我们这套细。以下几条看过但没抄，连同原因：

| 它们有 | 这里为什么不做 |
| --- | --- |
| 相对坐标 `relative: true`，0–999 千分比 | 我们需要「模型看到的图」与坐标同尺度，`ToScreen` 已经按展示尺寸换算。再加一层千分比只会多一个易错的口径 |
| `getAccessibilityTree({ showDiff })` 只返回变化的子树 | 收益最大但成本也最大：要稳定的节点身份（AT-SPI 的 `bus + path` 可以）、上一份树缓存、diff 渲染。当前 310 个 ref / 21k 字符一次全量，先记着 |
| `toggleMouse` 跨调用按住、`holdMs` 长按 | `drag` 已经覆盖「按住并移动」；跨调用的按住状态要处理清理与提醒，Multi-turn 状态不值得为少见场景引入 |
| `WINDOW_OBSCURED`：点位被别的窗口盖住时拒绝并给出替代路径 | 浏览器侧有 `elementFromPoint` 那套，桌面侧要读窗口栈（X11 `XQueryTree` 可以，Wayland 没有对应物）。先靠 `ref` 优先的指引绕开 |
| 应用级 consent（每个应用单独授权、按会话持久化、可撤销） | 任何应用都能操作，没有白名单；加一层授权是一整块产品功能，不在当前范围 |
| `SESSION_LOCKED` 锁屏检测 | 锁屏时坐标动作会打到锁屏界面。Linux 可以读 logind 的 `LockedHint`，但要拿到 session path 才准，还没做 |
| `hasUnreadableElements` 标记 | 我们读失败的节点直接跳过，不报告。加计数要改所有 `Safe*` 的返回路径，收益是一句提示 |

抄了的两条已经在上面：`invoke` 不抢焦点、粘贴后还原剪贴板。

## 未做

- Windows 的 UI Automation 与 macOS 的 AXUIElement 元素树。Linux 已有，另两个平台还只能靠像素。
- Windows 与 macOS 的窗口级截图。Linux 用 `screenshot ref=<frame 的编号>` 就能截单个窗口；另两个平台还没有按标题枚举窗口的入口，只能截全桌面再让模型自己看。
- GNOME 的剪贴板：没有 klipper 那样的 D-Bus 接口，只能提示装 wl-clipboard。
- 拖拽的多段路径、右键菜单专用动作、双击间隔配置。
