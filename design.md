# dsh-virtual-desktop · 立项卡（G0）与命名版本（G1）

> 架构师：沈型。本文只定形态、档位、契约与边界，不含实现代码；施工见 G2/G3。
> 输入：用户需求原话（`简述.md`）、本仓 `README.md` 固定身份、环境探针（样例 `dsh-menu@1.6.0`、`dsh-setting@1.0.0`、`dsh-purge@1.0.3` + 官方契约快照 `bundle-contract.md` / `cordis-model.md`）。

---

## 0. 可行性三问（先判该不该做插件）

| 问 | 答 |
| --- | --- |
| 内置能力（bash / 文件 / web）能零代码解决吗？ | **不能**。需要常驻本机进程抓屏 + `SendInput` 注入，还要在 DSH 渲染进程画 UI、把工具注册进模型工具集；三者都不是 shell/文件/web 能替代的。 |
| 真是插件问题吗？ | **是**。挂点全部落在 DSH 既有契约上：client slot / `webServer` 路由 / `tools` 注册 / bundle patch，不需要改内核。 |
| 三句话说清给谁用吗？ | **能**，见 §1。 |

不是 profile 组装问题，也不是核心缺陷。**结论：做成插件。**

---

## 1. 给谁 · 解决什么 · 怎么用（3 句）

1. **给谁**：在 Windows 桌面端 DSH 里、想边看真实桌面边让 AI 帮忙操作的使用者（本机自用，非远程桌面）。
2. **解决什么**：把真实 Windows 桌面经 WebRTC 搬进 DSH，实现双端同屏、人机双控、双光标，且人一动手 AI 立即让位。
3. **怎么用**：在 DSH 里说「用虚拟桌面」（或模型自主判定需要时）→ 右下角浮出无边框圆角小屏；平时无按钮，悬浮才出现叉/最小化/最大化，点绿点或叉在浮动、侧栏、最小化、整屏四态间切换。

---

## 2. 形态（一份 bundle 内四类挂点并存，均取自样例实证）

| 挂点 | 形态判据 | 沿用证据 |
| --- | --- | --- |
| bundle | 要被 profile 作为一层加载 | `dsh.bundle.patch` → `cordis.patch.yml`，按**包名** insert；样例三者一致 |
| 客户端 UI 扩展 | 要改 Web 端呈现、挂侧栏 | `window.__ModuleLoader__.load({ id: 包名, factory(require){ return { inject:['slots',…], apply(ctx){} } } })`；侧栏点位用 `ctx.slots.inject(slot, () => ctx.slots.register({name,id,order}, Component))`（`dsh-purge` 实证） |
| 宿主服务 | 要给 client 提供本地 HTTP 桥、给模型提供工具 | `index.js` 导出 `inject = ['webServer','tools']`，`ctx.webServer.register({kind:'exact',path,handler})`（`dsh-menu` 实证），`ctx.tools.register(defineTool(…))` |
| 配置型 | 端口、阈值、AI 默认开关等部署差异参数 | `Schema.object` + `apply(ctx, config)`；官方约定「无硬编码可调参数」，默认关 AI 注入写进 schema |

**为什么不是单一形态**：UI 必须在渲染进程、注入与路由必须在宿主进程、工具必须进模型工具集，三者运行上下文不同，任何一种单独形态都覆盖不全。

> 说明：小屏为自绘 `position:fixed` 层（圆角、无边框、四边四角拖拉，参考 `dsh-menu`/`dsh-setting` 自绘浮层做法）；侧栏绿点优先挂现成 slot。**具体 slot 名未验证**，见 §9。

---

## 3. 档位：**L（单包内三端）**

| 端 | 运行上下文 | 不可合并的理由 |
| --- | --- | --- |
| host | DSH node service 进程 | 唯一能碰端口、起本机 Agent 子进程、走 Windows API 的一端；渲染进程碰不到 |
| render | web 渲染进程 | 唯一能画 DOM/虚拟光标、捕获鼠标、做四边四角拖拉的一端；host 画不了 |
| tool | 模型工具集（注册在 host 侧） | AI 操作入口，语义独立，需独立参数契约与门控（默认关、33% 阈值、Interrupt） |

S 档不成立（三个进程上下文无法塞进单文件）；也不是同一上下文「多工具 + 配置」的 M 档。

---

