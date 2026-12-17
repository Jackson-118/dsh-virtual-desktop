# Changelog

## 0.5.37（2026-12-17 显式接入 DSH HTTP 路由准入）

- **背景**：awesome-dsh-plugin 收录条目因插件 `engines.dsh` 允许低于 0.2.3 的旧版 DSH 且 `webServer` 路由未显式声明准入策略，被维护者补了“注册了未接入 DSH 路由准入的 HTTP 路由”披露备注。
- **改动**：`index.js` 的 `route()` 注册 entry 增加 `auth: 'required'`（与 DSH 0.3.0-rc.3 默认准入一致，并保留 handler 内 loopback 检查）；`package.json` 的 `engines.dsh`、`dsh.compatibility.dsh` 以及 `@deepseek-ai/dsh-tools` 依赖范围收紧为 `>=0.2.3 <0.4.0`；README 系统要求同步改为 `0.2.3` 及以上。
- **不变**：`tools/dsvd.exe`、`tools/guestkey.exe`、`client.js` 和构建标签 `f80-multi` 未改，运行时行为不变。

## 未发布 · f81（2026-12-16 DSH 0.3.0-rc.3 重装 0.5.35 后：虚拟桌面弹 CrossDeviceResume 系统报错框、guestkey 没启动、腾讯电脑管家托盘跑到子会话）

- **现象**：用户更新 DSH 后从插件页重装失败（`ERR_PNPM_GIT_RESOLVE_FAILED: 'git' 不是内部或外部命令` / GitHub 超时），助手改为 `dsh plugin --profile desktop add @manbaout-08/dsh-virtual-desktop@0.5.35` 从 npm 装回。重新打开虚拟桌面后弹出标题为 `C:\WINDOWS\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe` 的「Windows 无法访问指定设备、路径或文件」系统框，同时主桌面腾讯电脑管家托盘图标消失、跑到子会话。
- **根因**：子会话登录时 Windows 偶发/整场跳过全部用户级启动项（`UserInitMprLogonScript` / HKCU Run / Startup 快捷方式均不执行；实测 dsvd 里先试过 RDP `SecuredSettings.StartProgram` 也被 `ConnectToChildSession` 忽略）。`guestkey.exe` 因此没有启动，`DIALOGGUARD` 没人关 `CrossDeviceResume` 报错框，`STARTUPGUARD` 也没人拦托盘副本。另腾讯 `QQPCTray.exe` 是同用户跨会话单实例且有自我保护（`Process.Kill` 返回拒绝访问），子会话副本起来后会把主会话托盘挤掉且注销子会话也不会自己回来。
- **修复（`tools/dsvd.cs`）**：
  - **任务计划 RunEx 投放 guestkey**：宿主启动时用任务计划 COM 注册隐藏、无触发器的按需任务 `DSH-VirtualDesktop-GuestKey`（当前用户 InteractiveToken / LeastPrivilege，无需管理员），子会话出现后调用 `IRegisteredTask::RunEx(flags=4 TASK_RUN_USE_SESSION_ID, childSid)` 直接把 `guestkey.exe` 投进子会话；首次失败（会话还没就绪）每 1.5s 重试，直到 `guestkey.runtime.<sid>` 落盘，最多 5 次。彻底不再依赖会被跳过的 Run/Startup 启动项，原有启动项保留兜底。
  - **主桌面腾讯托盘自愈**：宿主启动时记录 `QQPCTray.exe` 路径（运行进程优先、注册表卸载项兜底），子会话期间每 500ms 检查主会话是否还有 `QQPCTray`；缺失就在主会话重新启动它（4s 冷却），新实例会把子会话副本替掉，主桌面托盘恢复且子会话不再留托盘。
- **不变**：`guestkey.cs`/`index.js`/`client.js` 未改；`EXPECTED_HOST_BUILD`/`GuestKeyBuildTag`/`BuildTag` 保持 `f80-multi`（避免 DSH 运行中已加载插件误判 build mismatch 重启宿主）；`package.json` 0.5.36；`dsvd.exe` 164,352 B（SHA256 前 12 位 `BBE045E8458E`），`guestkey.exe` 仍 48,128 B（`2ED44708B2B6`）。
- **实测（真实子会话 53）**：`dsvd.exe --hidden` 连接子会话 53：`f81 guest launcher task registered: DSH-VirtualDesktop-GuestKey (ok)` → `RunEx sid=53 ok enginePid=9228` → `guestkey.log`：`DIALOGGUARD started sid=53`、`STARTUPGUARD started sid=53`、`guestkey build f80-multi`；宿主 `pre-kill CrossDeviceResume` 正常，guestkey 无 `DIALOGGUARD found`（无报错框残留）；`QQPCTray` 仅剩主会话 PID 18828（子会话副本 15780 已被替掉），主会话托盘 10s+ 稳定；`dsvd.log` 记 `main QQPCTray missing -> relaunched in host session`。测试子会话/测试 dsvd 已清理，主桌面 `QQPCTray` 已恢复。
- **部署**：`tools/dsvd.exe` 同步到 `C:\Users\19172\.dsh\plugins\dsh-virtual-desktop\tools\` 与 `C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop\tools\`；`package.json`/`CHANGELOG.md` 同步两处；未改动 `guestkey.exe`（仍 48,128 B / `2ED44708B2B6`）。已清理临时任务 `DSHTestCloseQQ`/`DSHTestGuest`、测试脚本与 `dsvd_test.exe`。

## 未发布 · f80（2026-12-16 5 只虚拟鼠标并行各做各的；只保留光标平滑移动+点击按下，去掉路线/圆环/火花等背景特效）

- **需求**：用户要求多鼠标并发（每个鼠标各干各的），移动/拖动时不要画路线/轨迹线；随后进一步明确不要「爆炸」特效——点击后背景不许出现圆环、放射火花、中心闪光/柔光等，只要像主桌面鼠标那样移动到哪、点击时轻微按下即可；滚动不要箭头，光标周围不要光晕/光圈。
- **5 个独立虚拟鼠标（`tools/dsvd.cs` `CursorAnim`）**：单全局状态改为 5 个独立 `SlotState`（各自 HasPos/X/Y/Moving/Drag/Press 状态与淡出计时，全部空闲才停表藏层）；`assets/cursors/` 映射 1 蓝 blue、2 粉 pink、3 紫 purple、4 白 white、5 金 gold（新增 `gold.cur`，由 blue 素材像素重着色生成，替换暗底几乎看不见的黑光标；不再用金色光环补可见性）。
- **极简动画（彻底去掉所有背景特效）**：删除 `DrawRipple`、`DrawScroll`、`DrawCursorHalo` 及 Ripple/ScrollFx 队列、拖影线/发光轨迹/流动箭头/起点终点光圈/八向火花/双圈/中心闪光；只保留光标本体 220ms easeOutCubic 平滑移动到目标点（`Move`/`Click`/`Scroll` 都先平滑滑过去，不跳）、点击时箭头自身 0.86→1.0 轻按回弹（150ms，连击按 160ms 间隔重复）、拖动时按住平滑移动（0.90 轻微压下）；拖动 startDelayMs 仍用于多鼠标并行顺序对齐。屏幕背景上不再绘制任何线条、圆环或粒子。
- **宿主协议与插件 API**：`dsvd.cs` 支持 move/click/scroll/drag 的 `cursor=1..5`，新增 `parallel` 命令（plan 行协议 `move|slot|x|y`、`click|slot|x|y|b|count`、`scroll|slot|x|y|delta`、`drag|slot|x1|y1|x2|y2|b`；同次不允许重复 cursor，最多 16 条；非 drag 同轮并发、多 drag 按 440ms 排队与 guestkey 单输入队列一致）。`index.js` 为单工具增加 `cursor` 参数并新增第 13 个工具 `vd_parallel(mouse1..mouse5)`（至少 2 只鼠标），更新所有工具描述与 README 为「1 蓝 2 粉 3 紫 4 白 5 金；只动光标，不画背景特效/轨迹线」。`package.json` 0.5.35，构建标签仍 `f80-multi`。
- **编译**：`csc` exit=0；`tools/dsvd.exe` 158,720 B（SHA256 前 12 `DB5B29C46A9E`）；`tools/guestkey.exe` 48,128 B（SHA256 前 12 `2ED44708B2B6`，f80 二修未改 guestkey）；`node --check index.js` 通过。
- **实测（真实子会话）**：
  - session 53：dsvd 连接新建子会话，guestkey 自动拉起（`guestkey build f80-multi`）；`parallel` 5 鼠标落位/并行移动/并行点击、`drag cursor=1`、混合 `parallel`（drag/move/click/scroll/move）、单工具 `click cursor=2` 全部 `ok:true`；dsvd.log 记 `automation parallel ok n=5` / `automation drag ok n=1` / `automation click ok n=1`，guestkey.log 记 `automation M/MC/W/DRAG`，证明 5 鼠标并行输入链路与 guestkey 协议真实可用。
  - 最终克制版视觉抓帧（真实连上子会话 38 的 dsvd，320×180 mini 窗口抓 121 帧，见证据 31）：`00_placed` 5 个彩色光标（蓝/粉/紫/白/金）同屏；`01_parallel_move` 5 个光标同时平滑移动、无轨迹线；`02_parallel_click` 原位点击仅光标自身按一下，背景无圆环/火花/闪光；`03_drag_noline` 单光标拖动中段无轨迹/光圈；`04_mixed_parallel` 拖/移/点/滚/移 5 只并行同屏；`05_click_cursor2` 单工具 cursor=2 生效。该轮为隔离测试用 dummy 宿主，Windows 偶发未执行 Run/Startup 启动项，guestkey 未在该子会话拉起，因此命令回执为 `guest-not-alive`（不影响宿主 CursorAnim 光标本体绘制）；同版本 guestkey 真实输入链路以上一轮 session 53 全部 `ok:true` 为准。
- **部署与清理**：`index.js`/`package.json`/`README.md`/`CHANGELOG.md`/`tools/dsvd.cs`/`tools/dsvd.exe`/`tools/guestkey.cs`/`tools/guestkey.exe`/`tools/assets/cursors/gold.cur` 同步到 `C:\Users\19172\.dsh\plugins\dsh-virtual-desktop` 与 `C:\Users\19172\.dsh\profiles\desktop\node_modules\@manbaout-08\dsh-virtual-desktop`；`%APPDATA%\dsh-virtual-desktop\guestkey.exe` 为 48,128 B / `guestkey.version`=`f80-multi`。测试探针 Run 键、Startup 快捷方式、计划任务与 vdprobe.exe 已清除，`UserInitMprLogonScript` 已恢复为 guestkey 路径，测试 dummy 宿主窗口与残留子会话已清理。

## 未发布 · f79（2026-12-16 虚拟桌面看不到鼠标点击/拖动动画；打开虚拟桌面后腾讯电脑管家等托盘软件跑到子会话、主桌面图标消失）

- **动画问题根因**：f54/f56/f57/f59 的旧实现只有极轻微的移动/点击/滚动提示（点击涟漪 alpha 58、半径 8→20px，光标压到 10~11px），观感几乎不可见；且没有拖动工具/拖动协议，AI 在 Blender 等场景里拖拽时只能靠脚本或拆成移动，虚拟桌面不显示任何拖动轨迹。
- **动画修复（`tools/dsvd.cs` `CursorAnim`）**：点击改为按左/右/中键配色的「外发光主环 + 延迟第二圈 + 8 向火花 + 中心柔光/白点 + 按下压缩回弹」（`RippleMs=560`）；移动加 12 点拖影（`TrailMs=340`）和光标光晕；新增 `CursorAnim.Drag(x1,y1,x2,y2,button,duration)`，440ms 内绘制起点、青蓝发光宽线 + 主色线 + 高光、沿轨迹流动的箭头、抓取点脉冲圈，松手后终点双圈扩散并保留 480ms 余像；滚动箭头加粗、加阴影和青蓝配色；光标最小尺寸提升到 12px。
- **新增 `vd_drag` 工具**：`tools/guestkey.cs` 新增 `DRAG` 协议与 `DoDrag`（按下 → 22 步×20ms 平滑移动 → 抬起，真实投递鼠标输入到子会话）；`tools/dsvd.cs` 新增 `drag` 命令分支并同步播放拖动动画；`index.js` 注册第 12 个工具 `vd_drag(x1,y1,x2,y2,button=left|right|middle)`，并在 `vd_screen` / 工具描述与 README 中明确要求 AI 的所有点击/移动/滚动/拖动都走 `vd_*` 工具（不要用 Blender 脚本或后台代码代替鼠标），否则不会触发虚拟鼠标动画。
- **托盘/杀毒软件迁移问题根因**：子会话是一次新的同用户登录，Windows 会再次执行 HKCU/HKLM Run、RunOnce、启动文件夹等开机启动项；单实例/托盘类安全软件在子会话再起一份后接管单实例，导致主会话托盘退出、主桌面图标「消失」，必须手动重开。
- **启动项守卫（`tools/guestkey.cs`）**：`Main` 拿到单实例锁后紧接 `DIALOGGUARD` 启动 `STARTUPGUARD`，早于 Explorer/启动项。启动时快照其它非零会话（主会话）正在运行的进程名，并解析 HKCU/HKLM Run/RunOnce、WOW6432Node Run/RunOnce 与用户/公共启动文件夹的可执行名；之后 32 秒（前 8 秒 50ms、之后 120ms 轮询）只结束本会话中「同名、非 Windows 目录、无可见主窗口且不在白名单」的进程，白名单含 explorer/dwm/系统 shell/guestkey/Blender/Edge/Chrome/Python/Node/PowerShell 以及输入法 `ChsIME`、`TabTip`（避免误杀导致输入法反复重启）。日志记录 `STARTUPGUARD started/killed/kill failed/finished`。
- **实测（真实子会话）**：`dsvd.exe` 以真实环境启动连接新建子会话 52，`guestkey.exe` 正常拉起（`guestkey build f79-anim`、`STARTUPGUARD started sid=52`）。`vd_click` 与 `vd_drag` 命令均返回 `ok:true`，`guestkey.log` 记录 `automation MC ...`、`automation DRAG 14343,34013 -> 51226,31583 b=0 steps=22 delay=20`；真实截图抓到 16 帧点击（双圈+8 向火花+中心闪光）和 22 帧拖动（青蓝发光轨迹+流动箭头+抓取圈+终点扩散环），见证据 29。
- **守卫实测**：在主会话启动带 Run 键的无窗口托盘探针 `probe_tray.exe` 模拟驻留安全软件；子会话 52 登录后 `STARTUPGUARD` 在 7.1s 时击杀子会话副本（`killed name=probe_tray pid=26232 session=52`），主会话探针 PID 28748 始终存活；随后还拦下 `cncmd`、`WidgetBoard`、`AUEPMaster`、`lghub_system_tray`、`TranslucentTB` 等子会话重复托盘副本，`STARTUPGUARD finished killed=7 candidates=66 sid=52`，且不再出现 `ChsIME` 被杀风暴。只读访问被拒绝的管理员级进程会记录 `kill failed`，不阻塞其它拦截。测试后已清理测试 Run 键、探针与子会话。见证据 30。
- **构建与部署**：`EXPECTED_HOST_BUILD` / `GuestKeyBuildTag` / `guestkey.cs BuildTag` 统一为 `f79-anim`，`package.json` 0.5.34；`dsvd.exe`（162,816 B，SHA256 前 12 位 `C7ABE38B4423`）、`guestkey.exe`（47,616 B，SHA256 前 12 位 `259CD2258E22`）重编译并通过 `node --check index.js`，已同步插件安装目录、`%APPDATA%\dsh-virtual-desktop\guestkey.exe` 与 `guestkey.version`，DSH 已正常重启。

## 未发布 · f78（2026-12-16 点「新建会话」后的空白新对话页右上角没有圆点，只能回旧对话关闭虚拟桌面）

- **根因（`client.js` `dotAnchor()`）**：新建会话尚未发第一条消息时，DSH 使用居中的欢迎/输入页布局，对话区右上角只有「打开右侧边栏」按钮，**没有「更多操作」⋮**。原锚点逻辑只认「更多操作/更多/More」或「⋮ 左侧同排按钮」，而「打开右侧边栏」被 `SIDE_DOCK_LABEL_RE` 排除，导致 `dotAnchor()` 返回 `null` → `tickDot()` 每帧 `hideDot()`；虚拟桌面宿主仍在运行，但新对话页右上角看不到圆点，只能回到旧对话或设置里关闭。发第一条消息后 DSH 渲染出带 ⋮ 的会话头，圆点才会自行回来。
- **修复**：`dotAnchor()` 在找不到「更多操作」时增加角落兜底：取对话区（`right <= convRight + 2`）右上角 `top < 110`、`right > innerWidth * 0.5` 最靠右的可见小按钮（空白页即「打开右侧边栏」）作为锚点，`dotAnchorIsMore=false`，圆点落在其左侧，位置与普通对话顶栏一致。原有设置面板隐藏、右侧边栏展开隐藏、离开对话页隐藏、占用锁与揭示动画等逻辑不变；发第一条消息后仍自动切回原「⋮ 左侧」锚点。
- 仅改 `client.js`，宿主构建仍为 `f77-settings`；`package.json` 0.5.33。
- **验证**：真实 DSH 页面（CDP）复现：旧对话圆点正常 → 点「新建会话」空白页后原逻辑 `anchor:null`、`dotDisplay:none`；修复后同一空白页 `anchor` 命中「打开右侧边栏」、圆点 `display:flex` 可见，点击可隐藏/显示虚拟桌面；发送第一条消息进入会话页后圆点自动切回「⋮ 左侧」原位置。

## 未发布 · f77（2026-12-16 设置页点「应用」报「宿主桥接未就绪，重启 DSH 后重试」，全屏设置无法应用）

- **根因（`index.js` 路由注册）**：DSH `ctx.webServer.register({kind:'exact', path})` 的 exact 路由按 **path 去重，不区分 HTTP method**。原代码对 `/dsh-virtual-desktop/settings` 连续注册了 `GET` 和 `POST` 两条：第一条 GET 成功，第二条 POST 抛 `duplicate exact route` 被 catch 里 `reuse` 静默丢弃；于是该 path 上实际只有 GET handler，前端 `POST /dsh-virtual-desktop/settings` 命中 GET handler 的 `req.method !== 'GET'` 分支返回 **405**。客户端 `request()` 把 404/405 当作「该候选 URL 无路由」继续试下一个，所有候选都 405 后 `lastError` 为空，抛出误导文案「宿主桥接未就绪，重启 DSH 后重试」。`plugin.log` 每次启动都有 `route already registered, reuse: /dsh-virtual-desktop/settings` 正是此问题。
- **修复**：`route()` 支持传入 method 数组；`/dsh-virtual-desktop/settings` 改为**只注册一次** `route(['GET','POST'], ...)`，handler 内按 `req.method` 分发 GET（读设置）与 POST（保存设置 + 需要时重启宿主）。其余单 method 路由不变。
- **验证**：用模拟 DSH webServer（按 path 去重、duplicate 报错）加载 `index.js` 实测：GET /settings 200 返回设置；POST /settings 200 保存 `windowMode:"full"` 并返回 `settings.windowMode=full`；重新 GET 读到 full。真实 DSH 重启后 `plugin.log` 不再出现 settings 的 `route already registered`，前端设置页保存不再 405。
- `GuestKeyBuildTag` / `guestkey.cs BuildTag` / `EXPECTED_HOST_BUILD` 升至 `f77-settings`，`package.json` 0.5.32；`dsvd.exe`、`guestkey.exe` 重编译并同步安装目录。

## 未发布 · f76（2026-12-16 小窗模式拖 DSH 右边框：缩小后小屏跟随右边框，但拉回原宽时小屏仍停在缩窄后的旧右缘位置）

- **根因（f75 引入的回归）**：f75 在 `FollowOwnerMove()` / `CheckUi()` 的边界夹紧分支里，把 `ClampMini()` 后的临时位置写回了 `miniOwnerOffset`。DSH 右边框缩窄时小屏被推着左移（正确），但 `miniOwnerOffset` 也被永久改成窄窗右缘的相对偏移；再拉宽右边框时 `want = owner + 新 offset` 仍在窄位，所以小屏停在旧窄右缘，只有拖 DSH 顶栏移动窗口时才按这个新 offset 跟着走。
- **修复（`tools/dsvd.cs`）**：把 `miniOwnerOffset` 明确为 **intended offset（用户原本想要的相对位置）**，与边界临时夹紧分离。`FollowOwnerMove()` 与 `CheckUi()` 只通过 `ClampMini()` 改变窗口显示位置，不再覆盖 offset；于是右边框缩窄时小屏仍逐帧贴住右边框左移，拉宽时 `want` 重新落入活动区后自动回到原位。新增 `CommitMiniDrag()`：用户在 `MiniOverlay` 上亲手拖动小屏松手时，才把新位置记为 intended offset（并同步 `MiniRect`/`lastOwnerRect`）；`ComputeMiniRect()`/`FinishMini()` 保留大窗缩回时的 intended offset，不因当时 DSH 较窄的临时夹紧而覆盖。
- **实测**：隔离宿主冻结前端上报后，先把小屏放在宽窗右侧/中间，拉窄右边框 600px（小屏跟随到新右缘），再拉回 1280px，小屏自动回到原位（不需要拖顶栏）；窄窗下用鼠标真实拖动小屏到新位置后再拉宽，小屏留在用户新位置；拖动 DSH 顶栏时仍按新 intended offset 跟随。
- `GuestKeyBuildTag` / `guestkey.cs BuildTag` / `EXPECTED_HOST_BUILD` 升至 `f76-restore`，`package.json` 0.5.31；`dsvd.exe`、`guestkey.exe` 已重编译并同步安装目录。

## 未发布 · f75（2026-12-16 小窗模式拖 DSH 右边框：缩小时小屏像被缩放/消失、拉大后活动区仍卡在旧窄宽，再拖顶栏才恢复）

- **录屏逐帧（`屏幕录制 2026-12-16 173259.mp4`，1102 帧 / 30fps / 2558×1598）与源码取证**：小屏始终是 320×180 物理像素、内容没有真的缩放；`拉小 DSH 右边框` 时小屏停在旧的绝对位置，`ApplyMiniRegion` 按当前 DSH 客户区把它裁成细条直至完全看不见；`拖 DSH 顶栏` 触发 `FollowOwnerMove` → `RefreshAreaFromBase()`，用当前 owner 外框 `Intersect` 旧活动区，看起来“恢复成贴右缘的窄窗”；随后 `拉大右边框` 只有尺寸变化、`dx=dy=0`，`FollowOwnerMove` 直接 return，`MiniArea` 停在被 `Intersect` 裁出的旧窄宽，直到再拖一次顶栏才重新变宽。根因是宿主活动区更新依赖前端 resize 上报 + 只在 owner 移动时刷新，缩放档位只是让前端 CSS 上报与物理客户区不一致、放大了这条时序缺口（f70 的归一化只修了活动区初始/上报值，没修“上报没到/只 resize 不 move”的刷新链）。
- **宿主权威活动区（`tools/dsvd.cs`）**：`RefreshAreaFromBase()` 每次都以当前 `OwnerClientRectNow()`（真实物理客户区）+ 固定顶栏物理像素 `AreaTopPx` 重建活动区，不再依赖前端 resize 上报时序；`AreaTopPx` 由新前端 `atf` 换算，旧前端无 `atf` 时 100% 用“客户区高 - report 高”反推、高 DPI 按 5% 兜底。`FollowOwnerMove()` 在 `dx=dy=0` 时也检测 DSH 客户区宽高变化并立即 `RefreshAreaFromBase()`/`ClampMini()`（逐帧跟手），被边框夹紧时把新位置写回 `miniOwnerOffset` 防止下次移动跳回旧位；`ApplyMiniRegion()` 在客户区变化当帧重算。`Poll()` 每 200ms 兜底刷新；`ComputeMiniRect()` 缩回小屏前、`RestoreFromSettings()`（原有 Refresh）都会按当前客户区重建。`ClampMini` 与尺寸无关，仍保持 320×180 原尺寸。
- **前端上报加固（`client.js`）**：`syncArea()` 改为 POST 成功才记录 `lastArea`（失败/卡住可重试，序号防止旧请求晚回覆盖新几何），key 纳入 `tf`；`resize` 松手 120ms 后补一次 settle 上报、`focus` 也补报。即使前端上报和宿主完全不同步，宿主侧独立重建也能自愈。
- **本机实测（100% 机，隔离的 `%TEMP%\vtest75env\vd` 宿主实例，**冻结 ui.json 模拟前端 resize 上报完全丢失**）**：`build=f75-resize`；DSH 客户区 1280×820 → 拉小右边框 600（客户区 680×820），小屏状态 `rect.x` 从 1248 变 660（= 300+680-320）、`visible=true`，截图可见小屏完整贴在新右缘而非被裁没；无任何 area 上报下把右边框拉回 1280，再用 reset 把小屏移到全窗右下角 (1260,750) 保持不动（证明活动区已扩回 1280）；reset 到左上角 y 被夹到 `client_top+40`（顶栏 40px 精确还原）；高度缩 260px 小屏仍在界内；拖 DSH +80,+30 小屏同步保持偏移在界内。日志：`area sync to owner client: client={...Width=780...}` → `{...Width=1280...}`。
- **多缩放档位通用实测（同一宿主，单次按 CSS 比例上报后同样冻结 ui）**：`75/125/150/175/200/300%`（report/客户区比例 1.334/0.8/0.667/0.571/0.5/0.334）与旧前端无 `atf` 100% 全部通过 shrink / grow / top 三项：`area normalized` 后 `topPx` 分别为 30/50/60/70/80/120（无 tf 100% 反推 40），缩右边框 500 小屏都夹在新客户区内，拉回后全窗右下角可停，左上角 y 精确等于 `client_top+topPx`。修的是宿主物理客户区闭环，不按档位硬编码，175%/200%/75% 与 150% 走同一路径。
- `GuestKeyBuildTag` / `guestkey.cs BuildTag` / `EXPECTED_HOST_BUILD` 升至 `f75-resize`，`package.json` 0.5.30；`dsvd.exe`、`guestkey.exe` 已重编译，插件安装目录与 `%APPDATA%\dsh-virtual-desktop\guestkey.exe` 同步。

## 未发布 · f74（2026-12-16 重装/更新后 150% 机器虚拟桌面中央 CrossDeviceResume 报错框仍在：宿主 15ms 抢杀 + 最早登录入口拉起 guestkey + 100ms 关窗）

- **用户最新截图（16:45，2559×1599）显示子会话中央仍有 `C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe` 的「Windows 无法访问指定设备、路径或文件」系统报错框**（`tools/dsvd.cs` + `tools/guestkey.cs` + `index.js`，tag `f74-dialog`）。前几版只是让 guestkey 提前做 `DIALOGGUARD`；实测 100% 机子会话里 `sihost.exe` 在 `explorer.exe` 启动后约 0.1~1.5s 就拉起 `CrossDeviceResume.exe`（还会在 2~3s 内再拉第二次），而 Startup 快捷方式 / HKCU Run 都被系统启动延迟拖到 explorer 后 6~23s 才执行 guestkey —— 这段空窗里没有任何守卫在子会话里，报错框一弹就是十几秒。f74 把空窗堵死：
  - **宿主侧 15ms 抢杀（`dsvd.cs` `StartEarlyCrossDeviceGuard`）**：Connect 前就起后台线程，每 15ms 调 `WTSGetChildSessionId` + `WTSEnumerateProcessesExW`（只枚举子会话，单次 <1ms，不扫全系统）；一旦子会话里出现 `CrossDeviceResume.exe` 立即 `Kill` 并等退出，日志 `f74 host guard sees child sid=… at +…ms`、`f74 host guard pre-kill CrossDeviceResume pid=… sid=… age=…ms`。实测 100% 机 session 37~43：子会话 ID 在 Connect 后 ~1.8~2.0s 可见，`CrossDeviceResume` 进程创建到杀掉 age=**3~22ms**（WTS 结构体按真实 64 字节布局 `UserTime/KernelTime = long` 修正，避免之前 56 字节步长错位读不到进程）；同一 pid 只记一次日志并 `WaitForExit(20)`。首次杀掉后 sihost 还会二次拉起，宿主在 12s 窗口内继续守（实测 session 42 第二次拉起 age=17ms 被杀）。
  - **最早的用户级登录入口（`dsvd.cs` `EnsureStartupShortcut`）**：实测 `HKCU\Environment\UserInitMprLogonScript` 直接指向 `%APPDATA%\dsh-virtual-desktop\guestkey.exe` 时由 userinit 在 Explorer 启动同一瞬间拉起，**不阻塞 Explorer**（session 41/42/43 均正常出桌面），比 HKCU Run 早 6~20s。该值仅在原值为空或已是 guestkey 时写入，已有用户登录脚本不覆盖并记日志 `logon script occupied`。同时保留 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\DSHVirtualDesktopGuestKey`（比 Startup 文件夹早约 2s，实测 17:14:53 explorer → 17:14:56 guestkey）与 Startup 快捷方式双兜底，guestkey 单实例互斥不会重复跑。实测 session 43：`CrossDeviceResume` 启动于 17:24:27.777，guestkey `DIALOGGUARD started` 17:24:27.853 —— 仅 **76ms** 后守卫就绪并 100ms 轮询。
  - **guestkey 守卫加速（`guestkey.cs`）**：`Main` 拿到单实例锁后**第一件事**就 `StartDesktopDialogGuard()`（日志/标记/DPI 写到守卫之后，省几十毫秒）；`DIALOGGUARD` 轮询 300ms→**100ms**；每 100ms 顺手清掉本会话 `CrossDeviceResume` 进程（实测 session 40 第二次拉起时 guestkey 抢先命中：`DIALOGGUARD periodic pre-kill pid=28292`，与宿主抢杀互补）；系统报错框三段式关窗从 WM_CLOSE → 400ms BM_CLICK → 1500ms kill，收紧为 **120ms BM_CLICK → 600ms kill**。用同标题 `C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe` + 中文原正文的 Win32 MessageBox 实测：`DetectStartupErrorDialog` 命中规则 A，`WM_CLOSE` 后 **69ms** 窗口消失。
  - **覆盖两种失败形态**：150% 机当前离线无法读取其日志/进程，但 f74 同时覆盖：① `CrossDeviceResume.exe` 进程能创建随后失败弹框 → 宿主 3~22ms 结束进程（远早于弹框绘制）；② ShellExecute 直接失败不产生进程、由 sihost 弹框 → guestkey 经登录脚本在 76~150ms 内就绪，100ms 轮询在约 0.1~0.2s 内关掉（旧版为 10~23s）。本机 100% 回归：session 43 正常连接 `build=f74-dialog`、`DIALOGGUARD started` 后 PING 正常、无 CrossDeviceResume 残留。
  - `BuildTag` / `GuestKeyBuildTag` / `EXPECTED_HOST_BUILD` 升至 `f74-dialog`，`package.json` 0.5.29；CHANGELOG、两处本机插件安装目录与 `%APPDATA%\dsh-virtual-desktop\guestkey.exe` 同步。

