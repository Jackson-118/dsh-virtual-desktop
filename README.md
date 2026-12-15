# dsh-virtual-desktop

DSH（DeepSeek Harness）的「第二块屏幕」：用 Windows 自己的**子会话**（`ConnectToChildSession`）开出第二个桌面——同一块磁盘、同一套已装软件、同一批原位图标、同一套用户配置。画面由本机 RDP 控件 `MsTscAx` 实时渲染，鼠标键盘直接进子会话，主桌面照样能切回来。

- 仓库：<https://github.com/Jackson-118/dsh-virtual-desktop>
- 版本：`0.5.22`（宿主 `0.5.22f58`）· License：MIT

## 特性一览

- **真子会话**，不是沙盒、不是虚拟机、不是自绘的假图标层；子会话里跑的是你 C 盘上的程序，桌面图标位置和主屏一致。
- **窗口自适应**：子会话桌面默认跟随主屏分辨率（如 1920×1080），窗口只做等比缩放——小屏 320×180，大窗默认 640×360（16:9，可自由拉伸），不会让 Windows 把图标重排。
- **圆点开关**：DSH 顶栏「更多操作」左边的小圆点控制虚拟桌面的显示/隐藏（灰=显示中，绿=已隐藏）。
- **系统键隔离**：大窗在前台时，Win / Alt+Tab / Alt+F4 等组合键只进子会话，不触发本机开始菜单/任务切换。
- **AI 自动化工具集 `vd_*`**：截屏、移动、点击、双击、滚动、输入文本、组合键——只在隔离子会话里生效，不碰你的真实电脑。
- **虚拟鼠标光标动画**：AI 调 `vd_move / vd_click / vd_scroll` 时，虚拟桌面窗口里会画出平滑移动的实心箭头（用户 `.cur` 素材，默认蓝色）、淡涟漪、滚动箭头。
- **单例占用锁**：同一时间虚拟桌面只归一个对话占用；可随时强制关闭释放。

## 安装

当前以**本地插件目录**形式使用（npm 尚未发布）：

1. 把本仓库放到 DSH 桌面版 profile 下，目录名保持 `@manbaout-08/dsh-virtual-desktop`：

   ```
   %USERPROFILE%\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop
   ```

2. 确认 `tools\` 里带有可执行文件：`dsvd.exe`（宿主）、`guestkey.exe`（子会话输入代理）、`credwpf.exe`（登录框）、`layout.exe`（备用图标布局工具）、`dsh.ico`（**f58 起宿主不再使用**，文件保留只为回滚）。
3. 重启 DSH（或在插件页启用/重载）。打开「设置（Ctrl+,）→ 左栏底部 → 虚拟桌面」。

> 环境：Windows 10/11 x64；编译脚本使用系统自带的 .NET Framework 4.x `csc.exe`，运行时不需要额外装依赖。
>
> 说明：GitHub 账号已由 `manbaout-08` 改名为 `Jackson-118`，仓库与作者信息已同步；npm 账号与包作用域仍是 `@manbaout-08`（插件目录、已装记录都绑定这个包名，**不要改 `package.json` 的 name**）。

## 快速开始

1. DSH 左下角齿轮（或 `Ctrl+,`）→ 设置 → 左栏最下面一页「虚拟桌面」→ 点「打开虚拟桌面」。
2. 第一次会让你输一次**开机密码**（弹 WPF 登录框，输错原地红字提示；叉掉就是「用户未认证」，下次再点会重新问）。密码校验通过后写入 Windows 凭据管理器（`TERMSRV/localhost`），之后自动进。
3. 连接成功后默认出现 **320×180 圆角无边框小屏**，贴在 DSH 对话区右下：
   - 鼠标移上去，右上角浮出两个白色线条图标按钮：`✕` 收起（圆点变绿，连接保持）、`⤢` 放大成大窗口。
   - 小屏完全绑在 DSH 主窗里，拖 DSH 它跟随，不会跑出屏幕。
4. 大窗（默认 640×360，可拖拽缩放、拉过的大小本轮记住）：
   - 右上角 `✕` 是**缩回小屏**（不是真关），标题栏双击也能缩回；真关闭在设置里点「关闭」。
   - 小→大、大→小都有快照缩放动画；放大结束时大窗标题栏以约 140ms 的"卷帘"摊开出现。
5. 设置页下半部分是性能选项：画质（高清/均衡/流畅）、进程优先级、窗口模式（窗口/全屏），点「应用」重启宿主生效。

## 交互规则（f58 当前行为）

### 圆点（顶栏「更多操作 ⋮」左边）

| 圆点 | 含义 | 悬停提示 | 点击行为 |
| --- | --- | --- | --- |
| **灰** `#c6c9d0` | 虚拟桌面开着（显示中） | 隐藏虚拟桌面 | 收起窗口（不断连、不退出） |
| **绿** `#25b06c` | 已隐藏 / 没有窗口 | 打开虚拟桌面 | 显示窗口（或打开） |
| 绿 + 设置面板开着（小屏模式） | 小窗被设置临时"停靠"隐藏 | 虚拟桌面已随设置隐藏 | 只弹提示「先关掉设置面板，再打开虚拟桌面」，不发请求 |
| 红 | 被**别的对话**占用 | 占用提示 | 只提示，不动作 |