## 4. 是否拆三包：**不拆**

官方 `cordis-model.md` §9 的三包拆分（Service Definition / Provider / Consumer）前提是**「能力要支持可替换提供方」**。本场景不满足：

- Local Agent 只有一种 backend（Windows `desktopCapturer` + `SendInput`），没有可替换的第二实现；
- AI 工具只有一套，不存在「换一个 consumer」的需求；
- host / render / tool 是**同一功能一条链路的三个进程端**，用户不可能只装其中一端；拆包还会让 client bundle id 与 package name 的强校验（`verify-bundle.mjs`）变复杂、引入版本漂移。

反证：`dsh-menu` 1.6.0 拆出 `dsh-setting`，是因为「标题栏菜单」与「侧栏齿轮」是**两个可独立安装、独立演进的用户功能**；本项目没有这种角色。

拆包理由落不到「哪个角色要独立演进」→ 按官方「不要预防性拆分」，**退回单包内三端**。

---

## 5. 包名与版本

| 项 | 取值 | 依据 |
| --- | --- | --- |
| npm 包名 / bundle id | `@manbaout-08/dsh-virtual-desktop` | README 固定身份；匹配 `(scope/)?dsh-[a-z0-9-]+` |
| 占用情况 | npm registry 查询返回 `Not found`（未发布/未占用） | 本轮只读查询实测，非推断 |
| version | `0.1.0` | 立项起点 |
| bundle id 约束 | 必须与包名**逐字相同** | `verify-bundle.mjs` 会校验 `__ModuleLoader__.load({id}) === pkg.name` |

---

## 6. `engines.dsh` 最终取值：**`">=0.2.0-rc.2 <0.3.0"`**

**判断：要补上，且与 `dsh.compatibility.dsh` 同值，两处都写。**

```json
"engines": {
  "dsh": ">=0.2.0-rc.2 <0.3.0",
  "node": ">=20.18"
},
"dsh": {
  "bundle": { "patch": "./cordis.patch.yml" },
  "client": { "platform": "web", "immediately": true },
  "compatibility": {
    "dsh": ">=0.2.0-rc.2 <0.3.0",
    "profiles": ["desktop"],
    "node": ">=20.18"
  }
}
```

**依据**：

1. 官方 `bundle-contract.md` §3 把 `engines.dsh` 列为「易漏字段」，明确「安装与 profile 启动会拒绝不满足范围的包」，G3/G6 自检项含「`engines.dsh` 有范围」；同页还注明「没有 `engines.dsh` 时改查 `@deepseek-ai/dsh*` peer 的范围」——**本包不声明这类 peer，没有 fallback，必须显式写**。
2. 三个样例的 `package.json` 都只有 `dsh.compatibility.dsh`、没有 `engines.dsh`；这是「已能装上」的经验事实，与 G1 通过标准不是同一件事，两者不互斥，一并写入风险最低。
3. 取值沿用样例的 `>=0.2.0-rc.2 <0.3.0`（含 rc，覆盖本机可能的 rc 版本），**不用**官方示例的 `>=0.2.0`（会排除 rc 版本）。两处逐字一致，避免语义漂移。

**未验证项**：真机 loader 是否对 `engines.dsh` 与 `dsh.compatibility.dsh` 并存做重复/冲突校验——样例无此组合，无法由样例证明；装机时验证一次，若冲突则以 `dsh.compatibility.dsh` 为准并回退删除 `engines.dsh`（需 team-lead 裁决，不改本卡取值）。

---

## 7. 安全基线（已对用户承诺，不可退）

| # | 基线 | 落地约束 | 验收点 |
| --- | --- | --- | --- |
| S1 | 仅本机 | `webServer` 与 WebRTC 信令**只绑 `127.0.0.1`**，禁 `0.0.0.0` | 启动日志打印 bind 地址；`netstat` 只见 127.0.0.1 |
| S2 | 人一动手即 Interrupt | AI 操作期间，client 捕获鼠标/键盘 → `POST /interrupt` → Agent 立即停注入并清待执行队列 | 带 `seq` 幂等；中断回执时间戳 |
| S3 | 33% 面积门控 | 鼠标注入前 host 校验 `areaRatio > 0.33`，未达阈值返回 403，不注入 | `/input` 拒绝日志 + client toast |
| S4 | AI 注入默认关 | `Schema.boolean().default(false)`；须显式 `POST /ai/toggle` 打开且同时满足 S3 | 冷启动后 `aiEnabled === false` |
| S5 | 边界写进 README | 不碰 UIPI 管理员窗口、网游反作弊场景；检测到提权目标窗口即拒绝并提示 | README「边界」章节 + 拒绝提示 |

