# dsh-virtual-desktop

Windows 桌面端 DSH 插件：把一块**独立的第二桌面**（Windows Sandbox / 虚拟机里的会话）以 JPEG 帧搬进无边框圆角小窗和一个带标题栏的最大化窗口，支持拖动、八向缩放、叠加光标，以及 AI 在那块桌面里自己点、拖、打字、按 Win 快捷键——全程不碰你正在用的桌面。

> 固定身份：npm 包名 `@manbaout-08/dsh-virtual-desktop`，仓库 `Jackson-118/dsh-virtual-desktop`，client bundle id 与包名逐字相同。市场条目请带 `dsh-plugin` topic。

## 是什么

宿主（DSH node service）起本机 PowerShell 助手抓屏，经**仅回环**的 `ctx.webServer` 路由把 JPEG 帧以 `multipart/x-mixed-replace`（MJPEG）推给渲染进程，`<img src>` 直接连续解码；渲染进程自绘一个小窗和对话头部绿点。**只有三个状态**：

| 态 | 表现 | 操作 |
| --- | --- | --- |
| `floating` | 右下角无边框圆角小窗（默认 420×262），平时无按钮，hover 才出最大化 / 叉 | 整块可拖、四边四角可缩放；面积 ≤ 33% 时屏内鼠标不注入 |
| `minimized` | 小窗完全隐藏，对话头部的绿点**点亮为绿色** | 点绿点立刻回到 `floating`（这是唯一的恢复入口） |
| `maximized` | 打开一个**带标题栏的正常窗口**（可最小化/最大化/关闭、有任务栏项），默认以最大化状态打开——「窗口全屏」而不是无边框接管 | 点叉或点右侧中部的常驻退出按钮关窗口回 `floating`；点绿点进 `minimized` |

**真·第二个桌面（0.2.0 起）。** 画面不再来自你这块屏幕，而来自一个**独立的 Windows 会话**——Windows Sandbox（或任何跑了 `agent/guest-agent.ps1` 的虚拟机）。因此你的程序、托盘工具、Wallpaper Engine、TranslucentTB 在那个桌面里**根本不存在**，那块的图标和壁纸跟你的桌面无关；反过来 AI 在第二桌面里开窗口、装软件、按 Win 快捷键，也不会影响你正在用的桌面（包括全屏游戏）。早先用 `Ctrl+Win+D` 切 Shell 虚拟桌面、再"把 DSH 窗口盖掉"的做法已被**移除**：同一个桌面会话里做不到"看不见我的软件"，那条路是错的。

数据面是**反连接**：guest 里的 agent 主动外连宿主 `TCP 47650`（沙盒内不需要任何入站规则；宿主机侧的入站放行由启用脚本在管理员环境下一次性建好，只放开 `172.16.0.0/12` 沙盒网段），一条 socket 同时送帧、送光标、收回执与 UIA 树。`/stream` 与 `/frame` 在 guest 接上后**只吐 guest 像素**，`/input` 也只往 guest 发——宿主侧一次 `SendInput` 都不调用。

**客户端是单例**：DSH 会**按对话面板逐个挂载**客户端模块，旧版本每挂一次就多一个浮窗 + 一个绿点（真机上出现过 5 个绿点、3 个浮窗）。现在用 `window.__dshVirtualDesktopMount` 作锁，新挂载先销毁旧实例，屏幕上永远只有一个。

绿点**绑定在对话头部 `···` 元素的左侧**（同一行垂直居中），每 120ms 跟随该元素，开关侧栏、缩放窗口都跟着走；并有**防重叠**逻辑——任何情况下都不会压到旁边的图标上。只在对**话视图**显示，插件/市场/设置页完全不出现。

浮窗右上角**只有两个按钮**：最大化在左、叉在右，**矢量图标**（不是字体符号，避免字形偏心）、透明背景、hover 才有浅色底。最大化**随时可用**（不受面积限制）；面积 > 33% 只解锁「在小屏内部用鼠标操作」，不弹窗。面板底色为不透明 `#14161b`（原先用了半透明主题变量，浅色主题下聊天文字会透过"屏幕"，看着像面板被压在文字下面）。