## 未发布 · f73（2026-12-16 通用 DPI：去掉分档硬编码，任意 Windows 缩放档位 100%–500% 1:1 同步）

- **f72 只按 150% 本机验证，映射仍是分档硬编码；175% 会被降成 150%、225/250/300/350% 会被降成 200%**（`tools/dsvd.cs` `Run()`，tag `f73-dpi`）：原映射 `125→125/140，140~175→150/140，≥176→200/180` 是为了绕开 `DeviceScaleFactor` 只接受 100/140/180 的限制而按静态分档写的，导致 175% 机器下发 150% → 子会话图标比真实桌面小 150/175，>200% 机器全部下发 200%。现改为：`DesktopScaleFactor` 直接下发宿主的实际百分比（夹到 RDP 支持的 100–500，不再分档）；`DeviceScaleFactor` 只取 100/140/180 中离宿主百分比最近的合法值（≤120→100，121–160→140，≥161→180）。两个属性各自独立 try/catch，任何一个失败都不影响另一个和后续连接。
  - 临时测试宿主（`%TEMP%ddpi\dsvd.exe`，通过环境变量强制 dsf/dev）本机实测子会话 GDI 实际百分比：`dsf=175/dev=180`→`pct=175 OK 1:1`（旧 `150/140` 同样条件→`pct=150 MISMATCH`）；`200/180`→`pct=200 OK`；`225/180`→`pct=225 OK`；`300/180`→`pct=300 OK`；`350/180`→`pct=350 OK`。证明显式子会话和 Windows RDP 接受 100–500 任意整数百分比，不需要也不应该分档。
  - **75%**：不是 Windows 系统缩放可选值（设置界面最低 100%，自定义范围 100%–500%）；实测向下发 `DesktopScaleFactor=75` 会被 RDP 拒绝（`ArgumentException 值不在预期的范围内`），子会话退回 100%。代码现对 <100 夹到 100 并写日志 `host 75% out of RDP range 100-500 -> clamped 100%`，不会抛异常中断。若未来系统出现低于 100% 的缩放（当前 Windows 不支持），需要在分辨率侧做等比例放大补偿而非 DPI 属性。
  - `BuildTag` / `GuestKeyBuildTag` / `EXPECTED_HOST_BUILD` 升至 `f73-dpi`，`package.json` 0.5.28；`CHANGELOG`、两处本机插件安装目录同步。

## 未发布 · f72（2026-12-16 150% 机器截图实测：子会话仍按 100% DPI 排版，图标网格 75.5px vs 真实桌面 115px）

- **虚拟桌面图标/任务栏仍比真实桌面小一圈、网格更密**（`tools/dsvd.cs` `DpiFix`，tag `f72-dpi`）：f71 已把 `DesktopScaleFactor/DeviceScaleFactor` 正确传给子会话（本机强制 150% 实验：子会话 2560×1600 下 GDI 比例 150%、Explorer 图标列距实测 115px，与真实 150% 桌面完全一致），但宿主端 `DpiFix.Scale` 在 150% 机器上算成了 1.0 → 传给子会话的缩放百分比是 100，而不是 150。根因：f69 为合并任务栏鲸鱼图标调用了 UIAutomation（`ResolveHostAumidFromTaskbar`），Windows 因此把进程提升为 `SYSTEM_DPI_AWARE`；之后 GDI 的 `DESKTOPHORZRES/HORZRES` 都返回 2560（比值 1.0），f66/f71 的「物理÷逻辑」早退成 100%，`GetDpiForSystem` 分支根本没机会执行。
  - 修复：`DpiFix.Ensure` 改为多源探测取最大可信值——① 临时 PMv2 线程 `SetThreadDpiAwarenessContext(-4)` + `GetDpiForSystem`/`GetDpiForMonitor`（不受进程感知模式影响，150% 子会话实测返回 144）；② 当前进程 `GetDpiForSystem`（系统感知进程在 150% 下实测 144）；③ GDI 物理/逻辑比值（仅在 >1.05 时采信，兼容 unaware 老路径）；④ 注册表 `LogPixels` 兜底。`PhysicalWidth/PhysicalHeight` 仍取 GDI 物理像素（系统感知进程下 `Screen.Bounds` 本身也是物理 2560×1600）。日志 `f66 dpi scale=… src=pmv2:144|GetDpiForSystem:144|gdi:…`。
  - **子会话真实 DPI 自检**：`guestkey` 启动时写 `%TEMP%\vd\guestkey.dpi.<sid>`（`pct=150 logical=1707x1067 phys=2560x1600`）；宿主连上后读取并打印 `child session dpi: … (host pct=150) OK 1:1 / MISMATCH`，任意机器都能从日志确认图标网格是否 1:1。`BuildTag`/`GuestKeyBuildTag`/`EXPECTED_HOST_BUILD` 升至 `f72-dpi`，升级后自动注销旧子会话并按 150% 重建。
  - 本机 100% 实测：`f66 dpi scale=1 src=pmv2:96`、`host screen logical=1920x1080 physical=1920x1080 dpiScale=1 remoteDesktop=1920x1080`、`ext.DesktopScaleFactor=100`，新 session 11 `child session dpi: pct=100 logical=1920x1080 phys=1920x1080 (host pct=100) OK 1:1`。150% 子会话探针（系统感知进程，复刻 dsvd 被 UIA 提升后的状态）：`aw=1 GetDpiForSystem=144`、PMv2 线程 `GetDpiForSystem=144/GetDpiForMonitor=144`；强制 150% 子会话桌面截图实测图标 4 列中心 56.5/171.5/286.5/401.5 → 列距 115px，与真实 150% 桌面列距 115px 一致。

## 未发布 · f71（2026-12-16 150% 机器截图取证：虚拟桌面图标比真实桌面小一圈/位置对不上 + 重装后 CrossDeviceResume 弹窗仍在）