---

## 8. UI 状态机（四态，供柯砌直接编码）

### 8.1 状态定义

| 态 | 位置 / 尺寸 | 可见控件 | 输入行为 |
| --- | --- | --- | --- |
| `floating` | DSH 右下角，无边框圆角小屏（初态） | 默认**无按钮**；hover 才出 叉 / 最小化 / 最大化 | 可拖动整块、四边四角拖拉缩放；**屏内鼠标操作默认禁用**（受 S3 门控） |
| `sidebar` | 缩到右侧边栏区域（对应 screenshot-1） | 面板图标；其**左侧绿点**（灰） | 点面板图标 → 展开；绿点可 toggle 最小化 |
| `minimized` | 完全隐藏，仅留侧栏绿点 | 绿点**亮** | 点绿点 → 恢复到进入前的可见态 |
| `maximized` | **占满整个 Windows 物理屏幕**（不是 DSH 内最大化） | 叉（回右下角）、最小化（建议） | 屏内鼠标操作放开；AI 注入仍受 S4 显式开关约束 |

### 8.2 迁移表

| From | 触发 | 条件 / 门控 | To |
| --- | --- | --- | --- |
| `floating` | 鼠标悬浮 | — | `floating`（仅显示三按钮，不改态） |
| `floating` | 点叉 | — | `sidebar` |
| `floating` | 点最小化 | — | `minimized`（记 `prev = floating`） |
| `floating` | 点最大化 | `areaRatio > 0.33` | `maximized`；未达阈值则 toast「面积不足」并拒绝 |
| `sidebar` | 点面板图标 | — | `floating` |
| `sidebar` | 点绿点（灰→亮） | — | `minimized`（记 `prev = sidebar`） |
| `minimized` | 点绿点（亮→灰） | — | `prev`（`floating` 或 `sidebar`） |
| `maximized` | 点叉 | — | `floating`（用户明确要求） |
| `maximized` | 点最小化（建议） | — | `minimized`（记 `prev = maximized`） |
| 任意 | 人输入（鼠标 / 键盘） | 仅当 AI 正在操作时 | 态不变；发 `Interrupt`，`controller = human` |

### 8.3 交互门控

| 项 | 条件 | 行为 |
| --- | --- | --- |
| 拖动整块 | `floating` | 允许；小屏内部不接受穿透点击 |
| 四边四角缩放 | `floating` | 允许，宽/高不得低于阈值（建议值须写进 `Schema`，不硬编码） |
| 面积 gate | `areaRatio = (小屏宽×高) / (DSH 视口宽×高)` | `> 0.33` → 解锁屏内鼠标操作 + toast「可最大化」；`≤ 0.33` → 仅拖动/缩放 |
| AI 注入 | gate 开 **且** `aiEnabled` 显式为真 **且** `controller = ai` | 任一不满足 → 403，不注入 |
| Interrupt | 人一动手 | 立即停 AI 注入、清队列、`controller = human` |

---

## 9. 未验证项（留给 G2/G3 真机确认）

1. **侧栏 slot 名**：侧栏面板按钮与绿点的具体 slot name 未在样例中出现（`dsh-purge` 只用到 `sidebar.workspaces.session.menu.item`），需真机枚举；若无可挂 slot，退回自绘 fixed 层并自行定位侧栏。
2. **`defineTool` 精确签名**：样例中无 `defineTool` 用例，工具参数契约按 `wire-contract.md` 草案，落地时核对宿主实际 API。
3. **`engines.dsh` 并存校验**：见 §6 末条。

---

## 10. 自检清单

- [x] 包名合 `dsh-`（`@manbaout-08/dsh-virtual-desktop`），npm 未发布
- [x] 档位 L 与形态不矛盾（三进程上下文 + 四类挂点，非单工具定 L）
- [x] 拆包理由落到「哪个角色要独立演进」——结论：无此角色，不拆
- [x] 未越界承诺 profile 组装或核心改动
- [x] 未写真实账号 / Token / 个人绝对路径