**本版三处明确偏差**（相对立项卡的原始措辞）：

1. **无 WebRTC**。宿主是 node service 进程，没有 `desktopCapturer` / wrtc；数据面为 `PowerShell → JPEG → GET /stream（MJPEG）`，实测约 16 fps（`captureIntervalMs=60`）。`wire-contract.md` 的 `/signal` 路由本版**不实现**。抓屏失败时显示「本机抓屏不可用」占位，**绝不伪造桌面画面**。

   **抓屏画的是 DSH 背后的真实桌面（混合模式）**：先 `CopyFromScreen` 整屏抓（任务栏、所有活动窗口都是真实像素），再把每个 DSH 窗口矩形用**桌面层**（Progman 抓到的壁纸 + 桌面图标）覆盖——所以既不会出现「DSH 套 DSH」，任务栏和图标又是真的。替代方案 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` 实测**跨进程被拒**（`ERROR_ACCESS_DENIED`，API 要求窗口属于当前进程），不可用。两条已知限制：① **被 DSH 窗口盖住的程序看不见**（那块显示的是桌面层，不是后面的窗口）；② DSH 仍盖在物理屏幕最前，小屏里点鼠标时注入的坐标命中的是 DSH 本身，**不能穿透操作后面的窗口**。
2. **三个 UI 控制/操作工具**。`vd_desktop_open`（浮出面板）、`vd_desktop_status`（决策前探状态，含 `guestConnected`）、`vd_desktop_act`（**在第二桌面里** move/click/drag/scroll/key/type/uia/fg）。前两个只改 UI，不受 `aiEnabled` 门控；`vd_desktop_act` 在无 guest 会话时直接返回 `no-guest-session`，**不会退回操作你的真桌面**。UIA 返回控件名+类型+矩形，模型据此点击，而不是从缩略图猜坐标。

3. **指针是叠加画的，不是截出来的。** 抓屏帧里没有系统光标（Windows 在最后一次输入来自键盘时还会把它隐藏），所以 agent 把 guest 会话内的光标位置作为独立事件上报，客户端在画面上叠加一个箭头（按下变黄、点击有涟漪），同时把本地箭头在该区域设为 `cursor: none`。效果是屏幕上同时存在两个箭头：你的在真桌面，插件里的在第二桌面。原生全屏窗口同理，并且它在自己获得焦点时装 `WH_KEYBOARD_LL` 钩子吃掉 Win 键、改向 guest 发送按住事件——**Win+D / Win+E 在第二桌面里生效，不会弹出你本机的开始菜单或切走你的游戏窗口**。

## 安装

仅支持 **Windows 桌面端**（`DeepSeek Harness.exe`）。`dsh web` / Linux / macOS 上所有路由返回 `501 desktop-only`，不会误调本机 API。

```bash
# 锁定精确版本（推荐，避免装到未来的不兼容版本）：
dsh plugin --profile desktop add @manbaout-08/dsh-virtual-desktop@0.2.0
```

也可用 GitHub 源码按 tag 直装（tag 与版本号逐字一致）：

```bash
dsh plugin --profile desktop add github:Jackson-118/dsh-virtual-desktop#v0.1.0
```

更严格可把 `#v0.1.0` 换成 `#<sha>` 锁死 commit。注意 pnpm ≥10 会对 git 依赖的 `prepare` 要求显式授权；本包是纯 JS、无 `prepare`，通常不需授权，但若所在 profile 统一开启了构建门禁，按 pnpm 打印的确切包键写进该 profile 的 `pnpm-workspace.yaml`：

```yaml
allowBuilds:
  '@manbaout-08/dsh-virtual-desktop': true
```

对源码可信的包授权等于允许安装脚本在本机执行；建议锁 commit（`github:Jackson-118/dsh-virtual-desktop#<sha>`）。装完重启一次 DSH。

## 启用第二桌面（只做一次）

沙盒不是插件能自己打开的功能，需要管理员改一次 Windows 设置并重启。要同时满足三件事，缺一不可（只勾"Windows 沙盒"这一项、不设置 hypervisor 启动类型，是这台机器上最典型的"功能显示已启用但 `WindowsSandbox.exe` 永远不存在"状态）：