- 新进 DSH 时**不显示**圆点；第一次从设置里打开虚拟桌面后才通过揭示动画出现。
- **打开 DSH 右侧边栏时圆点直接隐藏**（不移动、不悬浮）；关掉侧栏回到 ⋮ 左边。
- 圆点会避让顶栏的后台任务标签/其它小元素，不会压住它们；描准点差 ≤ 1px 时量化 + 滞回，不会抖。有「后台任务 N」胶囊时圆点**紧贴胶囊左缘**（净空 10px、同排垂直居中），胶囊消失回到原锚点（⋮ / 会话面板左边）；f57 起落位一律以**可见胶囊本体**（`bHt3XG_trigger` 按钮）为准，不再被胶囊内部文本节点或外层容器推远。
- 真关闭（设置里「关闭」）会清掉 `dot-armed.flag`，圆点消失；下次新进 DSH 回到「关闭 + 无圆点」。

### 设置面板与虚拟桌面互斥

- **小屏模式（mini）+ 设置开着**：小屏被停靠到屏外（保持连接、不 `SW_HIDE`），圆点**保持可见且为绿色**、提示「虚拟桌面已随设置隐藏」；关掉设置后小屏恢复，圆点转灰。
- **窗口模式（big）+ 设置开着**：大窗**不隐藏、不消失**，任务栏按钮保留（visible + 不透明），而且**层级与「设置没开」时完全一样**——不压到 DSH 后面、不抬到 DSH 上面、不 `SW_HIDE`（f57，取代 f56 的"退到 DSH 正后方"与 f53 的"抬到 DSH 之上"）。打开/关闭设置都不会改变大窗的 z 序、位置和焦点。**全屏模式（full）**同样只保证可见 + 不透明（无 z 序改动）。
- 设置面板开着时，键盘不转发进虚拟桌面（你在设置里打字）；关闭设置后自动恢复。

### 页面归属与占用锁

- 离开对话页（例如切到插件市场、设置等非对话页）→ 小屏自动停靠到屏外、圆点隐藏；回到对话页自动恢复。DSH 最小化不算离开。
- 虚拟桌面的占用锁记录在 `%TEMP%\vd\owner.json`，属于打开它的那个对话（`convId`）。别的对话再打开会被拒绝；任何对话都可以在设置里点「强制关闭虚拟桌面」来释放占用锁（兜底）。

### 系统键转发

- 大窗在前台时按 **Win / Alt+Tab / Alt+F4** 等组合键，由子会话里的 `guestkey.exe` 注入，本机开始菜单/任务切换不响应；点回本机后立即恢复本机。
- `guestkey.exe` 在子会话登录后自动运行（启动文件夹），版本戳 `f43-killapps`。
- 关闭虚拟桌面时宿主会向子会话发 `KILLAPPS`，按**白名单「宁漏勿杀」**清理 AI 打开的进程后再断连。

## 给 AI 用：`vd_*` 自动化工具

插件向 DSH 注册了 10 个工具。AI 在对话里调用它们，操作只发生在**隔离的虚拟桌面子会话**里，你真实电脑的鼠标键盘不受影响：

| 工具 | 作用 | 参数 |
| --- | --- | --- |
| `vd_status` | 查询状态（是否认证/运行/已连接、分辨率、占用锁） | — |
| `vd_open` | 打开虚拟桌面（未认证先弹一次登录框） | `reason?` |
| `vd_close` | 关闭虚拟桌面并释放占用锁 | — |
| `vd_configure` | 调画质/优先级/窗口模式/分辨率并重启宿主 | `quality`, `priority`, `windowMode`, `width`, `height`, `restart` |
| `vd_screen` | 截取虚拟桌面画面为 JPEG，返回文件路径与**桌面分辨率** | — |
| `vd_move` | 把子会话光标移到 (x, y)，不点击 | `x`, `y` |
| `vd_click` | 在 (x, y) 点击；支持左/右/中/双击 | `x`, `y`, `button`(left/right/middle/double), `count`(1~3) |
| `vd_scroll` | 在 (x, y) 滚动滚轮（正=向上，负=向下） | `x`, `y`, `delta` |
| `vd_type` | 向子会话当前焦点窗口输入文本（换行→Enter） | `text` |
| `vd_hotkey` | 在子会话里按组合键（如 `ctrl+shift+esc`、`win+r`） | `keys` |

