/**
 * dsh-virtual-desktop · host half（精简版）
 *
 * 只做一件事：把「本机真子会话桌面」拉起来并管好。
 *
 *   dsvd.exe   ← 宿主，用 CredSSP + ConnectToChildSession 开出真子会话窗口
 *   credwpf.exe← 登录框，只在这台机器还没存过密码时弹一次
 *
 * 之前那套「自绘图标层 / 沙盒 / 假屏幕 / 抓帧推流」全部删掉了：
 * 那些东西画出来的不是用户的桌面，只会让人以为点不动。
 */
import { execFileSync, spawn } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, renameSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { defineTool } from '@deepseek-ai/dsh-tools'

const here = dirname(fileURLToPath(import.meta.url))

export const name = 'dsh-virtual-desktop'
export const inject = ['webServer', 'tools']

export const Config = {
  type: 'object',
  fields: {},
  defaults: () => ({}),
  '~standard': {
    version: 1,
    vendor: 'dsh-virtual-desktop',
    validate(value) {
      return { value: value && typeof value === 'object' ? value : {} }
    },
  },
}

const VD_DIR = join(tmpdir(), 'vd')
const SUSPEND_FLAG = join(VD_DIR, 'suspended.flag')
// f41/功能B：页面归属。「on=1」= 用户当前不在对话页（插件市场 / 插件 / 自动化任务页等）。
// 宿主把它当作第四个隐藏源，与设置互斥叠加在同一条 park 路径上（§3.2）。
const PAGE_FLAG = join(VD_DIR, 'page-away.flag')
// f41/功能A：跨对话占用锁。内容 {conv, since, at}。放在插件服务端而不是前端 storage：
// 服务端是每个 DSH 进程一份的全局单例，所有对话的前端都打到它，文件层天然共享
// （DSH 渲染层的 sessionStorage 能否跨对话共享还没定论，见 §R1）。
const OWNER_PATH = join(VD_DIR, 'owner.json')
const PANEL_PATH = join(VD_DIR, 'settings-panel.json')
const SETTINGS_PATH = join(VD_DIR, 'settings.json')
const STATUS_PATH = join(VD_DIR, 'status.json')
const AUTH_PATH = join(VD_DIR, 'auth.json')
const LOG_PATH = join(VD_DIR, 'plugin.log')
const HIDE_FLAG = join(VD_DIR, 'hidden.flag')
const ARMED_FLAG = join(VD_DIR, 'dot-armed.flag')
const SESSION_PATH = join(VD_DIR, 'dsh-session.json')
const UI_PATH = join(VD_DIR, 'ui.json')
const VIEW_PATH = join(VD_DIR, 'view.json')
// f50/诊断：前端 __dvdDotDebug() 快照落盘文件（覆盖写，始终保留最新一帧）。
// 纯诊断用途，宿主其它逻辑一律不读，不影响任何定位状态。
const DIAG_PATH = join(VD_DIR, 'dot-diag.json')
// f63/取证：client.js __dvdSurvey() 的 DOM 结构 dump 落盘文件（一次性触发、限量输出）。
// 与 dot-diag.json 同一通道约定：纯诊断用途，宿主其它逻辑一律不读，不影响任何状态。
const SURVEY_PATH = join(VD_DIR, 'dom-survey.json')
// f41/功能C：自动化命令队列（工具 → 宿主）。工具写 vd-cmd.json，宿主 Poll() 消费后
// 删除它并回执 vd-result.json（按 seq 匹配）；截屏由宿主落盘 vd-cap.jpg。
// 选文件队列而不是直接调宿主：宿主是另一个进程、另一个会话，且已有「文件总线」先例。
const CMD_PATH = join(VD_DIR, 'vd-cmd.json')
const RESULT_PATH = join(VD_DIR, 'vd-result.json')
const CAP_PATH = join(VD_DIR, 'vd-cap.jpg')
const DSVD = join(here, 'tools', 'dsvd.exe')
const CREDWPF = join(here, 'tools', 'credwpf.exe')
// f71：必须与 tools/dsvd.cs 的 GuestKeyBuildTag / guestkey.cs 的 BuildTag 一致。
// DSH 卸载重装/热重载插件后旧 dsvd.exe 可能还活着（还是旧 guestkey / 旧弹窗守卫），
// spawnHost 发现 status.json 里的 build 不是这个值，就先停旧宿主再起新版。
const EXPECTED_HOST_BUILD = 'f80-multi'

const DEFAULT_SETTINGS = {
  width: 0,          // 0 = 跟随屏幕工作区
  height: 0,
  quality: 'high',   // high | balanced | smooth
  priority: 'aboveNormal',
  smartSizing: 1,
  windowMode: 'window', // window | full
}

/* --------------------------------------------------------------- 小工具 */

function ensureDir() {
  try { mkdirSync(VD_DIR, { recursive: true }) } catch {}
}

function log(message) {
  ensureDir()
  try {
    if (existsSync(LOG_PATH) && statSync(LOG_PATH).size > 300000) writeFileSync(LOG_PATH, '')
    writeFileSync(LOG_PATH, new Date().toISOString() + ' ' + message + '\n', { flag: 'a' })
  } catch {}
}

/**
 * f55（用户 bug：退出 DSH 再进 DSH，虚拟桌面里上一轮打开的应用还开着）：
 * stopHost() / resetForDshSession() 用 taskkill /F 强杀宿主，宿主来不及走
 * FormClosing / OwnerExitWatchdog 的 KILLAPPS 出口，子会话里 AI 打开的应用就留下来了。
 * 这里在杀进程前经 guestkey 的 dsvd_input 命名管道同步写一行 KILLAPPS。
 * 用 cmd 的重定向而不是 net.connect：这两个调用点都是同步函数，不能 await。
 * 不读回执（guestkey 那侧几百毫秒内完成），失败静默 —— 宿主侧 DSH-gone 出口是第二道保险。
 */
function killChildAppsSync() {
  try {
    // 注意：KILLAPPS 后面不能有空格（guestkey 只 TrimEnd('\r')，精确比较 token）。
    execFileSync('cmd.exe', ['/c', 'echo KILLAPPS>\\\\.\\pipe\\dsvd_input'],
      { stdio: 'ignore', windowsHide: true, timeout: 1500 })
    // 给 guestkey 时间结束应用（同步等待 ~450ms；退出路径可接受）
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 450)
    log('child apps cleanup sent before host stop')
  } catch (e) {
    log('child apps cleanup skipped: ' + String(e && e.message ? e.message : e))
  }
}

function readJson(path, fallback) {
  try {
    // C# 那边用 Encoding.UTF8 写文件会带 BOM，JSON.parse 会直接抛错，先剥掉
    const text = readFileSync(path, 'utf8').replace(/^\uFEFF/, '')
    return JSON.parse(text)
  } catch { return fallback }
}

function writeJson(path, value) {
  ensureDir()
  writeFileSync(path, JSON.stringify(value), 'utf8')
}

function readView() {
  const raw = readJson(VIEW_PATH, null)
  return raw?.mode === 'big' ? 'big' : 'mini'
}

function writeView(mode) {
  writeJson(VIEW_PATH, { mode: mode === 'big' ? 'big' : 'mini' })
}

function dotArmed() {
  return existsSync(ARMED_FLAG)
}

/** f41/功能B：宿主此刻是否因为「不在对话页」而应该把小屏 park 到屏外。 */
function pageAwayNow() {
  try { return existsSync(PAGE_FLAG) } catch { return false }
}

/* ------------------------------------------------ f41/功能A：占用锁 */

/** 归一化会话标识：只留安全字符，长度截断；空 → 空串（= 调用方没有会话上下文）。 */
function normConv(value) {
  const text = String(value ?? '').trim()
  if (!text) return ''
  return text.replace(/[^A-Za-z0-9_.:-]/g, '').slice(0, 64)
}

/** 读占用锁。文件缺失/损坏 → null。 */
function readOwner() {
  const raw = readJson(OWNER_PATH, null)
  if (!raw || typeof raw !== 'object') return null
  const conv = normConv(raw.conv)
  if (!conv) return null
  return { conv, since: String(raw.since ?? ''), at: Number(raw.at ?? 0) }
}

/**
 * 锁是否还在生效。判定必须带「宿主还活着」：
 * 宿主崩了/被外力杀掉之后，锁必须自动失效，否则那台桌面永远打不开（死锁）。
 * 注意 DSH 重启是另一条路（resetForDshSession 直接删 owner.json，语义更彻底）。
 *
 * f41（P3-2）：留 60s 宽限窗。claimOwner 之后到 spawnHost 连上之间有一段真空期
 * （进程在起、status.json 还没写），此时 dsvdAlive() 可能是 false，别的对话就会把
 * 刚写下的锁判成"过期"并抢走 —— 所以「锁龄 < 60s」一律仍算有效。
 * 反过来"宿主崩溃锁自动作废"不能改坏：崩溃时锁龄必然很快超过 60s（claimOwner 只在
 * /open 时写一次，不会续期），到点仍然自动失效，死锁兜底依旧成立。
 */
const OWNER_SNAPSHOT_GRACE_MS = 60000

function ownerActive(owner) {
  if (!owner) return false
  if (dsvdAlive()) return true
  const at = Number(owner.at ?? 0)
  if (!Number.isFinite(at) || at <= 0) return false
  const age = Date.now() - at
  return age >= 0 && age < OWNER_SNAPSHOT_GRACE_MS
}

/** 认主：写入/覆盖占用锁（同一对话重复 /open 时也走这里，幂等续期）。 */
function claimOwner(conv) {
  ensureDir()
  const previous = readOwner()
  const same = previous && previous.conv === conv
  const since = same && previous.since ? previous.since : new Date().toISOString()
  writeJson(OWNER_PATH, { conv, since, at: Date.now() })
  log('owner claimed conv=' + conv + (same ? ' (renew)' : previous ? ' (from ' + previous.conv + ')' : ' (new)'))
  return readOwner()
}

