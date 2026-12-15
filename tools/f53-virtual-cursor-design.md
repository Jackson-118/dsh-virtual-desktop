# f53 设计文档：虚拟鼠标光标覆盖层（CUA 观感）

> 状态：**已在 f54 实现**（实现要点 / 偏差口径见交接文档 §26；本轮只补注释，不改设计结论）。
> 目标文件：`tools\dsvd.cs`（宿主，主会话）。**不改 DSH 内部、不改 guestkey.cs、不改 RDP ActiveX 的输入链路。**
> 依据：交接文档 §8 第 1 条（禁止独立 topmost 全局 click-through 窗）、§19.2（隔离硬约束）、§24 问题C（现有 animator 不可复用）。

---

## 0. 结论（先给判断）

**可行，但有明确限制。** 推荐**方案①：宿主 form 的 owned 覆盖层**。

| 项 | 判断 |
| --- | --- |
| 能否让用户看见 AI 在虚拟桌面里的鼠标移动/点击 | **能**（宿主在主会话画，大窗本身显示的是子会话帧缓冲，覆盖层盖在它客户区上即可见） |
| 能否复用 `dsh-cua-animator` | **不能**（§24C 已核实：私有组件、无跨会话/指定 hwnd 的公开入口） |
| 是否需要子会话内再装东西 | **不需要**（不碰 guestkey，零隔离风险） |
| 主要限制 | ① 只能覆盖**我们自己窗口客户区**，画不到"虚拟桌面以外"；② `SmartSizing` 缩放比例必须与 RDP 控件实际渲染一致，比例算错光标就会偏；③ mini 320×180 上像素太少，光标要按比例缩小、观感有限；④ DPI 未做 per-monitor 感知时副屏可能亚像素偏移 |
| 工作量 | 宿主侧 ~400~600 行 / 1 个新类 + 6 处接线；**0 个新依赖**（GDI+ 已有） |

---

## 1. 覆盖层形式：form 的 owned 分层子窗口

### 1.1 形态

新增 `class CursorOverlay : Form`，**照抄现有 `MiniOverlay`（`tools\dsvd.cs` ≈5210 行）的成熟骨架**：

```csharp
public CursorOverlay(Form target)
{
    Target = target;
    Owner = target;                       // ⚠ 关键：owned window，随 owner 显隐/最小化/关闭
    FormBorderStyle = FormBorderStyle.None;
    ShowInTaskbar = false;
    StartPosition = FormStartPosition.Manual;
    BackColor = Color.Black;              // 只用 UpdateLayeredWindow 出图，BackColor 不参与
    SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
}

protected override bool ShowWithoutActivation { get { return true; } }

protected override CreateParams CreateParams
{
    get
    {
        var cp = base.CreateParams;
        // NOACTIVATE    0x08000000 : 永不抢焦点
        // TOOLWINDOW    0x00000080 : 不进 Alt+Tab
        // LAYERED       0x00080000 : UpdateLayeredWindow 逐像素 alpha
        // TRANSPARENT   0x00000020 : ⚠ 鼠标穿透（点它等于点下面），这是"只画不交互"的核心
        cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00080000 | 0x00000020;
        return cp;
    }
}
```

- **只覆盖 form 的客户区**（不含标题栏）：
  `Bounds = new Rectangle(form.PointToScreen(Point.Empty), form.ClientSize)`。
  mini 是无边框窗（`FormBorderStyle.None`，`ClientSize == Size`，320×180），big 是 Sizable，客户区就是 RDP 画面区域（`ax.Dock = Fill`）。
- **绝不做**：独立顶层窗 + `HWND_TOPMOST` + 全屏 click-through。这正是 §8 第 1 条否决的"浮在别的软件上"。本方案的窗口 `Owner = form`，owner 一关它就没了，永远不可能出现在别人软件上。

### 1.2 与现有 overlay 的关系