- **虚拟桌面图标大小/网格位置与真实桌面不 1:1（任意机器通用）**（`tools/dsvd.cs`）：150% 机器截图实测宿主真实桌面图标列距 ≈105–110 物理 px、行距 ≈145–150 px；虚拟桌面列距 ≈78 px、行距 ≈103 px，比例 0.72 ≈ 100/150 —— 子会话桌面分辨率够大，但 Explorer 仍按 **100% DPI 缩放**排版（图标/文字整体小一圈、网格更密、起始边距也缩小）；旧代码把 `DesktopScaleFactor` 设到 `AdvancedSettings9` 上，该属性不存在，日志每次 `adv.DesktopScaleFactor failed`。
  - `DpiFix` 新增物理分辨率读取：`DESKTOPVERTRES(117)` + 已有 `DESKTOPHORZRES(118)`，暴露 `PhysicalWidth/PhysicalHeight`（GDI 失败时用逻辑尺寸 × 缩放兜底）。
  - `Run()` 跟随屏幕（默认 `width=0,height=0`）时改用**宿主物理整屏分辨率**作为子会话 `DesktopWidth/DesktopHeight`（150% 机器 = 2560×1600，100% 机器 = 1920×1080），并在 `Connect` 前通过 `IMsRdpExtendedSettings.put_Property` 设置 `DesktopScaleFactor` / `DeviceScaleFactor`（必须 boxed `uint`；映射 100→100/100，125→125/140，150/175→150/140，≥176→200/180），与宿主 DPI 完全同步；移除 `ApplyAdvanced` 里无效的 `adv.DesktopScaleFactor` 设置。日志：`host screen logical=… physical=… dpiScale=… remoteDesktop=…`、`ext.DesktopScaleFactor=… -> …`、`ext.DeviceScaleFactor=… -> …`。
  - 本机 100% 实测：`host screen logical=1920x1080 physical=1920x1080 dpiScale=1 remoteDesktop=1920x1080`，`ext.DesktopScaleFactor=100 -> 100`、`ext.DeviceScaleFactor=100 -> 100`；150 缩放属性写入用独立 COM 探针验证 `put_Property("DesktopScaleFactor", (uint)150)` / `put_Property("DeviceScaleFactor", (uint)140)` 均成功并可读回，`int` 会 E_FAIL（代码统一传 `uint`）。
- **重装/升级 dsh-virtual-desktop 后虚拟桌面中央 `C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe` 报错框仍在**（`tools/dsvd.cs` + `tools/guestkey.cs` + `index.js`，tag `f71-dpi`）：f70 只在「磁盘上的 guestkey.version ≠ 当前 tag」时才触发注销旧子会话，且只查 `Process.GetProcessesByName("guestkey")`；用户卸载/重装插件后旧 `dsvd.exe` 仍活着（`index.js` 的 `spawnHost()` 看到进程活着直接返回），接回同一间旧子会话里的旧 guestkey（无弹窗守卫），所以永远弹窗。四层根因全部堵死：
  - **Startup 快捷方式自动创建**：全仓此前没有任何代码创建 `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\DSH输入代理.lnk`（0.5.3 时代手工遗留），新用户/卸载重装后缺失 → guestkey 根本不启动。`DeployGuestKey()` 每次启动调用 `EnsureStartupShortcut()`，用 `WScript.Shell` 创建/覆盖修复 `.lnk`（Target=`%APPDATA%\dsh-virtual-desktop\guestkey.exe`，WorkingDirectory 同目录，WindowStyle=7），日志 `startup shortcut ensured: … (ok)`。本机实测：删掉旧 lnk 后启动 dsvd 自动重建，新子会话 Startup 成功拉起 guestkey。
  - **运行中 guestkey 版本标记**：guestkey 启动即写 `%TEMP%\vd\guestkey.runtime.<sid>` = `BuildTag|pid|sid|ticks`；`LogoffStaleGuestKeySessions()` 改为枚举所有 `guestkey*` 进程（含被改名成 `guestkey.old-*` 的），逐会话校验 marker 的 BuildTag + PID，旧版/缺标记的直接 `WTSLogoffSession`；WTS 报告的子会话若没有健康 guestkey 进程也注销重登。`DeployGuestKey()` **无论磁盘版本戳是否已是新版都先做本检查**，不匹配就强制重铺并注销旧会话，彻底摆脱「重装插件仍接回同一旧会话」。
  - **等整间旧会话注销完再 Connect**：f70 只等 guestkey 进程退出（几百毫秒），但 Explorer/会话还要 ~8 秒才拆完；立刻 Connect 会连进正在注销的会话，2 秒后 `ext=2 disconnected`。现改为等待该 session 的所有进程退出（最多 20s）再继续，日志 `guestkey session N unhealthy (marker/build mismatch, pids=…)` → `WTSLogoffSession ok` → deploy → `Connect accepted`。本机模拟「删掉运行标记但 guestkey 仍活着」：15:33:07 判定 session 4 unhealthy → 注销 → 15:33:15 会话完全退出后重铺 → 15:33:17 Connect accepted 新 session 5，15:33:30 新 guestkey 启动（marker `f71-dpi|17296|5|…`），`connected:true, childSession:5` 持续稳定；再次启动 dsvd 识别 session 5 marker 健康，不注销直接复用（1.4 秒连上）。
  - **插件侧淘汰旧宿主**：`index.js` 新增 `EXPECTED_HOST_BUILD = 'f71-dpi'`，`dsvd.cs` 的 `status.json` 增加 `"build":"f71-dpi"`；`spawnHost()` 发现运行中宿主的 build 与期望不一致（卸载/重装/热重载前留下的旧 dsvd），先 `stopHost()` 再起新 dsvd（刚启动 15s 内 status 尚未落盘时不误杀）。
  - **弹窗守卫优先启动**：`guestkey.Main` 调整顺序为先 `StartDesktopDialogGuard()`（并立即 pre-kill 本会话 `CrossDeviceResume`），再起 Edge 守卫；本机新 session 日志实测 `DIALOGGUARD pre-kill CrossDeviceResume pid=8640`、`DIALOGGUARD started sid=5`。`GuestKeyBuildTag` / `BuildTag` 升至 `f71-dpi`。

## 未发布 · f70（2026-12-16 150% 机器第 4 段录屏逐帧取证：小屏只能左上 61% 区域拖动 + 重装后 CrossDeviceResume 弹窗仍在）

- **高 DPI / 缩放下小屏活动区只剩 DSH 左上角一块（字面意义的「只能在左上那块区域移动」）**（`client.js` + `index.js` + `tools/dsvd.cs`）：录屏 `屏幕录制 2026-12-16 141256.mp4`（1199 帧 / 2558×1598）逐帧模板追踪实测：DSH 主窗 `(372,142)-(2293,1374)` ≈ 1921×1232，但 320×180 小屏被硬夹在 `(362,130)-(1546,902)` ≈ 1184×772 —— 恰好是主窗的 61.6%×62.6%，右侧/下侧大片 DSH 区域拖不进去（f705 鼠标已到屏幕最右 x≈2530，小屏仍停在 x=1226，右缘 1546）。根因：前端 `miniGeometry()` 上报的 `area` 是 CSS/视口像素（约 1200×772，其中 1184 = 1200 与主窗左边求交后的宽度），高 DPI 机器上 CSS 视口只有宿主 DSH 主窗物理/宿主坐标的 1/1.6；宿主 `ApplyUiArea()` 把它当宿主坐标和 `OwnerRectNow()` 求交，活动区被裁成左上角一小块（`RefreshAreaFromBase` 还把它固化为 `AreaBase`）。修复：前端 area 增加缩放无关的 `tf = round(顶栏高/视口高×1000)`，`index.js writeUi` 落盘 `atf`；宿主新增 `OwnerClientRectNow()`（`GetClientRect+ClientToScreen`）与 `NormalizeAreaFromFrontend()`：当上报尺寸与真实客户区比例 <90% 或 >115% 时，用「真实客户区 − 顶栏高(=atf×客户区高)」重建活动区（100% 机器比例≈1 时原样放行，旧前端无 atf 时顶栏按 5% 兜底），日志记 `area normalized (dpi/zoom mismatch): report=… client=… tf=… -> … ratio=…`。本机 100% 反射验证：正常上报 1280×820 原样返回；模拟缩放错位 800×538 被重建为真实客户区 1280×818（仅扣 42px 顶栏）。
- **虚拟桌面中央 `CrossDeviceResume.exe`「Windows 无法访问指定设备、路径或文件」弹窗，删插件重装后仍出现**（`tools/dsvd.cs` + `tools/guestkey.cs`，tag `f70-dialog`）：根因是旧子会话里还跑着旧版 `guestkey.exe`（镜像文件被系统锁定），`DeployGuestKey()` 遇到 `File.Copy` 失败只写日志就放弃 → 重装插件/重启 DSH 都会重新连回同一个旧子会话，永远跑没有 `DIALOGGUARD` 的旧 guestkey，所以弹窗一直在（用户此前每一台都必须手动注销子会话/重启才能好）。修复分三层，全部自动、无需重装或逐台处理：
  - `DeployGuestKey()`：需要更新时先枚举非当前会话的 `guestkey` 进程，对其所在会话逐一 `WTSLogoffSession`（本机 PowerShell 实测返回 OK、旧会话 guestkey 立即退出），等旧进程退出（≤5s）再覆盖部署；若仍被锁，把运行中的旧 exe 改名 `guestkey.exe.old-<时间>` 后再把新文件复制到原路径（Windows 允许重命名运行中 exe），下次登录/连接自然拉起新版；日志 `guestkey stale in session N -> WTSLogoffSession ok/failed`、`guestkey deployed … (copy|rename-old-then-copy)`。
  - `DIALOGGUARD`（guestkey）升级：轮询 500→300ms；规则 A 放宽为标题含 `MicrosoftWindows.Client.CBS`/`CrossDeviceResume`/`\Windows\SystemApps\` 的 `#32770` 直接关（不再要求正文匹配）；规则 B 保留；新增规则 C：标题为 `C:\…\xxx.exe` 且正文含「无法访问指定设备」/`0xc000…` 等启动失败文案；关窗改为三段式：`WM_CLOSE` → 400ms 仍在则找「确定/OK」按钮 `BM_CLICK` → 1.5s 仍在则结束弹框所属进程（仅对已命中 A/B/C 的系统错误框）；启动时先结束本会话的 `CrossDeviceResume` 进程。新增测试入口 `guestkey.exe --guardtest`（只跑弹窗守卫）。
  - 本机实测：新 `guestkey.exe --guardtest` 运行后弹出标题 `C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe`、正文「Windows 无法访问指定设备、路径或文件。你可能没有适当的权限访问该项目。」的真实 `#32770` MessageBox，0.5s 内被识别（日志 `DIALOGGUARD found (systemapps-error-dialog:…) -> WM_CLOSE`）并关闭。
  - `BuildTag` / `GuestKeyBuildTag` 升至 `f70-dialog`。

## 未发布 · f69（2026-12-16 150% 机器逐帧取证：任务栏双鲸鱼不合并 + 放大/缩小糊屏出框 + CrossDeviceResume 弹窗确认）

- **窗口模式任务栏出现两个鲸鱼图标，虚拟桌面与 DSH 不合并**（`tools/dsvd.cs`）：录屏任务栏时间线（`证据12`）显示小屏态就有两只鲸鱼——左边是正在运行的 DSH 组，右边是固定快捷方式组；f146/f160/f400/f478 放大成窗口模式后高亮/蓝条跳到右边那只，说明宿主带着 `WS_EX_APPWINDOW` 进到了 pinned 快捷方式组。根因：宿主硬编码 `SetCurrentProcessExplicitAppUserModelID("electron.app.DeepSeek Harness")`，该机运行中 DSH 的真实 AUMID 与之不同。修复：启动时在创建任何窗口之前用 UI Automation 遍历任务栏 `Shell_TrayWnd` 的 `TaskListButton`（`AutomationId` = `Appid: <真实 AUMID>`），取名字含 `DeepSeek Harness`、非「已固定/pinned」且为运行窗口的按钮的 AppID，再调 `SetCurrentProcessExplicitAppUserModelID(resolved)`；读不到/失败/超时回退 `HostAumid`。日志新增 `f69 aumid=… (default | resolved from taskbar DSH button)`。编译 `dsvd.cs` 需额外引用 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\UIAutomationClient.dll`、`UIAutomationTypes.dll`、`WindowsBase.dll`。
- **小屏↔窗口模式放大/缩小期间整块区域发糊 + 明显矩形「框」**（`tools/dsvd.cs` `SnapshotOverlay`）：录屏逐帧（f176–f190 缩小、f258–f270 放大、f479–f489 再缩小）及 `证据13/14/15/16`：canvas 矩形内 DSH 文字明显发虚、边界像一条框，框外实时区域清晰。根因：`EnterBig`/`EnterMini` 以 `opaque=true` 调 `PrepareForAnimation`，`CopyScreenTo` 先按物理分辨率抓屏再高质量缩回逻辑尺寸铺到不透明覆盖窗，150% 机上又被 DWM 放大 1.5 倍 → 二次重采样发糊；canvas 边界即「框」。修复：不再抓底图/不再铺不透明画布。`SnapshotOverlay` 改为 `WS_EX_LAYERED` + `UpdateLayeredWindow` 逐像素 alpha 分层窗（复用 CursorOverlay 的 DIB 32bpp PArgb 通路）：每帧清透明后只画正在缩放/移动的那张快照帧（圆角 GraphicsPath 抗锯齿裁剪），帧以外 alpha=0，后面的 DSH/桌面保持实时清晰、零覆盖；标题栏卷帘 `SetRevealStrip` 从改窗口 Region 挖洞改为渲染时把落帘条带排除在帧绘制外（透明露出真实标题栏），`ClearReveal` 还原；`Dismiss` 释放 DIB 表面。本机 100% 对编译产物实际回归：canvas 内移动帧以外与底图差异 0 像素、卷帘条带与底图差异 0、Dismiss 后差异 0、圆角边缘透明无洋红/黑边。
- **虚拟桌面正中间 CrossDeviceResume.exe「Windows 无法访问指定设备、路径或文件」弹窗**（确认，无新代码改动）：放大截图（`证据17`）标题为 `C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe`、正文为该句，是 Win11 跨设备接续登录启动项在子会话里启动失败的 shell 错误框。f66/f67 的 `guestkey` `DIALOGGUARD` 规则 A（`#32770` + 标题含 `MicrosoftWindows.Client.CBS`/`CrossDeviceResume`/`\Windows\SystemApps\` + 正文含「无法访问指定设备」/英文同义句 → `WM_CLOSE`）已覆盖；该机仍在跑旧插件 f65（guestkey 旧版），升级 f69 后随宿主自动部署 `guestkey.exe`（`f67-dialog`）生效；若旧 guestkey 进程占用文件锁，需子会话重新登录一次。

## 未发布 · f68（2026-12-16 安装方式与兼容范围；让其他用户可直接从 DSH 插件页安装）

- **DSH 插件页「添加插件」填写 GitHub 仓库地址即可安装**（README）：删除「暂停发布」提示，补全安装步骤——DSH 左侧「插件」→「+ 添加插件」→ 填 `https://github.com/Jackson-118/dsh-virtual-desktop` → 安装 → 重启 DSH。实测用 DSH Desktop 0.3.0-rc.2 自带的 pnpm 11.28.5 执行 `pnpm add https://github.com/Jackson-118/dsh-virtual-desktop` 可正常拉取并安装为 `github:Jackson-118/dsh-virtual-desktop`，`files` 清单内的 `index.js`/`client.js`/`cordis.patch.yml`/`tools` 下全部 exe、光标、图标与 `locale` 都在包内，DSH 侧无需任何手工复制。
- **兼容范围放宽到 DSH 0.4.0 之前**（`package.json`）：`engines.dsh`、`dsh.compatibility.dsh` 与 `@deepseek-ai/dsh-tools` peer/dev 依赖由 `>=0.2.0-rc.2 <0.3.0` 改为 `>=0.2.0-rc.2 <0.4.0`。DSH 的兼容判定带 `includePrerelease`（已用 DSH 内置 semver 验证 0.3.0-rc.2 对旧范围也判满足），但 0.3.0 正式版发布后旧范围会拒绝加载；放宽后 0.2.x 与 0.3.x 都可安装，0.4.0 起再按实际适配调整。
- **常见问题：`ENOENT ...\.dsh\plugins\dsh-virtual-desktop\index.js` / `package.json`**（README）：这是把仓库手动放到 `~\.dsh\plugins\` 再用「本地目录」方式安装后，该目录被移动/删除造成的，profile 里残留的 `file:`/`link:` 依赖指向不存在的路径；与插件代码无关。文档说明改用 GitHub 仓库地址（或 npm 包名）安装即可避免，已遇到则在插件页卸载旧条目后重新按 GitHub 地址添加。

## 未发布 · f67（2026-12-16 150% 机器新截图取证后修复；暂停发布中）

- **虚拟桌面正中间弹「`pdfaccountsvr.exe - Application Error`：应用程序无法正常启动(0xc0000142)。请单击“确定”关闭应用程序。」**（`tools/guestkey.cs` + tag `f67-dialog`）：截图（2559×1599，150% 机宽窗深色 DSH 中虚拟桌面居中）可见是某开机启动 exe 在子会话里 DLL 初始化失败（0xc0000142）后 Windows shell 弹出的标准错误对话框，与 f66 的 CrossDeviceResume 同属「子会话登录启动项失败弹框」，但 f66 的规则只认 `Client.CBS`/`CrossDeviceResume` 标题 + 「无法访问指定设备」正文，抓不到这一类。
  - guestkey 的 `IsKnownStartupErrorDialog`（布尔）重构为 `DetectStartupErrorDialog`（返回命中原因，便于日志自证）：
    - 规则 A（f66 保留）：`#32770` 可见顶层窗口 + 标题含 `MicrosoftWindows.Client.CBS` / `CrossDeviceResume` / `\Windows\SystemApps\` + 子控件文本含「无法访问指定设备」/「无法访问指定的设备」/英文同义句 → `systemapps-access-denied`。
    - 规则 B（f67 新增，通用）：`#32770` 可见顶层窗口，正文含「应用程序无法正常启动」/「The application was unable to start correctly」/`0xc0000142`（DLL 初始化失败）/`0xc000007b`（架构不匹配）/`0xc0000135`（缺 .NET 或 DLL）/`0xc0000022`（访问被拒），且标题含 `Application Error` /「应用程序错误」/「应用程序无法正常启动」或带 `.exe` → `app-error:<标题>`。
  - `DIALOGGUARD` 每 500ms 的 `EnumWindows` 命中后仍 `PostMessage(h, 0x0010 WM_CLOSE)`，日志改为 `DIALOGGUARD close (原因) title='…'`；只认系统对话框类 `#32770`，不碰任何用户程序窗口，异常只记日志。
  - 同规则也覆盖其它在子会话里 init 失败的登录启动项（任何 exe 的 0xc0000142 框都会被自动关掉，弹多少次关多少次），不依赖逐机人工处理。`BuildTag` / `GuestKeyBuildTag` 升至 `f67-dialog`（子会话需重登一次生效）。