/** 释放占用锁。只有 /close、vd_close、DSH 重启三条路会调它（不做超时自动释放）。 */
function releaseOwner(reason) {
  const previous = readOwner()
  try { rmSync(OWNER_PATH, { force: true }) } catch {}
  if (previous) log('owner released conv=' + previous.conv + ' by ' + reason)
  return previous
}

/** 占用判定的唯一出口：前端 /status、/open 拒绝链都吃这一份结论，避免两处判据漂移。 */
function ownership(convId) {
  const owner = readOwner()
  const active = ownerActive(owner)
  const conv = normConv(convId)
  return {
    occupied: active,
    ownerConvId: active ? owner.conv : '',
    // ownedByMe 只在调用方报了 conv 时才有意义（工具/旧客户端不报 → 恒 false）
    ownedByMe: active && conv !== '' && owner.conv === conv,
    ownerSince: active ? owner.since : '',
  }
}

function armDot() {
  ensureDir()
  try { writeFileSync(ARMED_FLAG, '1') } catch {}
}

function disarmDot() {
  try { rmSync(ARMED_FLAG, { force: true }) } catch {}
}

function readUi() {
  return readJson(UI_PATH, null)
}

// 写小屏/大窗的几何：rect 是窗口左上角，area 是允许活动范围，reset=1 才把窗口挪过去
// f40: f36-f38a 的 diag/diagFull 诊断透传与粘性保留整体移除——client.js 已不再上报（f39 删 diagFull、
// f40 删 diag），宿主 CheckUi 也从不读取这两个字段，属于死代码；ui.json 只保留宿主实际消费的几何键。
function writeUi({ mode, rect, area, reset }) {
  const cur = readUi() ?? {}
  // f59/问题B③：修复「关设置 → 大窗弹回小窗」。
  // 根因：mini→big 是宿主侧的 ⤢（ExpandMini→EnterBig），只会写 view.json，
  // 不写 ui.json；ui.json.mode 因此一直停在 'mini'。此后前端任何一次「只带 area」
  // 的 /view（syncArea 40ms、开关设置引起的 DSH 客户区变化）都会经
  // writeUi 以 cur.mode='mini' 重写 ui.json，宿主 CheckUi() 见戳变化 +
  // mode('mini') != Mode('big') 就调 EnterMini —— 这就是「叉掉设置大窗变小窗」。
  // 修法：没有显式 mode 时，优先用宿主的**实时** status.mode（status.json 由宿主
  // 每轮 Poll 写入，权威）；宿主没跑才退回 cur.mode/readView。显式 mode 仍最高优先，
  // 所以用户主动的形态切换（设置里的窗口模式、首次打开）行为一字未变。
  let liveMode = null
  if (mode !== 'big' && mode !== 'mini') {
    try {
      const live = readStatus()
      if (live?.running && (live.mode === 'big' || live.mode === 'mini')) liveMode = live.mode
    } catch {}
  }
  const view = mode === 'big' || mode === 'mini' ? mode : (liveMode ?? cur.mode ?? readView())
  const next = {
    mode: view,
    ax: Number(area?.x ?? cur.ax ?? 0),
    ay: Number(area?.y ?? cur.ay ?? 0),
    aw: Number(area?.w ?? cur.aw ?? 0),
    ah: Number(area?.h ?? cur.ah ?? 0),
    // f70：顶栏占视口高度千分比（缩放无关）。缺省 -1 = 旧前端，未上报。
    atf: Number(area?.tf ?? cur.atf ?? -1),
    reset: reset ? 1 : 0,
    at: Date.now()
  }
  // 只收到 area（比如每秒的 syncArea）时不要把 rect 编造成 0,0,448×252；
  // 没有 rect 就交给宿主按 area 右下角自己摆。
  if (rect || cur.x !== undefined) {
    next.x = Number(rect?.x ?? cur.x ?? 0)
    next.y = Number(rect?.y ?? cur.y ?? 0)
    next.w = Number(rect?.w ?? cur.w ?? 320)
    next.h = Number(rect?.h ?? cur.h ?? 180)
  }
  writeJson(UI_PATH, next)
  return next
}

function readSettings() {
  const raw = readJson(SETTINGS_PATH, null)
  return { ...DEFAULT_SETTINGS, ...(raw && typeof raw === 'object' ? raw : {}) }
}

function saveSettings(patch) {
  const next = { ...readSettings() }
  for (const key of Object.keys(DEFAULT_SETTINGS)) {
    if (patch[key] === undefined || patch[key] === null) continue
    if (key === 'quality' && !['high', 'balanced', 'smooth'].includes(patch[key])) continue
    if (key === 'priority' && !['high', 'aboveNormal', 'normal', 'belowNormal'].includes(patch[key])) continue
    if (key === 'windowMode' && !['window', 'full'].includes(patch[key])) continue
    if (key === 'width' || key === 'height') {
      const n = Number(patch[key])
      if (Number.isFinite(n)) next[key] = Math.max(0, Math.min(5120, Math.round(n)))
      continue
    }
    if (key === 'smartSizing') { next[key] = patch[key] ? 1 : 0; continue }
    next[key] = patch[key]
  }
  writeJson(SETTINGS_PATH, next)
  return next
}

/* ------------------------------------- f41/功能C：自动化命令通道 */

// 一条命令 = 一次「写 cmd.json → 等 result.json（seq 匹配）」。宿主每 200ms 消费一次，
// 单轮往返 ~200~400ms；4s 是给首次唤醒/管道重连留的余量。
const CMD_TIMEOUT_MS = 4000

// seq 必须单调递增且跨 DSH 重启不重复：Date.now()*1000 + 进程内计数（宿主用 long 解析）。
// 宿主侧 `seq <= lastCmdSeq` 直接忽略，是幂等/防重放的唯一依据。
let cmdCounter = 0
let cmdChain = Promise.resolve()

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms))

function nextSeq() {
  cmdCounter = (cmdCounter + 1) % 1000
  return Date.now() * 1000 + cmdCounter
}

/**
 * 串行闸门：同一时刻只允许一条自动化命令在飞。
 * 宿主消费后会删除 vd-cmd.json，两条命令并发写就会互相覆盖（后写的那条被删掉、
 * 工具侧只能超时）。串行化把这类竞态从根上掐掉，代价是 AI 并发调用会排队。
 */
function serialize(task) {
  const run = cmdChain.then(task, task)
  cmdChain = run.then(() => undefined, () => undefined)
  return run
}

/** 所有 vd_* 自动化工具的前置检查：宿主在跑、且真的连上了子会话。 */
function automationReady() {
  const status = readStatus()
  if (!status.running) {
    return { ok: false, text: '虚拟桌面没有在运行，先调用 vd_open 打开它。这是隔离的虚拟桌面子会话，不影响用户真实电脑。' }
  }
  if (!status.connected) {
    return { ok: false, text: '虚拟桌面窗口在运行，但还没连上子会话（未认证或正在连接）。先调用 vd_status 看状态，必要时 vd_open 并完成一次登录。' }
  }
  return { ok: true }
}

/** 把宿主的失败码翻成 AI 能直接照做的文案。
 *  f47：guest-not-alive / timeout 的文案必须明确「禁止回退」—— 真机 14:15 的
 *  事故是 vd_hotkey 连续失败后 AI 放弃 vd_* 工具、改用 DSH 自带 CUA 去点了
 *  主桌面（下载目录被打开），隔离被绕过。文案要让模型只有一条路可走：等待并
 *  重试同一个 vd_ 工具。 */
function automationErrorText(out) {
  const result = out?.result ?? {}
  const code = String(result.error ?? out?.error ?? 'unknown')
  if (code === 'guest-not-alive') {
    return '虚拟桌面输入服务（guestkey）正在连接中，通常几秒内自动恢复（它每 3 秒与宿主握手一次）。请等待 3 秒后重试【同一个 vd_ 工具】。' +
      '禁止改用任何其他屏幕/电脑操作工具（截图点击、CUA、鼠标键盘类工具等），也禁止在用户主桌面/真实电脑上执行任何点击或按键——那会破坏隔离、操作到用户真实电脑。'
  }
  if (code === 'capture-failed') return '截屏失败：子会话画面当前还取不到（小屏尚未显示出画面，或窗口正在重建）。先点开虚拟桌面 / 切大窗让画面出来，再重试 vd_screen。'
  if (code === 'timeout') return '宿主 4 秒内没有回执：虚拟桌面可能正忙或输入服务正在重连（工具内部已自动重试过）。请等待 3 秒后重试【同一个 vd_ 工具】。' +
    '禁止回退到其他屏幕/电脑操作工具，也不要在主桌面执行任何操作——那会破坏隔离、操作到用户真实电脑。'
  if (code === 'busy') return '宿主正在处理上一条自动化命令（一轮只发一批，双击等命令会分几轮完成）。等一拍再重试。'
  if (code === 'cmd-write-failed') return '命令队列写入失败：' + String(out?.message ?? '磁盘不可写')
  if (code.startsWith('unknown-key:')) return '无法识别的按键名：' + code.slice('unknown-key:'.length) + '。可用 ctrl/alt/shift/win/esc/tab/enter/space/f1~f24/a~z/0~9 等。'
  if (code.startsWith('unknown-op')) return '宿主不认识这条命令（host 版本可能比插件旧）：请重新编译并部署 dsvd.exe。'
  if (code === 'bad-x' || code === 'bad-y') return '坐标必须是数字（子会话桌面像素，用 vd_screen 返回的 width/height = 桌面分辨率）。'
  if (code === 'empty-text') return 'vd_type 的 text 是空的。'
  if (code === 'empty-plan') return 'vd_parallel 没有收到任何动作；至少填写 mouse1~mouse5 中的一个。'
  if (code === 'bad-cursor') return 'vd_parallel 里的鼠标编号必须是 1~5。'
  if (code.startsWith('duplicate-cursor')) return 'vd_parallel 同一次调用里一个鼠标只能有一条动作；同一只鼠标多步操作请分多次调用。'
  if (code === 'too-many-actions') return 'vd_parallel 一次动作太多（单次每只鼠标一条，最多 5 条）。'
  if (code.startsWith('bad-action')) return 'vd_parallel 动作格式不正确：' + code + '。动作格式：move x y / click x y [按键] / drag x1 y1 x2 y2 [按键] / scroll x y delta。'
  return '自动化命令失败：' + code
}