- 现有 `MiniOverlay`（小屏右侧 X/+ 按钮层）只在 `Mode=="mini"` 用；`CursorOverlay` 是**另一个独立实例**，两种模式都用。
- 二者都是 form 的 owned 窗口，互相之间按"最后 raise 的在上"排。约定：每次 `CursorOverlay.Show()/Follow()` 之后调一次
  `SetWindowPos(cursor.Handle, overlay.Handle, ... SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE)`（overlay 存在时），让光标层压在按钮层之上；反之按钮层被光标盖住也无碍（光标层 click-through，按钮仍点得到）。
- 与 `SnapshotOverlay`（大窗标题栏卷帘）无交集：那是动画期临时层，光标层在动画期 `Hide()`（跟 `HideOverlay()` 同一批调用点）。

### 1.3 跟随

复用现有 `overlay.Follow()` 的调用点惯例（`Poll()` 末尾 ≈1137、`FollowOwnerMove` ≈1948/2022、`ApplyMiniRegion` 之后等）新增：

```csharp
static void FollowCursorLayer()
{
    if (cursor == null || cursor.IsDisposed) return;
    cursor.Follow();          // 内部做 Bounds 比对，变了才 SetBounds + 重画
}
```

`CursorOverlay.Follow()` 逻辑：如果 `Target.Bounds` 或 `ClientSize` 变了 → `SetBounds` + 重算比例（见 §2）+ 重画一帧。

---

## 2. 坐标映射：子会话像素 → 覆盖层客户区

### 2.1 输入坐标语义（已核实，不是归一化）

`ProcessAutomationCmd()`（≈3517）里：

```csharp
int rw = W > 0 ? W : Screen.PrimaryScreen.Bounds.Width;    // 子会话桌面宽（如 1920）
int rh = H > 0 ? H : Screen.PrimaryScreen.Bounds.Height;   // 子会话桌面高（如 1080）
case "move":  "M " + AbsCoord(x, rw) + " " + AbsCoord(y, rh)
```

`AbsCoord(pixels, span) = round(pixels * 65535 / (span - 1))`（≈3746）—— **x/y 是子会话桌面像素**（域 `[0, rw-1] × [0, rh-1]`），宿主只把它归一化成 0~65535 交给 `SendInput`。
所以动画层的输入域 = **`[0,rw] × [0,rh]` 像素**，单位与 `W/H`（设置里的分辨率）一致，**与截图 `vd_screen` 返回的 `dw/dh` 同域**（P1 注释已明确"工具坐标域一律用 dw/dh"）。

### 2.2 换算公式

设：
- `dw = W`（子会话桌面宽），`dh = H`（子会话桌面高）
- `cw = form.ClientSize.Width`，`ch = form.ClientSize.Height`（= 覆盖层宽高）

**big（窗口模式）**：RDP 控件默认 `SmartSizing = true`（`SA(adv,"SmartSizing", SmartSize)` ≈1028），即**等比缩放居中，四周留黑边**：

```
scale = min(cw / dw, ch / dh)                 // 等比
offX  = (cw - dw * scale) / 2
offY  = (ch - dh * scale) / 2
ox = offX + x * scale
oy = offY + y * scale
```

**mini（小屏）**：`320×180` 与常见 `1920×1080` 同为 16:9，`scale = 320/1920 = 0.1666`，`offX = offY = 0`；但**若用户把分辨率设成非 16:9**（如 1280×1024），必须走同一套 `min()` + 居中公式，否则光标会越跑越偏。

**实现上只写一个函数**（mini/big 共用）：

```csharp
// 返回覆盖层客户区坐标；比例/偏移在 Follow() 里预算一次（尺寸变了才重算）
Point ToLayer(int x, int y)
{
    return new Point(
        (int)Math.Round(offX + x * scale),
        (int)Math.Round(offY + y * scale));
}
```

### 2.3 必须先验证的假设（实现第一步，别跳过）