**坐标约定**：`x/y` 一律是**子会话桌面像素**，原点在桌面左上角，取值范围 `0..width-1 / 0..height-1`；`width/height` 取 `vd_screen` 返回的桌面分辨率（默认 1920×1080）。小屏截图是缩略图，按比例换算回桌面像素再调用。

**给 AI 的一句话**（可直接复制）：

> 请只用 `vd_*` 系列工具在虚拟桌面里操作，不要用其它屏幕/电脑操作工具。先 `vd_screen` 看画面，再用 `vd_move` / `vd_click` / `vd_scroll` 按桌面像素坐标操作。

**链路**：工具写 `%TEMP%\vd\vd-cmd.json` → 宿主每 200ms 消费一条 → 命名管道 `dsvd_input` → 子会话内 `guestkey.exe` 用 `SendInput` 注入 → 写 `%TEMP%\vd\vd-result.json` 回执（按 `seq` 匹配，串行一次一条）。

**失败策略（硬约定）**：`vd_*` 报 `guest-not-alive` / `timeout` 时工具内部会自动重试（2 次×1.2s）；AI 必须等 3 秒后重试**同一个 `vd_*` 工具**，**禁止回退到其它桌面/CUA 工具在主桌面执行操作**——那会绕过隔离、操作到你真实电脑。

### 虚拟鼠标光标动画（f54，f56 换素材）

AI 调用 `vd_move` / `vd_click` / `vd_scroll` 时，虚拟桌面窗口里会同步画出对应的鼠标动画（纯视觉，不改变发给子会话的输入字节）。**f56：箭头改用用户提供的实心三角 `.cur` 素材**（`tools/assets/cursors/`，内含 32/48/64 三种尺寸、热点在尖端 (1,1)），默认蓝色（深浅背景都清晰）；想换色只改 `tools/dsvd.cs` 顶部常量 `CursorAsset`（`black/white/blue/purple/pink.cur` 五个文件都已随包发布）后重编译。

| 调用 | 动画 |
| --- | --- |
| `vd_move` | 箭头从当前位置平滑滑到目标点（约 140ms easeOutCubic 插值） |
| `vd_click` | 点击点出现一圈很淡的涟漪（约 420ms）+ 箭头轻下沉；双击/多击出现多次独立涟漪 |
| `vd_scroll` | 光标旁出现 ↑/↓ 短箭头 + 位移（约 360ms） |
| `vd_type` / `vd_hotkey` | 无光标动画（键盘输入不画鼠标） |

- 覆盖层是宿主窗口的 owned 分层子窗口（`WS_EX_LAYERED|TRANSPARENT|NOACTIVATE|TOOLWINDOW`），只画在虚拟桌面窗口客户区内，**不会浮到其它软件上**，点击穿透。
- 定时器**只在有动画时运行**，动画播完 800ms + 淡出 260ms 后自动隐藏并停表（空闲零 CPU、零重绘）；队列上限 32。
- 坐标按窗口等比缩放 + 居中换算（`scale = min(cw/dw, ch/dh)`），窗口缩放/拖动时同帧跟随。若真机把大窗拉成非 16:9 后光标位置整体偏移，把 `tools/dsvd.cs` 里的 `static bool UniformScale` 改为 `false` 重编译即可（两轴独立拉伸）。
- **箭头大小跟着窗口/桌面的真实缩放走（f57）**：`目标像素 = clamp(round(32 × realScale), 8, 48)`，`realScale = min(客户区/桌面)`。大窗 640×360 显示 1920×1080 → ≈11px；mini 320×180 → 夹到 8px（保底可见）；1:1 → 32px。源帧仍按 32/48/64 取「≥ 目标的最小档」再降采样，缩小时边缘不发虚。上限 `CursorMaxPx=48` ⇒ 目标最大 48，所以**实际只会选到 32 / 48 两档**，64 档保留但暂不会被选中（运行时无害）。
- **不显示的情况（已知取舍）**：大窗/小窗模式 + 设置面板开着时（设置不参与操作）；小屏刚出现的 ~1.2s 揭示期；虚拟桌面窗口被隐藏/最小化。