## 未发布 · f66（2026-12-16 第三支 150% 机器录屏逐帧取证后修复；暂停发布中）

- **点大窗 ✕ 缩回小屏「大窗瞬间消失 → 小屏先闪出来 → 大窗快照又弹回来缩一遍」**（`tools/dsvd.cs`）：新录屏逐帧证据（f207 点 ✕ → f208–f211 空白 4 帧 → f212 小屏真窗出现 → f213 大窗尺寸快照弹出 → f213–f222 才做缩小动画；f584→f601、f419→f440 复现三次）。根因：`EnterMini` 的快照动画准备期里 `FinishMini(target, keepHidden:true)` 已把 `Mode="mini"`、`form` 已 `SW_HIDE`，但 `animating` 仍为 false；随后 `snapshot.PrepareForAnimation()` 的整屏抓屏 + `Application.DoEvents()` 把 1ms `follow` 定时器泵起来 → `MiniShowWatchdog()` 看到「Mode=mini + !animating + 不在屏上」→ `ShowMiniWindow()` 提前把真小屏放出来（日志里紧跟每次 collapse 的 `watchdog: mini off-screen while should-show -> ShowMiniWindow` 即此枪）；1 帧后 `AnimateSnapshot` 才弹出大窗快照重做缩小动画。新增 `switching` 切换准备期标志：`EnterMini`/`EnterBig` 自进入起置 true（try/finally 复位），follow 定时器与 `Poll()` 在 switching 期间直接 return，绝不在准备期做自愈显示/停靠/切模式。
- **最大化状态点 ✕ 缩回：闪 1 帧带标题栏的 Normal 大窗**（`tools/dsvd.cs` `EnterMini`，录屏 f419）：f30 的 `WindowState = Normal` 在捕获快照之前就还原并显示窗口。现与 `animateFromBig` 同判定：真要抓快照缩小动画时先 `form.Opacity=0` 再还原（实测 `PrintWindow(PW_RENDERFULLCONTENT)` 对 Opacity=0 的已还原窗口仍能拍到内容），fallback 分支恢复 `Opacity=1`。
- **双击标题栏缩回小屏偶发失效、变成系统原生「最大化」**（`tools/dsvd.cs`）：旧 `TitleDblHook(NativeWindow)` 绑在 `form.Handle` 上，`EnterBig` 切 `FormBorderStyle=Sizable` 会重建 HWND，钩子可能落在旧句柄上，于是双击退化成最大化（录屏 f287 突然整屏窗口模式）。改为在 `HostForm.WndProc` 直接拦 `WM_NCLBUTTONDBLCLK (0xA3)`（big 模式 → `BackToMini()`），随 HWND 重建永不失效。
- **`GetDpiForSystem()` 在 DPI-unaware 进程里恒返回 96，f65 主探测形同虚设**（`tools/dsvd.cs` `DpiFix`）：150% 机器日志铁证 `f65 dpi scale=1 src=GetDpiForSystem:96`，全靠 `VisibleFrame` 自校准 1.466 兜底。改主路径为 GDI 物理/逻辑比值：`DESKTOPHORZRES ÷ HORZRES`（`GetDeviceCaps`，不受 DPI 虚拟化影响，150% = 2560/1707 ≈ 1.4997），`GetDpiForSystem` 与注册表 `LogPixels` 降为兜底；启动日志 `f66 dpi scale=… src=gdi:phys/logical(…)`。
- **虚拟桌面正中间常驻 Windows 报错框**（`tools/guestkey.cs` + tag `f66-dialog`）：录屏 f0 起子会话桌面中央即有 `C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe` 的「Windows 无法访问指定设备、路径或文件。你可能没有适当的权限访问该项目。」——Win11 跨设备接续登录启动项在子会话里启动失败时 shell 弹的系统错误框，不是插件弹的。guestkey 新增 `DIALOGGUARD` 后台线程（500ms）：仅当窗口同时满足 `#32770` 对话框 + 标题含 `MicrosoftWindows.Client.CBS`/`CrossDeviceResume`/`\Windows\SystemApps\` + 正文含「无法访问指定设备」/英文同义句 → `PostMessage(WM_CLOSE)` 关闭；不碰任何用户窗口，异常只记日志。`GuestKeyBuildTag`/`BuildTag` 升至 `f66-dialog`（子会话需重登一次生效）。

## 未发布 · f65（2026-12-16 另一台 150% DPI 机器录屏逐帧取证后修复；暂停发布中）

- **高 DPI（125%/150%）下小屏↔窗口模式切换「整片被放大 / 残影 / 飞偏」**（`tools/dsvd.cs`）：进程仍保持 DPI-unaware（不改 f53 设计），新增 `DpiFix`（`GetDpiForSystem()/96`）在物理/逻辑坐标边界统一换算：
  - `VisibleFrame()` 的 `DWMWA_EXTENDED_FRAME_BOUNDS` 是**物理像素**，`form.Bounds` 是逻辑像素 → 150% 屏上 `EnterBig` 的终点 `to` 变成 1.5 倍大的错位矩形，快照一路飞向右下角并被放大 1.5 倍（实测动画终点 260px vs 真实大窗 175px），落位瞬间再跳回真实窗口；现换算回逻辑坐标。`BeginTitleBarReveal` 同源修复。
  - `SnapshotOverlay` 不透明底图：`Graphics.CopyFromScreen` 按**物理像素**抓屏，而覆盖层窗口被 DWM 按 1.5 倍放大 → 抓到错位区域又被再放大 1.5 倍（模板匹配实测残影=正常文字的 1.50×），放大/缩小两段动画都会出现巨型文字残影；新增 `CopyScreenTo()`：按物理矩形抓物理分辨率截图，再高质量缩回逻辑尺寸位图（100% 缩放时行为不变）。
  - **面向所有机器的通用兜底（不依赖单机实测）**：`DpiFix` 用 `GetDpiForSystem()`（覆盖 125/150/175/200/250% 任意系统缩放，非写死 1.5），取不到时回落注册表 `HKCU\Control Panel\Desktop\LogPixels`；`VisibleFrame` 增加 `IsSaneFrame` 合理性校验 —— 换算结果若与 `form.Bounds` 尺寸差 >15% 或中心偏移 >10%，先用 `DWM宽度/form.Bounds宽度` 反推缩放比自校准并覆盖全局 `DpiFix`，仍不合理就退回 `form.Bounds`（动画至多差几像素边框，永不飞偏放大）；启动日志新增 `f65 dpi scale=… src=… logicalScreen=…`，`VisibleFrame` 自校准/回退都会写日志，以后看日志即可判断，无需逐台录屏。
- **虚拟桌面里从 Win11 开始菜单固定图标点 Edge 打不开（静默退出）**（`tools/guestkey.cs` + `dsvd.cs` tag）：Start 固定项走 AppUserModelID / AppsFolder 启动，不读 `Start Menu\Programs\*.lnk` 的参数，FIXEDGE 覆盖不到；f61 的 WMI 事件守卫需要管理员（普通权限子会话必失败）。新增非管理员可用的轮询守卫 `EDGEGUARD-POLL`（后台线程 600ms）：发现本子会话新出现的 `msedge.exe` → 按 PID 读 `Win32_Process.CommandLine` → 若是不带 `--user-data-dir` 的浏览器主进程（无 `--type=` / `--no-startup-window` / `--headless`）则结束它并复用 `DoOpenEdge()` 以 `EdgeVD` 独立 profile 重启（3 秒冷却）；非本会话、拿不到命令行的进程一律放行。`GuestKeyBuildTag` / `BuildTag` 升到 `f64-edge`（子会话需重登一次生效）。

## 未发布 · f64（2026-12-16 四个真实 bug 修复；暂停发布中）

- **绿点跑进设置卡片**（`client.js`）：`settingsPanelOpen()` 时 `tickDot()` 直接隐藏圆点（开关虚拟桌面由设置里的「虚拟桌面」页签负责）；`dotAnchor()` 同时排除 `.AnXs9G_panel` / `aria-modal` 容器内按钮，不再把「打开配置文件」/ 关闭 X 当锚点。
- **设置关闭后小屏不出来、绿点永远点不动**：`suspended` 只在 big 分支被清除，大窗+设置开着缩回小窗后会永久残留 → `FinishMini` / `SyncSuspend` mini 分支 / `RestoreFromSettings` / `SyncOwnerState` 均清陈旧值；`RestoreFromSettings` 不再静默 return，留下原因日志；新增 `MiniShowWatchdog()`（300ms 节流，follow 定时器内）：本该显示却不在屏上（非停靠、非隐藏、无设置/挂起/页面/owner 遮罩）时重放 `ShowMiniWindow()` 自愈。设置里点「显示虚拟桌面」的提示改为「关闭设置面板后小屏会立即出现」。
- **录屏 / 截屏导致小屏自动隐藏**：`SyncOwnerState` 的 `ownerUnhealthy` 去掉 `!OwnerVisibleAtMini()`（不再按 z-order 判「被其他进程窗口遮挡」），只认 DSH 退出 / 最小化 / cloak。截图工具全屏遮罩、录屏悬浮条、Game Bar 不再触发 `HideMiniForOwner`。
- **小屏↔窗口模式切换整屏缩放 / 残影**：`EnterBig` / `EnterMini` 的动画画布由 `Union(..., WorkingArea)` 整块工作区收窄为 `from ∪ to` 的包围盒（+4px 安全边，与 VirtualScreen 相交），不再每次切换都铺一张全屏 TOPMOST 截图层；`AnimateSnapshot` 收尾撤层从固定 320ms 改为最短 120ms，并等标题栏卷帘结束后立即撤掉（最长 600ms）。进程 DPI 虚拟化保持原设计，本轮不改。

## 0.5.22 · f63（2026-12-15 当前部署；f55 → f63）

- **部署状态（2026-12-15 23:00）**：`tools/dsvd.exe` 130,560 B、`tools/guestkey.exe` 31,232 B（tag `f63-edge`）已覆盖开发目录与安装目录；DSH 无 `--remote-debugging-port` 重启；子会话 #13 已运行 f63-edge `guestkey`；GitHub `main` = `33db551`。
- **f63（FIXEDGE 重建）**：用户桌面完全没有 Edge `.lnk` 时，从开始菜单母本复制 `Microsoft Edge.lnk` 回桌面；只要存在任何文件名含 `edge` 的 `.lnk` 就跳过，复制用 `overwrite:false`；母本无参数时对副本补 `--user-data-dir=...\EdgeVD --no-first-run`。
- **f63（运行时取证）**：`__dvdSurvey()` 把顶栏/DOM 结构 POST 到 `/survey`，落盘 `%TEMP%\vd\dom-survey.json`；「后台任务 N」胶囊首次出现、右侧栏首次展开各自动采集一次，其余只在 console/CDP 手动触发。
- **f62**：Public Desktop 的 Edge `.lnk` patch 被拒时，仅当用户桌面存在同名且已带 `--user-data-dir=` 的副本，才删除这条坏链；其余情况只记日志。
- **f61**：WMI `Win32_ProcessStartTrace` 拦截子会话内默认 profile 的 Edge 启动（事件订阅需要管理员；普通权限下自动降级，不影响 f62 的删除兜底）。
- **f60**：FIXEDGE 把子会话 Edge 快捷方式改成独立 `EdgeVD` profile，点图标不再撞主会话 Edge 的 `User Data\lockfile`。
- **f59**：新增 `vd_open_edge`；圆点硬下限；大窗设置模式守卫；光标素材五色 + 尺寸下限。
- **f58**：去掉宿主窗口/exe 的鲸鱼图标，保留任务栏 AUMID 合并。
- **f57**：圆点贴「后台任务」胶囊本体重定位；虚拟光标随真实缩放；大窗与设置彻底解耦；Edge 真因=跨会话 profile 锁。
- **f56**：Edge KILLAPPS 确认；大窗停到 DSH 之后；虚拟光标换实心 `.cur` 光标。
- **f55**：DSH 重启后清理上一轮子会话应用；性能优化与旧构建产物清理。

## 0.5.22 · f54（2026-12-15 前序汇总）

汇总 f23～f54（宿主 `0.5.22f54`，`tools/dsvd.exe` 189,440 B；逐轮细节见交接文档 §15～§26）：

- **虚拟鼠标光标动画（f54）**：新增宿主侧 owned 分层覆盖层 `CursorOverlay` + `CursorAnim`。`vd_move`（140ms easeOutCubic 滑动）、`vd_click`（双圈涟漪 420ms + 下沉）、`vd_scroll`（上下箭头 360ms）同步显示虚拟鼠标；不发/不改任何输入字节，队列上限 32，16ms 定时器空即停，空闲零开销。不 TopMost、只画在虚拟桌面窗口客户区内、点击穿透。
- **自动化工具集 `vd_*`（f41～f47）**：`vd_status / vd_open / vd_close / vd_configure / vd_screen / vd_click / vd_move / vd_scroll / vd_type / vd_hotkey`；子会话像素坐标、命令文件 `vd-cmd.json` → 命名管道 → `guestkey.exe` → `SendInput`；失败自动重试并强制「重试同一工具、禁止回退主桌面」。
- **单例占用锁 + 页面归属（f41/f42）**：`owner.json` 绑定占用对话；离开对话页小屏自动停靠、圆点隐藏；占用被他人持有时圆点红色只提示，设置页可强制关闭释放。
- **退出清理（f45）**：关闭时向子会话发 `KILLAPPS` 按「宁漏勿杀」白名单清理 AI 打开的进程后再断连。
- **标题栏卷帘动画（f26）**：小屏放大成大窗时，结尾 140ms 内真实窗口标题栏像卷帘一样摊开出现（只动快照层 Region，宿主 bounds/RDP 客户区一帧不动）。
- **圆点行为修正（f25/f48/f51/f53）**：只认真设置卡片（≥420×300）不再误判下拉菜单；左邻锚点多路径 + 几何兜底；**打开右侧边栏时圆点直接隐藏**，关掉回 ⋮ 左边；小窗设置开着时圆点保持可见且为**绿色**、提示「虚拟桌面已随设置隐藏」。
- **大窗设置交互（f52/f53）**：大窗开设置时不再 `SW_HIDE`，改为抬到 DSH 之上保持可见（经典 TOPMOST→NOTOPMOST、无消息泵、不抢焦点；切到别的程序不抢镜）；全屏模式降级不抬前。小窗+设置仍停靠隐藏（不断连）。
- **双击打不开应用的诊断（f52）**：`dsvd.log` 增加 `B diag:` 采集（容器鼠标心跳、子窗口 dump、`GetDoubleClickTime()` 与双击矩形判定），只读不改输入链路。
- **自动诊断落盘（f50）**：前端每 2s 将圆点锚点/候选/坐标快照 POST 到 `/diag`，覆盖写 `dot-diag.json`，无需开 console。
- **实编修正（2026-12-15）**：`CursorAnim.Tick` 的 `catch (Exception e)` 与参数 `e` 重名（CS0136）→ `ex`；`UniformScale` 由 `const bool` 改 `static bool` 消除 CS0162 不可达警告。
- **作者/仓库更名**：GitHub 用户名 `manbaout-08` → `Jackson-118`（仓库地址、author、LICENSE 同步）；npm 包名保持 `@manbaout-08/dsh-virtual-desktop`。

## 0.5.22-fix (交接 §5 bug 修复，未改版本号)

- **首次点击不再被窗口激活吃掉**（交接 §5.2/§5.7）：新增 `armFirstClick()`，在 `pointerdown` 捕获阶段记录意图，450ms 内 `click` 未到达就补发；圆点和设置按钮共用。修复"第一次点圆点只激活 DSH""设置页点打开却停在未运行"。
- **`status.visible` 反映真实可见性**（§5.3）：owner 自动隐藏/大窗停车时不再谎报 `visible:true`；新增 `IsReallyOnScreen()`。
- **大窗跟随 DSH owner 隐藏**（§5.4）：DSH 关掉/最小化时大窗挪到屏外并保持 1% 不透明（**不 SW_HIDE**，否则 RDP 会断连），DSH 回来后按原矩形恢复。
- **首帧等待有提示**（§5.5）：揭示动画期间圆点 `busy` 呼吸、tip 显示"正在连接虚拟桌面…"，所有退出路径统一清理。
- **小屏跟随 DSH 不再滞后/漂移**（新报问题）：`FollowOwnerMove()` 从逐帧增量累加改为相对 owner 的**绝对偏移定位**；漏采一帧不再累积误差。`ApplyMiniBounds()`/`EnterMini()` 在用户挪动小屏后重设 offset 基准。
- 按用户拍板保持现状：§5.1 设置遮挡（等图片）、§5.6 圆点颜色语义。

## 0.5.22 (首帧不再先闪黑 / 圆点真正单例)

- **RDP 首帧黑块**：小屏第一次显示时，ActiveX 的 RDP 表面会在连接完成前先画一块黑底；父窗口的 Region 挖洞和 z-order 都挡不住这块独立 HWND。现在启动阶段先把 `ax` 挪到客户区外（`-4000,-4000`），form 先压到 `HWND_BOTTOM`，等 1.2 秒且 `PrintWindow` 抓到非空画面后，再把 `ax` 摆回 0,0 并 `RaiseMini()`。实测 f17/f18/f19 高速抓帧 0 个纯黑帧，设置打开时右侧直接出现活桌面。
- **设置卡片文件不再启动即删**：`Main` 不再删除 `%TEMP%\vd\settings-panel.json`；设置明明开着时宿主也能读到卡片矩形并提前挖洞。
- **小屏不再浮在其他软件上**：`OwnerVisibleAtMini()` 从 z-order 顶向下枚举，DSH 之前只要有别的进程可见窗口与小屏相交就收起；记事本置顶/豆包侧栏压住时小屏消失，移开后恢复。
- **圆点单例改成共用 DOM 节点**：`buildDot()` 复用已有 `[data-dvd-dot]`，不再每次删掉重建；多个插件实例（包括 isolated world / 热重载残留）共用同一颗圆点，避免 6 颗绿点互相删除、来回闪。处理函数用 `onclick` 覆盖而不是叠加监听，一次点击只发一次请求。
- **首帧显示路径统一**：`FinishMini`、`RestorePrepared`、`SyncVisibility` 都走 `ShowMiniWindow()`；`EnterBig`/`RestoreMiniForOwner` 会先 `RestoreRdpSurface()`，避免 RDP 表面停在客户区外。
- 实测：连续 reload 3 次圆点始终 `1` 个、x 固定 1138；设置关掉后小屏完整 320×180、画面连续；拖 DSH 小屏相对位置固定。

## 0.5.21 (设置层真正压在小屏前面 / 小屏绑死在 DSH 里 / 单圆点)

- **小屏不再用静态切片伪装“在设置后面”**：设置打开时，只对宿主顶层窗口做 Region 挖洞（DSH 客户区 ∩ 小屏圆角 − 设置卡片矩形），RDP 子窗口只做圆角、不再套父窗口坐标系的 cut，避免 0.5.12 的大片黑块。真实小屏始终可见、始终是同一个 RDP 画面，设置关掉只是把洞补回去，画面不重建、不重抓、不闪。
- **显示前先挖洞**：`FinishMini`、`SyncVisibility`、`RestorePrepared`、`RestoreMiniForOwner` 都在 `ShowWindow` 之前读取设置卡片并应用 Region；启动时强制创建 handle 后先挖洞再 Show。设置已经开着时点“打开/显示虚拟桌面”，不会再先压到设置上再“沉下去”。
- **宿主不再抢 DSH 前台**：`HostForm.ShowWithoutActivation` 在小屏/隐藏启动时为 true；之前宿主 `Show()` 把 DSH 顶到后台、Edge/其他窗口浮上来，小屏看起来就像压到别人上面。
- **小屏只在 DSH 真在前时露出**：新增 `OwnerAboveForeground()`，先认同进程窗口（设置弹窗等），再看 z-order；DSH 被别的应用盖住时收起小屏，DSH 回到前面时恢复。`SyncOwnerState` 每 40ms 检查一次，不再 1ms 走一遍 z-order。
- **跟随与挖洞节流**：`FollowOwnerMove` 仍 16ms 跟随，但 Region 用 handle+矩形 key 缓存，形状没变就不重复 `SetWindowRgn`；`SyncSuspend` 40ms 检查一次设置卡片，关设置后洞补得更快。
- **右上角只留一个圆点**：`dotAnchor()` 排除 `[data-dvd-dot]` 自身，避免圆点把自己当锚点、每帧向左跑；`purgeDots()` 清旧节点；`__dshVdDotOwner` token 让旧实例自动退出。实测连续隐藏/显示 3 轮始终 `1` 个圆点，x 固定 1138。
- 实测：设置打开时设置卡片完整在前、右侧露出活的小屏；关闭设置后小屏恢复完整 320×180，无重新弹出；DSH 右移 120px 小屏跟随且仍在 DSH 内；其他应用置前时小屏收起。

## 0.5.20 (大窗置前 / 动画压住其他窗口 / DSH 回收焦点)

- **大窗显示和放大动画结束后真正置前**：新增 `RaiseBig()`，`ShowWindow + SetWindowPos(HWND_TOP) + BringWindowToTop + SetForegroundWindow + Activate`。之前 DSH 在前台时 `SetForegroundWindow` 可能被系统拒绝，大窗实际躲在 DSH 后面，看起来像“打不开/不能拉”。
- **动画快照强制 TOPMOST**：`SnapshotOverlay.ShowNoActivate()` 显示后再 `SetWindowPos(HWND_TOPMOST)`，避免动画期间焦点切回豆包/资源管理器时，快照被其他窗口盖住，露出“别人的界面”。
- **缩回小屏后把 DSH 拿回前台**：`ActivateDshOwner()`，避免大窗隐藏后 Windows 自动激活上一个应用，DSH 被压到后面。
- **设置 peek 挖洞外扩 8px**：设置卡片实际矩形和前端上报有十几像素误差，按卡片挖洞会有一条小屏切片压在设置边框上；现在切洞向外扩 8px，设置完整在前，小屏只在右侧露出。
- **圆点防消失**：前端脚本重载/入场动画被 token 取消时，`data-appear` 可能停在 `out`，按钮在但看不见；空闲态强制恢复 `in`。
- 实测：大窗 640×360 客户区、可拖右下角自由拉伸到 856×599；放大/缩回快照均为完整 1920 桌面（左 5 列 / 右 2 列），无白条/白闪；设置页显示“隐藏虚拟桌面”、状态“显示中、1920×1080、#4”。

## 0.5.19 / 0.5.18 / 0.5.17 (0.5.16 收尾)

- `PrintWindow(form.Handle)` 抓整窗再按客户区裁切，替代 `PrintWindow(ax)` 的 1:1 左上角裁切；小屏、放大动画、设置 peek 都恢复完整 1920 桌面布局。
- `SnapshotOverlay` 不透明整画布底图，消除透明色键边缘白线/粉边/花屏；`EnterBig/EnterMini` 加 `animating` 保护，避免连续点击叠加成“弹两次”。
- 大窗 `RaiseBig`、圆点置左、设置切洞外扩等收尾修复。
- 前端圆点 `dotAnchor()` 优先找“更新/update”，找不到取头部一排最左按钮；圆点固定在更新按钮左边，形成 4 个按钮一排。

## 0.5.14 (动画帧不再抓到别的窗口 / 满帧重绘)

- **动画与设置 peek 改为抓 RDP 控件本身**：`CaptureRdp()` 优先 `PrintWindow(ax.Handle)`，不再 `CopyFromScreen` 小屏区域。之前 WorkBuddy、资源管理器、浏览器压在小屏上时，放大动画会把它们的界面一起拍进去，就是用户看到的“闪一下乱七八糟的东西”。`PrintWindow` 拿到的是控件自己的客户区，被遮挡也能得到正确桌面；只有控件抓黑时才回退屏幕抓图。
- **动画每帧整张画布重绘**：`SnapshotOverlay.SetFrameRect` 不再只 Invalidate(old ∪ new)。透明色键窗快速放大时，局部重绘会让某一帧只画出一条/几条画面，肉眼就是“几道白东西一直乱闪”；现在每帧 `Invalidate()` 全画布，并开 `DoubleBuffered`，不再出现缺帧/残影/白条。
- **默认大窗再缩小到 640×360 客户区（外框约 656×399）**：远端仍是完整 1920×1080，按比例缩放，左侧 5 列 / 右侧 2 列的图标布局和本机桌面一致；窗口更小，仍然可以自由拉伸，拉过的大小只在本轮记住。
- **设置 peek 防动画中间态**：`SyncSuspend()` 在小屏缩放动画期间直接 return，等 `mini animation done` 后再按稳定下来的 `form.Bounds` 抓 peek，避免截到动画中间帧、或把设置卡片拍进切片。
- README / 桌面说明同步 0.5.14。

## 0.5.13 (设置 peek 与 640 默认窗)

- 小屏设置 peek 使用 RDP 控件抓图前的过渡版本：默认大窗 640×360，动画每帧整画布重绘，peek 在动画结束后再同步。
- 设置页按钮状态修复沿用 0.5.12：未运行=打开，运行且隐藏=显示，运行且可见=隐藏；已运行时点按钮不再走 `/open` 导致“点一下反而消失”。

## 0.5.12 (设置层在后面露着 / 按钮状态 / 1920 桌面布局 / 外框动画)

- **设置打开时小屏不隐藏，也不盖设置**：前端把设置卡片屏幕矩形 POST 给宿主，宿主在 mini 模式抓一张当前小屏画面，用 `SnapshotOverlay` 只保留“小屏减去卡片交集”的切片，click-through topmost 显示，真实 mini 暂时 `SW_HIDE`。视觉上设置卡片完整在前面，小屏从卡片右侧/下方露一条，不再出现小屏压住设置、也不出现 Region 挖洞的大片黑块。
- **设置页按钮反映真实状态**：未运行=「打开虚拟桌面」；运行且 `visible=false`=「显示虚拟桌面」；运行且可见=「隐藏虚拟桌面」。已运行时点按钮按 `visible` 调 `/hide` 或 `/show`，不再重复 `/open` 写 `hidden.flag`。
- **远端恢复 1920×1080**：窗口模式不再用 640×360 远端，避免 Windows 把桌面图标重排成 6–7 列；小屏/大窗都是完整 1920 桌面的等比缩放，左侧 5 列、右侧 2 列和本机一致。
- **放大目标改为整块外框**：`EnterBig` 快照动画目标从客户区改为 `form.Bounds`（含标题栏/边框），动画结束不再露出一条白色标题栏；大窗 `Sizable`，可自由拉伸，最小 480×300。

## 0.5.11 (设置同屏最终版：小屏不隐藏、大窗会恢复前台、按钮定位核实)

- **小屏模式设置打开不再隐藏（最终实现）**：0.5.10 的“彻底删掉 syncSuspend”描述不准确；0.5.11 恢复 `syncSuspend`，但按模式分流：`mode==='mini'` 一律发 `on:false`，宿主 `SyncSuspend()` 在 mini 且非 PreparedHidden 时直接 return，不写 `suspended.flag`、不 `SW_HIDE`。打开/关闭设置小屏都保持显示。
- **大窗模式设置让位修好**：之前 `syncSuspend` 用 `state.status.mode`，切 big 后可能仍是旧 mini，导致大窗不隐藏；现在优先 `dot.status.mode`，并加 `suspendMode`，模式变化会重新发请求。设置关闭后大窗 `ShowWindow + BringWindowToTop + SetForegroundWindow + FocusRdp`，不会躲在 DSH 后面。
- **设置弹层检测加强**：除 `.AnXs9G_overlay` / `[role="dialog"]` / `[aria-modal]`，再认设置页「打开配置文件」按钮；DSH 改 class hash 后仍能识别，大窗让位不会失效。
- **圆点位置核实**：当前 DSH 新版「更多操作」左边那个按钮 UIA 名是「会话面板」，不是「检查更新」；`dotAnchor()` 仍优先 aria 含“更新/update”，找不到再按几何取最近按钮。实测圆点落在「会话面板」左边，一排 4 个。
- **放大不再出现白色标题栏**：切 `FormBorderStyle=Sizable` 会重建 HWND，WinForms 会在切完后把窗口重新 Show 出来；DWM 白色标题栏不吃 `Opacity=0`，会一直盖在快照上。现在所有边框/位置设置完再 `SW_HIDE` 一次，动画全程只留快照层。
- **快照边缘不再带白线/白角**：小屏抓图 `src` 往里收 1px，避免把 client 边缘的 DSH 白底拍进去；`SnapshotOverlay` 增加圆角裁剪，动画从 10px 圆角渐变到 0（缩回反向），白色圆角三角形被裁掉，不会放大成白边。
- **单实例闸门**：`dsvd.exe` 启动加 `Local\dsh-virtual-desktop-dsvd` Mutex；插件状态文件偶尔把活着的旧宿主看成已退出时，第二次启动会直接退出，不会再出现小屏+大窗两个宿主同屏、“弹两次”。
- README / 桌面说明同步 0.5.11。

## 0.5.10 (圆点让位更新按钮 / 缩回不闪白 / 拉伸防白条 / 图标同大 / 设置不藏小屏)

- **圆点移到「检查更新」左边**：DSH 新版在「更多操作」左边新增了更新按钮，旧代码固定 `left-30` 正好压在更新按钮上。现在 `dotAnchor()` 按几何位置找「更多操作」左侧最近的那个按钮（更新），圆点再放到它左边，一排正好 4 个：圆点、更新、更多、侧栏。
- **大窗缩回小屏不再闪白标题栏**：`FinishMini(target, keepHidden:true)` 在 `Sizable→None` 重建 HWND 时不再 `ShowWindow`；`EnterMini` 先 `SW_HIDE` 再切边框，动画结束才显示小屏，避免那一下白色标题栏/边框。
- **快照多盖 240ms**：动画结束宿主 `Show` 后，RDP 还要一两帧才画好；快照层从 70ms 延长到 240ms，最后一瞬间不会露白条、黑块或左上角裁切。
- **手动拉伸加防白预览**：`ResizeBegin` 时先抓当前 RDP 画面盖在客户区，窗口怎么拉都由这张图跟着缩放；松手后等 220ms、RDP 画好再揭开。拉伸过程中不会再出现右半边白块。
- **窗口模式远端子会话改 640×360**：与大窗客户区 1:1，桌面图标不再被 1600→640 缩成 18px；小屏 320×180 正好整数 2 倍，SmartSizing 不会只显示左上角一块。全屏模式仍用 1920×1080 1:1。
- **设置打开不再隐藏小屏**：前端删掉 `syncSuspend` 自动 `suspend`；小屏固定在 DSH 右下角，设置卡片在中间，两者不重叠。圆点在弹窗打开时只禁用点击，虚拟桌面继续显示。大窗模式下设置仍按原逻辑让位。
- README 同步窗口分辨率、圆点位置、设置行为。

## 0.5.9 (默认大窗 16:9 / 子窗重排 / 动画黑块与花屏 / 插件重复路由容错)

- **默认大窗改 640×360 客户区**（严格 16:9，外框约 656×399），工作区居中；不再一上来 1600×900 盖住桌面。大窗保持 `Sizable`，最小 480×300，不设最大尺寸，用户拉过的大小会被记住。
- **修 RDP 内部子窗不跟随**：`ForceRdpLayout` 现在同时重排 `UIMainClass`、`UIContainerClass`、`IHWindowClass`、`OPContainerClass`、`OPWindowClass`；否则 1600×900 会被 1:1 裁进小窗，只剩左上角、图标巨大。
- **动画层改回固定画布 + 透明色键**：`BackColor/TransparencyKey=Magenta`，不再使用 `Opacity`（两者冲突会让未绘制区域变黑）；画布铺满工作区后全程不动，只改帧矩形并局部重绘，修掉黑块、花屏、白条和“弹两次”。
- **动画实测**：小→大 24 帧 / 385ms，大→小 21 帧 / 325ms，约 60fps。
- **小屏按钮**：纯白矢量线、圆角、无底板/白边、hover 手型；标题栏小鲸鱼 `dsh.ico` 保留。
- **插件重复路由容错**：DSH 热重载/重复装载时旧实例未 dispose，`/dsh-virtual-desktop/status` 会报 `duplicate exact route`；`route()` 现在捕获这个错误并复用旧路由，不再让整个插件变成“异常”。

## 0.5.8 (动画不抖 / 小屏真正绑进 DSH)

- **快照层改成固定画布**：以前每帧 `SetBounds` 移动快照窗口，DWM 每帧重定位，肉眼就是“屏幕在抖”。现在动画层一次铺满起点∪终点，窗口全程不动，只改画布里的绘制矩形；窗口位置固定，缩放由画布内部完成。
- **快照层不再挂宿主 Owner**：宿主动画期间会 `SW_HIDE`，owned window 会被系统一起藏掉，导致前几帧只剩桌面。快照层改成独立 `TopMost + ToolWindow`，宿主隐藏也能正常显示。
- **快照改 GDI+ `DrawImage`**：透明分层窗口上 GDI `StretchBlt` 在这个环境不落到彩色层，画面会完全透明；换成 GDI+ 双线性绘制，实测 23 帧 / 0.40s，约 58fps。
- **小屏位置改成相对 DSH 的本地偏移**：前端 `area` 的 `window.screenX` 在拖动时可能滞后；宿主记下“area - owner 当时的位置”，移动时只按 owner 位移重算一次，避免 FollowOwnerMove 和 ui.json 双重平移。
- **去掉 320px 大位移忽略**：快速拖动 DSH 时不再漏帧；只有 owner 恢复时才走 `RestoreMiniForOwner` 单独处理位移。
- **再加两层边界**：活动区同时夹在 DSH 主窗和当前屏幕工作区内，DSH 拖到屏幕边缘外时小屏不会跟着跑丢。

## 0.5.7 (小屏↔大窗：完整桌面 / 不闪标题栏)

- **子会话分辨率改为 1600×900**（320×180 的整数 5 倍），大窗客户区也是 1600×900：大窗 1:1 不裁右边/下边，小屏按 5 倍缩放得到完整桌面；不再出现“图标巨大、只看到左上角一块”。
- **小屏快照改用 `PrintWindow(宿主 HWND)`**：`CopyFromScreen` 抓小屏时拿到的是 RDP 未缩放的 1:1 左上角裁切，放大动画里会变成巨大图标；改抓宿主窗口后，小→大第一帧就是完整桌面。
- **切换边框后再次 `SW_HIDE`**：`FormBorderStyle` 从 `None` 切 `Sizable` 时 WinForms 会重建 HWND 并把窗口重新显示，导致动画期间闪白标题栏；现在改完边框、位置后再隐藏一次，整个 380ms 只看到快照层，动画结束才 `Show`。
- 保留 0.5.6 的 GDI `StretchBlt` + 1ms Timer 快照动画；实测小→大 24~25 帧 / 0.39~0.40s，大→小 20~21 帧 / 0.33s。
- **小屏位置、按钮、设置层级、owner 跟随逻辑不变**。
- **大窗改为固定边框固定 1600×900 客户区**：拖拽缩放/最大化会让 RDP 重新裁切，所以先锁死尺寸，保证任何一次放大都是完整桌面。标题栏 `✕` 仍只缩回小屏。

## 0.5.6 (小屏↔大窗 60fps 丝滑动画)

- **动画期间不再逐帧改宿主窗口**：小→大先把宿主一次性摆到最终大窗位置并 `Opacity=0`，只让独立的 `SnapshotOverlay` 从 320×180 放大到 1766×949；大→小先把宿主一次性收回小屏并透明，只让大窗快照缩回。RDP ActiveX 和 WinForms 布局全程不参与逐帧 resize，卡顿的根因被移除。
- **快照改 GDI `StretchBlt`**：WinForms/GDI+ 的 `DrawImage` 在本机放大到 1766×949 时单帧要 20~100ms；改为缓存源 HBITMAP + 目标 DC 的 `StretchBlt(HALFTONE)`，单帧约 1~9ms。
- **1ms 动画计时器 + 立即 `Update()`**：每帧 `SetBounds` 后同步 `Update()`，实测小→大 23 帧 / 0.39s，大→小 21 帧 / 0.33s，帧间隔稳定在 15~16ms（约 60fps），不再出现明显的一帧一帧。
- **不隐藏 RDP 控件**：动画只靠宿主 `Opacity=0` 隐藏，ActiveX 保持可见并完成一次性 resize；动画结束恢复 `Opacity=1` 并强制 `ax.Invalidate()/Update()`，避免大窗只剩左上角 320×180、其余全黑。取消动画时也会恢复宿主透明度。
- 小→大 380ms、大→小 320ms，保持 smoothstep 起落缓动；标题栏/小屏按钮仍按原来的语义出现。


## 0.5.5 (DSH 启动即关闭 / 圆点首次揭示动画)

- **新进 DSH 默认虚拟桌面关闭**：插件加载时按 `process.pid` 区分「DSH 新启动」和「同进程热重载」；新进程会结束上一轮残留的 `dsvd.exe`，清掉 `hidden/suspend/dot-armed/ui` 状态，并把 `view.json` 回到 mini。新进 DSH 不再出现「已打开但隐藏」的宿主。
- **圆点按需出现**：新增 `%TEMP%\vd\dot-armed.flag` 和 `status.armed`。没有从设置里打开过虚拟桌面时，右上角完全没有圆点；设置里点「打开虚拟桌面」后才会挂载圆点。
- **首次打开揭示动画**：设置里打开时 `POST /open {deferShow:true}`，宿主和子会话先连上但窗口视觉隐藏；隐藏不能用 `SW_HIDE`/`Opacity=0`/挪出屏幕（RDP ActiveX 会 15 秒断连），改为留在小屏原位置、`Opacity=0.01`。前端圆点 520ms 淡入放大（绿点），停 480ms，再用 650ms 慢慢变灰；圆点动画可以在设置弹窗开着时播放，确认设置弹层已关闭后才 `POST /show` 放出 320×180 无边框小屏，避免小屏盖住设置。
- **小屏↔大窗快照动画**：切换前先 `CopyFromScreen` 抓一张客户区，用独立的 `SnapshotOverlay` 盖住 RDP ActiveX 的逐帧 resize；窗口按 smoothstep 380ms 放大 / 260ms 缩回，结束后再揭开真实画面。这样 RDP 控件不会在每一帧重绘时闪白。抓图前先隐藏小屏按钮，避免把 ✕/⤢ 拍进快照。
- **宿主支持 `--hidden`**：`dsvd.exe --hidden` 启动时写 `hidden.flag`，以 1% 不透明度留在原位预连接；专门给上面的“先连上但不出现”用。`--probe` 仍只打印凭据。
- **真关闭清圆点**：`/close` 会删 `dot-armed.flag`，下次新进 DSH 仍是“关闭 + 无圆点”。

## 0.5.4 (小屏去白边 / 跟手 / 设置层级 / 键盘焦点)

- **小屏去掉 DWM 白色外框**：不再给无边框小窗加 `WS_THICKFRAME`，DWM 圆角偏好 + 零扩展边框，屏幕截图四角圆润且没有白边；按钮保持纯白矢量线，无底板、无白色描边。
- **小屏跟手**：拖 DSH 主窗时宿主每 16ms 读 owner 的真实窗口矩形，小屏按同样的 dx/dy 贴身走；拖拽期间忽略前端有延迟的 `ui.json area`，避免前端和宿主各平移一次把窗口甩飞。owner 最小化恢复/跨屏瞬移超过 320px 时不跟随，下一帧再按 area 夹回 DSH 聊天区。
- **设置层级**：DSH 设置不是独立 HWND，而是主窗口内的 `.AnXs9G_overlay`。前端 300ms 检测到设置遮罩打开就 `POST /suspend {on:true}`，宿主连小屏和覆盖层一起隐藏；设置关掉立即恢复原形态和原位。`RaiseMini` 不再在 `GetWindow(GW_HWNDPREV)=0` 时用 `SetWindowPos(NULL)` 把小屏顶成 HWND_TOP。
- **DSH 关闭/最小化/切虚拟桌面**：owner 不可见、`IsIconic` 或 DWM `DWMWA_CLOAKED` 时小屏一起隐藏，恢复后再显示，不再孤零零留在桌面。
- **大窗键盘进子会话**：`AxRdp` 重写 `WndProc`，收到 `WM_LBUTTONDOWN` 就把焦点交给 RDP 的 `UIMainClass`/`IHWindowClass`；点回本机桌面焦点自然回本机。Alt / Alt+Tab / Alt+F4 也通过 `guestkey` 注入子会话。
- **标题栏鲸鱼**：`dsh.ico` 多尺寸黑鲸鱼通过 `WM_SETICON` 同时设置 small/big icon，大窗标题栏标题左侧恢复小鲸鱼。
- **输入代理快捷方式**：桌面 `0DSH输入代理.lnk` 移到插件 `tools\` 下并设为隐藏，不再占桌面。

## 0.5.3 (设置让位 / 图标按钮 / Win 键真正进子会话)

- **设置弹窗永远压住虚拟桌面**：设置不是独立窗口，而是 DSH 主窗口里的 DOM 模态，外部窗口没法靠 Z 序钻到它下面。现在网页侧 300ms 检查一次全局弹窗，弹窗打开就 `POST /suspend {on:true}`，宿主把主窗体和覆盖层一起 `SW_HIDE`；设置关掉立刻恢复原来的形态和位置（小屏/大窗都记得）。`Application.Run` 会把启动时隐藏的窗体重新显示，所以 `Shown` 事件和 `SyncSuspend` 每 200ms 都会再压一次，避免闪一下。
- **小屏右上角两颗按钮彻底去底板**：不再画白色/灰色圆角实底，只保留白色 4.6px 圆头描边做「光晕」+ 深色 2.0px 图标；鼠标移上去图标放大 1.08，光标变手型。按钮仍是 28×28，位置距右上角 4px，间距 6。
- **小屏 ✕ 后圆点立即变绿**：前端圆点状态轮询 2500ms → 400ms；宿主点 ✕ 是同进程直接写 `hidden.flag`，状态文件在 1 帧内更新，实测 0.8s 内已绿。
- **Win 键真正只进虚拟桌面**：RDP ActiveX 在窗口模式下不接管系统键，按 Win 会同时弹本机开始菜单和子会话开始菜单。现在宿主装 `WH_KEYBOARD_LL` 低级键盘钩子：大窗在前台时吞掉 `VK_LWIN/RWIN`，通过命名管道 `dsvd_input` 发给子会话里的 `guestkey.exe`，由它用 `SendInput` 注入。配合 `allowBackgroundInput=false`：点回本机桌面后 RDP 不再后台收键，Win 恢复本机。
- **新增 `tools/guestkey.exe`**：只在子会话运行（控制台会话自动退出），命名管道常驻，收到 `WIN/WINUP` 注入 Win 键；`PING` 用于宿主探活。安装时放到 `%APPDATA%\dsh-virtual-desktop\guestkey.exe`，并在桌面和「启动」文件夹各放一个快捷方式；子会话登录会自动启动，桌面的 `0DSH输入代理` 可在代理意外退出时手动拉起。
- **大窗聚焦更稳**：`FocusRdp()` 先找 RDP 的 `UIMainClass`/`IHWindowClass` 子窗口再 `SetFocus`，`form.Activated` 时重新抓一次；`ax.TabStop=true`。
- 删掉无效的 `KeyboardHookMode` 设置（当前 ActiveX 版本没有这个属性，写了也不会生效）。

## 0.5.2 (小屏不再被宿主窗口盖住 / 不再飞屏)

- **修「小屏被 DSH 窗口盖住、只剩一片白」**：以前只按进程名找 `DeepSeek Harness` 的主窗口当 owner，窗口重建或前台换成别的宿主时就挂错。现在优先取「点按钮那一刻的前台应用窗口」的根 owner（设置弹窗也能正确回到主窗），并且每 2 秒检查一次 owner，窗口没了就重新认、重新挂，再把小屏提回最前（不抢焦点）。
- **修最小化时把 area 算成 -32000**：Chromium 最小化会把 `screenX/screenY` 报成 -32000，前端原来照算，宿主再把小屏夹到 -31046。现在前端在 `visibilityState=hidden` 或坐标 < -10000 时直接跳过；宿主也校验 area 必须和屏幕相交、尺寸合理，不合法就退回主屏工作区。
- **修 `/view` 只传 area 时被编造成 `0,0,448×252`**：现在只写 area，不写 rect；宿主没有 rect 就按 area 右下角自己摆，不会跑到左上角。
- 小屏右上角 ✕ / 放大图标再加大加粗（线宽 1.9、✕ 半宽 6.3、箭头 6.4×4.8），按钮仍是 28×28 浅色实底。
- 显示小屏后主动提到 owner 之上（`SetWindowPos HWND_TOP`，`SWP_NOACTIVATE`），避免刚打开时被前台窗口压住。

## 0.5.1 (小屏收口：位置、圆角、按钮和大窗语义)

- **修「小屏卡在中间、往右拖不动」**：原来拿右栏 `.acoR2W_panel` 的 `left` 当右边界，可右栏收起后它仍留在 DOM 里、宽度还是 576，于是聊天区被误判成只有 412 宽。改成用正文列 `.an3WzG_body` 的实时宽度，只有右栏真的贴着正文右边（展开态）才把 `panel.left` 当边界；收起时小屏可以横跨整个对话区（实测 988px 范围内随便拖）。
- **小屏缩到 320×180**（还是 16:9），默认贴在对话区右下。
- **小屏四角改圆角**：`SetWindowRgn` 圆角裁切（半径 10），DWM 圆角在无边框 ToolWindow 上不生效，所以走 Region；覆盖层的透明底也按同一圆角走，四角点不到。
- **右上角两个按钮重画**：实色浅底（不再半透明透出深色桌面）、28×28、圆角 9、右上边距 8、间距 6；图标改成自己画的矢量线（✕ 与双斜箭头），线宽 1.7、端点圆头、几何居中，不再用 Segoe 字体图标。
- **大窗右上角的 ✕ 不再真关**：只缩回小屏（`FormClosing` 拦 `UserClosing`，`e.Cancel=true` 后 `EnterMini`），宿主和子会话都留着；真关闭只有设置里的「关闭」（taskkill /F）。
- **真关闭后下次重开回到小屏**：`/close` 会把 `view.json` 写回 `mini`。
- **位置记忆**：放大前记住小屏停在哪，大窗按 ✕ 缩回来还在原位；大窗自己的尺寸/位置也记住，再点放大还是上次拉的大小。
- 大窗最小尺寸从 800×500 放宽到 480×300，拉伸更自由。
- 去掉「设置弹窗出现就暂停小屏」的试验逻辑（它会让刚点开虚拟桌面时看不到小屏）。

## 0.5.0 (无边框小屏)

- **虚拟桌面多了一个「小屏」形态。** 从设置里第一次打开、或点圆点打开时，默认是 368×207 的无边框小屏：无标题栏、不进任务栏、不抢焦点（`WS_EX_NOACTIVATE`），挂在 DSH 主窗口下当 owned window，始终压在这一个 DSH 窗口的聊天内容之上；只看得见，点不动里面的东西，只能拖着走。
- **小屏被关在聊天区里。** 网页侧算出可用矩形（左不过左侧栏竖线、右不过右侧栏展开后的左界、上不过标题栏、下不过输入框上方），随 DSH 窗口一起换算成屏幕坐标；宿主拖动时按这个矩形夹边，拉不出去。
- **悬停右上角出两个浅色按钮：** `✕` 只隐藏（写 `hidden.flag`、圆点变绿、连接和子会话都留着，再点绿点回来还是小屏）；`⤢` 直接放大成现在那个大窗口，小屏消失。
- **记住上次形态。** 小屏被叉后点绿点 → 还是小屏；放大成的大窗被叉掉（真关闭）后点绿点 → 还是大窗，回来的位置和大小按上次。
- **大窗标题栏双击 → 缩回小屏**，不用去设置里绕。
- 小屏画面是同一个 RDP 控件的实时缩放（`SmartSizing`），不是截图、不是假图标层：图标、壁纸、任务栏都对得上。
- 输入屏蔽用一个独立的 layered 覆盖窗（`UpdateLayeredWindow`，整面 alpha=1）吃掉鼠标，只有那两颗按钮是实心的；底部 RDP 收不到点击，键盘也进不去。

## 0.4.1 (把「藏起来」和「真关掉」分清楚)

- **设置里多一行「窗口」**：`显示中` / `已隐藏` / `未运行`，和「虚拟桌面：已连接」分开看。以前只看「已连接 #2」，藏起来和真关掉长得一样，很容易以为没关。
- **隐藏 ≠ 关闭**：绿点只藏窗口（`ShowWindow(SW_HIDE)`，任务栏和 Alt+Tab 里都没有，子会话还连着）；设置里的「关闭」是真结束宿主 + 断开子会话（`qwinsta` 里 #2 立刻变 `Disc`）。
- **设置里点「关闭/隐藏」后圆点立刻换色**，不再等 2.5 秒轮询。
- **`显示虚拟桌面`**：运行中且已隐藏时，按钮文案变成「显示虚拟桌面」，点它是 `/show` 秒开（实测 706ms，pid 不变），不会重新连一遍。
- **关闭前先认进程名**：`stopHost()` 用 `tasklist /FI "PID eq n"` 确认那个 pid 确实是 `dsvd.exe` 才 kill，防止 DSH 重启后 status.json 里的旧 pid 被别的程序复用、误杀别人的进程；关闭时顺手删 `hidden.flag`。
- 没在跑的时候「关闭」按钮是灰的（disabled）。

## 0.4.0 (右上角小圆点：隐藏 / 打开虚拟桌面)

- **「更多操作」左边多了一颗状态圆点。** 24×24 的透明按钮里放一颗 7px 圆点，用 rAF 每帧贴着 `button[aria-label="更多操作"]` 的左边缘摆（`left = 按钮.left - 30`），所以开合右侧边栏、拉窗口时它跟那三个点一起动 —— 逐帧采样 26 帧，间距恒为 6px，没有跳帧。
- **颜色是状态，不是装饰。** 灰 `#c6c9d0` = 虚拟桌面窗口在屏幕上；绿 `#25b06c` + 一圈淡绿光晕 = 没有窗口（被叉掉或被圆点藏起来）。2.5 秒轮询一次 `/status`，状态变了自动换色。
- **悬停：** 圆点自身 `scale(1.4)`，180ms 贝塞尔曲线过渡；同时弹出跟 DSH 原生一样的深色胶囊提示，灰点写「隐藏虚拟桌面」、绿点写「打开虚拟桌面」。
- **点一下：** 灰点 → `POST /hide`，宿主把窗口 `ShowWindow(SW_HIDE)` 收起来，**不断开子会话、不退出进程**，再点绿点 `POST /show` 秒开（不用重连）；绿点且宿主没在跑 → 走原来的 `/open`。
- **宿主侧：** `dsvd.exe` 每 200ms 看一次 `%TEMP%\vd\hidden.flag`，状态变化才调 `ShowWindow`，并往 `status.json` 写 `visible`；插件 `/status` 一并透出。设置里的「关闭」还是真关闭（taskkill），两者分开。
- **设置弹窗打开 / 任何 `[role=dialog]` 出现时圆点自动隐藏**，不会浮在灰色遮罩上。