`SmartSizing` 到底是"等比居中"还是"拉伸铺满"，直接决定公式里 `scale` 取一个还是两个。**验证方法（1 分钟，不改代码）**：

1. 把虚拟桌面分辨率设成 **非** 客户区长宽比的怪比例（如 1920×1080 + 把大窗拉成正方形）；
2. 用 `vd_click` 点子会话里**左上角**一个图标、再点**右下角**一个图标，看实际点中位置是否与图标对齐；
3. 若两个方向缩放置不同（拉伸），改成 `scaleX = cw/dw, scaleY = ch/dh` 两轴独立。

设计里默认按等比（与 mstsc 的 smart sizing 行为一致），并**在实现时留一个 `bool uniformScale` 常量**，两分钟可切。

### 2.4 DPI

宿主目前**没有**声明 per-monitor DPI 感知（全仓无 `SetProcessDpiAwareness` / `AutoScaleMode`），属于系统 DPI 虚拟化：form 与覆盖层被同一套虚拟化处理，**同一显示器内不会错位**。
风险在**跨显示器混合 DPI**：主屏 150% + 副屏 100% 时，虚拟化后的 bitmap 会被系统拉伸，光标可能偏 1~2px 且发虚。缓解：覆盖层尺寸/坐标一律用 **form 的 `ClientSize` / `PointToScreen`**（同一坐标系），不自己算屏幕物理像素；后续若要精修，加 `GetDpiForWindow`（Win10+）只在画箭头尺寸时用。

---

## 3. 绘制：GDI+ → `UpdateLayeredWindow`

复用 `MiniOverlay.Blit()`（≈5444）这套已验证过的 `UpdateLayeredWindow` 通路，零新依赖：

```
每帧：new Bitmap(cw, ch, Format32bppArgb) → Graphics(抗锯齿/高质量插值) → Clear(Transparent)
      → 画光标箭头 + 点击涟漪 + 拖影 → Blit(bmp)   // UpdateLayeredWindow(..., ULW_ALPHA)
```

### 3.1 光标本体

- 经典箭头（7 点折线，白填充 + 1.2px 深色描边 + 极淡投影），在 mini 下按 `scale` 等比缩小（最小 10px），保证小屏也看得见但不糊住画面。（f54 实测口径：绘制倍率 `uiScale=clamp(min(scaleX,scaleY),0.6,1.5)`，箭头高 `max(10, 20*uiScale)`，mini 320×180 上为 **12px**。）
- 移动：**插值动画**。收到新坐标时不是瞬移，而是从上一位置用 ~140ms 缓出（`easeOutCubic`）插值过去——这才是用户说的"像网上 CUA 操作 Blender 那种"观感。
- 拖尾：可选项，画 3 个逐渐变淡的历史位置（默认关，避免 mini 上糊成一片）。

### 3.2 点击/滚轮反馈

- `click`：以点击点为圆心画 2 道扩散圆环（半径 6→22，alpha 160→0，总时长 ~420ms）；`down` 相位箭头轻微下沉 1px。
- `move`：只移动、不涟漪。
- `scroll`：在光标旁画出 ↑/↓ 短箭头 + 2 帧位移，~360ms 消失。
- `type` / `hotkey`：可选，在光标旁闪一个极小的按键徽标（默认关）。

### 3.3 帧率与开销（关键约束）

- **定时器只在有动画时跑**：`System.Windows.Forms.Timer`（UI 线程，间隔 16ms ≈60fps），动画队列空了立即 `Stop()`。空闲时**零 CPU、零重绘**（绝不能常驻 60fps 重画一个全客户区的 layered window）。
- 每帧一张 `cw × ch` 的 32bpp 位图：big 1600×900 ≈ 5.7MB 分配/帧 —— 60fps 下 GC 压力偏大。**优化（实现时就做）**：位图/Graphics 复用（成员变量，尺寸变了才重建），只有光标所在的小脏矩形区域重画 + 整帧 Blit（`UpdateLayeredWindow` 不支持局部更新，但整帧 Blit 的代价远小于分配位图）。
- 页面上限：同时最多 32 个动画事件（超出丢最旧），防止 AI 连发 200 条 move 把 UI 线程打满。