## 数据与日志（`%TEMP%\vd\`）

| 文件 | 说明 |
| --- | --- |
| `settings.json` | 性能设置：`width`/`height`（0=跟随主屏）、`quality`、`priority`、`windowMode`、`smartSizing` |
| `status.json` | 实时状态：连接/子会话号/分辨率/画质/优先级/可见性/占用锁/形态 mini\|big |
| `view.json` / `ui.json` | 网页侧下发的形态/聊天区矩形 |
| `owner.json` | 单例占用锁（`conv` 对话 id + 时间） |
| `auth.json` | 认证状态 |
| `dsh-session.json` | 当前 DSH 进程 PID（区分新启动与插件热重载） |
| `vd-cmd.json` / `vd-result.json` | `vd_*` 命令队列与回执（串行消费后自动删除，别手改） |
| `vd-cap.jpg` | 最近一次 `vd_screen` 截图 |
| `dot-diag.json` | 圆点自动诊断快照（每 2s 覆盖写，用于定位圆点锚点问题） |
| `*.flag` | `dot-armed.flag`（圆点已挂载）、`page-away.flag`（页面归属）、`suspended.flag`（大窗设置暂停）、`hidden.flag` 等 |
| `dsvd.log` / `plugin.log` / `guestkey.log` | 宿主/插件/子会话输入代理日志（排查问题先看这里） |

## HTTP 接口

均为本地回环接口（由 DSH 插件服务提供）：

| 方法 | 路径 | 作用 |
| --- | --- | --- |
| GET | `/dsh-virtual-desktop/status` | 认证/运行/连接/子会话号/分辨率，含 `armed`（是否显示圆点）与占用状态（带 `?conv=` 算 `ownedByMe`） |
| POST | `/dsh-virtual-desktop/auth` | 弹登录框；`{"action":"reset"}` 清认证 |
| POST | `/dsh-virtual-desktop/open` | 未认证先认证，拉起宿主并等连上；`{"deferShow":true}` 只连上先不显示（圆点揭示动画用） |
| POST | `/dsh-virtual-desktop/close` | 真关掉宿主并清圆点 armed；`{"force":true}` 强制关闭并释放占用锁 |
| POST | `/dsh-virtual-desktop/hide` | 只隐藏窗口（连接保留） |
| POST | `/dsh-virtual-desktop/show` | 显示窗口 |
| POST | `/dsh-virtual-desktop/view` | 网页侧下发形态与聊天区矩形：`{mode:"mini"\|"big", rect, area, reset}` |
| POST | `/dsh-virtual-desktop/suspend` | 设置/暂停互斥；`{on:"true/false", rect}` |
| POST | `/dsh-virtual-desktop/page` | 页面归属上报；`{away:"true/false"}` |
| POST | `/dsh-virtual-desktop/diag` | 圆点诊断落盘（写 `dot-diag.json`） |
| GET/POST | `/dsh-virtual-desktop/settings` | 读/写性能设置；`restart:true` 立即重启宿主生效 |

工具：`vd_status`、`vd_open`、`vd_close`、`vd_configure`、`vd_screen`、`vd_move`、`vd_click`、`vd_scroll`、`vd_type`、`vd_hotkey`。

## 结构

```
index.js                插件宿主半边：路由 + vd_* 工具注册 + 启停 dsvd
client.js               前端：设置页「虚拟桌面」页签、顶栏圆点、小屏/大窗切换与跟随
tools/dsvd.exe          子会话宿主（WinForms + MsTscAx）：连接/窗口/动画/自动化
tools/dsvd.cs           宿主源码（当前 f58，~6646 行）
tools/guestkey.exe/.cs  子会话输入代理：命名管道 dsvd_input → SendInput
tools/credwpf.exe/.cs   登录框（WPF，圆角白底，CapsLock 提示）
tools/layout.exe/.cs    图标坐标 capture/apply（备用）
tools/dsh.ico           DSH 鲸鱼图标（**f58 起宿主窗口不再显示鲸鱼图标**：`UseDshIcon=false`，不设 form.Icon / 不 WM_SETICON / exe 不嵌 ico；**任务栏仍与 DSH 合并**，AUMID 未改；文件保留仅供回滚）
tools/build-fixes-f58.cmd  当前版的编译+部署脚本（参考用，按本机路径改）
tools/f53-virtual-cursor-design.md  虚拟鼠标覆盖层设计文档
tools/f53-balance.cjs   括号平衡检查工具（C# 源码自检）
docs/                   架构图与 f41 设计文档
```