/**
 * 写命令 + 等回执（单次尝试）。调用方必须已在 serialize() 里。
 * 返回 { ok, result } 或 { ok:false, error }；result 是宿主回执原文。
 */
async function sendCommandOnce(op, args = {}, limitMs = CMD_TIMEOUT_MS) {
  ensureDir()
  const seq = nextSeq()
  // 先清旧回执：否则上一条的 result 会被误当成这一条的（seq 不匹配会继续等，
  // 但清掉能让「宿主根本没跑」这种情况更快报超时，而不是读到陈旧成功）。
  try { rmSync(RESULT_PATH, { force: true }) } catch {}
  try {
    // P3-8：宿主 200ms 一轮随时可能读这个文件，直接 writeFileSync 有半截读风险。
    // 先写 .tmp 再原子 rename（与宿主写 vd-result.json 的做法对齐）。
    const tmp = CMD_PATH + '.tmp'
    writeFileSync(tmp, JSON.stringify({ seq, id: 'vd-' + seq, ts: Date.now(), op, ...args }), 'utf8')
    renameSync(tmp, CMD_PATH)
  } catch (error) {
    return { ok: false, error: 'cmd-write-failed', message: String(error?.message ?? error) }
  }
  log('vd cmd op=' + op + ' seq=' + seq)
  const started = Date.now()
  while (Date.now() - started < limitMs) {
    const result = readJson(RESULT_PATH, null)
    if (result && Number(result.seq) === seq) {
      log('vd result op=' + op + ' seq=' + seq + ' ok=' + (result.ok === true) + (result.error ? ' err=' + result.error : ''))
      return { ok: result.ok === true, seq, result }
    }
    await sleep(120)
  }
  log('vd timeout op=' + op + ' seq=' + seq)
  return { ok: false, error: 'timeout', seq }
}

/* f47: 管道瞬时失败的自动重试。
 * guestkey 每 3 秒向宿主 PING 一次，管道瞬断（guest-not-alive / 宿主侧
 * TimeoutException / 结果 4s 未回）通常在 1~3 秒内自愈 —— 与其把失败抛给 AI、
 * 诱发它「回退主桌面操作」破坏隔离（真机 14:15 事故），不如在这里原样重发
 * 同一条命令。最多重试 2 次、每次间隔 1.2s；只对两类瞬时错误重试，业务性
 * 失败（bad-x / unknown-key / busy 等）照旧立刻返回。重试成功直接返回成功。
 * 注意：每次重试用新 seq，宿主幂等（seq 单调）不受影响；调用方仍在同一个
 * serialize() 闸门里，重试不会与别的命令交错。 */
const CMD_RETRY_DELAYS_MS = [1200, 1200]

function cmdRetryable(out) {
  const code = String(out?.result?.error ?? out?.error ?? '')
  return code === 'guest-not-alive' || code === 'timeout'
}

async function sendCommand(op, args = {}, limitMs = CMD_TIMEOUT_MS) {
  let last = null
  for (let attempt = 0; attempt <= CMD_RETRY_DELAYS_MS.length; attempt += 1) {
    if (attempt > 0) {
      const prevErr = String(last?.result?.error ?? last?.error ?? '?')
      log('vd retry op=' + op + ' attempt=' + (attempt + 1) + '/' + (CMD_RETRY_DELAYS_MS.length + 1) +
        ' after ' + CMD_RETRY_DELAYS_MS[attempt - 1] + 'ms (prev err=' + prevErr + ')')
      await sleep(CMD_RETRY_DELAYS_MS[attempt - 1])
    }
    const out = await sendCommandOnce(op, args, limitMs)
    if (out.ok || !cmdRetryable(out)) return out
    last = out
  }
  return last
}

/** 像素坐标校验：必须是有限数字（子会话分辨率下的绝对值）。 */
function readCoord(value) {
  const n = Number(value)
  return Number.isFinite(n) ? Math.round(n) : null
}

/** f80：虚拟鼠标编号 1~5，默认 1 号（蓝色）。 */
function readCursorId(value) {
  if (value === undefined || value === null || value === '') return { id: 1 }
  const n = Number(value)
  if (!Number.isFinite(n) || Math.round(n) < 1 || Math.round(n) > 5) {
    return { error: '虚拟鼠标编号 cursor 必须是 1~5（1 蓝、2 粉、3 紫、4 白、5 金）。' }
  }
  return { id: Math.round(n) }
}

/** f80：把 vd_parallel 的 mouseN 动作串解析成宿主可读的 plan 行。 */
function parseMouseAction(text, cursorId) {
  const raw = String(text ?? '').trim()
  if (!raw) return null
  const parts = raw.split(/\s+/)
  const op = parts[0].toLowerCase()
  if (op === 'move' && parts.length === 3) {
    const x = readCoord(parts[1])
    const y = readCoord(parts[2])
    if (x === null || y === null) return { ok: false, error: 'move 需要数字坐标 x y' }
    return { ok: true, cursor: cursorId, plan: 'move|' + cursorId + '|' + x + '|' + y, summary: '移到 (' + x + ',' + y + ')' }
  }
  if (op === 'click' && (parts.length === 3 || parts.length === 4)) {
    const x = readCoord(parts[1])
    const y = readCoord(parts[2])
    if (x === null || y === null) return { ok: false, error: 'click 需要数字坐标 x y' }
    const button = String(parts[3] ?? 'left').trim().toLowerCase()
    let b = 0
    let count = 1
    if (button === 'right') b = 1
    else if (button === 'middle') b = 2
    else if (button === 'double') { b = 0; count = 2 }
    else if (button !== 'left') return { ok: false, error: 'click 的按键只接受 left / right / middle / double' }
    return {
      ok: true, cursor: cursorId,
      plan: 'click|' + cursorId + '|' + x + '|' + y + '|' + b + '|' + count,
      summary: '点击 (' + x + ',' + y + ') ' + (button === 'double' ? '双击' : button),
    }
  }
  if (op === 'drag' && (parts.length === 5 || parts.length === 6)) {
    const x1 = readCoord(parts[1])
    const y1 = readCoord(parts[2])
    const x2 = readCoord(parts[3])
    const y2 = readCoord(parts[4])
    if (x1 === null || y1 === null || x2 === null || y2 === null) return { ok: false, error: 'drag 需要四个数字坐标 x1 y1 x2 y2' }
    const button = String(parts[5] ?? 'left').trim().toLowerCase()
    const b = button === 'right' ? 1 : button === 'middle' ? 2 : button === 'left' ? 0 : -1
    if (b < 0) return { ok: false, error: 'drag 的按键只接受 left / right / middle' }
    return {
      ok: true, cursor: cursorId,
      plan: 'drag|' + cursorId + '|' + x1 + '|' + y1 + '|' + x2 + '|' + y2 + '|' + b,
      summary: '从 (' + x1 + ',' + y1 + ') 拖到 (' + x2 + ',' + y2 + ') ' + button,
    }
  }
  if (op === 'scroll' && parts.length === 4) {
    const x = readCoord(parts[1])
    const y = readCoord(parts[2])
    const deltaRaw = Number(parts[3])
    const delta = Number.isFinite(deltaRaw) ? Math.round(deltaRaw) : 0
    if (x === null || y === null) return { ok: false, error: 'scroll 需要数字坐标 x y' }
    if (delta === 0) return { ok: false, error: 'scroll 的 delta 必须是非零整数（正=向上，负=向下）' }
    return {
      ok: true, cursor: cursorId,
      plan: 'scroll|' + cursorId + '|' + x + '|' + y + '|' + delta,
      summary: '在 (' + x + ',' + y + ') ' + (delta > 0 ? '向上' : '向下') + '滚动 ' + Math.abs(delta) + ' 格',
    }
  }
  return { ok: false, error: '不认识的动作或参数个数不对（支持 move x y / click x y [按键] / drag x1 y1 x2 y2 [按键] / scroll x y delta）' }
}

function readAuth() {
  const raw = readJson(AUTH_PATH, null)
  if (!raw || typeof raw !== 'object') return { authenticated: false, reason: 'none' }
  return {
    authenticated: raw.authenticated === true,
    user: typeof raw.user === 'string' ? raw.user : '',
    reason: typeof raw.reason === 'string' ? raw.reason : '',
    at: typeof raw.at === 'string' ? raw.at : '',
  }
}

/* --------------------------------------------------------------- 宿主进程 */

const state = {
  proc: null,
  startedAt: 0,
  lastOpenError: '',
  authProc: null,
  authWaiters: [],
}

function dsvdAlive() {
  if (state.proc && state.proc.exitCode === null) return true
  // 也可能是重启 DSH 前就在跑的实例
  const status = readJson(STATUS_PATH, null)
  if (!status || !status.pid) return false
  try { process.kill(status.pid, 0); return true } catch { return false }
}

/**
 * 状态快照。convId 是调用方（某个对话的前端）的会话标识：只用于算 ownedByMe，
 * 不传就是「没有会话上下文」（工具调用 / 旧客户端），此时 ownedByMe 恒 false。
 */