---

## 4. 触发：在 `ProcessAutomationCmd` 打点（不动输入链路）

在 `switch (op)` 里**只加视觉通知，不改 `batches`**。伪代码：

```csharp
case "move":
    batches.Add(...);                                    // ← 原样，一个字符不改
    CursorAnim.Move(GetInt(text,"x",0), GetInt(text,"y",0));
    break;

case "click":
    ...
    for (...) batches.Add(...);                           // ← 原样
    CursorAnim.Click(nxPix, nyPix, b, count);             // 用**原始像素** x/y，不是 AbsCoord 后的 0~65535
    break;

case "scroll":
    batches.Add(...);                                     // ← 原样
    CursorAnim.Scroll(GetInt(text,"x",0), GetInt(text,"y",0), d);
    break;
```

硬约束：
1. **动画只是视觉**，不参与实际注入；`guestkey` 收的还是原来那些 `M/MC/W` 行，字节级不变（隔离链路零风险）。
2. **坐标用原始像素**（`GetInt(text,"x")`），**绝不用 `AbsCoord()` 的结果**（那是 0~65535 归一化值，拿它当像素画会跑到左上角一小块）。
3. `cap` / `type` / `hotkey` 不动（如要给 `type` 加按键徽标，同样只在动画层加）。
4. 幂等：`seq <= lastCmdSeq` 早退发生在 switch 之前，动画天然不会重放（和输入注入同一道闸门）。
5. 多击（`count=2`）拆成多批、每批间隔一个 200ms 轮询周期 → 动画层自然会画出两次独立涟漪，观感与真实双击一致。
6. 命令消费全程在 UI 线程（`Poll()` 里），动画只往队列里塞一条记录 + `Start()`，**绝不同步画图**（保持 §19.2 的"一轮最多碰一次管道、不阻塞消息泵"预算）。
   - **f54 实现注（有意偏差，已保留）**：事件入口（`Move/Click/Scroll`）在入队后会**同步画一帧首帧**（一次 `UpdateLayeredWindow`，毫秒级），否则第一条命令到首帧画面最坏要等一个 16ms tick、观感像"卡一拍"。仍**不做阻塞式绘制循环/不 Sleep**，消息泵预算不变。

### 4.1 还应该在哪打点（建议）

| 触发源 | 位置 | 说明 |
| --- | --- | --- |
| vd_* 自动化命令 | `ProcessAutomationCmd`（≈3517） | 主体，必做 |
| 溢出/失败回执 | `WriteAutomationResult` | 可选：光标旁闪红色小叉，让用户看出"这条失败了" |
| 模式切换 | `EnterMini` / `EnterBig` | 重置比例 + 隐藏光标（避免旧坐标残留） |

---

## 5. 生命周期

| 时机 | 动作 | 落点（现有函数） |
| --- | --- | --- |
| 宿主启动、`form` 句柄就绪 | 创建 `CursorOverlay`（不 Show，等第一次命令再 Show） | `Run()` 建 form 之后 |
| 第一次动画 | `Show()` + `Follow()` | `CursorAnim.Start()` |
| 动画结束 | 定时器 `Stop()`；可见性可选：全部淡出后 `Hide()`（推荐，省一个可见窗） | 动画队列空 |
| form 移动/缩放 | `Follow()` 重算 Bounds + 比例 | `FollowOwnerMove` / `ForceRdpLayout` / `Poll()` 末尾 |
| 模式切换 big↔mini | `Follow()` + 清空动画 + 重算比例 | `EnterBig` / `EnterMini` |
| 设置面板 park / 圆点隐藏 / owner 隐藏 / 动画期 | **一起隐藏**（跟 `HideOverlay()` 同批调用） | 所有现有 `HideOverlay()` 调用点（≈1224/1325/1403/1492/2317/2459/21xx…） |
| 最小化 / 关窗 | owned 关系自动跟着走；`FormClosing` 里 `Dispose()` | 退出清理（与 `KILLAPPS` 那条路径并列） |