| 必需项 | 作用 |
| --- | --- |
| `Containers-DisposableClientVM` | Windows 沙盒本体 |
| `VirtualMachinePlatform` | 沙盒依赖的虚拟机平台 |
| `bcdedit /set hypervisorlaunchtype auto` | 让 Windows 启动时加载 hypervisor；为 `off` 时前两项都白搭 |

1. 双击 `tools/enable-second-desktop.cmd`（弹一次 UAC）。它把上面三项一次做完，并在管理员环境下顺手建好 47650 端口的入站规则（只放开 172.16.0.0/12 沙盒网段），最后**不会自动重启**，窗口里能看到结果。
2. 自己挑个时间重启一次。DSH 与本插件不用改配置。
3. 重启后核对（两条都得 `True`）：

```powershell
Test-Path C:\Windows\System32\WindowsSandbox.exe
(Get-CimInstance Win32_ComputerSystem).HypervisorPresent
```

4. 之后在 DSH 里打开面板，点右上工具条的**第二桌面**按钮，或调用接口：

```powershell
# 查看是否就绪 / 启动 / 停止（端口由 DSH 每次运行随机分配，见 %TEMP%\dsh-virtual-desktop.log）
powershell -File sandbox.ps1 check
powershell -File sandbox.ps1 start
powershell -File sandbox.ps1 status
```

要撤销：`tools/enable-second-desktop.cmd undo`，再重启一次，机器回到原样。

**注意副作用**（任何 hypervisor 方案都躲不掉，不只是沙盒）：开 hypervisor 后 VMware Workstation / VirtualBox / 安卓模拟器会切到 WHP 后端，可能变慢或需要升级；少数带内核反作弊的游戏在 hypervisor 开着时不允许启动。真遇到就 `undo` + 重启。

`start` 会生成一份 `.wsb`（NAT 网络、内存上限 3072MB、vGPU、把 `agent/` 只读映射进 `C:\Agent`、登录即自启 agent），启动 Windows Sandbox，agent 自己外连回来，面板就变成那块桌面。关掉沙盒 = 一切回到原样，磁盘上的临时虚拟磁盘随之删除。

**占用**（实测口径，不是估算）：

| 项 | 大小 |
| --- | --- |
| 插件本体 | 源码约 180KB，`file:` 安装几乎不额外占盘 |
| 沙盒静态文件 | 2-5GB（启用功能时落盘）；运行时临时 VHDX 1-2GB，关闭即删 |
| 沙盒内存 | 上限可配，默认 3072MB，`MemoryInMB` 改 1024-2048 也能用 |
| 关闭虚拟桌面后 | 常驻只剩插件自身（几百 KB + 一个监听 socket），不吃 GB 级内存 |

启用 Hyper-V/Sandbox 后系统会常驻约 300-500MB 且 AMD 平台有 1-5% 的性能损失，这与"是否开着沙盒窗口"无关——这是路线本身的代价，已确认接受。

## 配置

配置走 Standard-Schema 形态的 `Config`（默认值写进 schema）。本包为**零依赖**发布：若宿主能提供 Schemastery 实现，可直接替换同形的 `objectSchema`；当前为等价的最小 descriptor，`~standard.validate` 会对越界数值做钳制。所有部署相关值都是字段，未在实现里硬编码阈值常量。