## 0.3.3 (换成 DSH 鲸鱼图标，任务栏并进 DSH)

- **窗口/任务栏图标换成 DSH 的鲸鱼。** 从 `DeepSeek Harness.exe` 里按 16/24/32/48/64/128/256 七个尺寸抽出原图标，打成 `tools/dsh.ico`；`dsvd.exe` 启动时从同目录读它，标题栏和任务栏都用这一套，跟 DSH 一模一样。
- **标题栏只留「DSH 虚拟桌面」。** 去掉了「  ·  已连接 #2」这类后缀，连接成功也不再改标题（之前 Poll 每次状态变化都拼一遍）。
- **任务栏跟 DSH 合成一个按钮。** 调 `SetCurrentProcessExplicitAppUserModelID("electron.app.DeepSeek Harness")`，把宿主进程的 AUMID 设成 DSH 那个；任务栏实测从两个按钮变成「DeepSeek Harness - 2 个运行窗口」，悬停可在这两个窗口之间切，等于挂在 DSH 底下的第二个窗口，不再单独占一格。
- **顺带把 `tools/` 的交付清单补上 `dsh.ico`**，`package.json` 的 files 本来就带整个 `tools` 目录，不用改。

## 0.3.2 (修「点过虚拟桌面，灰底一直不消失」)