要点：
- **owner 给了自动语义**：`Owner = form` 后，form 最小化/隐藏时 owned 窗不会被单独留在桌面上（这正是不做独立 topmost 的收益）。
- 但 **`SW_HIDE` 状态**要显式跟：`park` 到屏外（-4000 + 1%）时 owned 窗会跟着移出屏幕，无需处理；`settingsHidden`（mini 被 park）时也一起走了。
- 覆盖层**永不参与鼠标命中**（`WS_EX_TRANSPARENT`），所以它盖住 RDP 控件**不会**让用户点不动窗口、也不会吞掉 vd_* 的注入。

---

## 6. 风险与难点（逐条给结论）

| # | 风险 | 判断 | 依据 / 缓解 |
| --- | --- | --- | --- |
| R1 | **RDP ActiveX 内部子窗口会不会盖住 overlay？** | **不会** | overlay 是 form 的 **owned 顶层窗口**，不参与 form 内部子窗口的父子裁剪；RDP 子窗口（`UIMainClass`/`IHWindowClass`）都在 form 的客户区内、层级低于任何 owned 窗。`MiniOverlay`（X/+ 按钮）已经在同一位置证明这条路可行（真机长期在用）。 |
| R2 | **layered window 在 RDP 客户区上方可见吗？** | **可见，但有一个已知坑** | DWM 逐像素合成，`UpdateLayeredWindow` 出图正常。坑：宿主某些路径会改 `form.Opacity`（0.01 park/动画），**owner 的 alpha 会连带影响 owned 窗**——park 期间一起"消失"是期望行为；但 `EnterBig` 动画把 Opacity 压到 0 的瞬间 overlay 也会淡出，**动画期必须 `Hide()`**（已在 §5 列）。 |
| R3 | **SmartSizing 比例算错 → 光标偏移** | **中风险，必须先做 §2.3 的一次实测** | 若等比假设不成立，只需把 `scale` 拆成 `scaleX/scaleY`（预留常量）。分辨率改设置后必须重算（`Follow()` 里比对 `W/H`）。 |
| R4 | **多显示器 / DPI 混用** | **低风险，可接受** | 进程未声明 per-monitor 感知 → 系统虚拟化统一处理，同一屏内不错位；混合 DPI 副屏可能偏 1~2px。精修需 `GetDpiForWindow`（后续可加）。overlay 坐标一律走 `PointToScreen`/`ClientSize`，不自己算物理像素。 |
| R5 | **mini 320×180 上太小、糊** | **观感局限，非技术障碍** | 光标按 `scale` 缩小（下限 10px），涟漪半径也按 scale 缩放；mini 下建议只画箭头 + 单击涟漪，关掉拖尾/徽标。 |
| R6 | **性能（全客户区 layered 每帧 Blit）** | **可控** | 只在动画期跑；位图/Graphics 复用；动画队列上限 32；空闲 0 开销。大窗 60fps 下 UpdateLayeredWindow 一次 ~1~3ms，UI 线程可接受（与动画期 RDP 渲染共存，实测再调帧率到 30fps 也行）。 |
| R7 | **设置面板开着时（big 已抬到 DSH 之上）光标层会不会挡设置** | **不会** | 光标层是 form 的 owned 窗，只在 form（大窗）客户区内，不会画到 DSH 的设置卡片上。 |
| R8 | **AI 连发大量命令把 UI 线程打满** | **可控** | 动画队列封顶 32、丢最旧；`ProcessAutomationCmd` 本身一轮只消费一条命令（现有闸门）。 |
| R9 | **和 guestkey 的时序不一致（动画先到、真实输入晚 200ms）** | **已知、可接受** | 动画在宿主侧、命令下发到子会话有 ~200ms 轮询延迟；观感上"光标先动、界面后响应"是正常 CUA 表现。若要严格同步，需 guestkey 回执后再画 —— 不建议（会加重子会话通信）。 |

