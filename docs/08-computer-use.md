# 桌面操作（builtin:computer）

`computer_read` 读桌面（无障碍树或截图），`computer_act` 点、拖、打字、按键、滚动。默认关闭，打开方式：

```sh
pi -e builtin:computer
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

带 `[ref=eN]` 的是能操作的元素，后面的括号是它的屏幕坐标，`{active}` 是当前活动窗口，`{focused}` 是键盘焦点所在的控件。`computer_act` 的 `click` 与 `type` 收 ref：走 AT-SPI 的 `Action.DoAction` 与 `EditableText.SetTextContents`，不依赖元素此刻在最上层，也不会因为坐标换算点偏一格。

树从 accessibility bus 读（`org.a11y.atspi.Registry` 的根往下）。无障碍关着时先把它打开，否则多数应用根本不注册树。几个实现细节：

- **名字用单属性 `Get`，不用 `GetAll`。** Qt 的 AT-SPI 桥对 `GetAll` 回 `UnknownInterface`，gdbus 直接调也一样；`Get` 正常。
- **每个节点的三次调用分开降级。** 一个应用缺某个接口不该让整棵子树消失，尤其 `GetChildren` 失败会连子节点都没有。
- **只看看得见的。** 每个候选节点查一次 `GetState`，`SHOWING` 与 `VISIBLE` 都没有的不出行——桌面树里一半以上是滚出视口或折叠起来的元素。
- **焦点只在活动窗口里算。** 后台窗口里的控件也常带 `FOCUSED` 位（Qt 尤其明显），只认活动窗口子树里的那个，否则整份树都是 `{focused}`。
- **预算**：800 个节点、每应用 200 个、48k 字符、6 秒。按应用封顶是因为一个文件网格能吃掉整份预算，让其余窗口一个都看不见。实测 25 个应用里 5 个有可见内容、310 个 ref、387 行 21k 字符、约 1.2 秒。
- **跨进程**：节点分散在各应用的连接上，所有调用都是 D-Bus 往返。同一个节点的四条查询并发发出，否则一棵 800 节点的树要两秒多。

Windows 与 macOS 没有接入无障碍 API（UIA / AXUIElement），`snapshot` 在那里退回截图并说明原因。

## 坐标

坐标是**截图里的像素**，永远是模型看到的那张图的坐标。图片被缩放时由会话层换算回屏幕像素，模型不用乘比例：让它自己乘，忘一次就点偏十几个控件。

三条硬规则：

- 没有截图就不许动坐标。`computer_act` 在 `_shownWidth` 还是 0 时直接拒绝，提示先 `computer_read`。
- 越界只报错不夹取。夹回边界会静默点到旁边的控件，比报错更糟。
- 缩放发生在截图之后、编码之前（`ComputerOptions.MaxLongEdge`，长边上限 1600）；`Images.AutoResize` 关掉时也照做，因为这一步决定模型看到多大的图。
- 放大图不改变坐标基准。`screenshot ref=e5` 只把那张图裁小，`computer_act` 的坐标仍是整屏像素；工具结果里写明这一点，否则模型会拿放大图里的相对坐标去点。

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

## 各平台的坑

**Wayland 下打中文要过剪贴板。** `/dev/uinput` 只能发键码，发不了字符，所以 `type` 遇到非 ASCII（或换行、制表）时改成「写剪贴板 + Ctrl+V」。写剪贴板走 KDE 的 `org.kde.klipper.klipper.setClipboardContents`，纯 D-Bus 调用，不开子进程。GNOME 没有这个接口，那时报错让用户装 wl-clipboard，而不是静默失败。粘完要等 60 毫秒让剪贴板落地，紧接着发 Ctrl+V 会读到旧内容。

**portal 截图是文件。** portal 把 PNG 写到临时目录再把 `file://` 递回来，读完就删。授权被拒时 portal 回错误码 1 或 2，工具把它翻译成中文。`interactive=false`：模型点不了「允许」，弹窗只会卡到超时。

**X11 的键码依赖键盘布局。** ASCII 字符经 `XKeysymToKeycode` 查当前布局，查不到就报错。非 ASCII 走临时键位：找一个 level 0 与 level 1 都为空的键码，用 `XChangeKeyboardMapping` 映射成 `0x01000000 | 码点` 的 Unicode keysym，发一次键再恢复。改 keymap 会广播 `MappingNotify`，映射与恢复都在同一把锁里做完。XWayland 下这只对 X11 应用有效，原生 Wayland 应用走的是自己的键盘状态。

**Windows 多显示器按虚拟桌面坐标。** 绝对移动带 `MOUSEEVENTF_VIRTUALDESK`，坐标原点在虚拟桌面左上角，可能是负数。文本走 `KEYEVENTF_UNICODE`，不依赖键盘布局，中文可以打。

**macOS 用 `CGRectInfinite` 抓所有显示器。** `CGWindowListCreateImage` 传无限矩形让系统自己拼整块桌面，副屏在主屏左边时图像原点对应负坐标，与 `CGEvent` 的全局坐标一致。截图先检查 `CGPreflightScreenCaptureAccess()`，没权限时直接说清楚去哪开，而不是返回一张全黑的图。

## 验证状态

- 无障碍树在本机实测：25 个应用、518 个 ref、Dolphin 的文件网格与按钮都带名字与坐标。

- Linux X11 与 Linux Wayland 都在本机实测：截图尺寸正确、`XTEST` 与 uinput 移动指针后回读位置一致。
- 缩放换算实测：1920x1080 屏缩到 1600x900，动作给 (800, 400) 落到屏幕 (960, 480)，与 `xdotool` 回读一致。
- Wayland 打中文真机验证过：真实 KDE 会话里写剪贴板、uinput 发 Ctrl+V，Tk 输入框收到「中文粘贴测试」。这条测试会往桌面注入按键，默认跳过，设 `PI_COMPUTER_PASTE_TEST=1` 才跑。
- Windows 与 macOS 的代码只保证编译通过，**没有在真机上跑过**。P/Invoke 签名与结构布局是对着官方文档写的，第一次实机运行时最可能出问题的地方是会崩或返回 0，而不是悄悄错位。

## 未做

- Windows 的 UI Automation 与 macOS 的 AXUIElement 元素树。Linux 已有，另两个平台还只能靠像素。
- Windows 与 macOS 的窗口级截图。Linux 用 `screenshot ref=<frame 的编号>` 就能截单个窗口；另两个平台还没有按标题枚举窗口的入口，只能截全桌面再让模型自己看。
- GNOME 的剪贴板：没有 klipper 那样的 D-Bus 接口，只能提示装 wl-clipboard。
- 拖拽的多段路径、右键菜单专用动作、双击间隔配置。