## 从源码构建

宿主是单个 C# 文件，用 .NET Framework 自带的 `csc.exe` 编译即可（参考 `tools/build-fixes-f58.cmd`）：

```bat
:: 1) 关掉 DSH，并确认任务管理器里没有 dsvd.exe（否则文件被锁，复制会失败）
:: 2) 编译宿主（f58 起不要再带 /win32icon:dsh.ico，exe 不再嵌鲸鱼图标）
"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe ^
  /out:dsvd.exe ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll dsvd.cs
:: 3) 编译输入代理（只有改了 guestkey.cs 才需要；必须同时升级 BuildTag）
"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /out:guestkey.exe guestkey.cs
:: 4) 复制到插件安装目录的 tools\ 下
```

- 改 `guestkey.cs` 必须改 `BuildTag` 版本戳，且子会话要**重新登录**一次才会换成新版（旧的 guestkey 被子会话进程锁着，无法热替换）。
- `client.js` 是前端（硬链接到安装目录），重启 DSH 即加载；改它不需要重编译宿主。
- 宿主源码改完后重启 DSH 时，若旧 `dsvd.exe` 还在跑，先结束它或先「关闭虚拟桌面」再编译。

## 排障

- **黑屏 / 一直 connecting**：多半是凭据里没有明文密码，或上一轮子会话失联。`dsvd.exe --probe` 可打印 `credential ok user=… pwlen=…`；`pwlen=0` 就重新认证一次。失联时在 `query session` 里 `logoff <旧子会话号>`，下次打开会自动新建。
- **「未认证」不消失**：`%TEMP%\vd\auth.json` 里 `authenticated` 为 `false`，点卡片里的打开会重新弹登录框。
- **编译后部署失败 `COPY TO PROFILE FAILED`**：`dsvd.exe` 还在跑，锁住了安装目录的 exe。关 DSH 不会自动结束宿主，先在设置里点「关闭虚拟桌面」或结束 `dsvd.exe` 进程，再跑编译脚本。
- **虚拟鼠标不出现**：先确认 `vd_move/vd_click` 返回成功；再检查是否处于「设置面板开着」（不显示）、小屏刚出现不足 1.2s、窗口被隐藏/最小化。大窗+设置开着是已知取舍。
- **光标位置和实际点击不一致**：大窗被拉成非 16:9。把 `tools/dsvd.cs` 里 `static bool UniformScale` 改 `false` 重编译（两轴独立缩放）。
- **双击桌面图标没反应**：看 `%TEMP%\vd\dsvd.log` 里的 `B diag:` 行（容器收到鼠标的心跳/子窗口 dump/双击判定窗口）；把相关日志发出来定位。若一条都没有，说明鼠标事件落在 RDP 内部子窗口上。
- **圆点位置不对**：`%TEMP%\vd\dot-diag.json` 每 2s 记录锚点、候选按钮、dock 识别与最终坐标；或看 `dsvd.log` / console 的 `[dvd]` 日志。
- **占用锁卡住**：设置页点「强制关闭虚拟桌面」，或删除 `%TEMP%\vd\owner.json` 后重启宿主。

## 已知限制

- **大窗/小窗 + 设置面板开着时不显示虚拟鼠标光标**（设置不参与操作）；小屏刚出现的揭示期同理。
- **全屏模式（铺满工作区）开设置时大窗不做任何 z 序处理**（f57 起窗口模式也一样：开/关设置都不改大窗层级），设置面板被大窗挡住时请把它挪开或切回窗口模式。
- 光标本体尺寸随真实缩放（f57）：mini 320×180 由 32px 改为下限 8px、大窗 640×360 由 32px 改为 ≈11px、1:1 仍 32px；源帧始终取 ≥ 目标的最小档（32/48/64）降采样。因 `CursorMaxPx=48`，64 档当前不会被选中（保留无害）。
- 混合 DPI 副屏可能偏 1~2px；`vd_screen` 的第三级 `FromScreen` 降级截屏可能把仍在屏上的光标箭头一起拍进去（正常 `PrintWindow` 路径不含）。
- `vd_*` 的动画在宿主侧，比真实注入早约 200ms（观感可接受）。
- 大窗→小屏缩回时标题栏仍是瞬间消失（未做对称卷帘动画）。
- 占用锁按对话隔离，多个会话同时用需要先释放或等待。

## 许可

MIT © Jackson-118 · <https://github.com/Jackson-118/dsh-virtual-desktop>
