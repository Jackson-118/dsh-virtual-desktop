# G2 跨端 wire 契约草案（client ↔ host ↔ agent ↔ model）

> 架构师：沈型。**只定契约，不写实现**。四端职责见 `design.md` §3。
> 依据：宿主路由 `ctx.webServer.register({kind:'exact',path,handler})`、client 相对路径 `fetch`（均出自 `dsh-menu` / `dsh-purge` 实证）。

---

## 0. 分层与通用约定

| 项 | 约定 |
| --- | --- |
| 控制面 | HTTP，统一前缀 `/dsh-virtual-desktop/`；client 用相对路径 `fetch`，并对 `baseURI` / 根路径做多候选容错（沿用 `dsh-purge` 的 `candidates()`） |
| 数据面 | 画面帧与输入事件走 **WebRTC**（video track + DataChannel），**不塞进 HTTP body** |
| 绑定 | host 的 `webServer` 与 WebRTC 信令**仅绑 `127.0.0.1`**（S1），监听地址写进启动日志 |
| 坐标 | 全部归一化 `0..1`（x 从左、y 从上）；agent 结合物理分辨率 + DPI 换算成系统坐标 |
| 序号 | `seq` 单调递增，用于幂等与 Interrupt 对齐；`appliedAt` 用 ISO 时间 |
| 环境 | 非 `DeepSeek Harness.exe` 时返回 `501 desktop-only`（沿用 `dsh-menu` 判据），绝不误注入 |

---

## 1. HTTP 路由表

| 方法 | 路径 | 请求体 | 响应体 | 说明 |
| --- | --- | --- | --- | --- |
| `GET` | `/dsh-virtual-desktop/status` | —（可选 `?sessionId=`） | `{ ok, state, agent:{connected, screen:{w,h,dpiScale}}, injection:{aiEnabled, gateOpen, areaRatio, controller}, build:{version} }` | 状态查询；client 轮询兜底 + 首帧同步 |
| `POST` | `/dsh-virtual-desktop/session/start` | `{ viewport:{w,h}, wantVideo:true }` | `{ ok, sessionId, signal:{host:'127.0.0.1', port, room}, screen:{w,h,dpiScale} }` | 起 Agent、建信令；`signal.host` 必须为回环 |
| `POST` | `/dsh-virtual-desktop/session/stop` | `{ sessionId }` | `{ ok }` | 停 Agent、释放监听 |
| `POST` | `/dsh-virtual-desktop/signal` | `{ sessionId, type:'offer'\|'answer'\|'candidate', payload:object }` | `{ ok, type, payload }` | SDP / ICE 中转；host 只转发，不解析 |
| `POST` | `/dsh-virtual-desktop/input` | 见 §2 | `{ ok, seq, appliedAt }` \| `403 { ok:false, error }` | 输入注入；`source` 区分人/AI |
| `POST` | `/dsh-virtual-desktop/interrupt` | `{ sessionId, reason:'human-input'\|'user', seq }` | `{ ok, interrupted, controller:'human' }` | 人一动手立即中断 AI（S2） |
| `POST` | `/dsh-virtual-desktop/state` | `{ sessionId, state:'floating'\|'sidebar'\|'minimized'\|'maximized', areaRatio }` | `{ ok, gateOpen }` | client → host 同步 UI 态与面积，host 据此算门控 |
| `POST` | `/dsh-virtual-desktop/ai/toggle` | `{ sessionId, enabled:boolean }` | `{ ok, enabled }` | 显式开/关 AI 注入（S4），默认 false |

### 错误码（统一 `error` 枚举）

| HTTP | error | 含义 |
| --- | --- | --- |
| 400 | `bad-request` | 字段缺失/坐标越界 |
| 403 | `gate-closed` | `areaRatio ≤ 0.33`，拒绝鼠标注入（S3） |
| 403 | `ai-disabled` | `aiEnabled === false`（S4） |
| 403 | `not-controller` | `source='ai'` 但 `controller !== 'ai'` |
| 405 | `method-not-allowed` | 方法不符 |
| 501 | `desktop-only` | 非桌面端 |
| 503 | `agent-offline` / `signal-not-ready` | Agent 未连 / 信令未就绪 |

---

## 2. `/input` 请求字段（人与 AI 共用）