function readStatus(convId = '') {
  const raw = readJson(STATUS_PATH, null)
  const settings = readSettings()
  const auth = readAuth()
  const alive = dsvdAlive()
  const connected = alive && raw?.connected === true
  // 没在跑的时候不要拿上一次的 status.json 冒充现状
  const live = alive ? raw : null
  const own = ownership(convId)
  return {
    ok: true,
    authenticated: auth.authenticated,
    authReason: auth.reason,
    authUser: auth.user,
    running: alive,
    connected,
    // 用户是否在这个 DSH 会话里主动打开过虚拟桌面：没打开过就连圆点都不出现。
    armed: dotArmed(),
    // 窗口是否露在屏幕上：进程活着但被小圆点隐藏时是 false
    visible: alive ? live?.visible !== false : false,
    // f41/功能B：窗口是否因为「不在对话页」而被 park 到屏外。宿主 status.json 里
    // 有权威值（200ms 一轮），文件存在与否是即时真相，两者取或以免前端慢一拍。
    pageAway: alive ? (live?.pageAway === true || pageAwayNow()) : false,
    // f41/功能C：宿主是否正在分轮投递一条自动化命令（轮询每条命令最多一批，双击分几轮）。
    busy: alive ? live?.busy === true : false,
    // f41/功能A：占用锁三件套。occupied=锁生效且宿主活着；ownedByMe=这把锁属于
    // 本次请求的对话（前端据此把圆点染红或保持灰/绿）。服务端是唯一权威。
    occupied: own.occupied,
    ownerConvId: own.ownerConvId,
    ownedByMe: own.ownedByMe,
    ownerSince: own.ownerSince,
    state: alive ? Number(live?.state ?? 0) : 0,
    childSession: alive ? Number(live?.childSession ?? 0) : 0,
    width: Number(live?.width ?? settings.width ?? 0),
    height: Number(live?.height ?? settings.height ?? 0),
    quality: live?.quality ?? settings.quality,
    priority: live?.priority ?? settings.priority,
    smartSizing: settings.smartSizing,
    windowMode: settings.windowMode,
    mode: alive ? (live?.mode === 'mini' ? 'mini' : 'big') : readView(),
    rect: alive && live?.rect ? live.rect : null,
    pid: alive ? Number(live?.pid ?? 0) : 0,
    at: live?.at ?? '',
    error: state.lastOpenError,
  }
}

function spawnCred() {
  if (state.authProc && state.authProc.exitCode === null) return state.authProc
  if (!existsSync(CREDWPF)) {
    log('credwpf.exe 缺失: ' + CREDWPF)
    return null
  }
  // 需要开一次登录框时，先把旧状态置为未认证，避免读到上一次的成功
  writeJson(AUTH_PATH, { authenticated: false, user: '', reason: 'pending', at: new Date().toISOString() })
  const child = spawn(CREDWPF, [], { detached: false, stdio: 'ignore', windowsHide: false })
  state.authProc = child
  child.on('exit', () => {
    state.authProc = null
    const auth = readAuth()
    for (const resolve of state.authWaiters.splice(0)) resolve(auth)
  })
  return child
}

/** 等用户输完密码；取消（叉掉窗口）立刻返回未认证。 */
function waitForAuth(limitMs = 240000) {
  if (readAuth().authenticated) return Promise.resolve(readAuth())
  const child = spawnCred()
  if (!child) return Promise.resolve({ authenticated: false, reason: 'login-window-missing' })
  return new Promise((resolve) => {
    const timer = setTimeout(() => {
      const index = state.authWaiters.indexOf(done)
      if (index >= 0) state.authWaiters.splice(index, 1)
      resolve(readAuth())
    }, limitMs)
    function done(auth) {
      clearTimeout(timer)
      resolve(auth)
    }
    state.authWaiters.push(done)
  })
}

function spawnHost(options = {}) {
  const hidden = options.hidden === true
  if (dsvdAlive()) {
    const st = readJson(STATUS_PATH, null)
    const build = st && typeof st.build === 'string' ? st.build : ''
    // 刚起的宿主可能还没写出第一份 status.json：给 15 秒启动宽限，别自己把自己杀掉。
    const startingFresh = build === '' && state.proc && state.proc.exitCode === null && Date.now() - state.startedAt < 15000
    if (build === EXPECTED_HOST_BUILD || startingFresh) {
      if (hidden) { try { writeFileSync(HIDE_FLAG, '1') } catch {} }
      return { ok: true, already: true }
    }
    // f71：运行中的宿主是旧构建（卸载/重装插件前遗留）。先停掉，再起新版 dsvd，
    // 新 dsvd 启动时会校验子会话里的 guestkey 并把旧子会话注销重建。
    log('dsvd build mismatch (running=' + (build || 'none') + ', expected=' + EXPECTED_HOST_BUILD + '), restarting host')
    try { stopHost() } catch {}
  }
  if (!existsSync(DSVD)) {
    state.lastOpenError = 'dsvd.exe 缺失'
    return { ok: false, error: state.lastOpenError }
  }
  ensureDir()
  try { rmSync(STATUS_PATH, { force: true }) } catch {}
  try { rmSync(HIDE_FLAG, { force: true }) } catch {}
  if (hidden) { try { writeFileSync(HIDE_FLAG, '1') } catch {} }
  const settings = readSettings()
  const args = []
  if (settings.windowMode === 'full') args.push('--full')
  if (hidden) args.push('--hidden')
  const child = spawn(DSVD, args, { detached: true, stdio: 'ignore', windowsHide: false })
  child.unref()
  state.proc = child
  state.startedAt = Date.now()
  state.lastOpenError = ''
  log('dsvd 启动 pid=' + child.pid + (hidden ? ' hidden' : ''))
  return { ok: true, pid: child.pid }
}

function pidIsDsvd(pid) {
  try {
    const out = execFileSync('tasklist', ['/FI', `PID eq ${pid}`, '/FO', 'CSV', '/NH'], { encoding: 'utf8', windowsHide: true })
    return /"dsvd\.exe"/i.test(out)
  } catch {
    return false
  }
}