| 字段 | 默认 | 作用 |
| --- | --- | --- |
| `captureIntervalMs` | `60` | 抓屏帧间隔（实测综合约 16 fps） |
| `captureQuality` | `62` | JPEG 质量 20–100 |
| `captureScale` | `0.5` | 抓屏缩放 0.25–1 |
| `captureMode` | `hybrid` | `hybrid` 整屏真抓 + DSH 区域贴桌面层；`screen` 纯整屏（会出现 DSH 套 DSH） |
| `captureTimeoutMs` | `5000` | 等首帧的最长时间 |
| `captureIdleMs` | `30000` | 无请求多久后停抓屏助手（助手退出后按 0.5s→8s 退避自动重启） |
| `inputCommandTimeoutMs` | `5000` | PowerShell 助手执行 / 退出等待上限 |
| `panelWidth` / `panelHeight` | `420` / `262` | 小窗初始尺寸 |
| `minPanelWidth` / `minPanelHeight` | `240` / `150` | 缩放下限 |
| `maxPanelWidthRatio` / `maxPanelHeightRatio` | `0.9` / `0.9` | 缩放上限（视口比例） |
| `panelRight` / `panelBottom` | `20` / `104` | 小窗右下角留白（默认抬到输入框上方） |
| `areaGate` | `0.33` | S3 面积门控，`areaRatio > areaGate` 才放开屏内鼠标 |
| `statusIntervalMs` | `1000` | client 轮询 `/status` 的间隔（兜底同步） |
| `dotOffset` / `dotSize` | `18` / `12` | 绿点直径 |
| `dotRight` / `dotTop` | `96` / `56` | 绿点距窗口右上角的固定偏移（不随侧栏开关移动） |
| `maxBodyBytes` / `inputQueueMax` | `65536` / `32` | 请求体上限与输入队列深度 |
| `psExecutable` / `psExecutionPolicy` | `powershell.exe` / `Bypass` | 助手启动参数 |
| `aiEnabled` | `false` | S4 默认关；只锁输入注入，不锁 `vd_desktop_open` / `vd_desktop_status` 的 UI 控制 |
| `fullscreenEnabled` | `true` | 允许起独立全屏窗口（没有第二桌面会话时仍会拒绝，见边界） |
| `loopbackOnly` | `true` | 拒绝非回环来源（S1） |
| `localInputEnabled` | `false` | **本机镜像是否允许点击**。默认 false：镜像就是你自己那块屏幕，点它等于往你的真桌面 `SendInput`，鼠标会被拽到点到的位置。只有确实想远程操控本机时才开 |

路由（全部以 `/dsh-virtual-desktop/` 为前缀，仅 `127.0.0.1`）：

| 方法 | 路径 | 用途 |
| --- | --- | --- |
| `GET` | `status` | 三态、门控、抓屏 `{seq, available}`、构建版本、UI 配置同步 |
| `GET` | `stream` | `multipart/x-mixed-replace` MJPEG 连续流（`<img src>` 直连，约 16 fps） |
| `GET` | `frame` | 单帧 `image/jpeg` + `Cache-Control: no-store`；无帧时 `503 agent-offline` |
| `POST` | `state` | client 上报 `{state, areaRatio}`，host 回 `gateOpen` |
| `POST` | `ai/toggle` | 显式开关 AI 输入注入；本版没有注入类工具，保留给后续版本与人工调用 |
| `POST` | `interrupt` | 人一动手立即停注入、清队列、`controller = human` |
| `POST` | `input` | 归一化 0..1 坐标的鼠标 / 键盘注入；S3 / S4 / controller 三重门控 |
| `POST` | `maximize` | `{enabled}` 起停独立的全屏查看窗口（带标题栏的正常窗口） |
| `POST` | `vd` | `{action: 'enter'|'leave'}` 真·虚拟桌面切换（Shell 快捷键 + 文档化 COM 验证） |

非桌面端 `501 desktop-only`，方法不符 `405`，门控失败 `403`，字段错误 `400`。

### 模型工具（本版三个）

| 工具 | 参数 | 规范返回 | 说明 |
| --- | --- | --- | --- |
| `vd_desktop_open` | `{ reason?: string }` | `{ ok, state, error }`（成功 `state: 'floating'`） | 「用虚拟桌面」的触发入口：只递增 host 的 `openRequest`，client 轮询后浮出小屏；不做系统输入注入，非桌面端返回 `desktop-only` |
| `vd_desktop_status` | `{}` | `{ state, areaRatio, gateOpen, aiEnabled, guestConnected, screen }` | 决策前探状态；`guestConnected` 为假时**不要**尝试 act |
| `vd_desktop_act` | `{ action, x?, y?, x2?, y2?, button?, delta?, keys?, text?, depth? }` | `{ ok, result, error }` | 在**第二桌面会话内**执行 `move/click/drag/scroll/down/up/key/type/uia/fg/ping`；坐标是 guest 宽高的 0..1 分数；`uia` 返回控件名+类型+像素矩形。未接入会话 → `no-guest-session`，**绝不回退到操作本机** |