```json
{
  "sessionId": "string",
  "source": "human | ai",
  "seq": 1,
  "type": "move | down | up | click | scroll | key",
  "x": 0.0,
  "y": 0.0,
  "button": "left | right | middle",
  "clicks": 1,
  "keys": ["Ctrl", "A"],
  "deltaX": 0,
  "deltaY": 0,
  "durationMs": 250
}
```

- `x` / `y` 必填且归一化；`button/clicks/keys/deltaX/deltaY/durationMs` 按 `type` 选用。
- `durationMs` 用于 AI 缓动（简述关键点 2）；`source='ai'` 时 host 强校验 S3 + S4 + controller。
- `source='human'` 时不接受 `durationMs`（人类输入即时注入）。

---

## 3. WebRTC 数据面

| 通道 | 方向 | 消息 | 字段 |
| --- | --- | --- | --- |
| video track `vd-screen` | agent → client | 桌面画面帧 | 二进制帧，client `<video>` 播放 |
| DataChannel `vd-control` | agent → client | `cursor` | `{ kind:'cursor', actor:'ai', x, y, seq }` → 更新 AI 虚拟光标 |
| DataChannel `vd-control` | agent → client | `interrupt-ack` | `{ kind:'interrupt-ack', seq, at }` |
| DataChannel `vd-control` | host → client | `ui-state` | `{ kind:'ui-state', state, reason:'ai-open' }` → AI 想用时自动浮出桌面 |

> 用户说「用虚拟桌面」/ AI 想用即出屏：统一由工具 `vd_desktop_open` 触发，`host` 经 `ui-state` 推给 client；client 另外轮询 `/status` 兜底。

---

## 4. `defineTool` 工具名与参数草案

统一前缀 `vd_`，避免与其他插件工具重名。所有工具的 `execute` 前置校验：`gateOpen && aiEnabled && controller === 'ai'`，不满足则**返回结构化拒绝**（不抛异常）：`{ ok:false, error:'gate-closed'|'ai-disabled'|'not-controller' }`。

| 工具名 | 参数 | 返回 | 备注 |
| --- | --- | --- | --- |
| `vd_desktop_open` | `{ reason?:string }` | `{ ok, state:'floating' }` | 用户触发词 / AI 自主决定时用；最小化态自动恢复 |
| `vd_desktop_status` | `{}` | `{ controller, gateOpen, areaRatio, screen:{w,h,dpiScale}, state }` | AI 决策前先探状态 |
| `vd_mouse_move` | `{ x:[0,1], y:[0,1], durationMs?:number }` | `{ ok, seq }` | 缓动；每步回传 `cursor` |
| `vd_mouse_click` | `{ x, y, button?:'left'\|'right'\|'middle', clicks?:number }` | `{ ok, seq }` | — |
| `vd_mouse_drag` | `{ from:{x,y}, to:{x,y}, durationMs?:number }` | `{ ok, seq }` | 缓动拖拽 |
| `vd_scroll` | `{ x, y, deltaX:number, deltaY:number }` | `{ ok, seq }` | — |
| `vd_type_text` | `{ text:string, intervalMs?:number }` | `{ ok, seq }` | 逐字注入 |
| `vd_key_press` | `{ keys:string[] }` | `{ ok, seq }` | 组合键 |
| `vd_interrupt` | `{}` | `{ ok, controller:'human' }` | AI 主动让出；人动手时 client 直接打 `/interrupt` |

---

## 5. 时序约束（供 G2 落状态机）

1. AI 动作期间 `controller = ai`；client 收到任一人类输入 → 立即 `POST /interrupt` → host 通知 Agent 停注入并清队列 → 回执后置 `controller = human`。
2. `vd_mouse_move` / `vd_mouse_drag` 的每一步都发 `cursor`，前端虚拟光标随缓动更新；`Interrupt` 后停止后续步。
3. `/state` 上报的 `areaRatio` 由 client 按 `小屏面积 / DSH 视口面积` 计算，host 只做 `> 0.33` 布尔判定并回传 `gateOpen`。
4. `session/stop`、插件 dispose 时：`ctx.effect` 返回的清理器内**串行**停 Agent、关信令、撤监听（官方顺序陷阱：多异步处置器并发，不保证逐个完成）。

---

## 6. 未验证项

1. `defineTool` 的精确 API 签名（样例未出现），参数名落地时以宿主实际导出为准。
2. 侧栏 slot 名与 DataChannel 建立时机（client 先连还是 agent 先连）需真机联调。
3. `/signal` 是否需要 STUN/TURN —— 两端都在本机，预期纯 host 候选即可，实测确认。