- **灰底卡死的根因：** 0.3.1 是把内容塞进 DSH 自己的 `.AnXs9G_options` 里、还手动改它页签的 `AnXs9G_active` class。React 并不知道我们动过 DOM，它下次重渲染又把选中态加回去，于是「通用设置 / 模型 / 虚拟桌面」能同时亮着灰底，点别的页签也压不下去；塞在 React 管理的容器里还会干扰它卸载节点。
- **改法一：内容不再进 React 的 DOM。** 我们的页面改成一层 `.dvd-overlay`，挂在 `<body>` 上，用 `.AnXs9G_options` 的 `getBoundingClientRect()` 定位，尺寸位置每 250ms 跟一次（改窗口、改缩放都不会错位）。React 那棵树的子节点一点没动，开关弹窗绝不会再被卡住。
- **改法二：不碰 DSH 的选中态 class。** 页签按钮只借非 `active` 的 class；我们自己打开时加 `dvd-nav-on` 上灰底，同时给面板挂 `dvd-open`，用一条 CSS `.AnXs9G_panel.dvd-open .AnXs9G_navCell[aria-current="true"]{background:transparent!important}` 把原来那项的灰底压掉 —— 全程零 class 改写，切页签立刻恢复正常。
- **改法三：浮层不穿透点击。** 浮层自己吃掉 `pointerdown / mousedown / mouseup / click / wheel`，不会触发 DSH「点遮罩关弹窗」，滚轮也只滚卡片。
- **修复验证（CDP 实测）：** 打开 → 只剩「虚拟桌面」一项灰底；点「通用设置」→ 浮层消失、只剩「通用设置」灰底、右栏原生内容完整回来；再开再关 ✕ → `panel:false / overlay:false / 无残留遮罩`；点「打开虚拟桌面」14 秒后 `已连接 / #2 / 1920×1080`。

## 0.3.1 (搬进 DSH 设置，不再浮在右下角)

- **删掉右下角悬浮胶囊。** 那颗「虚拟桌面」在聊天区外面飘着，跟 DSH 自己的 UI 不是一套东西；现在完全移除，只在设置里出现。
- **设置里新增一页「虚拟桌面」。** 挂在「账号与余额 / 通用设置 / 模型 / 内置插件 / Agent 预设 / 桌宠配置」后面，图标用 `dsw-icon-compare-split`，页签高度 40、字号 14、圆角 12 全部沿用 DSH 自己的 nav 样式（直接克隆它的按钮节点和 class）。
- **内容区照 DSH 的卡片排版。** 20px 圆角、`1px solid rgba(0,0,0,.16)` 细边、13px 正文、40px 行高，分两张卡：连接状态（登录认证 / 虚拟桌面 / 子会话 / 分辨率 + 打开·关闭）和性能（画质 / 优先级 / 窗口 + 应用）。
- **切页签、关弹窗都不留痕。** 点 DSH 自己的任意页签会自动收起我们的内容并还原原来的 DOM；设置弹窗关掉再开、React 重渲染后会自动把页签补回去，并且只补一个（之前用 `data-dvdEntry` 大小写不一致，导致注入成百上千个，已改成 `data-dvd-entry` 并加去重）。