**总判断：可行（方案①）。** 唯一必须在写代码前做的验证是 **R3（SmartSizing 比例）**，用 §2.3 的三步一分钟实测即可定死。

---

## 7. 实现清单（确认后再动）

| 步骤 | 内容 | 预估 |
| --- | --- | --- |
| S1 | 新增 `class CursorOverlay : Form`（`CreateParams` 四标志 + `Follow()` + `Blit()` 复用 MiniOverlay 写法） | ~180 行 |
| S2 | `static CursorOverlay cursor` + `EnsureCursorLayer()` / `HideCursorLayer()` / `FollowCursorLayer()`，接到现有 `HideOverlay()` 调用点与 `Poll()` 末尾 | ~60 行 |
| S3 | 动画状态机 `CursorAnim`：队列、插值、涟漪、16ms Timer（空即停）、上限 32 | ~200 行 |
| S4 | `ProcessAutomationCmd` 的 move/click/scroll 三处打点（只加 3 行调用） | ~10 行 |
| S5 | 比例计算 `UpdateScale()`（mini/big 共用，`uniformScale` 常量） | ~30 行 |
| S6 | 退出清理（`FormClosing` / cleanup 路径 `cursor.Dispose()`） | ~5 行 |
| S7 | 编译脚本 `tools\build-fixes-f54.cmd`（以 f53 为模板，OUT=`dsvd_0.5.22f54.exe`，guestkey 不变） | 复制改 2 行 |

**总工作量：约 500 行宿主代码，0 新依赖，1 次重编译，不需要子会话重新登录。**

---

## 8. 验收清单（实现后真机）

1. `vd_move` 到一个坐标：虚拟桌面里出现箭头，从上一位置**平滑滑到**目标点（不是瞬移）。
2. `vd_click`：在点击点出现扩散涟漪，箭头轻微下沉；双击出现两次涟漪。
3. `vd_scroll`：光标旁出现上下箭头 + 位移。
4. 光标位置与真实点击落点**一致**（用 `vd_click` 点桌面图标验证；mini 和 big 各测一次，big 再把窗口拉成非 16:9 测一次）。
5. big + 设置开着（f53 新行为：大窗在 DSH 之上）：光标只在**大窗客户区内**，不越界、不画到 DSH 上。
6. 用户鼠标点覆盖层 = 点下面的窗口（click-through），不会出现"点不动虚拟桌面"。
7. 大窗拖动/缩放时箭头跟着**同帧**走（不滞后），允许 1 帧误差。
8. 空闲 5 分钟后 `任务管理器` 里 dsvd.exe CPU ≈ 0（空闲不跑定时器）。
9. 关掉虚拟桌面 → 覆盖层一起消失，**屏幕上不留任何残影**（这是 §8 铁律：绝不浮在别的软件上）。
10. 回归：键盘转发、页面归属、占用锁、vd_* 全链路、圆点（f51/f53）行为不变。

---

## 9. 明确不做（防止后续跑偏）

1. **不做**独立 topmost 全屏 click-through 窗（§8 第 1 条已否决）。
2. **不做**在子会话内画（那要改 guestkey，触碰 19.2 的硬约束，且子会话 layered window 与 SendInput 同步更重）。
3. **不碰** DSH 的 `dsh-cua-animator` / `dsh-cua-windows`（私有组件、无公开入口，§24C）。
4. **不改变**发给 guestkey 的任何字节。
5. **不抢焦点**（`WS_EX_NOACTIVATE` + `ShowWithoutActivation` + `SWP_NOACTIVATE`）。
