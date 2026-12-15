# f41 系统设计：占用单例 + 页面归属 + 虚拟桌面专属自动化工具集

> 架构师 Bob（Gao）。基于实读 client.js(1223 行) / index.js(681 行) / tools/dsvd.cs(4405 行) / tools/guestkey.cs(98 行) / 交接文档 §0~§18 / CHANGELOG 全量。
> 本文档只追加，不改 f27~f40 任何已验证机制。

---

## 0. 核实结论（先读，工程师必须知道的事实）

| 疑问 | 核实结果 | 设计影响 |
|---|---|---|
| MCP 工具注册格式 | `index.js` 已有 4 个先例：`ctx.tools.register(defineTool({name, description, parameters, output:{schema, render}, execute}))`，输出统一 `{ok, text}` | 功能 C 直接套该格式 |
| guestkey 管道扩展点 | `dsvd.cs` L683-695：`keyQueue.Take()` → `NamedPipeClientStream(".","dsvd_input")` → `WriteLine(cmd)`。guestkey 服务端 `StreamReader.ReadLine()` 循环读到 EOF，**天然支持一次连接写多行批量执行**；现有 10 个命令（WIN/WINUP/ALTDOWN/ALTUP/TABDOWN/TABUP/F4DOWN/F4UP/ALTTAB/PING）一字不动 | 新命令只加 `Handle()` 分支 |
| ⚠️ **宿主没有 SendInput 鼠标热路径** | 任务描述所称"SendInput 绝对坐标热路径（f21）"属 0.2.x 时代 local-agent，**0.3.0 已整包删除**。当前 dsvd.cs 0 处 SendInput；鼠标进入子会话只靠 RDP ActiveX 前台转发 | 功能 C 的鼠标注入必须在 **guestkey.exe（子会话内）** 用 SendInput 新造——但只是 guestkey.cs 加 ~60 行，不是新进程 |
| guestkey 部署 | `%APPDATA%\dsh-virtual-desktop\guestkey.exe` 已存在；Startup 目录有 `DSH输入代理.lnk` 自动启动。**当前 index.js/dsvd.cs 均无部署/更新代码**（0.5.3 时代手工部署） | 必须新造版本化部署机制（见 §3.6） |
| 隐藏状态机 | dsvd.cs mini 分支：`SyncSuspend()` 读 `SuspendFlag` → `settingsHidden` → `ParkForSettings(true)`（屏外+1%不透明，RDP 不断连）；`SyncVisibility()` 读 `HideFlag`；另有 owner 隐藏（ownerAutoHidden）。**三源已并存**，页面归属加第四源走同一条 park 路径 | 见 §3.2 |
| 圆点状态机 | `paintDot()`：`data-state=on`(灰#c6c9d0=窗口显示) / `off`(绿#25b06c=没窗口) / busy 呼吸动画；reveal 状态机 idle→pending→appearing→green→gray→done；胶囊提示 `.dvd-tip` 已存在（DSH 风格深色胶囊） | 红色=新增 `data-state=locked`，不碰 on/off |
| 页面探测线索 | client.js 全文无路由监听（无 hashchange/popstate），只有 DOM 探测先例：`button[aria-label="更多操作"]`（dotAnchor，跨版本稳定）、`.AnXs9G_panel`（设置）、MutationObserver | 对话页判定复用 aria-label 锚点，见 §3.2 |
| DSH 对话架构 | 未能在静态代码中定论（Electron 6 进程 + sessions UUID 目录；`__ModuleLoader__` 在 asar 内）。两种模型都可能：①多对话=独立 webContents/窗口（sessionStorage 隔离）②单窗口切换对话（需 DOM 提取会话标识） | convId 获取做成双模型兼容（§3.1），T02 首步真机验证 |
| 宿主命令通道 | 前端↔插件服务端走 HTTP（%TEMP%\vd 文件为共享状态），插件服务端↔dsvd.exe **只走文件**（ui.json/status.json/flags），dsvd.exe 200ms Poll | 功能 C 沿用文件队列协议（§3.5） |

---

## Part A · 系统设计

### 1. 实现思路

**核心难点与选型**：
1. **跨对话占用状态**：DSH 渲染层的 storage 不能可靠跨对话共享（模型未定论）→ 状态一律放**插件服务端**（index.js + `%TEMP%\vd\owner.json`），前端只做无状态上报/展示。服务端是全局单例（每 DSH 进程一份），文件层天然共享。
2. **页面归属**：不做路由逆向，复用已验证的 DOM 锚点探测（`aria-label="更多操作"` 可见性 = 对话页），新端点 `/page` 上报，宿主把 PAGE_FLAG 并入 mini park 判定。
3. **自动化工具集**：工具层=装配。`MCP 工具(index.js) → %TEMP%\vd\vd-cmd.json 文件队列 → dsvd.exe Poll(200ms) 消费 → dsvd_input 管道 → guestkey.exe SendInput(子会话)`；截屏复用 `CaptureRdp` 加落盘变体。guestkey 协议**只加不改**。
4. **架构模式**：延续现状——文件总线（file bus）+ 轮询，不引入新进程间通信框架。

### 2. 文件清单

```
client.js                     # 前端：页面探测/红点/胶囊/convId（T01,T02）
index.js                      # 插件服务端：/page、owner.json、MCP 工具集（T01,T02,T04）
tools/dsvd.cs                 # 宿主：PAGE_FLAG、命令队列消费、CaptureRdpToFile、guestkey 部署（T01,T03）
tools/guestkey.cs             # 子会话注入端：鼠标/滚轮/文本/按键新命令（T03）
tools/build-fixes-f41.cmd     # 编译脚本（纯 ASCII、OUT=dsvd_0.5.22f41.exe、无 taskkill）（T01）
tools/build-fixes-f41c.cmd    # guestkey 同轮编译脚本（T03）
CHANGELOG.md                  # 每任务追加（T02,T05）
README.md                     # 工具使用说明同步（T04,T05）
docs/f41-design.md            # 本文档：验收清单回填（T05）
docs/sequence-diagram.mermaid # 时序图
docs/class-diagram.mermaid    # 类图
```

### 3. 关键设计

#### 3.1 功能 A：跨对话占用锁

**状态存放**：`%TEMP%\vd\owner.json`（index.js 新增常量），内容 `{conv: "<convId>", claimedAt: ISO, lastSeen: epoch}`。
- 所有对话的 client.js 调同一插件服务端 → 服务端内存 + 文件即全局权威。
- `resetForDshSession()` 清理列表追加 owner.json（DSH 重启=全清，语义正确）。

**convId 获取（双模型兼容，T02 首步真机验证择一）**：
- 模型①（每对话独立 webContents）：`sessionStorage.__dshConvId`（首次随机 UUID，重启对话窗口不变）。
- 模型②（单窗口切换对话）：从 DOM/URL 提取当前会话标识——优先 `location.hash` 中的会话 ID；兜底会话列表选中项特征。每轮轮询带当前值。
- 统一封装 `getConvId()`，客户端只管每轮上报，服务端以**最近一次上报**为准。

**获取/释放时机**：
- `POST /open` 增加 body `{conv}`。服务端：owner.json 不存在或 `conv` 相同 → 认主（写 owner.json）；被他人持有 → `{ok:false, error:'occupied-by-other'}`，**不 spawn 宿主**。
- 释放：仅 (a) `POST /close`（携带任意 conv 均可，见下）(b) DSH 进程重启。**不做"未见 N 秒自动释放"**——单窗口模型下用户切走对话不该丢锁（"不能抢"）。
- 兜底死锁解除：被占用对话的设置面板显示"虚拟桌面已被其他对话占用"，其「关闭」按钮可用（关闭是显式用户操作，不算抢）。此交互待用户拍板，默认启用。
- MCP 工具 `vd_open`：同样检查 owner.json；`vd_close` 释放。工具侧无 conv 上下文 → 工具调用视为"当前对话"操作（UNCLEAR，见 §5）。

**红常亮圆点驱动**：
- `refreshDot()` 的 GET 加 `?conv=`；`readStatus()` 新增 `occupied: owner 存在 && 宿主 alive`、`ownedByMe: owner.conv === 本次请求 conv`。
- `paintDot()` 优先级：`locked > reveal 状态 > busy > on/off`。`status.occupied && !ownedByMe` → `dot.el.dataset.state = 'locked'`。
- CSS 新增（不碰现有规则）：`.dvd-dot[data-state=locked]::before{background:#d94a4a;box-shadow:none}`。灰/绿语义与揭示动画一字不动。

**胶囊弹窗**：复用现有 `.dvd-tip` 节点（已验证的 DSH 风格深色胶囊）。locked 态：hover 文案 `已在其他对话使用`；点击走 `flashNotice('已在其他对话打开了虚拟桌面，请回到占用它的对话关闭')`，不发任何请求。`paintDot()` 的 tip 文案分支加 locked 情况（注意与 noticeTimer 的既有互斥）。

**"其他对话点打开被拒"路径**：设置面板 `act('open')` → `result.error === 'occupied-by-other'` → `setNote('已在其他对话打开了虚拟桌面；回到那个对话关闭后才能在这里打开。')`；按钮不禁用（点了有明确反馈，避免假死回归 f25 教训）。

#### 3.2 功能 B：仅对话页显示（多隐藏源优先级）

**隐藏源全景（mini 模式，优先级从高到低，全部=park，互不冲突）**：

| 源 | 信号 | 现状 |
|---|---|---|
| 用户隐藏 | `hidden.flag` | 已有（SyncVisibility） |
| 设置互斥 | `suspended.flag` + settingsHiddenRect | 已有（f24~f25） |
| owner 隐藏 | owner 不可见/被盖 | 已有（f23） |
| **页面归属** | `page-away.flag`（新） | f41 新增 |

**页面探测（client.js）**：
```
onConversation() = 
  存在 button[aria-label="更多操作"] 且 rect.width>0 && rect.height>0
  && !settingsPanelOpen()
```
- 依据：dotAnchor 已用该 aria-label 锚点跨版本稳定；遵守"hash 类名不可依赖"教训。一次性 `console.debug('[dvd] page detect', found)` 诊断日志（仿 settingsHit1Logged 模式）。
- 探测频率：并入现有 `setInterval(syncSuspend, 120)` 同一轮询，去重后 `POST /dsh-virtual-desktop/page {on: !onConversation()}`（on=true 表示离开对话页）。
- 圆点联动：`tickDot()` 中 `!onConversation()` → `hideDot()`（防 anchor 在非对话页仍存在的意外）。
- DSH 最小化（visibilityState=hidden）不算页面离开（owner 隐藏机制接管）。

**宿主（dsvd.cs）**：
- 新增 `static string PageFlag = Path.Combine(Dir, "page-away.flag")`。
- `SyncSuspend()` mini 分支：`bool want = File.Exists(SuspendFlag) || File.Exists(PageFlag);`——页面离开与设置互斥走**同一条** `settingsHidden → ParkForSettings(true) → RestoreFromSettings()` 路径（复用 f24~f25 全部已验证恢复语义：屏外 parked、关设置首帧不闪、RestoreFromSettings 的"只在真正显示时归位"等）。`settingsHiddenRect` 语义不变。
- 大窗分支**不动**（页面归属只约束小屏，大窗行为不变，避免 §16.8 D2 类冷启动回归）。
- `Status().visible` 计算式追加 `&& !pageAway`（仿 settingsHidden 项），前端设置页"窗口：显示中/已隐藏"如实反映。
- index.js `/page` 端点：`body.on===true → writeFileSync(PageFlag,'1') else rmSync`，回 `{ok:true, pageAway}`；`resetForDshSession` 清理列表追加 PageFlag。
- PANEL_PATH 挖洞只随设置互斥走（页面离开时对话页在上层，无需挖洞，保持 park 即可）。

#### 3.3 功能 C：虚拟桌面专属 MCP 工具集

**工具清单（index.js，全部走 defineTool 既有格式，描述文案明确引导"操作发生在隔离的虚拟桌面子会话中，不影响用户真实电脑"）**：

| 工具名 | 参数 | 行为 |
|---|---|---|
| `vd_screen` | 无 | 截取子会话当前画面，返回 `{ok, text, path, width, height, base64?}`（JPEG 落盘 %TEMP%\vd\vd-cap.jpg；若 defineTool 支持 image 内容块则同时返回 base64，否则 text 里带路径与尺寸说明） |
| `vd_click` | `x,y`(像素，子会话分辨率), `button?: 'left'|'right'|'double'` | 移动+点击 |
| `vd_move` | `x,y` | 移动光标 |
| `vd_scroll` | `x,y`, `delta:number`(负=向下，格) | 移动后滚轮 |
| `vd_type` | `text:string` | Unicode 文本注入（\n → 拆成 Enter 键） |
| `vd_hotkey` | `keys:string` 如 `"ctrl+shift+esc"`, `"win"`, `"alt+f4"` | 组合键（服务端解析成 VK 序列） |

**命令通道（文件队列，沿用现有文件总线模式）**：
```
index.js execute() → 校验 dsvdAlive() → 写 %TEMP%\vd\vd-cmd.json
  { seq, op:'click'|'move'|'scroll'|'type'|'hotkey'|'cap', ...参数, at }
→ dsvd.exe Poll(200ms) 发现 seq 变化 → guestAlive 检查
  → 按命名管道 dsvd_input 写入批量行（一次连接多行）
  → 写 %TEMP%\vd\vd-cmd-result.json { seq, ok, error, w, h, capPath? }
→ index.js 轮询 result（200ms×最多 15 次 = 3s 超时）→ 组装返回
```
- seq 单调递增防串包；宿主侧忽略 `seq <= lastSeq` 的命令。
- 坐标归一化：**dsvd.exe 负责**（它知道子会话分辨率 width/height）：`nx = x * 65535 / (w-1)`，管道协议一律传 0~65535 绝对值。工具参数用像素（AI 从 vd_screen 拿到 `width/height` 后直观换算）。

**guestkey 协议扩展（只加不改，现有 10 命令一字不动）**：

| 命令 | guestkey 动作（SendInput） |
|---|---|
| `M nx ny` | MOUSEEVENTF_ABSOLUTE\|MOVE |
| `MC nx ny b` | move + 按下/抬起（b: 0左 1右 2中；双击由宿主发两次 MC） |
| `MD nx ny b` / `MU nx ny b` | 按下 / 抬起（拖拽用） |
| `W nx ny d` | move + MOUSEEVENTF_WHEEL（d=格数，正向上） |
| `TX <utf8 文本>` | 逐字符 KEYEVENTF_UNICODE down/up |
| `KD vk` / `KU vk` | 虚拟键按下/抬起（组合键由宿主拆成多行批量） |

- 管道编码：`new StreamWriter(pipe)` 默认 UTF8，guestkey `StreamReader` 同 → 中文 TX 无障碍；TX 行内禁止 \n（服务端已拆行）。
- 绝对坐标说明：子会话单显示器 1920×1080，MOUSEEVENTF_ABSOLUTE 0~65535 恰好覆盖全屏，无需 VIRTUALDESK 标志。

**截屏**：dsvd.cs 新增 `CaptureRdpToFile(path)`——复用 `CaptureRdp` 的三级降级（PrintWindow(form) → PrintWindow(ax) → FromScreen），从返回的 SnapshotOverlay 取位图存 JPEG（质量 ~80）。parked/隐藏时 PrintWindow 依然有效（f0.5.14 已验证被遮挡可抓）。

**宿主命令处理链改动（dsvd.cs）**：
- 新增静态 `lastCmdSeq` + `ProcessAutomationCmd()`：Poll 内每轮调一次（在 CheckUi 之后），读 vd-cmd.json（正则/JSON 宽松解析，仿 ReadSettingsPanel），幂等判断，组装批量行写入管道（复用 keyQueue 消费者的管道写法，但**独立方法**，不混入键盘钩子路径）。
- 结果写 vd-cmd-result.json（UTF-8 无 BOM，index.js readJson 已剥 BOM 双向兼容）。

#### 3.6 guestkey.exe 部署与更新机制（新造）

- **部署源**：dsvd.exe 启动时把**同目录**的 guestkey.exe 复制到 `%APPDATA%\dsh-virtual-desktop\guestkey.exe`（dsvd.exe 与 guestkey.exe 同在插件 tools/ 下，用户重编译后 dsvd.exe 更新即带新 guestkey）。
- **版本戳**：复制前比较 `%APPDATA%\dsh-virtual-desktop\guestkey.version`（内容=宿主版本常量，如 `f41`）；一致则跳过。
- **生效时机**：guestkey.exe 由子会话登录（Startup 快捷键）启动，**更新需子会话重新登录/重启 guestkey 才生效**。宿主不做跨会话 kill（风险大收益小）。
- **旧版探测**：dsvd 收到 guestkey 无法识别的命令时管道不报错但无效果——兜底：`ProcessAutomationCmd` 写 result 前先发 `PING` 探活（现有命令），探活失败 → result `{ok:false, error:'guest-not-alive'}`；工具层把它转成明确文案"子会话输入代理未就绪，请重新登录虚拟桌面子会话后重试"。
- **功能 C 工具前置检查**：execute() 先 `GET` status，`connected!==true` → 直接返回"虚拟桌面未运行，先打开虚拟桌面"。

### 4. 程序调用流（关键路径）

见 `docs/sequence-diagram.mermaid`（占用锁 open 拒绝链 / 页面离开 park 链 / 自动化命令链）与 `docs/class-diagram.mermaid`。

### 5. Anything UNCLEAR（假设与待拍板）

1. **DSH 对话架构未定论**：T02 第一步必须真机验证（开两个对话 → 各自 sessionStorage 是否隔离 / location.hash 是否含会话 ID / 是否各有圆点）。两模型兼容方案已内建（§3.1），验证后只需启用对应分支。
2. **MCP 工具会话上下文**：工具 execute 时框架是否暴露"来自哪个对话"未知。假设=无；工具侧占用检查退化为"桌面空闲才可 vd_open，被占用返回错误"（不区分是不是本对话）——与 UI 锁一致足够用。
3. **defineTool 是否支持 image 输出块**：vd_screen 先返回文件路径+尺寸文本；若框架支持 `[{type:'image',...}]` 再升级为内嵌 base64（T04 时查 @deepseek-ai/dsh-tools 类型定义决定）。
4. **被占用对话能否关闭别人的桌面**：默认允许（死锁兜底），文案明确提示。待用户拍板，若否 → 只能回 A 关闭，接受极端死锁需 DSH 重启。
5. **单窗口模型下同窗口多对话同时可见**（分屏）：视为极端场景，不做适配（owner 绑定前台窗口，行为=跟随前台）。
6. **大窗模式与页面归属**：只约束小屏；大窗用户手动开关，不做自动隐藏。

---

## Part B · 任务分解

### 6. 依赖包

无新增第三方包。全部使用现有环境：
- Node 内置：`fs`（index.js 已有）、命名管道由 dsvd.cs/guestkey.cs 承担
- `@deepseek-ai/dsh-tools` 的 `defineTool`（已有依赖）
- .NET Framework（csc，用户本机编译，脚本 build-fixes-*.cmd）

### 7. 任务列表（按依赖排序）

> 阶段 1 = 功能 B（最小、独立、先验证状态机）；阶段 2 = 功能 A（依赖 B 的隐藏/圆点状态机收敛）；阶段 3 = 功能 C（协议扩展+工具集，最大）。T03 与 T01/T02 改动区域不重叠，可并行。

---

**T01 · 阶段1 · 功能 B：页面归属（探测 + 端点 + 宿主 park 叠加）**
- Source Files: `client.js`、`index.js`、`tools/dsvd.cs`、`tools/build-fixes-f41.cmd`（新建）
- Dependencies: 无
- Priority: P0
- 内容：client.js `onConversation()` 探测 + `/page` 上报（120ms 轮询去重）+ 非对话页 hideDot + 一次性诊断日志；index.js `/page` 端点 + PageFlag 常量 + resetForDshSession 清理 + status 透出 `pageAway`；dsvd.cs PageFlag 常量 + SyncSuspend mini 分支并入 + Status().visible 追加 pageAway 项 + 大窗分支零改动；新建编译脚本（纯 ASCII、无 taskkill、OUT=dsvd_0.5.22f41.exe）。
- 验收：①对话页小屏正常显示，切到插件市场/插件/自动化任务页 ≤0.5s 小屏隐藏（状态页"窗口：已隐藏"）；②切回对话页小屏原位恢复、无闪黑、位置正确；③设置互斥与页面归属叠加：设置开着切页面再回来，关闭设置后小屏恢复；④回归 §17.6 全部 12 条（小屏不乱消失/圆点可点/缩回不偏）；⑤真机 console 出现一次 `[dvd] page detect ...`。

**T02 · 阶段2 · 功能 A：跨对话占用锁（服务端权威 + 红圆点 + 拒绝交互）**
- Source Files: `index.js`、`client.js`、`CHANGELOG.md`
- Dependencies: T01
- Priority: P0
- 内容：**首步真机验证对话架构**（sessionStorage 隔离性 / hash 会话 ID / 多圆点），按结果启用 getConvId 分支；index.js owner.json 读写 + `/open`/`/close`/`/status?conv` 改造 + occupied/ownedByMe 字段 + resetForDshSession 清理 + vd_open/vd_close 工具占用检查；client.js 红色态 CSS（locked）+ paintDot 优先级 + tip 文案 + flashNotice 拒绝反馈 + 设置面板被拒 setNote + 占用状态显示与兜底关闭按钮。
- 验收：①A 打开后，B 的圆点红色常亮、hover 显示"已在其他对话使用"、点击弹出拒绝提示且不发请求；②B 设置面板点"打开虚拟桌面"得到明确拒绝文案，宿主未 spawn 新进程；③A 一切正常（圆点灰/绿、小屏、设置）；④B 不可能在任何路径把 A 顶掉（无自动抢）；⑤A 关闭后 B 立即可开（圆点恢复语义）；⑥DSH 重启后锁清空；⑦灰/绿语义与揭示动画回归无变化。

**T03 · 阶段3a · 功能 C：子会话执行基座（guestkey 协议扩展 + 宿主命令通道 + 部署机制）**
- Source Files: `tools/guestkey.cs`、`tools/dsvd.cs`、`tools/build-fixes-f41c.cmd`（新建）
- Dependencies: 无（与 T01/T02 可并行）
- Priority: P1
- 内容：guestkey.cs 新增 M/MC/MD/MU/W/TX/KD/KU 分支（现有 10 命令一字不动）+ 版本日志行；dsvd.cs lastCmdSeq + ProcessAutomationCmd（Poll 消费 vd-cmd.json → 管道批量写 → vd-cmd-result.json）+ CaptureRdpToFile + 坐标归一化 + guestkey 部署/版本戳/PING 探活；新建 guestkey 同轮编译脚本。
- 验收：①编译产物落盘 dsvd.exe + guestkey.exe 且部署复制正确（version 戳更新）；②手工构造 vd-cmd.json：move/click/type/scroll/hotkey 在子会话内生效、真实桌面零影响（焦点、鼠标全程不动）；③seq 幂等：重复命令不重复执行；④PING 探活失败时 result 写 guest-not-alive；⑤现有 WIN/ALT/TAB/F4/PING 行为回归不变（大窗键盘路径）；⑥guestkey.log 出现新命令记录。

**T04 · 阶段3b · 功能 C：MCP 工具集注册（index.js 六工具）**
- Source Files: `index.js`、`README.md`、`docs/f41-tools.md`（新建：工具参数/坐标规范/示例）
- Dependencies: T03
- Priority: P1
- 内容：defineTool 注册 vd_screen/vd_click/vd_move/vd_scroll/vd_type/vd_hotkey（描述文案引导 AI"操作发生在虚拟桌面内，不影响真实电脑"）；文件队列写入 + result 轮询（3s 超时）+ 前置检查（未认证/未运行/占用提示）+ vd_type 换行拆分 + vd_hotkey VK 解析表；查 defineTool 是否支持 image 输出块并落地 vd_screen 返回形态；README 工具章节。
- 验收：①DSH 对话里 AI 调 vd_screen 拿到子会话截图（路径/尺寸正确，画面=小屏所见）；②AI 用 vd_click/vd_type 完成一次"打开记事本并输入文字"全流程，全程真实电脑无任何输入泄漏；③虚拟桌面未开时调用返回明确引导文案；④每个工具 3 秒超时返回可读错误；⑤现有 vd_status/vd_open/vd_close/vd_configure 回归不变。

**T05 · 集成收尾：回归清单 + 文档同步**
- Source Files: `CHANGELOG.md`、`README.md`、`docs/f41-design.md`（验收清单回填）
- Dependencies: T01, T02, T03, T04
- Priority: P2
- 内容：汇总用户执行步骤（双击 build-fixes-f41.cmd + build-fixes-f41c.cmd、重启 DSH、子会话重新登录一次使新 guestkey 生效）；三功能交叉回归清单（占用中切页面、占用中开设置、自动化进行中切页面/开设置的 park 交互）；f27~f40 保护项逐条核对表；文档定稿。
- 验收：①交叉场景清单逐条可执行；②§18 全部保护项未被破坏的静态核对结论写入文档；③用户操作步骤一步不缺。

### 8. Shared Knowledge（跨任务约定）

- **f27~f40 保护清单（一字不可破坏）**：f27/f28/f29 焦点与修饰键防卡键、f30 watchdog、f31 GrabFocusOnConnect=false、f32 前台防线/无 HWND_BOTTOM、f33 挖洞防白截断、f34 RdpState 抖动、f39c miniGeometry 三层降级、f40 ui.json 最小化。改 dsvd.cs 只在指定方法内动刀。
- guestkey 现有命令（WIN/WINUP/ALTDOWN/ALTUP/TABDOWN/TABUP/F4DOWN/F4UP/ALTTAB/PING）协议与语义一字不动；圆点灰=开/绿=关语义不变，红 locked 是新增强态且优先级最高。
- 文件总线约定：所有 C#→JS 状态文件 UTF-8（JS 侧 readJson 剥 BOM）；JS→C# 配置文件 C# 侧用宽松正则解析（仿 ReadSettingsPanel），别用严格 JSON 反序列化；`.cs` 文件保持 UTF-8 BOM + CRLF。
- 编译：用户双击 `build-fixes-*.cmd`（纯 ASCII、无 taskkill、OUT 版本号递增）；前端 client.js/index.js 硬链接，reload DSH 即生效。
- 坐标约定：工具层=子会话像素；管道层=0~65535 绝对归一（dsvd.exe 换算）。
- 所有新状态文件放 `%TEMP%\vd\`（Dir 常量），命名蛇形；所有新 flag 必须进 `resetForDshSession()` 清理列表。
- 诊断日志模式：一次性 `console.debug('[dvd] ...')`（仿 settingsHit1Logged），宿主侧 `W_("...")`。

### 9. 任务依赖图

```mermaid
graph TD
    T01["T01 功能B 页面归属<br/>(client.js+index.js+dsvd.cs+build脚本)"]
    T02["T02 功能A 占用锁<br/>(index.js+client.js+CHANGELOG)"]
    T03["T03 功能C 执行基座<br/>(guestkey.cs+dsvd.cs+build脚本)"]
    T04["T04 功能C MCP工具集<br/>(index.js+README+docs)"]
    T05["T05 集成回归+文档<br/>(CHANGELOG+README+design)"]
    T01 --> T02
    T03 --> T04
    T01 --> T05
    T02 --> T05
    T04 --> T05
```

### 10. 风险清单与兜底

| # | 风险 | 兜底 |
|---|---|---|
| R1 | DSH 对话架构两模型不确定，convId 方案选错 → 锁失效或误锁 | getConvId 双分支内建；T02 首步真机验证；最坏情况（同 webContents 多 tab 且无 hash）退化为"每窗口一把锁"并在文档声明局限 |
| R2 | 页面探测 aria-label 锚点被 DSH 改版移除 → 小屏永远隐藏或永不隐藏 | 一次性诊断日志定位；探测失败（找不到锚点）默认视为"在对话页"（宁可多显示，小屏绝不凭空消失——对齐 f39c 兜底哲学）；按 §6.3 重校 |
| R3 | guestkey 更新需子会话重登录才生效，用户不知道 | 版本戳+PING 探活+明确错误文案；T05 操作步骤写明"重编译后子会话需重新登录一次" |
| R4 | vd_screen 截图体积大（1920×1080 JPEG ~150KB→base64 ~200KB）撑爆工具输出 | JPEG 质量 80；文件路径返回为主，base64 视框架能力为辅 |
| R5 | 文件队列 200ms 延迟 × 多步自动化太慢 | 单步 200~400ms 对 AI 自动化可接受；后续优化空间（批处理 seq）已在协议留余地（多行批量已支持） |
| R6 | 红点与 busy 呼吸动画/揭示动画状态冲突 | paintDot 优先级链 locked 最高；flashNotice 与 noticeTimer 既有互斥沿用 |
| R7 | T01/T03 都改 dsvd.cs，合并冲突 | 区域完全隔离（SyncSuspend vs ProcessAutomationCmd/CaptureRdp）；T05 统一静态核对（括号平衡+关键符号计数，仿 §18.5） |
| R8 | 自动化命令在宿主 parked/动画中执行产生怪异行为 | ProcessAutomationCmd 前置守卫：animating/suspended 时 result 返回 `busy-parked`，AI 重试即可 |
| R9 | B 对话能关 A 的桌面（默认启用）引发争议 | 已列 UNCLEAR 待拍板；若否决，死锁时 DSH 重启兜底（resetForDshSession 全清） |