## 0.3.0 (真子会话，假屏幕全拆)

这一版把「假装是桌面」的东西全删了，只留一条真链路：Windows 子会话 + 本机 RDP 控件。

- **假屏幕清零。** `capture.ps1` / `compose.ps1` / `fullscreen.ps1` / `input.ps1` / `sandbox.ps1` / `virtualdesktop.ps1` / `guest-link.mjs` / `agent/*` / `tools/vdd/*`（Parsec 虚拟显示器 + 自绘图标层）全部移出插件，`tools/` 只剩 `dsvd`、`credwpf`、`layout` 三个真用得上的。
- **画面就是子会话本身。** 宿主 `dsvd.exe` 用 `CredSSP + ClearTextPassword + ConnectToChildSession` 开真会话：同一块磁盘、同一套软件、同一批原位图标。浏览器里不再有任何 `<img>` 抓帧、假光标或缩放图层。
- **分辨率＝主屏，窗口再缩放。** 子会话桌面固定拿到 `1920×1080`（主屏 bounds），窗口默认按工作区 92% 显示。图标坐标和主屏 1:1，不用事后重排；`full` 模式铺满工作区但不置顶，Alt+Tab 随时回主屏。
- **面板重做。** 右下角一颗胶囊（绿点＝已连接），点开是白底圆角卡片：认证/窗口/子会话/分辨率四行状态，打开·关闭两个按钮，下面是画质档、性能优先级、窗口模式的性能块，一次「应用并重启宿主」生效。
- **认证只问一次。** 登录框校验通过后写 `%TEMP%\vd\auth.json` 并把密码存进凭据管理器，之后 `open` 直接连；叉掉＝`authenticated:false`，DSH 侧会明确报「用户未认证」，再点重新弹窗。
- **接口重写。** `index.js` 2432 行 → 约 480 行：`/status`、`/auth`、`/open`、`/close`、`/settings`，工具 `vd_status` / `vd_open` / `vd_close` / `vd_configure`。
- **顺手修掉 BOM。** C# 用 `Encoding.UTF8` 写出的 `settings.json` / `auth.json` 带 BOM，`JSON.parse` 会直接抛错，现在读之前先剥掉。

## 0.2.9 (25% gate, a visible pointer, no flickering tray, click log)

- **Gate 33% → 25%.** `areaGate` default is 0.25, so the small panel can be clicked once it covers a quarter of the screen instead of a third.
- **The pointer is visible again over the panel.** The picture set `cursor:none` on a real second display, on the theory that the painted cursor would stand in for it — but that painted cursor only exists after the agent moves, so the user was aiming with nothing on screen until a click flashed a ripple.
- **The tray mirror is gone.** Copying the primary taskbar's notification area over the second taskbar fought the animated wallpaper (visible flicker) and was never clickable, because Windows only owns that area on the primary display. The second screen keeps its own clock and nothing fake.
- **Icon launch tolerates slow double clicks.** Injected taps arrive 300–700 ms apart; the shell's 500 ms double-click test dropped the second one. The layer now pairs two presses on the same icon within 900 ms itself.
- **Every injected press is logged.** `%TEMP%\dsh-vd-input.log` records time, actor, screen/local coordinates and the window under that point, so "the click did nothing" can be answered with evidence instead of guesses.

## 0.2.8 (720p, a pointer that comes back, Win opens over there)

- **720p instead of 1080p.** `monitorWidth` 1920 → 1280 (height follows the display ratio, so 1280×720) and the JPEG quality 90 → 74. A frame is ~46–60 KB instead of ~126 KB; this was the "画质太高了…太卡" complaint, and the picture is still readable at full screen.
- **The pointer can no longer be booked inside the second screen.** `SaveCursorHome` refuses to record a position that is already on that display and falls back to the primary screen's centre. A second press while the pointer was over there used to overwrite the saved home, so every restore put the arrow back inside the picture.
- **A drag that ends outside the panel still releases.** The press is captured on the frame and the release is heard on `document` (plus `pointercancel` and window `blur`), and `up` is sent without coordinates so it is not dropped by the letterbox guard.
- **Win opens on the second screen, not on the user's own.** Injecting VK_LWIN opened the session's Start menu over the user's desktop, so the panel now presses the Start button that lives on that display's taskbar instead (atomic click, pointer restored).
- **Desktop files stay in sync because they are the same files.** The icon layer reads the real Desktop folders with a watcher; there is no copy to drift.

## 0.2.7 (desktop 2 is this PC's second monitor, not another system)

The sandbox was the wrong shape: another OS, another empty desktop, none of the user's disk. This release drops it as the default and puts the panel on a real extended display.

- **A real extended display, created by a virtual monitor.** Parsec VDD (`ROOT\DISPLAY\0001`) adds `\\.\DISPLAY17` 1920×1080 at x=1920. It is the same Windows, the same C:/D: disks, the same apps and accounts — Start, task view, tray and every installed program are the ones on this machine, not a copy.
- **`vddhost.exe` keeps the display alive.** The driver unplugs its monitor about a second after creation unless it is polled, so the host pings the adapter every 40 ms for as long as the plugin runs.
- **`agent/local-agent.exe` replaces the sandbox agent.** It captures that display with `StretchBlt(HALFTONE)` and streams JPEG at `monitorWidth`/`monitorFps`/`monitorQuality` (1920/30/82 → ~25–27 fps, ~70 KB a frame), and injects with `SendInput` in absolute virtual-desktop coordinates.
- **Two pointers, not one.** Hover is no longer forwarded: the only system cursor would be dragged into the picture. The user's arrow stays on their screen, a ghost arrow is painted under it inside the panel, and a click saves the cursor position, injects on screen 2 and puts it back. Keys refuse to fire unless a window on screen 2 owns the focus (`monitor-not-focused`), so nothing leaks to the user's own window.
- **Maximise is a normal bordered maximised window.** The immersive/topmost conversion is gone: title bar, minimise/maximise/close, `WindowState=Maximized`. It also activates itself on open instead of opening behind the browser, which is what made "最大化" look dead.
- **Letterbox presses are ignored.** Both the panel and the viewer used to clamp an out-of-picture press to the nearest edge; on this screen that edge is the taskbar's show-desktop corner, which collapsed the session. Such presses are now dropped.
- **Sandbox leftovers refused.** The retired sandbox agent keeps reconnecting to 47650 from the VM; `guest-link.mjs` now only accepts 127.0.0.1 in monitor mode and logs the refusals.
- **A tap no longer parks the pointer on the other screen.** Every press used to be sent as `down` … `up`, so for as long as the user held the button the one system pointer sat on desktop 2 — the "my mouse turned into another mouse" report. A tap is now a single atomic `click` (move, press, release, restore inside the agent, ~20 ms), and only a press that travels past 6 px becomes a real `down`/`drag`. Measured: cursor 960,540 before and after a click that opened desktop 2's Start menu.
- **Hover never moves the pointer.** Both the panel and the maximised viewer posted a `move` for every mouse-move, which dragged the user's arrow into the picture. Moves are only forwarded while a drag is in progress.
- **No second ghost arrow.** In monitor mode the OS pointer already sits over the picture, so the extra painted arrow made it look like two mice; the overlay now keeps only the click ripple and the AI cursor.
- **Desktop icons on the second screen.** `deskicons.exe` is a click-through layer over the wallpaper that draws the real `%USERPROFILE%\Desktop` + `Public Desktop` entries in a 92×96 grid. Double-clicking one launches it and the new window is moved onto that display, because Windows still opens new windows on the primary monitor.
- **The agent has its own pointer.** `local-agent` keeps `AiX/AiY/AiDown` updated only by `actor:"ai"` commands and reports those instead of the session cursor, so the arrow the agent moves stays drawn on the picture after the human's own mouse goes back to their screen. The two pointers are separate objects now; Windows only has one real cursor, so the agent's is remembered and painted.
- **Sharper picture: 82 → 90.** At 1080p the picture is scaled up by the viewer, and 82 looked mushy there; a frame is ~126 KB over localhost.
- **Touch injection is not available on this machine.** `InjectTouchInput` is the only Windows mechanism that clicks without touching the session pointer; the touch stack is stripped from this install (`TabletInputService` does not exist, injection returns 87). Recorded here so the 20 ms restore is not mistaken for an unfinished idea.

## 0.2.6 (sharper picture, no fake desktop leftovers)

- **The panel now actually switches to the guest.** The MJPEG stream chooses its source when the connection opens, so a panel that attached while the sandbox was still booting kept showing the local mirror forever (`connected=true` in `/guest`, user's own wallpaper in the panel). When `source` flips between `local` and `guest`, the client re-opens the stream.
- **`DshAgent` is not created any more.** `desktopObjectName` now defaults to `''` and `capture.ps1` is spawned with an empty `-DesktopName`, so the retired `CreateDesktop` surface is not built at all — previously the flag alone kept creating it in the background.
- **Sharper guest picture.** Guest JPEG quality 55 → 85; panel and maximize layer use `object-fit: contain` (aspect preserved, black letterbox) instead of `fill`, which was stretching 1520×823 into 16:9.
- **Dead code and test litter removed.** Deleted `tools\deskobj-run.ps1`, `desk2-icons.ps1`, `desk2-tray.ps1`, `desk2-run.ps1`, the `vd-demo*/vd-launch*/vd-compose/vd-move/vd-native/vd-session` demos, `mirror-click-check.mjs`, `ui-check.mjs`, `stream-probe.ps1`, `ps5-*.ps1`; cleared `%TEMP%\dsh-vd-compose`, `sbxdiag`, `deskctest`, `sbxshare`, `sbx-*.wsb`, `guest-*.jpg`, `panel-*.jp(e)g/png`.
- **Maximise is sharp-ish and clickable again.** The viewer used to stretch 1520×823 into a 16:9 window (squashed, taskbar row drifting out of the picture) and mapped the pointer against the control instead of the picture. It now letterboxes the frame, paints black bars, and both the painter and `Get-Frac` share the same drawn rectangle. Verified: a physical click on the taskbar Start button inside the maximised window opened the sandbox Start menu, a double-click opened the Recycle Bin, and dragging its title bar moved the window.
- Known limit: the sandbox guest desktop is pinned at 1520×823 by this build (resizing/full-screening the sandbox window does not renegotiate the remote resolution), so maximizing upscales ~1.26×. Quality 85 is the remaining lever. **Do not resize the sandbox window**: changing its size leaves the guest taskbar positioned for the old geometry, and it can disappear until the session is restarted.

## 0.2.5 (the fake desktop is gone; the second desktop is a Windows Sandbox session)

0.2.4's desktop object never had a shell, so its taskbar, icon column and tray were painted by the compositor. The user's verdict: "完全不对". This release drops that layer and puts the panel on top of the guest path that already existed: a Windows Sandbox session with a real explorer.

- **Why the desktop object could never look real.** On a hidden desktop, classic Win32 windows still repaint through `WM_PRINT`/`PrintWindow`, but the Win11 taskbar and Start menu are XAML composed by DWM, and DWM only composes the input desktop. Measured: `Shell_TrayWnd` existed at 0,1032 1920×48 while `Start`, `ReBarWindow32` and `TrayNotifyWnd` stayed `0×0`, and `PrintWindow` returned a black strip. Same-session desktop objects are therefore a dead end for a real taskbar.
- **Sandbox detection fixed (this was the connection bug).** Newer builds run the frame as `WindowsSandboxServer` + `WindowsSandboxRemoteSession`; `sandbox.ps1` only looked for `WindowsSandbox`/`WindowsSandboxClient`, so `sandboxRunning` stayed false and the guest gate rejected every agent connection (`rejected: 141`). Both name sets are checked now.
- **The generated `.wsb` no longer kills its own boot.** `MemoryInMB` and `vGPU` made this build reject the config silently: the launcher exited, only `WindowsSandboxServer` was left, no `vmwp`, no agent. Both elements are removed; the sandbox boots with defaults.
- **Keyboard into the guest actually works now.** The panel posted `{type:'key', key|text}`, while `guestArgs()` only read a `keys` array, so typing and Enter/Esc/Tab arrived as empty chords. `text` maps to the agent's `type` command, `key` to a one-key chord, `keys` stays for chords. The Win key is forwarded as `win` while a guest is attached (it opens the sandbox's own Start menu) and is only swallowed on the local mirror.
- **The hand-painted surface is off.** `desk2Surface()` returns inactive, so the panel no longer falls back to the compositor's fake taskbar/icons; the picture is the sandbox's real desktop, streamed by `guest-agent.ps1` at 12 fps.
- Verified end to end: sandbox booted, agent attached (1520×823), panel click on the Recycle Bin opened it inside the sandbox, `Win` opened the real Start menu (Edge / Settings / File Explorer / `WDAGUtilityAccount`), and desktop 1 kept its own focus and pointer.

## 0.2.4 (a real desktop object, not a Win+Tab desktop)

The user's verdict on 0.2.3 was still "还是不太行", with a pointer to how the official desktop works: a `CreateDesktop` object inside the same logon session — same kernel, no image, no shell stealing input. That is what the panel is backed by now, and the panel itself (picture, taskbar, pointer, maximize) is unchanged.

- **Backend replaced: Windows virtual desktop 2 → detached desktop object.** `compose.ps1` gained `-DesktopName`: it `OpenDesktop`s (or `CreateDesktop`s) that desktop, holds the handle for as long as the panel streams, and enumerates windows with `EnumDesktopWindows` instead of reading `state.json`. Programs are started into it by `tools/deskobj-run.ps1`, which passes the desktop in `STARTUPINFO.lpDesktop`. The desktop is not attached to any monitor, so nothing there can appear on, or take focus from, the desktop the user is working on. Verified: `DESKSPIKE` launched, `EnumDesktopWindows` found it at 160,120 656×459, `PrintWindow` produced a complete picture, and the user's desktop gained no window.
- **Input works across the desktop boundary — two defects found and fixed.** (1) A handle from another desktop answers `IsWindow=false`, `GetClientRect=false`, `PostMessage=false` (`ERROR_INVALID_WINDOW_HANDLE`) until the process has enumerated that desktop once; `vd-input.ps1` now opens the desktop **and** walks it before posting. (2) A frame window does not forward mouse messages to its children, so a click on a button's coordinates landed on the frame and did nothing; input now hit-tests down to the deepest child with `ChildWindowFromPointEx` and translates the point into that child's client space. Verified end to end: panel click → `{"ok":true,"hwnd":658114,"x":163,"y":116}` → the test app's `clicks=1`; typing `HELLO DESKTOP` arrived as `text=clicksHELLO DESKTOP=1`; title-bar drag moved the window 160,120 → 337,244.
- **"最大化里点不动" had a third cause, in the viewer.** `fullscreen.ps1` computed the click position from `$this.Location` — the control's own position, i.e. always 0,0 — so every click was sent to the top-left corner. It now maps the real cursor with `PointToClient`. Its input queue also never drained (a runspace that silently never ran), and its POSTs went through the system proxy; input is posted inline with `Proxy = $null`. Verified: physical click at 331,267 inside the maximized window → viewer log `send down 0.1724,0.2472` → desktop object's `clicks=4`.
- **The desktop has an icon column again — made of the user's own shortcuts.** A detached desktop has no shell, so there is nothing to capture. `compose.ps1` now reads `%USERPROFILE%\Desktop` and `C:\Users\Public\Desktop` (`*.lnk/*.exe/*.bat/*.cmd`), pulls each icon with `SHGetFileInfo`, and draws the same left-hand column Windows draws. Double-clicking one (two presses within 900 ms) launches it inside the detached desktop. Nothing is invented: every cell is a real file.
- **The taskbar is the user's taskbar.** It now lists their pinned shortcuts (read from `…\User Pinned\TaskBar`, real icons, centred like Windows 11), then any window that has no pin; the focused window is underlined, the clock shows time and date. A pin that is not running **launches** (`hit:"taskbar-launch"`); one that is running raises its window. Previously the bar only knew about windows that happened to exist.
- **Sharper picture.** `captureQuality` 62 → 85. The frame was already 1:1 with the monitor; the softness was JPEG, visible mostly when maximized.
- Panel badge now reads `独立桌面` in this mode, and `/status` reports `secondDesktop.mode = "desktop-object"`, `desktop = "DshAgent"` and the live window count.

**Limits that are physics, not bugs** (told to the user, not worked around): packaged/UWP apps (记事本/画图/计算器/设置/商店应用) are activated by the shell and cannot be placed on a detached desktop; console programs need `CREATE_NEW_CONSOLE` (the launcher sets it); Start / search / task view are one shell surface per session and can only appear on the desktop in front, so the Win key is swallowed here.

## 0.2.3 (desktop 2 that behaves like a desktop)

- **Picture is composed at the monitor's own resolution.** The canvas used to be a fixed 1280×720, so the maximized viewer had to stretch it — that is the "最大化太糊了". `compose.ps1` now defaults `-Width/-Height` to the primary screen (1920×1080 here); the frame and the panel are 1:1. Verified `SIZE:1920 1080 1`.
- **Maximize means a real full-screen desktop 2.** Maximizing the viewer switches it to borderless, top-most, screen-sized (F11 toggles, the window can be restored) so the picture covers the real taskbar instead of leaving desktop 1's bar underneath the picture. Verified: `POST /maximize {enabled:true}` → `{"ok":true,"mode":"window"}`, screenshot shows desktop 2 at 1:1 with no double taskbar.
- **The taskbar under the picture is desktop 2's, not desktop 1's.** Windows has exactly one taskbar per session, so capturing `Shell_TrayWnd` showed the user's own buttons. The bar is now drawn by the compositor from `state.json`: start mark, one button per desktop-2 window (real executable icon, active one underlined), clock. Clicking a button raises that window (`hit:"taskbar-app"`, `raised:true`); clicking an empty spot does nothing — the old fallback clicked the *real* taskbar, which popped a menu on the user's desktop.
- **Dragging windows works.** A press on a title strip is intercepted (`titleDrag:true`) and the window is moved with `SetWindowPos` (`vd-input.ps1 -Action winmove`) as the pointer travels — DefWindowProc would otherwise enter a move loop that reads the physical cursor, which lives on desktop 1. Verified: 7-Zip 489,220 → 527,252 → restored.
- **Clicks give visible feedback.** The pressed window is moved to the top of the paint order (z-order is the only "activation" an inactive desktop has), and the panel now draws a real pointer inside the picture plus a ring on every press — the "前端堆出来的虚拟鼠标".
- **Win key no longer leaks to desktop 1.** While the picture has focus the key is swallowed (panel) or eaten by the low-level hook (full-size viewer) with a one-line explanation, because Start / search / task view are one set of shell surfaces for the whole session and can only open on the desktop in front. This is a Windows limit, not a missing call.
- **Clicks inside the viewer use down/up, not a single `click`.** A `click` event carries neither drag nor double-click, so the maximized window could not drag or open anything by double-click; `fullscreen.ps1` now posts `down`/`up`/`move`, and printable keys travel as `text` (WM_CHAR) while special keys go as aliases.
- Diagnostics: `/input` now logs every human press with its normalised coordinates and the window it hit (`desk2 down 0.450,0.450 hit=1510508`).