三者都由 `inject: ['webServer', 'tools']` 里的 `ctx.tools.register(defineTool(...))` 注册，与路由一起放进同一个 `ctx.effect` 串行清理。`@deepseek-ai/dsh-tools` 在 `peerDependencies` 与 `devDependencies` 双声明，范围 `>=0.2.0-rc.2 <0.3.0`（实测本机 DSH 内置 `0.2.2-rc.5`）。`output.render` 只把同一个规范值翻成模型可读文本，`execute` 遵守 `exec.signal`。

`vd_desktop_act` 的宿主侧等价接口是 `POST /dsh-virtual-desktop/guest/command`（命令白名单相同，`run`/`quit` 需 `guestAllowExec`）；人类在面板/全屏窗口里的点击走 `POST /input`，同一时间只有一个目标：guest 接上后 `/input` 也只发往 guest。没有 guest 会话时 `/input` 一律 `409 local-mirror-readonly`（除非显式打开 `localInputEnabled`），所以点画面不会带动你本机的鼠标。

## 验证

无需安装依赖，三条静态检查即可在源码目录跑完：

```bash
node scripts/verify-bundle.mjs
node --check index.js && node --check client.js && node --check scripts/verify-bundle.mjs
python3 C:/Users/19172/.workbuddy/plugins/marketplaces/experts/plugins/dsh-plugin-builder/skills/dsh-plugin-builder/scripts/validate_plugin.py . --env
```

`verify-bundle.mjs` 会核对 client bundle id === 包名、patch 行引用包名、`files` 覆盖入口与三个 `.ps1` 助手，以及 `engines.dsh` 与 `dsh.compatibility.dsh` 逐字同值。PowerShell 助手语法可用本机解析器检查：

```powershell
$files = @('capture.ps1','input.ps1','fullscreen.ps1')
foreach ($f in $files) {
  $tokens = $null; $errors = $null
  [void][System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $f), [ref]$tokens, [ref]$errors)
  if ($errors.Count) { $errors | ForEach-Object { Write-Output $_.Message } }
}
```

本机调试路径（沿用立项卡记录）：

- DSH：`C:\DSH\DeepSeek Harness.exe`
- 本机 node：`C:\DSH\resources\runtime\primary-runtime\dependencies\node\bin\node.exe`
- 本机 pnpm：`C:\DSH\resources\runtime\primary-runtime\dependencies\pnpm\bin\pnpm.cjs`
- profile：`C:\Users\19172\.dsh\profiles\desktop`（pnpm workspace，nodeLinker hoisted）
- 装法：在 profile 的 `package.json` 里写依赖并加进 `dsh.profile.bundles`，再执行
  `node <pnpm.cjs> install --config.minimumReleaseAge=0`

装完可只看层是否生效：**注意 `desktop` profile 由 Electron 独占管理，CLI 直接 `--profile desktop --dump-config` 会报 `profile "desktop" is managed exclusively by the Electron application`**。核验时请复制一份 profile 到临时 `DSH_HOME`，改名（例如 `dshvd`）后运行 `dsh --profile dshvd --dump-config`，输出应出现 `# == @manbaout-08/dsh-virtual-desktop` 与本包这一层。真机证据（截图、路由回执、`netstat` 只见回环）由 G4/G6 补；`assets/` 里的 `screenshot-floating.png` / `screenshot-fullscreen.png` 目前是**待替换的真实截图路径**，尚未拍图，禁止用 AI 生成图占位。

## 卸载

```bash
dsh plugin --profile desktop remove @manbaout-08/dsh-virtual-desktop
```

重启 DSH 后小窗与绿点一并消失。插件卸载走同一个 `ctx.effect` 清理器，按「输入队列 → 全屏窗口 → 抓屏助手 → 路由注册」的顺序串行收尾，不会留下 PowerShell 子进程。

## Compatibility