function stopHost() {
  const status = readJson(STATUS_PATH, null)
  let pid = Number(status?.pid ?? 0)
  // 重启过 DSH 的话 state.proc 是空的，只能靠 status.json；pid 可能已经被别的程序复用，先认进程名
  if (!pid && state.proc?.pid) pid = Number(state.proc.pid)
  if (!pid) return false
  if (!pidIsDsvd(pid)) return false
  // f55：先让子会话清理 AI 打开的应用，再强杀宿主（强杀不会触发宿主自己的 KILLAPPS）。
  killChildAppsSync()
  try { execFileSync('taskkill', ['/PID', String(pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true }) } catch {}
  try { rmSync(HIDE_FLAG, { force: true }) } catch {}
  // f41/功能B：宿主没了，page-away.flag 立刻变成陈旧状态。不清掉的话下次 /open
  // （用户此刻必然在对话页点开）会让宿主从第一帧就按「离开页面」park，而前端的
  // syncPage 去重键没变不会重报 —— 小屏就永远藏着。clear 掉 + refreshDot 的
  // pid 变化强制重报（client.js）两道一起兜。
  try { rmSync(PAGE_FLAG, { force: true }) } catch {}
  // f41/功能C（P2）：宿主没了，命令队列/回执立刻是陈旧状态。不删的话下次 spawnHost
  // 的新宿主（lastCmdSeq=0）会把上一条残留命令当新命令重放 —— 用户看到的是"没人点，
  // 桌面自己动了一下"。命令文件由宿主消费后自删，这里兜的是"消费前就被杀掉"的情况。
  try { rmSync(CMD_PATH, { force: true }) } catch {}
  try { rmSync(RESULT_PATH, { force: true }) } catch {}
  try { writeJson(STATUS_PATH, { connected: false, state: 0, text: 'closed', pid, at: new Date().toISOString() }) } catch {}
  state.proc = null
  return true
}

/**
 * 每次 DSH 真正启动时，把上一次留下的 dsvd.exe 和所有状态清干净：
 * 新进 DSH 应该是「虚拟桌面没开」、右上角也没有圆点。
 * 用 process.pid 区分「DSH 新启动」和「同一进程里插件热重载」，
 * 后者不能杀宿主，否则改一行前端就把用户的虚拟桌面干掉。
 */
function resetForDshSession() {
  ensureDir()
  const pid = Number(process.pid)
  const previous = readJson(SESSION_PATH, null)
  if (previous && Number(previous.pid) === pid) return false

  const had = dsvdAlive()
  let stopped = false
  if (had) stopped = stopHost()   // stopHost 内部已先 KILLAPPS 再强杀
  if (had && !stopped) killChildAppsSync()  // pid 读不到时的兜底：至少把子会话应用清掉
  // status.json 可能缺失或是旧 pid；兜底把本插件的宿主进程清掉
  try { execFileSync('taskkill', ['/IM', 'dsvd.exe', '/T', '/F'], { stdio: 'ignore', windowsHide: true }) } catch {}

  // f41/功能B：PAGE_FLAG（页面归属）进清理列表 —— DSH 重启 = 所有隐藏源清零（§8 约定）。
  // f41/功能A：OWNER_PATH（占用锁）同理 —— DSH 重启 = 全部解锁（设计 §3.1 释放时机 b）。
  // f41/功能C（P2）：CMD_PATH/RESULT_PATH 也进清理列表 —— 新 DSH 会话 = 没人在等回执，
  // 残留命令若被新宿主消费就是"凭空一次点击"（新宿主 lastCmdSeq 从 0 起，挡不住）。
  for (const path of [HIDE_FLAG, SUSPEND_FLAG, PAGE_FLAG, OWNER_PATH, PANEL_PATH, ARMED_FLAG, UI_PATH, CMD_PATH, RESULT_PATH]) {
    try { rmSync(path, { force: true }) } catch {}
  }
  writeView('mini')
  try {
    writeJson(STATUS_PATH, { connected: false, state: 0, text: 'closed', pid: 0, visible: false, mode: 'mini', at: new Date().toISOString() })
  } catch {}
  writeJson(SESSION_PATH, { pid, at: new Date().toISOString() })
  state.proc = null
  log('new DSH session pid=' + pid + ' stopped=' + stopped + ' (virtual desktop reset to closed)')
  return true
}

async function waitForConnected(limitMs = 45000, convId = '') {
  const started = Date.now()
  while (Date.now() - started < limitMs) {
    const status = readStatus(convId)
    if (status.connected) return status
    if (!status.running) return status
    await new Promise((r) => setTimeout(r, 400))
  }
  return readStatus(convId)
}

/* ------------------------------------------------------------------ 路由 */

function json(res, code, body) {
  res.writeHead(code, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' })
  res.end(JSON.stringify(body))
}

function isLoopback(address) {
  if (!address) return true
  return address === '127.0.0.1' || address === '::1' || address === '::ffff:127.0.0.1'
}

function readBody(req, maxBytes = 65536) {
  return new Promise((resolve, reject) => {
    let size = 0
    const chunks = []
    req.on('data', (chunk) => {
      size += chunk.length
      if (size > maxBytes) { reject(new Error('body too large')); req.destroy(); return }
      chunks.push(chunk)
    })
    req.on('end', () => {
      if (chunks.length === 0) { resolve({}); return }
      try { resolve(JSON.parse(Buffer.concat(chunks).toString('utf8'))) } catch { reject(new Error('bad-json')) }
    })
    req.on('error', reject)
  })
}

export function apply(ctx) {
  ensureDir()
  resetForDshSession()
  const disposers = []

  function route(method, path, handler) {
    const allowed = Array.isArray(method) ? method : [method]
    const entry = {
      kind: 'exact',
      path,
      // 显式声明需要 DSH 登录态：与 DSH >= 0.2.2-rc.2 的默认准入一致，避免被目录判为未接入准入的公开路由。
      auth: 'required',
      handler: async (req, res) => {
        if (!isLoopback(req.socket?.remoteAddress ?? '')) return json(res, 403, { ok: false, error: 'loopback-only' })
        // f77：DSH webServer 的 exact 路由只按 path 去重，同一路径的 GET/POST 必须
        // 合并在同一个 handler 里分发；分别 register 会让第二个 POST 被当成
        // duplicate 复用 GET handler，POST 永远 405，前端就报「宿主桥接未就绪」。
        if (!allowed.includes(req.method)) return json(res, 405, { ok: false, error: 'method-not-allowed' })
        try {
          await handler(req, res)
        } catch (error) {
          json(res, 500, { ok: false, error: 'internal', message: String(error?.message ?? error) })
        }
      },
    }
    try {
      disposers.push(ctx.webServer.register(entry))
    } catch (error) {
      // DSH 热重载/重复装载时同一个插件的旧实例可能还没 dispose，路由会已存在。
      // 复用旧路由即可，不要让整个插件变成“异常”而打不开。
      if (/duplicate exact route/i.test(String(error?.message ?? error))) {
        log('route already registered, reuse: ' + path)
        return
      }
      throw error
    }
  }

  /* 状态：DSH 面板、工具、以及「未认证」提示都读它。
     f41/功能A：?conv=<会话标识> 时额外算出 ownedByMe，前端据此决定圆点红不红。 */
  route('GET', '/dsh-virtual-desktop/status', (req, res) => {
    let conv = ''
    try { conv = normConv(new URL(req.url ?? '/', 'http://127.0.0.1').searchParams.get('conv')) } catch {}
    json(res, 200, readStatus(conv))
  })

  /* 认证：弹一次登录框，成功即写 auth.json + 凭据管理器 */
  route('POST', '/dsh-virtual-desktop/auth', async (req, res) => {
    const body = await readBody(req)
    if (body.action === 'reset') {
      writeJson(AUTH_PATH, { authenticated: false, user: '', reason: 'reset', at: new Date().toISOString() })
      return json(res, 200, { ok: true, authenticated: false })
    }
    const auth = await waitForAuth()
    json(res, 200, { ok: auth.authenticated === true, authenticated: auth.authenticated === true, reason: auth.reason })
  })

  /* 形态与位置：小屏 / 大窗，以及小屏允许待着的范围（DSH 传过来的屏幕坐标） */
  route('POST', '/dsh-virtual-desktop/view', async (req, res) => {
    const body = await readBody(req)
    const mode = body.mode === 'big' || body.mode === 'mini' ? body.mode : undefined
    if (mode) writeView(mode)
    // f40: diag/diagFull 透传移除（client.js 不再上报，宿主不读）
    const view = writeUi({ mode, rect: body.rect, area: body.area, reset: body.reset === true })
    // 宿主开着就让它下一轮（200ms）自己切；没开就只记着，等打开时用
    json(res, 200, { ok: true, view, status: readStatus() })
  })

  /* 打开：未认证先认证；认证过了就直接开真子会话。
     deferShow=true：先把宿主和子会话拉起来但窗口保持隐藏，前端走「圆点出现→绿→灰→小屏出现」的揭示动画。
     f41/功能A：body.convId 是调用方会话标识（兼容旧名 body.conv）。已有占用且不是自己 → 直接拒绝，不 spawn 宿主。
       没有 conv（MCP 工具 / 旧客户端）时不抢锁也不拒：没有会话身份就没有认主资格，
       保持现有归属不变（工具层的完整语义留给 T04 用会话上下文重做）。 */
  route('POST', '/dsh-virtual-desktop/open', async (req, res) => {
    const body = await readBody(req)
    const deferShow = body.deferShow === true
    const conv = normConv(body.convId ?? body.conv)
    const owner = readOwner()
    if (conv && ownerActive(owner) && owner.conv !== conv) {
      state.lastOpenError = 'occupied'
      log('open refused conv=' + conv + ' owner=' + owner.conv)
      return json(res, 200, {
        ok: false,
        error: 'occupied',
        reason: 'occupied',
        ownerConvId: owner.conv,
        status: readStatus(conv),
      })
    }
    const auth = readAuth()
    if (!auth.authenticated) {
      const done = await waitForAuth()
      if (!done.authenticated) {
        state.lastOpenError = 'not-authenticated'
        return json(res, 200, { ok: false, error: 'not-authenticated', status: readStatus(conv) })
      }
    }
    // 认证过了才认主：用户叉掉登录框不该白占一把锁。
    if (conv) claimOwner(conv)
    // 认主成功就把上一次的拒绝原因洗掉，别让 /status.error 一直挂着旧的 'occupied'
    state.lastOpenError = ''
    if (dsvdAlive()) {
      if (deferShow) {
        // 已经开着：先藏起来（如果本来可见），等前端圆点动画结束再 /show
        try { writeFileSync(HIDE_FLAG, '1') } catch {}
        await new Promise((r) => setTimeout(r, 350))
        armDot()
        const status = readStatus(conv)
        return json(res, 200, { ok: status.connected === true, deferred: status.connected === true, status })
      }
      // 已经开着且前端不是揭示模式：隐藏状态就先拿出来，不再重连
      try { rmSync(HIDE_FLAG, { force: true }) } catch {}
      armDot()
      await new Promise((r) => setTimeout(r, 600))
      return json(res, 200, { ok: true, deferred: false, status: readStatus(conv) })
    }
    if (!readUi()) writeUi({ mode: readView(), reset: true })
    const started = spawnHost({ hidden: deferShow })
    if (!started.ok) {
      // 没拉起来就把刚认的主退掉，别让一次失败的开占着锁
      if (conv) releaseOwner('open-failed')
      return json(res, 200, { ok: false, error: started.error, status: readStatus(conv) })
    }
    const status = await waitForConnected(45000, conv)
    if (status.connected) armDot()
    json(res, 200, { ok: status.connected === true, deferred: deferShow && status.connected === true, status: readStatus(conv) })
  })

  /* 关闭：真关宿主 + 释放占用锁。
     f41/功能A：这里**故意不校验 conv** —— 「关闭」是显式用户操作，任何对话都能关，
     这也是占用对话被删/找不到时唯一的解死锁出口（配合设置面板的「强制关闭」按钮）。
     body.force 只用于日志区分「普通关闭」与「设置面板里的强制关闭」。 */
  route('POST', '/dsh-virtual-desktop/close', async (req, res) => {
    const body = await readBody(req).catch(() => ({}))
    const stopped = stopHost()
    disarmDot()
    const released = releaseOwner(body.force === true ? 'force-close' : 'close')
    // 真关闭之后下次重开回到小屏（大窗的 X 只缩回小屏，不再真关）
    writeView('mini')
    json(res, 200, {
      ok: true,
      stopped,
      force: body.force === true,
      releasedConv: released?.conv ?? '',
      status: readStatus(normConv(body.convId)),
    })
  })

  /* 小圆点：把窗口藏起来 / 再拿出来（都不动子会话连接，也不退出宿主） */
  route('POST', '/dsh-virtual-desktop/hide', (req, res) => {
    ensureDir()
    try { writeFileSync(HIDE_FLAG, '1') } catch {}
    setTimeout(() => json(res, 200, { ok: true, status: readStatus() }), 450)
  })

  route('POST', '/dsh-virtual-desktop/show', (req, res) => {
    try { rmSync(HIDE_FLAG, { force: true }) } catch {}
    setTimeout(() => json(res, 200, { ok: true, status: readStatus() }), 450)
  })

  /* 设置面板等模态出现时：大窗让位；小屏整体隐藏（f24 起设置与小屏互斥），关闭后恢复 */
  route('POST', '/dsh-virtual-desktop/suspend', async (req, res) => {
    const body = await readBody(req)
    ensureDir()
    const panel = body.panel && [body.panel.x, body.panel.y, body.panel.w, body.panel.h].every(Number.isFinite)
      ? {
          x: Math.round(body.panel.x), y: Math.round(body.panel.y),
          w: Math.round(body.panel.w), h: Math.round(body.panel.h),
          // 1 = 坐标相对 DSH 客户区，由宿主用真实窗口原点还原成屏幕坐标。
          // 不用 window.screenX，因为拖窗时它会滞后，导致挖洞位置偏移。
          rel: body.panel.rel === 1 ? 1 : 0,
        }
      : null
    try {
      if (body.on === true) writeFileSync(SUSPEND_FLAG, '1')
      else rmSync(SUSPEND_FLAG, { force: true })
      if (panel && panel.w > 120 && panel.h > 100) writeFileSync(PANEL_PATH, JSON.stringify(panel))
      else rmSync(PANEL_PATH, { force: true })
    } catch {}
    json(res, 200, { ok: true, suspended: body.on === true, panel })
  })

  /* f41/功能B：页面归属。前端每 120ms 轮询里探测一次「是否还在对话页」并在这里
     上报。on=true 表示离开了对话页 → 宿主把小屏 park 到屏外（与设置互斥同一条路径，
     两源叠加时任一源仍为 on 就保持隐藏）；on=false 表示回到对话页 → 可能触发恢复。
     宿主没在跑时也照写：flag 由 resetForDshSession / stopHost 清理，不会留脏。 */
  route('POST', '/dsh-virtual-desktop/page', async (req, res) => {
    const body = await readBody(req)
    ensureDir()
    const on = body.on === true
    try {
      if (on) writeFileSync(PAGE_FLAG, '1')
      else rmSync(PAGE_FLAG, { force: true })
    } catch {}
    json(res, 200, { ok: true, pageAway: on })
  })

  /* f50/诊断（纯只读、无副作用）：前端每 2s 把 window.__dvdDotDebug() 的快照 POST 到
     这里，服务端覆盖写到 %TEMP%\vd\dot-diag.json，主理人用 Read 工具直接读该文件
     即可拿到真实 DOM 数据，无需用户开 console。复用 route() 的 loopback 校验与
     readBody 体积上限；整个 handler try/catch 全包，写失败静默返回 ok，绝不影响
     任何已有路由或定位逻辑。 */
  route('POST', '/dsh-virtual-desktop/diag', async (req, res) => {
    const body = await readBody(req, 262144)
    ensureDir()
    try {
      const snapshot = body && typeof body === 'object' && !Array.isArray(body) ? body : {}
      writeFileSync(DIAG_PATH, JSON.stringify(snapshot, null, 2), 'utf8')
    } catch {}
    json(res, 200, { ok: true })
  })

  /* f63/取证（纯只读、无副作用）：client.js 的 __dvdSurvey() 把「顶栏 / 后台任务
     胶囊 / 右侧栏 / 圆点自身」的真实 DOM 结构 POST 到这里，服务端覆盖写到
     %TEMP%\vd\dom-survey.json。触发方式见 client.js f63 段：console / CDP 手动
     调用 window.__dvdSurvey()，或后台任务胶囊首次出现 / 右侧栏首次展开时各自动
     一次。客户端已限量（各段截断、整体 <30KB），readBody 上限 512KB 兜底；
     整个 handler try/catch 全包，写失败静默返回 ok，绝不影响任何已有路由或
     定位逻辑。 */
  route('POST', '/dsh-virtual-desktop/survey', async (req, res) => {
    const body = await readBody(req, 524288)
    ensureDir()
    try {
      const snapshot = body && typeof body === 'object' && !Array.isArray(body) ? body : {}
      writeFileSync(SURVEY_PATH, JSON.stringify(snapshot, null, 2), 'utf8')
    } catch {}
    json(res, 200, { ok: true })
  })

  /* 设置：分辨率 / 画质 / 优先级 / 窗口模式，改完重启宿主生效。
     f77：GET + POST 同一路径只能注册一次（DSH webServer 按 path 去重），
     否则 POST 会命中 GET handler 返回 405，前端误报「宿主桥接未就绪」。 */
  route(['GET', 'POST'], '/dsh-virtual-desktop/settings', async (req, res) => {
    if (req.method === 'GET') {
      return json(res, 200, { ok: true, settings: readSettings() })
    }
    const body = await readBody(req)
    const settings = saveSettings(body.settings ?? body)
    let restarted = false
    if (body.restart === true && dsvdAlive()) {
      stopHost()
      await new Promise((r) => setTimeout(r, 800))
      spawnHost()
      await waitForConnected()
      restarted = true
    }
    json(res, 200, { ok: true, settings, restarted, status: readStatus() })
  })

  /* ---------------------------------------------------------------- 工具 */

  const textOut = (text) => [{ type: 'text', text }]

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_status',
    description: '查询 DSH 虚拟桌面（本机真子会话桌面）的状态：是否已认证、窗口是否在运行、是否已连上子会话。',
    parameters: {},
    output: {
      schema: {
        type: 'object',
        properties: {
          ok: { type: 'boolean', required: true },
          text: { type: 'string', required: true },
        },
        additionalProperties: false,
      },
      render: (_args, value) => textOut(value.text),
    },
    async execute() {
      const status = readStatus()
      const parts = []
      parts.push(status.authenticated ? '已认证' : '未认证（需要输一次开机密码）')
      parts.push(status.connected ? '已连接子会话' : status.running ? '窗口在运行但未连上' : '未运行')
      if (status.childSession) parts.push('子会话 #' + status.childSession)
      if (status.width) parts.push(status.width + '×' + status.height)
      parts.push('画质 ' + status.quality + ' / 优先级 ' + status.priority)
      // f41/功能A：占用情况如实报给 AI（工具没有会话上下文，只能描述不能判定归属）
      parts.push(status.occupied ? '占用锁：' + (status.ownerConvId || '某个对话') : '占用锁：空闲')
      // f41/功能C：正在分轮投递上一条自动化命令（双击/多行文本会占几轮，每轮 <=300ms）
      if (status.busy) parts.push('正在执行上一条自动化命令')
      return { ok: true, text: parts.join('，') }
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_open',
    description: '打开 DSH 虚拟桌面（本机真子会话桌面）。如果还没认证，会先弹出一次登录框；用户取消则返回 not-authenticated。',
    parameters: {
      reason: { type: 'string', description: '打开原因，仅供上下文。' },
    },
    output: {
      schema: {
        type: 'object',
        properties: {
          ok: { type: 'boolean', required: true },
          text: { type: 'string', required: true },
        },
        additionalProperties: false,
      },
      render: (_args, value) => textOut(value.text),
    },
    async execute() {
      if (!readAuth().authenticated) {
        const auth = await waitForAuth()
        if (!auth.authenticated) return { ok: false, text: '用户未认证：登录框被取消或密码未通过，虚拟桌面没有打开。' }
      }
      // f41/功能A：工具没有会话上下文，所以**不认主也不拒绝**——认主只能由前端
      // /open 带着 conv 来做，否则会用 "default" 把真正占用它的对话挤成红点。
      // 但要如实告诉 AI「现在有别的对话占着」，避免它反复调 vd_open 以为能抢过来。
      const owner = readOwner()
      const occupiedByOther = ownerActive(owner)
      if (!dsvdAlive()) {
        const started = spawnHost()
        if (!started.ok) return { ok: false, text: '打开失败：' + started.error }
      }
      const status = await waitForConnected()
      if (!status.connected) return { ok: false, text: '窗口已启动但还没连上子会话，检查 ' + STATUS_PATH + '。' }
      return {
        ok: true,
        text: '虚拟桌面已连上子会话' + (status.childSession ? ' #' + status.childSession : '') + '。' +
          (occupiedByOther ? '（注意：它当前被另一个对话占用，界面上归那个对话管；要释放请在任一对话的设置里点「强制关闭虚拟桌面」。）' : ''),
      }
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_close',
    description: '关闭 DSH 虚拟桌面窗口（结束子会话宿主）。',
    parameters: {},
    output: {
      schema: {
        type: 'object',
        properties: {
          ok: { type: 'boolean', required: true },
          text: { type: 'string', required: true },
        },
        additionalProperties: false,
      },
      render: (_args, value) => textOut(value.text),
    },
    async execute() {
      const stopped = stopHost()
      // f41/功能A：工具侧关闭也释放占用锁 —— 这是「占用对话被删/找不到」时
      // AI 侧唯一能解死锁的手段（不需要知道占用者是谁）。
      const released = releaseOwner('vd_close')
      const tail = released ? '（已释放占用锁，归 ' + released.conv + '）' : ''
      return { ok: true, text: (stopped ? '虚拟桌面已关闭。' : '本来就没在运行。') + tail }
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_configure',
    description: '调节 DSH 虚拟桌面的性能：画质档（high/balanced/smooth）、进程优先级（high/aboveNormal/normal/belowNormal）、窗口模式（window/full）、分辨率。改完会重启宿主生效。',
    parameters: {
      quality: { type: 'string', description: 'high | balanced | smooth' },
      priority: { type: 'string', description: 'high | aboveNormal | normal | belowNormal' },
      windowMode: { type: 'string', description: 'window（普通窗口）| full（铺满工作区）' },
      width: { type: 'number', description: '子会话桌面宽度，0 表示跟随当前屏幕' },
      height: { type: 'number', description: '子会话桌面高度，0 表示跟随当前屏幕' },
      restart: { type: 'boolean', description: '是否立即重启宿主生效，默认 true' },
    },
    output: {
      schema: {
        type: 'object',
        properties: {
          ok: { type: 'boolean', required: true },
          text: { type: 'string', required: true },
        },
        additionalProperties: false,
      },
      render: (_args, value) => textOut(value.text),
    },
    async execute(args) {
      const settings = saveSettings({
        quality: args.quality,
        priority: args.priority,
        windowMode: args.windowMode,
        width: args.width,
        height: args.height,
      })
      const shouldRestart = args.restart !== false && dsvdAlive()
      if (shouldRestart) {
        stopHost()
        await new Promise((r) => setTimeout(r, 800))
        spawnHost()
        await waitForConnected()
      }
      return {
        ok: true,
        text: '设置已保存：画质 ' + settings.quality + '，优先级 ' + settings.priority + '，窗口模式 ' + settings.windowMode +
          (shouldRestart ? '，宿主已重启。' : '，下次打开生效。'),
      }
    },
  })))

  /* ---------------------------------- f41/功能C：子会话自动化工具集
     f59：新增第 7 个工具 vd_open_edge。全部走同一条链路：写 %TEMP%\vd\vd-cmd.json →（宿主 Poll 200ms 消费）
     → dsvd_input 管道 → guestkey.exe 在**子会话内** SendInput → vd-result.json 回执。
     注入只发生在隔离的虚拟桌面子会话里：用户真实桌面的焦点、鼠标、键盘都不动，
     所以描述文案统一明确这一点（避免模型以为自己在操作用户本人的电脑）。 */

  const vdOutput = {
    schema: {
      type: 'object',
      properties: {
        ok: { type: 'boolean', required: true },
        text: { type: 'string', required: true },
        path: { type: 'string' },
        width: { type: 'number' },
        height: { type: 'number' },
      },
      additionalProperties: false,
    },
    render: (_args, value) => textOut(value.text),
  }

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_screen',
    description: '截取 DSH 虚拟桌面（隔离的虚拟桌面子会话）的当前画面，保存为 JPEG 并返回文件绝对路径与分辨率。桌面是独立的隔离子会话，看不到也不会影响用户真实电脑上的窗口。看完截图后用 vd_click / vd_move / vd_scroll / vd_drag 按同一套像素坐标操作它；有 1~5 号五个不同颜色的虚拟鼠标（cursor=1~5），需要多只鼠标同时各做各的事时用 vd_parallel。**所有鼠标点击、移动、滚动和拖动都必须调用这些 vd_ 工具完成（不要用 Blender 脚本或后台代码代替鼠标操作），这样虚拟桌面里才会显示每个鼠标各自的平滑移动和点击按下反馈（只动光标本体，不画背景特效或路线轨迹线）。**',
    parameters: {},
    output: vdOutput,
    async execute() {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      return serialize(async () => {
        const out = await sendCommand('cap', {})
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        const result = out.result ?? {}
        // P1：坐标域 = **桌面**分辨率（dw/dh），不是截图尺寸（w/h）。小屏只有 320×180
        // 缩略图，若按截图宽度换算坐标，点正中会落到桌面最左 1/6 —— 这里必须分开报。
        const deskW = Number(result.dw ?? result.w ?? 0)
        const deskH = Number(result.dh ?? result.h ?? 0)
        const imgW = Number(result.w ?? 0)
        const imgH = Number(result.h ?? 0)
        const path = String(result.path ?? CAP_PATH)
        const scaled = imgW > 0 && deskW > 0 && (imgW !== deskW || imgH !== deskH)
        return {
          ok: true,
          path,
          width: deskW,
          height: deskH,
          text: '已截取虚拟桌面画面：' + path + '（图像 ' + imgW + '×' + imgH + '，桌面 ' + deskW + '×' + deskH + '）。' +
            (scaled
              ? '注意：这张图是桌面 ' + deskW + '×' + deskH + ' 的**缩放预览**（小屏下只有 ' + imgW + '×' + imgH + '）；' +
                '坐标一律按桌面像素算，图上量到的位置要换算：child_x = img_x × ' + deskW + ' / ' + imgW +
                '，child_y = img_y × ' + deskH + ' / ' + imgH + '。'
              : '图与桌面同尺寸，直接用图上的像素坐标即可。') +
            '坐标系原点在桌面左上角，x 向右、y 向下，取值范围 0..' + Math.max(0, deskW - 1) + ' / 0..' + Math.max(0, deskH - 1) + '。' +
            'vd_click / vd_move / vd_scroll / vd_drag 接收的就是这套**桌面像素**。它们都有可选参数 cursor=1~5，分别代表 1 蓝、2 粉、3 紫、4 白、5 金五个独立虚拟鼠标；要让多只鼠标同时各自操作，用 vd_parallel 一次提交。所有鼠标操作请走这些 vd_ 工具（不要用 Blender 脚本/后台代码直接改鼠标），这样虚拟桌面上才会播放对应鼠标的平滑移动/点击按下反馈（只动光标，不画背景特效或路线线）。',
        }
      })
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_click',
    description: '在 DSH 虚拟桌面（隔离的虚拟桌面子会话）里的一次点击：先移动所选虚拟鼠标到 x,y 再按下抬起。支持左键/右键/中键/双击。点击时只会让该光标本体轻微按一下再回弹，不在背景上画圆圈、火花或闪光。可用 cursor 选择 1~5 号虚拟鼠标；需要多只鼠标同时各点各的，用 vd_parallel。操作发生在隔离桌面内部，用户真实电脑的鼠标指针和前台窗口完全不受影响。',
    parameters: {
      x: { type: 'number', description: '目标点 x（子会话桌面像素 0..width-1，width 取 vd_screen 的返回值）' },
      y: { type: 'number', description: '目标点 y（子会话桌面像素 0..height-1，height 取 vd_screen 的返回值）' },
      button: { type: 'string', description: 'left（默认）| right | middle | double（双击左键）' },
      count: { type: 'number', description: '点击次数 1~3，默认 1；双击也可以直接传 button=double' },
      cursor: { type: 'number', description: '虚拟鼠标编号 1~5（默认 1）：1 蓝、2 粉、3 紫、4 白、5 金。每只鼠标有独立位置。' },
    },
    output: vdOutput,
    async execute(args) {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      const x = readCoord(args.x)
      const y = readCoord(args.y)
      if (x === null) return { ok: false, text: 'vd_click 的 x 必须是数字（子会话桌面像素坐标）。' }
      if (y === null) return { ok: false, text: 'vd_click 的 y 必须是数字（子会话桌面像素坐标）。' }
      const button = String(args.button ?? 'left').trim().toLowerCase()
      let count = Number.isFinite(Number(args.count)) ? Math.round(Number(args.count)) : 1
      if (count < 1) count = 1
      if (count > 3) count = 3
      if (!['left', 'right', 'middle', 'double'].includes(button)) {
        return { ok: false, text: 'vd_click 的 button 只接受 left / right / middle / double。' }
      }
      const cur = readCursorId(args.cursor)
      if (cur.error) return { ok: false, text: cur.error }
      return serialize(async () => {
        const out = await sendCommand('click', { x, y, button, count, cursor: cur.id })
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        const label = button === 'double' ? '双击左键' : ('button=' + button)
        return {
          ok: true,
          text: '已在虚拟桌面里让 ' + cur.id + ' 号虚拟鼠标对 (' + x + ',' + y + ') 执行 ' + label + (count > 1 ? ' ×' + count : '') + '。真实电脑的鼠标没有被移动。',
        }
      })
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_move',
    description: '把 DSH 虚拟桌面（隔离的虚拟桌面子会话）里选中的虚拟鼠标平滑移动到 x,y，不点击（只有光标本体滑动，不画路线轨迹线）。用于悬停展开菜单或定位光标。cursor 可选 1~5 号（1 蓝、2 粉、3 紫、4 白、5 金）；需要多只鼠标同时移动用 vd_parallel。光标只在隔离桌面里动，用户真实电脑的鼠标指针不动；需要按住拖动时请用 vd_drag。',
    parameters: {
      x: { type: 'number', description: '目标点 x（子会话桌面像素）' },
      y: { type: 'number', description: '目标点 y（子会话桌面像素）' },
      cursor: { type: 'number', description: '虚拟鼠标编号 1~5（默认 1）：1 蓝、2 粉、3 紫、4 白、5 金。每只鼠标有独立位置。' },
    },
    output: vdOutput,
    async execute(args) {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      const x = readCoord(args.x)
      const y = readCoord(args.y)
      if (x === null || y === null) return { ok: false, text: 'vd_move 的 x / y 必须是数字（子会话桌面像素坐标）。' }
      const cur = readCursorId(args.cursor)
      if (cur.error) return { ok: false, text: cur.error }
      return serialize(async () => {
        const out = await sendCommand('move', { x, y, cursor: cur.id })
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        return { ok: true, text: cur.id + ' 号虚拟鼠标已平滑移到 (' + x + ',' + y + ')。真实电脑的鼠标没有被移动。' }
      })
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_drag',
    description: '在 DSH 虚拟桌面（隔离的虚拟桌面子会话）里执行一次真实鼠标拖拽：从 (x1,y1) 按下按键，平滑移动到 (x2,y2) 后松开。用于拖滑块、拖物体、拖窗口边缘或框选。虚拟桌面里对应光标会按住并平滑移动，不画路线轨迹线，也不会在背景上画光圈。cursor 可选 1~5 号；需要多只鼠标同时动作时用 vd_parallel。真实电脑的鼠标和窗口完全不受影响。',
    parameters: {
      x1: { type: 'number', description: '起点 x（子会话桌面像素）' },
      y1: { type: 'number', description: '起点 y（子会话桌面像素）' },
      x2: { type: 'number', description: '终点 x（子会话桌面像素）' },
      y2: { type: 'number', description: '终点 y（子会话桌面像素）' },
      button: { type: 'string', description: '拖拽按键：left（默认）| right | middle' },
      cursor: { type: 'number', description: '虚拟鼠标编号 1~5（默认 1）：1 蓝、2 粉、3 紫、4 白、5 金。每只鼠标有独立位置。' },
    },
    output: vdOutput,
    async execute(args) {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      const x1 = readCoord(args.x1)
      const y1 = readCoord(args.y1)
      const x2 = readCoord(args.x2)
      const y2 = readCoord(args.y2)
      if (x1 === null || y1 === null || x2 === null || y2 === null) {
        return { ok: false, text: 'vd_drag 的 x1 / y1 / x2 / y2 必须是数字（子会话桌面像素坐标）。' }
      }
      const button = String(args.button ?? 'left').trim().toLowerCase()
      if (!['left', 'right', 'middle'].includes(button)) {
        return { ok: false, text: 'vd_drag 的 button 只接受 left / right / middle。' }
      }
      const cur = readCursorId(args.cursor)
      if (cur.error) return { ok: false, text: cur.error }
      return serialize(async () => {
        const out = await sendCommand('drag', { x1, y1, x2, y2, button, cursor: cur.id })
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        return {
          ok: true,
          text: '已在虚拟桌面里让 ' + cur.id + ' 号虚拟鼠标从 (' + x1 + ',' + y1 + ') 拖动到 (' + x2 + ',' + y2 + ')（' + button + ' 键）。真实电脑的鼠标没有被移动。',
        }
      })
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_scroll',
    description: '在 DSH 虚拟桌面（隔离的虚拟桌面子会话）里滚动滚轮：所选虚拟鼠标先移到 x,y，再按 delta 格数滚动（正数向上、负数向下）。滚动时只把光标平滑移到该位置，不画滚动箭头或其他背景动画。cursor 可选 1~5 号；需要多只鼠标同时操作时用 vd_parallel。只滚动隔离桌面里的内容，不影响用户真实电脑。',
    parameters: {
      x: { type: 'number', description: '滚轮位置 x（子会话桌面像素）' },
      y: { type: 'number', description: '滚轮位置 y（子会话桌面像素）' },
      delta: { type: 'number', description: '滚轮格数：正数向上滚，负数向下滚（-3 = 向下 3 格）' },
      cursor: { type: 'number', description: '虚拟鼠标编号 1~5（默认 1）：1 蓝、2 粉、3 紫、4 白、5 金。每只鼠标有独立位置。' },
    },
    output: vdOutput,
    async execute(args) {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      const x = readCoord(args.x)
      const y = readCoord(args.y)
      const delta = Number(args.delta)
      if (x === null || y === null) return { ok: false, text: 'vd_scroll 的 x / y 必须是数字（子会话桌面像素坐标）。' }
      if (!Number.isFinite(delta) || Math.round(delta) === 0) return { ok: false, text: 'vd_scroll 的 delta 必须是非零数字（正=向上，负=向下，单位=滚轮格）。' }
      const cur = readCursorId(args.cursor)
      if (cur.error) return { ok: false, text: cur.error }
      return serialize(async () => {
        const out = await sendCommand('scroll', { x, y, delta: Math.round(delta), cursor: cur.id })
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        return { ok: true, text: '已在虚拟桌面 (' + x + ',' + y + ') 让 ' + cur.id + ' 号鼠标向' + (delta > 0 ? '上' : '下') + '滚动 ' + Math.abs(Math.round(delta)) + ' 格。' }
      })
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_parallel',
    description: '让最多 5 个虚拟鼠标并行执行各自的动作（每个 mouseN 字段对应一只固定颜色/编号的鼠标：mouse1 蓝、mouse2 粉、mouse3 紫、mouse4 白、mouse5 金）。每个字段填一条动作串：move x y；click x y [left|right|middle|double]；drag x1 y1 x2 y2 [left|right|middle]；scroll x y delta。例：mouse1="click 400 300"，mouse2="drag 800 200 1200 600"，mouse3="scroll 1500 700 -3"。移动/点击/滚动会同时开始、同屏并行显示各自光标；系统只有一个真实输入队列，所以多个 drag 会按 mouse1→mouse5 依次执行（视觉也依次）。同一只鼠标要连续做多步时请分多次调用。操作全部发生在隔离虚拟桌面内，不影响真实电脑。',
    parameters: {
      mouse1: { type: 'string', description: '1 号蓝色鼠标的动作，例如 "move 300 200" / "click 400 300" / "drag 100 100 400 400" / "scroll 800 600 -3"' },
      mouse2: { type: 'string', description: '2 号粉色鼠标的动作（同 mouse1 格式），留空表示这只鼠标不参与' },
      mouse3: { type: 'string', description: '3 号紫色鼠标的动作（同 mouse1 格式），留空表示这只鼠标不参与' },
      mouse4: { type: 'string', description: '4 号白色鼠标的动作（同 mouse1 格式），留空表示这只鼠标不参与' },
      mouse5: { type: 'string', description: '5 号金色鼠标的动作（同 mouse1 格式），留空表示这只鼠标不参与' },
    },
    output: vdOutput,
    async execute(args) {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      const parsed = []
      for (let i = 1; i <= 5; i += 1) {
        const raw = args['mouse' + i]
        if (raw === undefined || raw === null || String(raw).trim() === '') continue
        const act = parseMouseAction(raw, i)
        if (!act.ok) {
          return {
            ok: false,
            text: 'vd_parallel 的 mouse' + i + ' 格式不对：' + act.error +
              '。可用格式：move x y / click x y [left|right|middle|double] / drag x1 y1 x2 y2 [left|right|middle] / scroll x y delta。',
          }
        }
        parsed.push(act)
      }
      if (parsed.length === 0) {
        return { ok: false, text: 'vd_parallel 至少要在 mouse1~mouse5 中填写一条动作。' }
      }
      if (parsed.length === 1) {
        return { ok: false, text: 'vd_parallel 是为多鼠标并行设计的；只有一只鼠标时请直接调用 vd_move / vd_click / vd_drag / vd_scroll（并传 cursor）。' }
      }
      const plan = parsed.map((a) => a.plan).join('\n')
      const dragCount = parsed.filter((a) => a.plan.startsWith('drag|')).length
      return serialize(async () => {
        const out = await sendCommand('parallel', { plan })
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        const summary = parsed.map((a) => a.cursor + ' 号鼠标' + a.summary).join('；')
        return {
          ok: true,
          text: '已让 ' + parsed.length + ' 个虚拟鼠标并行执行：' + summary + '。' +
            (dragCount > 1 ? '（多个拖动按鼠标编号顺序依次执行）' : '') + '真实电脑的鼠标没有被移动。',
        }
      })
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_type',
    description: '向 DSH 虚拟桌面（隔离的虚拟桌面子会话）当前焦点窗口输入文本（支持中文/emoji，按 Unicode 逐字符注入）。文本里的换行会被拆成回车键。输入只进隔离桌面，用户真实电脑的键盘和当前输入框都不受影响。',
    parameters: {
      text: { type: 'string', description: '要输入的文本；\\n 会变成 Enter 键' },
    },
    output: vdOutput,
    async execute(args) {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      const text = typeof args.text === 'string' ? args.text : String(args.text ?? '')
      if (!text) return { ok: false, text: 'vd_type 需要非空的 text。' }
      // 队列文件是 JSON，单个命令 256KB 以内（宿主也会再兜一层），超出直接拒绝更清楚
      if (text.length > 4000) return { ok: false, text: 'vd_type 的文本太长（上限 4000 字符），请分段调用。' }
      return serialize(async () => {
        const out = await sendCommand('type', { text })
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        const lines = text.split(/\r\n|\r|\n/).length
        return {
          ok: true,
          text: '已在虚拟桌面里输入 ' + text.length + ' 个字符' + (lines > 1 ? '（含 ' + (lines - 1) + ' 个换行 → Enter）' : '') + '。真实电脑的键盘没有被注入。',
        }
      })
    },
  })))

  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_hotkey',
    description: '在 DSH 虚拟桌面（隔离的虚拟桌面子会话）里按一个组合键，例如 "ctrl+shift+esc"、"win"、"alt+f4"、"ctrl+a"。按下顺序发送、抬起顺序相反，不会把修饰键卡住。组合键只作用于隔离桌面，用户真实电脑的快捷键不会被触发。',
    parameters: {
      keys: { type: 'string', description: '组合键，用 + 连接，如 ctrl+shift+esc / alt+f4 / win+r / ctrl+a' },
    },
    output: vdOutput,
    async execute(args) {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      const keys = typeof args.keys === 'string' ? args.keys.trim() : ''
      if (!keys) return { ok: false, text: 'vd_hotkey 需要 keys，例如 "ctrl+shift+esc"。' }
      if (keys.length > 80) return { ok: false, text: 'vd_hotkey 的 keys 太长，最多 80 字符。' }
      return serialize(async () => {
        const out = await sendCommand('hotkey', { keys })
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        return { ok: true, text: '已在虚拟桌面里按下 ' + keys + '（抬起顺序相反）。真实电脑没有收到这个快捷键。' }
      })
    },
  })))

  /* f59/问题C：在虚拟桌面里一键打开 Edge（独立个人资料）。
     用户原话：「在虚拟桌面里面打不开浏览器，直接把这个嵌入到虚拟桌面里面
     msedge --user-data-dir=%LOCALAPPDATA%\EdgeVD --no-first-run」。
     真因（f57 §29.4）：主会话 Edge 独占默认 User Data\lockfile，子会话同用户不同
     session 拿不到锁 → 静默退出。走同一条 vd_* 队列 → 宿主 edge op → guestkey
     在子会话内 Process.Start，带独立 EdgeVD profile，不与真实桌面 Edge 抢锁。
     前置：guestkey.cs 已升级到 f59-edge，用户需重登一次子会话；旧 guestkey 会
     静默忽略 EDGE（回执仍 ok，但窗口不会出）——文案里如实提示这一点。 */
  disposers.push(ctx.tools.register(defineTool({
    name: 'vd_open_edge',
    description: '在 DSH 虚拟桌面（隔离的虚拟桌面子会话）里打开 Microsoft Edge 浏览器。使用独立个人资料 %LOCALAPPDATA%\\EdgeVD，因此即使你真实桌面的 Edge 正开着也能打开，不会抢它的个人资料锁，也不会影响真实电脑上的任何窗口。',
    parameters: {},
    output: vdOutput,
    async execute() {
      const ready = automationReady()
      if (!ready.ok) return { ok: false, text: ready.text }
      return serialize(async () => {
        const out = await sendCommand('edge', {})
        if (!out.ok) return { ok: false, text: automationErrorText(out) }
        return {
          ok: true,
          text: '已请求在虚拟桌面里用独立个人资料（%LOCALAPPDATA%\\EdgeVD）启动 Edge；它不会和你真实桌面的 Edge 抢锁。若在虚拟桌面里没看到 Edge 窗口，多半是子会话里的输入代理还是旧版：把虚拟桌面重登一次（退出再进）后重试即可。',
        }
      })
    },
  })))

  ctx.effect(() => {
    return () => {
      for (const dispose of disposers.splice(0)) {
        try { dispose() } catch {}
      }
    }
  }, 'dsh-virtual-desktop: native child-session host')
}