## 0.2.2 (a mirror is not a remote desktop)

Three reports from the same session, all "the picture is still my own desktop":

- **Clicking the picture dragged the real mouse across the screen.** Cause: the client sends `pointerdown`/`pointerup`, which reached `/input` as `down`/`up`, and the area gate only covered `move`/`click`/`scroll` — so a press fell through to `SendInput` on the host and the user's own cursor teleported to whatever they clicked. Fixed on both sides: `localInputEnabled` (new, default **false**) makes the route answer `409 local-mirror-readonly` for **every** input type while no second desktop is attached, and the gate now covers `down`/`up`/`key` too for anyone who opts in. Client-side the click is refused before the round trip, the picture shows `cursor: not-allowed`, the badge reads `本机镜像 · 不可点击`, and the first click explains it once in a toast (verified: second click is silent). Measured through CDP — `status.injection.localInput=false`, `/input down` → `409 {"error":"local-mirror-readonly"}`, `/input move` → same, `cursorComputed=not-allowed`, toast once then null.
- **"Enabled but there is still no sandbox" is now a reported state, not a mystery.** `sandbox.ps1 check` returns `rebootPending` (CBS `RebootPending` key) alongside `sandboxInstalled`, and the panel uses the pair: not installed + reboot owed → *"沙盒已经启用，只差重启一次"*; not installed at all → the button asks for elevation itself. Verified on this machine, which is exactly in the middle state: `{"sandboxInstalled":false,"rebootPending":true,"hint":"Features are enabled; RESTART Windows once, then the sandbox appears."}`.
- **The one-time setup can be started from the panel.** New `/backend {action:'enable'}` launches `enable-second-desktop.ps1` through `Start-Process -Verb RunAs`, so the user does not have to find a `.cmd`. It reports `needsRestart: true` instead of pretending the sandbox is ready; elevation cannot be inherited, only requested. The script now ships at the package root (`files` entry added, hardlinked to the `tools/` original) — without that, the button would have answered `enable-script-missing` on a real install while working in the dev tree. (Code-complete; the elevation launch itself could not be exercised here because the features were already enabled and a stray UAC prompt was not worth inflicting.)
- **Proof the cursor stays put:** `tools/cursor-still.mjs` reads the OS cursor, dispatches a real `pointermove`/`down`/`up` at the centre of the picture, and reads it again — `before=1857,693 after=1857,693 moved=false`. All six input types answer `409 local-mirror-readonly` (probed `down/up/move/click/scroll/key`).
- Also fixed a duplicated `sandboxRunning` key in the guest summary, and `tools/ui-check.mjs` gained `--wait` because toasts self-dismiss after 2.4 s and the old 3 s wait made a correct UI look broken.

## 0.2.1 (no more fake second desktop)

Reported on a machine where Windows Sandbox is **not** enabled: the panel still showed the user's own desktop (icons, wallpaper, running apps), maximizing produced an infinite Droste recursion, and the new second-desktop button killed the picture instead of doing anything. All three had the same root — there was no second desktop to show — but each had its own code defect too.

- **Host-local agents can no longer masquerade as a second desktop.** `guest-link.mjs` gained a `guestExpected()` gate: a connection is accepted only while a sandbox session is actually running (or `guestAllowLocalDebug` is on for channel work). Verified: the previous debug recipe (host agent dialing in over the WLAN IP) is now refused and logged — `guest refused from 192.168.31.10:63933 (no sandbox session running)` — while `tools/guest-selftest.mjs`, which opts out of both gates, still reports `RESULT: PASS` (9 fps, 188 KB frames, `ping`/`fg`/`uia`, `commands failed 0`).
- **Sandbox state is tracked, not assumed.** `sandboxRunning` / `sandboxStartedAt` are maintained from `sandbox.ps1 status` — once at load, on start/stop, and on a 12 s probe that only runs while the panel is actually open or a session is expected, and only once `check` reports the sandbox binaries exist (so an un-enabled machine spawns nothing at all, because each probe costs a PowerShell process). Measured on this machine: 45 s with the panel open and the sandbox absent → zero extra helper processes, only the persistent capture helper. This flag is what opens and closes the connection gate and what makes the fallback to the local mirror honest.
- **The second-desktop button no longer blanks the picture.** It used to call `showPlaceholder()` when the backend returned `ok: false`, which hid the live mirror — "I pressed it and it turned my desktop view off". Now it keeps the frame, shows a one-line Chinese reason in a toast (`这台电脑还没启用沙盒…以管理员运行 tools\enable-second-desktop.cmd，重启一次即可`), and marks itself busy while the request is in flight. Verified through CDP: after the click `frameVisible=true`, `emptyVisible=false`, `badge=本机镜像`.
- **Maximizing a local mirror is refused instead of recursing.** A window that captures the screen it lives on captures itself; that is the recursion, and no amount of masking fixes it properly. `/maximize` now answers `{ ok: true, mode: null, error: 'no-second-desktop' }` unless a guest session is live, and the panel says why in plain words and stays a floating window. Verified with a direct call: `{"ok":true,"mode":null,"error":"no-second-desktop"}`. (The old capture helper had hid this by painting the desktop layer over every DSH window rectangle — which is also why "DSH wasn't in the captured picture"; that trick only ever covered DSH's own windows, never the fullscreen window.)
- **A sandbox that boots but never attaches is reported.** `sandboxStalled` (running, no agent, 60 s) surfaces once as a toast naming the two things that cause it (the 47650 inbound rule, the in-sandbox agent), instead of a permanently black panel.
- **The one-time setup script is complete.** `tools/enable-second-desktop.ps1` now does all three required things — `Containers-DisposableClientVM`, `VirtualMachinePlatform` **and** `bcdedit /set hypervisorlaunchtype auto` — creates the firewall rule while elevated (restricted to `172.16.0.0/12`), prints before/after state, no longer restarts the PC by itself, and supports `undo`. On this machine the previous single-feature script was not enough: `WindowsSandbox.exe` still absent and `HypervisorPresent=False`.
- New `tools/ui-check.mjs`: drives the real panel over CDP and prints what the user sees (frame/placeholder/badge/toast/buttons/source), so "点按钮黑屏"类问题有可复现的验收手段。

## 0.2.0 (isolated session instead of a mirror)

- **The panel no longer mirrors your screen.** `Ctrl+Win+D` desktop switching, "hide my windows" tricks and primary-screen capture are gone as the picture source: the panel now shows a **separate Windows session** (Windows Sandbox, or any VM running `agent/guest-agent.ps1`). Your apps, tray tools, Wallpaper Engine, TranslucentTB and everything else stay exactly where they are — the second desktop is a different machine's screen, so it cannot show them and does not try to.
- **Guest channel** (`guest-link.mjs`): the agent dials OUT to the host over TCP 47650, so no inbound port is needed inside the guest. One socket carries frames (`VDFR`), pointer state (`VDCU`), command acks (`VDOK`) and UIA trees (`VDUI`); commands go the other way (`VDCT`). Verified end to end on this machine: 9-11 fps at 1080p, ~170-190 KB/frame, `ping`/`fg`/`uia` round trips, injected `move` landing within 1 px of target.
- **All input is executed inside the guest.** `/input` and the new `vd_desktop_act` tool post to the session; the host never calls `SendInput` while a guest is attached, which is what makes "let the AI work while I play" actually safe. A host-local agent is refused unless `guestAllowLocalDebug` is set, and `vd_desktop_act` returns `no-guest-session` rather than silently falling back to your desktop.
- **Overlay pointer.** A captured frame contains no system cursor, so the agent reports it as a separate event and the client draws it (white arrow, khaki while a button is held, click ripple). The local arrow is suppressed over the picture (`cursor: none`). The guest's own pointer and yours are visibly independent.
- **Native window is the second desktop too** (`fullscreen.ps1` rewritten): pulls the host MJPEG route, paints frames in a titled, taskbar-backed window opened with `WindowState=Maximized` (`IsZoomed=True`, 1936x1048 measured), forwards clicks/wheel/keys, and installs a `WH_KEYBOARD_LL` hook while focused so **Win+D / Win+E / Win+L press inside the guest instead of opening your host Start menu**.
- **New model tool `vd_desktop_act`** (move/click/drag/scroll/key/type/uia/fg) plus `guestConnected` in `vd_desktop_status`, so the model sees whether it is allowed to act at all. `uia` returns real control bounds, because "click the OK button" needs a rectangle, not a guess from a thumbnail.
- **Sandbox lifecycle** (`sandbox.ps1`): generates a `.wsb` (NAT networking, 3 GB cap, vGPU, read-only agent mapping, agent autostart), start/stop/status/check as JSON, plus `tools/enable-second-desktop.cmd` for the one-time admin enable + reboot.
- Fixed three PowerShell traps that each produced "no picture" with no error: `return $byteArray` unwrapping to `Object[]` (only 1 byte of a 190 KB frame reached the wire), case-insensitive dynamic scope letting a local `$magic`/`$port` overwrite a lookup table and a parameter, and `[byte[]]$null` staying `$null`. Also: localized exception text broke reconnect detection, so link loss is now decided by exception type plus consecutive failures (verified: the agent re-attaches on its own after a host restart).
- Honest limits: the sandbox path itself cannot be exercised until Windows Sandbox is enabled (needs admin + one reboot), so `sandbox.ps1 start` and the Win-key hook are code-complete but unverified on a real guest; on this machine `HypervisorPresent=False` while the BIOS reports virtualization enabled, which points at Hyper-V/Sandbox being off rather than at the firmware. Encoding note: `.ps1` files with Chinese text must keep a UTF-8 BOM or PowerShell 5.1 misparses them.

## 0.1.0 (real second desktop)

- **The virtual desktop is now a REAL Windows virtual desktop**, not a mirror of the current screen. Opening the panel runs `virtualdesktop.ps1`, which creates + switches to a fresh desktop via the shell's own shortcuts (Ctrl+Win+D) and walks back home (Ctrl+Win+Left) when the panel hides. Your apps, tray tools and wallpaper-per-app state stay untouched on the original desktop; the AI opens things on the new one. Every switch is verified through the DOCUMENTED `IVirtualDesktopManager` COM interface (own-window GUID reads verified on this machine); a switch that cannot be verified is reported as `error: switch-not-verified`, never pretended. No undocumented COM vtables are touched, so explorer cannot be crashed by an interface drift.
- **Maximize is a normal titled window again** (`fullscreen.ps1` rewritten): standard Sizable border with Minimize/Maximize/Close and a taskbar entry, opened maximized — "窗口全屏", not a borderless takeover. The picture inside excludes DSH windows and its own rectangle (desktop layer painted there), so it never shows itself inside itself.
- Green dot: bound to the header `···` element with **collision avoidance** — it shifts left instead of ever sitting on top of another header icon, and follows the `···` through sidebar toggles at 120ms cadence.
- `/status` now reports `vd: {lastAction, ok, error}`; new route `POST /vd {action: enter|leave}`; placeholder and toasts carry the real helper error.
- Honest limits: shell-shortcut switching could not be exercised from the agent sandbox (simulated input is filtered there — the helper correctly reported `switch-not-verified` in the route test); it must be confirmed once on the real machine. Desktop identity reads (documented COM) ARE verified on this machine.

## 0.1.0 (picture actually flows)

- **Fixed: the panel could never show a picture.** Two independent bugs stacked:
  1. The client read `status.capture`, but the host reports frames at `status.agent.capture` — so the client concluded "no capture" forever and never opened the stream.
  2. `publishStreamFrame()` was defined *inside* `registerRoutes()`, while the frame decoder that calls it lives in `startCapture()` at apply scope. Every frame threw a `ReferenceError`, which the decoder's `catch` swallowed into `error: 'frame-decode-failed'`, so the stream stayed silent even though the helper was producing frames.
  Verified end-to-end over real HTTP: 67 MJPEG frames in 6s, `/status` then reports `available: true`.
- Green dot is **bound to the header `···` element** (immediately to its left, vertically centred) and re-measured every 120ms, so it follows that element through sidebar toggles and window resizes instead of sitting at a window-fixed offset.
- Maximized state gets an **always-visible exit button** pinned to the right edge, vertically centred — the hover toolbar alone was not enough when the panel covers the whole window.

## 0.1.0 (visual + maximize + diagnostics round)

- **Panel no longer looks like it sits behind the conversation.** The panel background came from `--dsw-alias-bg-layer-1`, which is translucent in the light theme, so chat text showed through the "screen" and read as "文字盖在窗口上面". The panel now paints an opaque `#14161b` frame with its own text colours, and the host wrapper carries `z-index: 2147483646`.
- **Maximize now fills the DSH window**, not the OS screen: the app frame (and its own close button) stays visible, the panel goes `inset: 0`, the icon switches to a restore glyph, and close returns to the floating corner. The WinForms fullscreen takeover is no longer started by the client.
- **Buttons are vector icons**, centred with flexbox — font glyphs (`×`, `□`) sat off-centre inside their hover background, which is what "不在黑色背景中心" was.
- **Green dot is now truly fixed**: a constant offset from the top-right corner (`dotRight` / `dotTop`), no more probing of `···` or the panel button, so opening the sidebar cannot make it slide.
- **Frame delivery has a fallback**: if the browser rejects the MJPEG stream, the client switches to single-frame polling automatically, and the placeholder now prints the host's real `capture.error` instead of a generic sentence.
- **Capture is diagnosable**: the host resolves an absolute `powershell.exe` path (an Electron child does not always inherit a PATH containing it) and appends spawn args, helper `ERR:` lines, stderr and exit codes to `%TEMP%\dsh-virtual-desktop.log`.

## 0.1.0 (single-instance fix)

- **Fixed: N panels and N green dots.** The shell mounts the client module once per chat pane, so `apply()` ran several times and every mount appended its own panel and dot (5 dots were visible). The client is now a singleton keyed on `window.__dshVirtualDesktopMount`: a new mount disposes the previous instance before drawing anything.
- Green dot anchors to the **rightmost** `···` in the header band, so it stays with the icon row that also holds the sidebar panel button, instead of being dropped by a window-width filter when the sidebar is open.
- Default panel size/offset in the client now matches the host config (420×262, 104px above the composer).
- Verified: the installed copy spawns `capture.ps1` with the exact host arguments and produces frames (first frame 1.3s, ~10-16 fps measured), so the earlier "本机抓屏不可用" placeholder was the pre-restart build that still had the `$pid` bug.

## 0.1.0 (interaction + smoothness fix round)

- **Fixed: capture helper died on startup.** `$pid = ...` overwrote a read-only PowerShell automatic variable, so `capture.ps1` printed `ERR:` and exited immediately — the panel only ever showed the "capture unavailable" placeholder. Renamed to `$ownerPid`.
- **Fixed: the panel could not be dragged.** `.dsh-vd-panel` inherited `pointer-events: none` from its zero-size host, so only the resize handles (which set `pointer-events: auto`) received input. The panel now sets `pointer-events: auto`.
- **Fixed: the green dot was a dead end.** Close used to move the panel to a `sidebar` state that the dot could only push further into `minimized`. The `sidebar` state is gone: close = minimize (dot turns green), dot = restore. Three states only.
- **Smoother:** replaced per-frame `/frame` polling (~6 fps) with a `multipart/x-mixed-replace` MJPEG stream (`/stream`) that an `<img>` decodes continuously — measured ~16 fps end to end.
- **Capture rewritten (hybrid):** full-screen `CopyFromScreen` (real taskbar, real live windows) with every DSH window rectangle repainted by the desktop layer (wallpaper + desktop icons captured from Progman), so there is no "DSH inside DSH" recursion. `captureMode: screen` restores the plain full-screen capture.
- Capture helper now auto-restarts with capped backoff (0.5s → 8s) instead of staying dead until DSH restarts.
- Panel raised to the top layer (it was being covered by the composer/taskbar) and moved above the input box by default; default size 420×262.
- Green dot: sticky anchor next to the header `···`, so a header re-render no longer throws it at the sidebar; still chat-view only.
- README states plainly that this is a mirror of the real desktop, not an isolated desktop: AI actions land on the real desktop, and windows hidden behind DSH are not visible in the panel.

## 0.1.0 (UI + composite-capture revision)

- Capture now composites the desktop BEHIND the DSH window via `PrintWindow` (wallpaper + all non-DSH top-level windows), instead of `CopyFromScreen` which produced a recursive "DSH inside DSH" image. `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` was rejected for cross-process use (`ERROR_ACCESS_DENIED`), so it is not used.
- Known capture limit: GPU-composited surfaces (some games/hardware video) may appear blank under `PrintWindow`.
- Known interaction limit: the DSH window still covers the physical screen, so clicks injected at physical coordinates land on DSH while it is foreground; the composite view is for seeing the desktop, not click-through operation of background windows.
- UI: removed the minimize button; toolbar is maximize (left) + close (right), transparent background, larger glyphs.
- UI: maximize is always available; the 33% ratio now gates only mouse interaction inside the panel (no blocking toast).
- UI: the green dot is anchored to the LEFT of the chat header "..." button, aligned with that row, and is shown only on the chat view.
- UI: panel z-index lowered so it stops covering unrelated DSH UI; resize handles enlarged and made reliably draggable.

## 0.1.0

- First release. Bundled host + web client under `@manbaout-08/dsh-virtual-desktop`.
- Loopback-only control plane: `status`, `frame`, `state`, `ai/toggle`, `interrupt`, `input`, `maximize`.
- Live JPEG frames from a local PowerShell `CopyFromScreen` helper; no WebRTC data plane in this version.
- Four-state panel (`floating` / `sidebar` / `minimized` / `maximized`) with drag, eight resize handles and the 33% area gate.
- Self-drawn sidebar green dot with deep-shadow-root panel-button probing and a visible fallback position.
- Input injection via PowerShell `SendInput` / `SetCursorPos`, with serial queue, generation-based Interrupt and an elevated-foreground guard.
- Standalone borderless fullscreen WinForms window, with an in-DSH fullscreen layer fallback.
- Two UI-control model tools registered: `vd_desktop_open` (bumps `openRequest`; client polls `/status` and raises the panel) and `vd_desktop_status`. Neither injects input, so S4 does not gate them.
- Mouse/keyboard injection tools are deferred; `aiEnabled` starts false and `/input` remains for human input under the S3 gate.