- DSH `>=0.2.0-rc.2 <0.3.0`（`engines.dsh` 与 `dsh.compatibility.dsh` 双写同值）
- profile: `desktop`
- Node `>=20.18`
- Windows x64，桌面端 `DeepSeek Harness.exe`

## 边界与未验证项

- **抓屏诊断**：助手启动参数、助手 `ERR:`、stderr、退出码都会追加到 `%TEMP%\dsh-virtual-desktop.log`（超过 200 KB 自动清空）。面板占位文字会带上宿主真实的 `capture.error`，不会再只显示一句笼统的「未检测到助手」。宿主优先使用绝对路径 `%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`，避免 Electron 子进程继承的 PATH 里没有 PowerShell。
- **画面通道有回退**：优先 MJPEG 连续流；若浏览器拒绝该流，client 自动退回单帧 `/frame` 轮询，保证仍能出画面。
- **第二桌面的验证边界（重要）**：guest 协议与输入通道已在本机用「跑在本机的 agent 冒充 guest」全链路实测通过——9~11 fps、1080p 帧 170-190KB、`ping/fg/uia` 往返、注入 `move(0.5,0.42)` 后回读归一化光标 `0.4995/0.4991`（1px 内）、`/frame` 头 `x-dsh-vd-source: guest`、`/maximize` 起原生窗口且 `IsZoomed=True`（1936×1048，带标题栏，不是无边框）。但**沙盒本身还没跑起来**：本机 `WindowsSandbox.exe` / `vmcompute.exe` 不存在、`HypervisorPresent=False`（BIOS 四项虚拟化都是 True，说明是功能未启用而非固件问题），所以 `sandbox.ps1 start` 与 `WH_KEYBOARD_LL` 的 Win 键转发属于「代码完成、待沙盒启用后实测」。`check/status/wsb` 三个动作已实测输出正确 JSON。
- **为什么必须换路线**：同一个桌面会话内，「不显示我自己的软件」是做不到的——软件就在同一块屏幕上，无论 `Ctrl+Win+D`、隐藏窗口还是排除抓屏，都只是把它们遮住。要真的看不见，只能换一块屏幕，也就是换**会话**（沙盒 / 虚拟机）。
- **本机镜像不可点击**：`localInputEnabled=false`（默认）时，`/input` 对 `move/down/up/click/scroll/key` 全部返回 `409 local-mirror-readonly`，面板画面 `cursor: not-allowed`、角标显示 `本机镜像 · 不可点击`，首次点击用一条提示说明原因。原因很直接：镜像是你自己那块屏幕，点它等于在你的真桌面上 `SendInput`，你的鼠标会被拽到点到的坐标——早期版本正是漏掉了 `down/up` 的面控，才出现"鼠标乱飘"。
- **没重启就等于没启用**：`sandbox.ps1 check` 同时报 `sandboxInstalled` 与 `rebootPending`。两者组合才说明真相：`installed=false, rebootPending=true` 是"功能已开、只差重启"（这台机器当前就是这个状态），此时面板按钮只提示重启而不会假装能启动；`installed=false, rebootPending=false` 时按钮才会去请求一次提权（`/backend {action:'enable'}`，内部 `Start-Process -Verb RunAs`）。
- **主机侧绝不注入**：guest 接上后 `/stream`、`/frame`、`/input` 全部只认 guest；`vd_desktop_act` 无会话时报错而不回退。**只有沙盒真的在跑的时候才接受 agent 连接**（`guestExpected` 闸门，状态来自 `sandbox.ps1 status`，面板开着时每 12 秒校正一次；面板关着不探测、不起进程），所以任何本机进程都无法冒充"第二桌面"把你的真桌面显示成第二桌面——这正是 0.2.0 调试期出现过的问题。排障需要本机 agent 时显式设 `guestAllowLocalDebug`。监听端口绑定 `0.0.0.0` 是沙盒走 NAT 的必需项，通道只传第二桌面的画面与输入。
- **本机镜像下不开放原生全屏**：抓自己所在屏幕的窗口必然把自己抓进去（无限递归），遮窗口也遮不干净。因此没有 guest 会话时 `/maximize` 返回 `mode: null, error: 'no-second-desktop'`，面板提示原因并留在小窗；接入第二桌面后全屏窗口才可用。
- **安全边界**：控制路由仅绑回环；屏幕注入前 host 校验 `areaRatio > areaGate`，否则 `403 gate-closed`——但**该门控只管本机镜像**：第二桌面是隔离会话，人类在里面点击不可能影响用户，所以会话接上后不再要求把小窗拖到 33% 以上。人一动手发 `/interrupt`，当前输入子进程被杀、队列作废、generation 递增，旧任务即使跑完也会被丢弃。
- **UIPI / 反作弊**：`input.ps1` 会检查前台窗口令牌是否已提权，遇到管理员窗口返回 `elevated-target` 并拒绝注入；**不碰网游反作弊场景**，不要把本插件用于此类目标。多显示器时坐标按主屏 `PrimaryScreen.Bounds` 换算。助手按 64 位进程布局编组 `SendInput`。
- **全屏退化**：独立 WinForms 窗口起不来（无 PowerShell / 无 WinForms / 超时）时，host 返回 `mode: null`，client 自动改用 DSH 内 fixed 全屏图层并 toast 说明；这条退化路径尚未真机确认。
- **绿点探测**：按文本 / aria-label / 头部图标行位置启发式找 `···`，不依赖未验证的 slot 名；带粘性锚点，头部重绘时沿用上次坐标，不会跳到侧栏。不同 DSH 构建的图标排布可能变化，真机需确认一遍，失败时仍有可见兜底位置。
- **配置 schema**：当前使用内置的等价 Standard-Schema descriptor（零依赖）；与宿主 Schemastery 实现的并保存放方式留 G4 真机确认。
- **engines 双写**：样例中无 `engines.dsh` 与 `compatibility.dsh` 并存的实证，真机 loader 是否重复校验留 G4；若冲突，以 `dsh.compatibility.dsh` 为准。
- **已做的隔离真跑（非 GUI）**：在临时 `DSH_HOME` 的干净 profile 副本里 pnpm 离线安装成功，`--dump-config` 出现本包 layer 且无本包相关告警；再用本机 DSH exe 的 Node 运行时加载真实 `@deepseek-ai/dsh-tools@0.2.2-rc.5` 的 `defineTool`，对 `apply(fake ctx)` 跑 38 项检查全过——2 个工具注册、7 条路由、`/status` `/state` `/ai/toggle` `/input` 的回执与门控、`openRequest` 递增、`exec.signal` 中断、9 个 disposer 串行清理。这一步抓出并修复了「工具 schema 用了标准 JSON-Schema 的 `required: []` / `required:false`，被 dsh-tools author DSL 拒绝、导致整个 effect 挂载失败」的阻断 bug。
- **抓到助手的实跑证据（本机）**：`capture.ps1` 直接在本机跑出 `SIZE:1920 1080 1` / `MODE:hybrid` / 连续 `DATA:` 帧；用真实助手进程 + 同格式 MJPEG 写出端实测 **3 秒 49 帧（≈16 fps）**，`multipart` 边界与 JPEG 帧头逐帧匹配。这条修掉了 `$pid` 覆盖 PowerShell 只读自动变量导致助手一启动就 `ERR:` 退出的 bug（这正是「灰屏、什么都没有」的原因）。
- **未验证（真 GUI）**：没有 DSH 桌面 GUI 进程参与；模型在真实会话里实际调用 `vd_desktop_open` / `vd_desktop_status`、`openRequest` 浮屏时序、`<img>` 是否连续解码 MJPEG、`/maximize` 起独立 WinForms 窗口、`input.ps1` 实跑与 UIPI `elevated-target` 拒绝路径、绿点真机位置与拖动/缩放手感均**未验证**。上述 38 项是 stub 上下文回执，不等于「已装上」或「已验证注入」。
- **截图**：`screenshots.json` 目前只是真实文件名的占位，尚无真机截图。

## License

MIT

---

A frameless live-desktop panel for the DSH Windows desktop: PowerShell capture to JPEG over a loopback-only HTTP route, drag/resize, an independent fullscreen window, and gated local input injection. No WebRTC and no AI tool registration in this version.
