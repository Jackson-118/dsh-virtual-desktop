/**
 * Host half of dsh-virtual-desktop.
 *
 * Runs in the DSH node service process (not the Electron main process). It owns
 * three local things the render process cannot reach:
 *
 *   - a loopback-only HTTP control plane on ctx.webServer
 *   - a PowerShell capture helper producing JPEG frames
 *   - PowerShell input / fullscreen helpers, with a single serial injection
 *     queue and a generation counter so Interrupt really cancels pending work
 *
 * Two UI-control model tools are registered: `vd_desktop_open` raises an
 * openRequest counter that the client polls, and `vd_desktop_status` reports
 * state. Neither injects input, so S4's aiEnabled switch does not apply.
 * Mouse/keyboard injection tools are deferred; `/input` remains for human
 * input from the panel and still follows S2 / S3.
 */
import { spawn, spawnSync } from 'node:child_process'
import { appendFileSync, existsSync, readFileSync, statSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { defineTool } from '@deepseek-ai/dsh-tools'
import { createGuestLink } from './guest-link.mjs'

const here = dirname(fileURLToPath(import.meta.url))
const requireLocal = createRequire(import.meta.url)
const buildVersion = requireLocal('./package.json').version

/**
 * Capture helper diagnostics. Without this, a helper that refuses to start only
 * shows up as a placeholder in the panel with no reason attached, which is
 * exactly the situation that made "no picture" impossible to explain.
 */
const LOG_PATH = join(tmpdir(), 'dsh-virtual-desktop.log')

function logLine(message) {
  try {
    if (existsSync(LOG_PATH) && statSync(LOG_PATH).size > 200000) writeFileSync(LOG_PATH, '')
    appendFileSync(LOG_PATH, new Date().toISOString() + ' ' + message + '\n')
  } catch {}
}

/**
 * Prefer the absolute PowerShell path: an Electron child process does not
 * always inherit a PATH that contains System32\WindowsPowerShell\v1.0.
 */
function resolvePsExecutable(requested) {
  if (typeof requested === 'string' && requested.length > 0 && requested !== 'powershell.exe') return requested
  const root = process.env.SystemRoot ?? process.env.windir ?? 'C:\\Windows'
  const candidate = join(root, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
  try {
    if (existsSync(candidate)) return candidate
  } catch {}
  return requested ?? 'powershell.exe'
}

/* --------------------------------------------------------------- config */

/**
 * A deployment-safe schema descriptor. The host is expected to provide a
 * Standard-Schema implementation for Cordis config; when no schema package is
 * resolvable (this source is shipped dependency-free), this equivalent
 * minimal descriptor keeps defaults inside the schema instead of hard-coded
 * in the implementation. Every deployment-varying value is a field here.
 */
function field(type, defaultValue, min, max) {
  return { type, default: defaultValue, min, max }
}

function objectSchema(fields) {
  const names = Object.keys(fields)
  const defaults = () => {
    const out = {}
    for (const key of names) out[key] = fields[key].default
    return out
  }
  return {
    type: 'object',
    fields,
    defaults,
    '~standard': {
      version: 1,
      vendor: 'dsh-virtual-desktop',
      validate(value) {
        const input = value === undefined || value === null ? {} : value
        if (typeof input !== 'object' || Array.isArray(input)) {
          return { issues: [{ message: 'config must be an object' }] }
        }
        const out = {}
        for (const key of names) {
          const spec = fields[key]
          const given = input[key] === undefined ? spec.default : input[key]
          if (spec.type === 'number') {
            if (typeof given !== 'number' || !Number.isFinite(given)) {
              return { issues: [{ path: [key], message: 'must be a finite number' }] }
            }
            out[key] = Math.max(spec.min, Math.min(spec.max, given))
          } else if (spec.type === 'boolean') {
            if (typeof given !== 'boolean') return { issues: [{ path: [key], message: 'must be boolean' }] }
            out[key] = given
          } else if (spec.type === 'string') {
            if (typeof given !== 'string') return { issues: [{ path: [key], message: 'must be a string' }] }
            out[key] = given
          }
        }
        return { value: out }
      },
    },
  }
}

export const Config = objectSchema({
  captureIntervalMs: field('number', 60, 16, 2000),
  captureQuality: field('number', 85, 20, 100),
  captureScale: field('number', 0.5, 0.25, 1),
  captureMode: field('string', 'hybrid', 0, 0),
  /* Retired with the hand-painted desktop. Empty = the local mirror only; the
     real second desktop is the sandbox session, not a CreateDesktop object. */
  desktopObjectName: field('string', '', 0, 0),
  captureTimeoutMs: field('number', 5000, 500, 30000),
  captureIdleMs: field('number', 30000, 5000, 600000),
  inputCommandTimeoutMs: field('number', 5000, 500, 30000),
  /* Sized for the real desktop-2 view: at 420x262 a 1920x1080 desktop shrinks to
     a thumbnail you cannot aim at. 880x500 keeps text legible and still leaves
     most of the screen for whatever the user is doing on desktop 1. */
  panelWidth: field('number', 1120, 200, 2400),
  panelHeight: field('number', 640, 140, 1600),
  minPanelWidth: field('number', 240, 160, 1200),
  minPanelHeight: field('number', 150, 100, 900),
  maxPanelWidthRatio: field('number', 0.9, 0.3, 1),
  maxPanelHeightRatio: field('number', 0.9, 0.3, 1),
  panelRight: field('number', 20, 0, 400),
  panelBottom: field('number', 104, 0, 400),
  areaGate: field('number', 0.25, 0.05, 1),
  statusIntervalMs: field('number', 1000, 250, 10000),
  dotOffset: field('number', 18, 8, 48),
  dotSize: field('number', 12, 6, 24),
  dotRight: field('number', 96, 24, 400),
  dotTop: field('number', 56, 0, 400),
  maxBodyBytes: field('number', 65536, 1024, 1048576),
  inputQueueMax: field('number', 32, 1, 256),
  psExecutable: field('string', 'powershell.exe', 0, 0),
  psExecutionPolicy: field('string', 'Bypass', 0, 0),
  aiEnabled: field('boolean', false, 0, 0),
  fullscreenEnabled: field('boolean', true, 0, 0),
  loopbackOnly: field('boolean', true, 0, 0),
  /* Second desktop: guest session (Windows Sandbox / VM) channel. */
  guestEnabled: field('boolean', true, 0, 0),
  /* Which desktop the panel shows.
     'monitor' = a real extended display of THIS Windows session (Parsec VDD):
                 same disk, same account, same shell, real taskbar. This is the
                 "second screen of my own PC" the panel is supposed to be.
     'sandbox' = an isolated Windows Sandbox session: a different OS image with
                 mapped folders, which is NOT the user's own desktop. */
  backend: field('string', 'monitor', 0, 0),
  /* 720p is the sweet spot here: the capture is scaled on the CPU, so a 1080p
     picture cost more than it showed. The height follows the display ratio. */
  monitorWidth: field('number', 1280, 640, 3840),
  monitorFps: field('number', 30, 5, 60),
  /* A full 1080p picture at 82 looked soft once the viewer scaled it up to the
     whole screen, so the real display is shipped at 90. Localhost has the
     bandwidth; the encoder is still the bottleneck, not the socket. */
  monitorQuality: field('number', 74, 10, 100),
  monitorLaunchOnStart: field('boolean', true, 0, 0),
  guestPort: field('number', 47650, 1024, 65535),
  // The sandbox reaches the host through its NAT gateway, so 127.0.0.1 is not
  // enough; binding all interfaces is required, and the channel only carries
  // guest-session input, never host input.
  guestBindAll: field('boolean', true, 0, 0),
  guestMemoryMB: field('number', 3072, 512, 32768),
  guestFps: field('number', 12, 1, 60),
  /* JPEG quality for the guest picture. 55 was fine for a thumbnail and visibly
     mushy once the panel fills a 1080p screen; 85 costs ~2x bytes on localhost. */
  guestQuality: field('number', 85, 10, 100),
  // 'run' launches a program inside the guest. Harmless in a sandbox, but the
  // same agent can be pointed at the local desktop for debugging, so it is
  // opt-in.
  guestAllowExec: field('boolean', false, 0, 0),
  // Only for debugging the channel on the local machine: when false (the
  // default) an agent connecting from 127.0.0.1 is refused, so nothing the
  // panel does can ever reach the desktop the user is working on.
  guestAllowLocalDebug: field('boolean', false, 0, 0),
  guestIdleMs: field('number', 20000, 2000, 600000),
  /* Human input aimed at the *local mirror* (no second desktop attached) is off
     by default. The mirror shows the user's own screen, so "clicking inside the
     picture" means SendInput on their real pointer — the mouse then jumps across
     the screen they are actually using. That is never what "second desktop" should
     do, so it is opt-in for anyone who really wants remote control of this PC. */
  localInputEnabled: field('boolean', false, 0, 0),
})

function resolveConfig(given) {
  const result = Config['~standard'].validate(given)
  if (result.issues !== undefined) {
    throw new Error('dsh-virtual-desktop: invalid config: ' + result.issues.map((i) => i.message).join(', '))
  }
  return result.value
}

/* ------------------------------------------------------------ utilities */

const isDesktop = () => /DeepSeek[ -]?Harness/i.test(process.execPath)

function json(res, code, body) {
  res.writeHead(code, {
    'content-type': 'application/json; charset=utf-8',
    'cache-control': 'no-store',
  })
  res.end(JSON.stringify(body))
}

function isLoopback(address) {
  return address === '127.0.0.1' || address === '::1' || address === '::ffff:127.0.0.1'
}

function readBody(req, maxBytes) {
  return new Promise((resolve, reject) => {
    const chunks = []
    let size = 0
    let failed = false
    req.on('data', (chunk) => {
      if (failed) return
      size += chunk.length
      if (size > maxBytes) {
        failed = true
        reject(new Error('body-too-large'))
        req.destroy()
        return
      }
      chunks.push(chunk)
    })
    req.on('end', () => {
      if (failed) return
      const text = Buffer.concat(chunks).toString('utf8').trim()
      if (text === '') {
        resolve({})
        return
      }
      try {
        const value = JSON.parse(text)
        resolve(value !== null && typeof value === 'object' && !Array.isArray(value) ? value : {})
      } catch {
        reject(new Error('bad-request'))
      }
    })
    req.on('error', (error) => {
      if (!failed) {
        failed = true
        reject(error)
      }
    })
  })
}

function disposeOne(resource) {
  if (typeof resource === 'function') {
    try { resource() } catch {}
    return
  }
  if (resource !== null && typeof resource === 'object' && typeof resource.dispose === 'function') {
    try { resource.dispose() } catch {}
  }
}

function waitForExit(child, limitMs) {
  if (child === null) return Promise.resolve()
  if (child.exitCode !== null || child.signalCode !== null) return Promise.resolve()
  return new Promise((resolve) => {
    let done = false
    const finish = () => {
      if (done) return
      done = true
      clearTimeout(timer)
      child.removeListener('exit', finish)
      resolve()
    }
    const timer = setTimeout(finish, limitMs)
    child.once('exit', finish)
  })
}

function psArgs(script, extra) {
  return ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', join(here, script), ...extra]
}

/* ------------------------------------------------------------------ apply */

export const name = 'dsh-virtual-desktop'
export const inject = ['webServer', 'tools']

export function apply(ctx, rawConfig) {
  const cfg = resolveConfig(rawConfig)

  const session = {
    uiState: 'floating',
    prevState: 'floating',
    openRequest: 0,
    areaRatio: 0,
    gateOpen: false,
    aiEnabled: false,
    controller: 'human',
    seq: 0,
    disposed: false,
    interrupt: { reason: null, seq: 0, at: null },
    capture: {
      child: null, frame: null, seq: 0, at: 0, connected: false, error: null,
      lastHit: 0, screen: { w: 0, h: 0, dpiScale: 1 }, waiters: [], buffer: '',
      restarts: 0, restartTimer: null, streams: new Set(),
    },
    fullscreen: { child: null, mode: null, error: null, ready: [], buffer: '' },
    vd: { action: null, ok: null, error: null, at: 0 },
    desk2: null,
    inputChain: Promise.resolve(),
    generation: 0,
    activeInput: null,
  }

  /* ------------------------------------------------ second desktop channel */

  const GUEST_BOUNDARY = 'dshvdg'

  // When a guest session is attached its frames replace the local mirror in
  // /stream and /frame, so the client keeps one image source and needs no
  // knowledge of which backend produced the pixels.
  /* The extended display of this very Windows session. `vdd` is the process
     that plugs it in (Parsec VDD, pinged to keep it alive), `agent` the process
     that streams it back and injects input. Both are optional: with backend
     'sandbox' they stay null and the sandbox session takes over. */
  const monitor = session.monitor = {
    vdd: null,
    agent: null,
    icons: null,
    ready: false,
    error: null,
    logFile: join(tmpdir(), 'dsh-vd-monitor.log'),
    timer: null,
    retry: null,
    restarts: 0,
  }

  const guest = createGuestLink({
    port: cfg.guestPort,
    bindAll: cfg.guestBindAll,
    pluginDir: here,
    sandboxScript: join(here, 'sandbox.ps1'),
    psExecutable: resolvePsExecutable(cfg.psExecutable),
    memoryMB: cfg.guestMemoryMB,
    fps: cfg.guestFps,
    quality: cfg.guestQuality,
    commandTimeoutMs: cfg.inputCommandTimeoutMs,
    log: logLine,
    boundary: GUEST_BOUNDARY,
    /* The monitor backend dials in from 127.0.0.1 on purpose: it is this PC's
       own second display, not a foreign session. */
    allowLoopback: cfg.backend === 'monitor' ? true : cfg.guestAllowLocalDebug,
    allowRemote: cfg.backend !== 'monitor',
    /* Accept a guest connection only while a second desktop is actually
       expected. Without this, any process on this PC can dial in — and the panel
       would then present the user's own desktop as the "second desktop". */
    guestExpected: () => (cfg.backend === 'monitor' ? monitor.vdd !== null : guest.state.sandboxRunning === true),
  })
  session.guest = guest

  /* ------------------------------------------- second-monitor backend */

  function monitorLog(line) {
    try {
      if (existsSync(monitor.logFile) && statSync(monitor.logFile).size > 200000) writeFileSync(monitor.logFile, '')
    } catch {}
    try { appendFileSync(monitor.logFile, new Date().toISOString() + ' ' + line + '\n') } catch {}
  }

  function killStaleMonitorHelpers() {
    // The virtual monitor is now INTENDED TO PERSIST across DSH restarts:
    // unplugging/replugging it is what makes the whole screen rescale on every
    // DSH launch (handoff doc §1.9). Never taskkill vddhost.exe here.
    // Only the per-session agent and icon layer are stale-prone — kill those,
    // they are cheap to respawn and must be "one agent, one icon layer".
    for (const image of ['local-agent.exe', 'deskicons.exe']) {
      try { spawnSync('taskkill', ['/F', '/IM', image], { windowsHide: true, stdio: 'ignore' }) } catch {}
    }
  }

  /* Windows only paints desktop icons on the primary monitor, so the virtual
     screen came up as a bare wallpaper. This layer draws the real Desktop items
     on it (double-click runs them). It is a normal window pushed to the bottom
     of the z-order, so real windows still sit above it. */
  function spawnIconLayer() {
    if (session.disposed || cfg.backend !== 'monitor') return
    if (monitor.icons !== null) return
    const exe = join(here, 'tools', 'vdd', 'deskicons.exe')
    if (!existsSync(exe)) return
    try {
      const child = spawn(exe, [], { windowsHide: true, stdio: 'ignore' })
      monitor.icons = child
      monitorLog('icons spawned pid=' + child.pid)
      child.on('exit', (code) => {
        if (monitor.icons !== child) return
        monitor.icons = null
        monitorLog('icons exit code=' + code)
      })
    } catch (error) {
      monitorLog('icons spawn failed: ' + String(error?.message ?? error))
    }
  }

  function spawnMonitorAgent() {
    if (session.disposed || cfg.backend !== 'monitor') return
    const exe = join(here, 'agent', 'local-agent.exe')
    if (!existsSync(exe)) {
      monitor.error = 'agent-missing'
      monitorLog('local-agent.exe missing at ' + exe)
      return
    }
    try {
      const child = spawn(exe, [
        '--port', String(cfg.guestPort),
        '--width', String(cfg.monitorWidth),
        '--fps', String(cfg.monitorFps),
        '--quality', String(cfg.monitorQuality),
      ], { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
      monitor.agent = child
      monitor.error = null
      child.stdout.setEncoding('utf8')
      child.stdout.on('data', (d) => monitorLog('agent: ' + String(d).trim()))
      child.stderr.setEncoding('utf8')
      child.stderr.on('data', (d) => monitorLog('agent! ' + String(d).trim().slice(0, 400)))
      child.on('exit', (code) => {
        if (monitor.agent !== child) return
        monitor.agent = null
        monitor.ready = false
        monitorLog('agent exit code=' + code)
        if (!session.disposed) scheduleMonitorRetry(1000)
      })
      monitorLog('agent spawned pid=' + child.pid)
    } catch (error) {
      monitor.error = String(error?.message ?? error)
      monitorLog('agent spawn failed: ' + monitor.error)
      scheduleMonitorRetry(2000)
    }
  }

  function scheduleMonitorRetry(delay) {
    if (session.disposed || cfg.backend !== 'monitor') return
    if (monitor.retry !== null) return
    monitor.retry = setTimeout(() => {
      monitor.retry = null
      if (session.disposed) return
      monitor.restarts += 1
      // The display process is the floor: if it died, everything above it has to
      // be rebuilt, agent included.
      if (monitor.vdd === null) startMonitorBackend()
      else spawnMonitorAgent()
    }, delay)
    if (typeof monitor.retry.unref === 'function') monitor.retry.unref()
  }

  function startMonitorBackend() {
    if (session.disposed || cfg.backend !== 'monitor') return
    if (monitor.vdd !== null) return
    const vddExe = join(here, 'tools', 'vdd', 'vddhost.exe')
    if (!existsSync(vddExe)) {
      monitor.error = 'vdd-helper-missing'
      monitorLog('vddhost.exe missing at ' + vddExe)
      return
    }
    killStaleMonitorHelpers()
    // The unplug is asynchronous; give Windows a beat before plugging the new
    // display, otherwise both survive and the desktop lands on DISPLAY3.
    setTimeout(() => {
      if (session.disposed) return
      // A previous DSH session may have left the persistent vddhost running.
      // Its keepalive loop owns the existing virtual display; spawning another
      // one would ADD a second monitor and trigger the rescale again. Adopt it
      // instead of starting a new one.
      try {
        const probe = spawnSync('tasklist', ['/FI', 'IMAGENAME eq vddhost.exe', '/FO', 'CSV', '/NH'], {
          encoding: 'utf8', windowsHide: true,
        })
        if (typeof probe.stdout === 'string' && /vddhost\.exe/i.test(probe.stdout)) {
          monitorLog('vddhost already running; adopting persistent display')
          monitor.restarted = true
          monitor.timer = setTimeout(() => {
            spawnMonitorAgent()
            spawnIconLayer()
          }, 2500)
          return
        }
      } catch {}
      try {
        const child = spawn(vddExe, ['run', '1'], { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
        monitor.vdd = child
        monitorLog('vdd spawned pid=' + child.pid)
        child.stdout.setEncoding('utf8')
        child.stdout.on('data', (d) => monitorLog('vdd: ' + String(d).trim()))
        child.stderr.setEncoding('utf8')
        child.stderr.on('data', (d) => monitorLog('vdd! ' + String(d).trim().slice(0, 400)))
        child.on('exit', (code) => {
          if (monitor.vdd !== child) return
          monitor.vdd = null
          monitor.ready = false
          monitorLog('vdd exit code=' + code)
          if (!session.disposed) scheduleMonitorRetry(1500)
        })
        // The monitor needs a moment to appear before an agent can find it.
        monitor.timer = setTimeout(() => {
          spawnMonitorAgent()
          spawnIconLayer()
        }, 2500)
      } catch (error) {
        monitor.error = String(error?.message ?? error)
        monitorLog('vdd spawn failed: ' + monitor.error)
        scheduleMonitorRetry(2000)
      }
    }, 900)
  }

  function stopMonitorBackend() {
    if (monitor.timer !== null) { clearTimeout(monitor.timer); monitor.timer = null }
    if (monitor.retry !== null) { clearTimeout(monitor.retry); monitor.retry = null }
    // Leave `vdd` (the virtual display) ALIVE on purpose: the handoff doc §1.9
    // requires the monitor to persist, otherwise Windows replugs a display on
    // every DSH start and the whole screen rescales. Only stop the per-session
    // agent + icon layer; the keepalive child survives process exit.
    for (const key of ['agent', 'icons']) {
      const child = monitor[key]
      monitor[key] = null
      if (child !== null) { try { child.kill() } catch {} }
    }
    // taskkill covers a spawn that lost its handle (agent/icons only; vddhost
    // is deliberately excluded — see killStaleMonitorHelpers).
    killStaleMonitorHelpers()
    monitor.ready = false
  }


  /* Loopback HTTP base for the native window. DSH binds an ephemeral port per run,
     so it is read from the server at spawn time rather than hard-coded; the object
     shape is logged once because guessing it silently yielded a window with no
     picture, which costs far more debugging time than one extra log line. */
  try { logLine('webServer keys: ' + Object.keys(ctx.webServer ?? {}).join(',')) } catch {}

  function apiBaseUrl() {
    const ws = ctx.webServer
    const guesses = [
      () => ws?.listenedPort,
      () => ws?.server?.address?.()?.port,
      () => (typeof ws?.address === 'function' ? ws.address()?.port : undefined),
      () => ws?.httpServer?.address?.()?.port,
      () => ws?.port,
    ]
    for (const guess of guesses) {
      let port
      try { port = guess() } catch { continue }
      if (typeof port === 'number' && port > 0) return 'http://127.0.0.1:' + port
    }
    return null
  }

  function guestIsLive() {
    if (!cfg.guestEnabled) return false
    const s = guest.state
    if (!s.connected || !s.frame) return false
    const fresh = Date.now() - s.frameAt
    return fresh < Math.max(3000, cfg.guestIdleMs)
  }

  /* ----------------------------------------------------------- capture */

  function resolveFrameWaiters() {
    const waiters = session.capture.waiters.splice(0)
    for (const waiter of waiters) {
      clearTimeout(waiter.timer)
      waiter.resolve(session.capture.frame)
    }
  }

  function failFrameWaiters(reason) {
    const waiters = session.capture.waiters.splice(0)
    for (const waiter of waiters) {
      clearTimeout(waiter.timer)
      waiter.reject(new Error(reason))
    }
  }

  const STREAM_BOUNDARY = 'dshvd'

  // Pushes the newest frame into every open MJPEG response. This lives at apply
  // scope on purpose: the frame decoder runs inside startCapture(), so a
  // definition nested in registerRoutes() is unreachable from there and every
  // frame throws a ReferenceError (which the decoder's catch turns into
  // "frame-decode-failed", leaving the stream silently empty).
  function publishStreamFrame() {
    const frame = session.capture.frame
    if (frame === null) return
    // An open stream is itself demand: without this the idle watchdog would
    // kill the helper 30s into a perfectly healthy stream.
    if (session.capture.streams.size > 0) session.capture.lastHit = Date.now()
    const head = Buffer.from(
      '--' + STREAM_BOUNDARY + '\r\nContent-Type: image/jpeg\r\nContent-Length: ' + frame.length + '\r\n\r\n',
      'ascii',
    )
    for (const res of session.capture.streams) {
      try {
        res.write(head)
        res.write(frame)
        res.write('\r\n')
      } catch {
        session.capture.streams.delete(res)
      }
    }
  }

  function startCapture() {
    if (session.disposed || session.capture.child !== null) return
    session.capture.error = null
    try {
      const psExe = resolvePsExecutable(cfg.psExecutable)
      const captureArgs = psArgs('capture.ps1', [
        '-IntervalMs', String(cfg.captureIntervalMs),
        '-Quality', String(cfg.captureQuality),
        '-Scale', String(cfg.captureScale),
        '-Mode', String(cfg.captureMode),
        // No desktop name: the local mirror is just a fallback picture now.
        '-DesktopName', '',
      ])
      logLine('spawn capture: ' + psExe + ' ' + captureArgs.join(' '))
      const child = spawn(psExe, captureArgs, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
      session.capture.child = child
      session.capture.buffer = ''
      child.stdout.setEncoding('utf8')
      child.stdout.on('data', (chunk) => {
        session.capture.buffer += chunk
        let cut = session.capture.buffer.indexOf('\n')
        while (cut >= 0) {
          const line = session.capture.buffer.slice(0, cut).trim()
          session.capture.buffer = session.capture.buffer.slice(cut + 1)
          cut = session.capture.buffer.indexOf('\n')
          if (line.startsWith('DATA:')) {
            try {
              session.capture.frame = Buffer.from(line.slice(5), 'base64')
              if (session.capture.frame.length === 0) throw new Error('empty frame')
              session.capture.seq += 1
              session.capture.at = Date.now()
              session.capture.connected = true
              session.capture.error = null
              session.capture.restarts = 0
              resolveFrameWaiters()
              publishStreamFrame()
              if (session.capture.seq === 1) logLine('first frame bytes=' + session.capture.frame.length)
            } catch {
              session.capture.error = 'frame-decode-failed'
            }
          } else if (line.startsWith('SIZE:')) {
            const parts = line.slice(5).split(' ')
            if (parts.length >= 3) {
              session.capture.screen = {
                w: Number(parts[0]) || 0,
                h: Number(parts[1]) || 0,
                dpiScale: Number(parts[2]) || 1,
              }
            }
          } else if (line.startsWith('ERR:')) {
            session.capture.error = line.slice(4)
            session.capture.connected = false
            logLine('helper ERR: ' + session.capture.error)
            failFrameWaiters(session.capture.error)
          }
        }
      })
      child.stderr.setEncoding('utf8')
      child.stderr.on('data', (chunk) => {
        const text = String(chunk).trim()
        if (text.length > 0) logLine('helper stderr: ' + text.slice(0, 600))
      })
      const markOffline = () => {
        if (session.capture.child !== child) return
        session.capture.child = null
        session.capture.connected = false
        session.capture.error = session.capture.error ?? 'agent-offline'
        logLine('capture offline: ' + session.capture.error)
        failFrameWaiters('agent-offline')
        restartCaptureSoon()
      }
      child.on('exit', (code) => {
        logLine('capture exit code=' + code)
        markOffline()
      })
      child.on('error', (error) => {
        session.capture.error = String(error?.message ?? error)
        logLine('capture spawn error: ' + session.capture.error)
        markOffline()
      })
    } catch (error) {
      session.capture.error = String(error?.message ?? error)
      logLine('capture start failed: ' + session.capture.error)
      restartCaptureSoon()
    }
  }

  // A capture helper can die for transient reasons (screen lock, DPI change,
  // Electron restart). Retry with a capped backoff instead of leaving the panel
  // stuck on the "unavailable" placeholder forever.
  function restartCaptureSoon() {
    if (session.disposed) return
    if (session.capture.restartTimer !== null) return
    const delay = Math.min(8000, 500 * 2 ** Math.min(4, session.capture.restarts))
    session.capture.restarts += 1
    session.capture.restartTimer = setTimeout(() => {
      session.capture.restartTimer = null
      if (session.disposed) return
      startCapture()
    }, delay)
    if (typeof session.capture.restartTimer.unref === 'function') session.capture.restartTimer.unref()
  }

  function stopCapture() {
    if (session.capture.restartTimer !== null) {
      clearTimeout(session.capture.restartTimer)
      session.capture.restartTimer = null
    }
    for (const res of session.capture.streams) {
      try { res.end() } catch {}
    }
    session.capture.streams.clear()
    const child = session.capture.child
    session.capture.child = null
    session.capture.connected = false
    session.capture.frame = null
    failFrameWaiters('agent-offline')
    if (child === null) return Promise.resolve()
    try { child.kill() } catch {}
    return waitForExit(child, cfg.inputCommandTimeoutMs)
  }

  /**
   * Real virtual-desktop switching. The helper only uses the shell's own
   * shortcuts plus the DOCUMENTED IVirtualDesktopManager COM interface, and it
   * verifies every switch before reporting success — a failed switch is an
   * error, never a pretence.
   */
  function runVd(action) {
    return new Promise((resolve) => {
      const args = psArgs('virtualdesktop.ps1', ['-Action', action])
      logLine('spawn vd: ' + action)
      let child
      try {
        child = spawn(resolvePsExecutable(cfg.psExecutable), args, {
          windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'],
        })
      } catch (error) {
        session.vd = { action, ok: false, error: String(error?.message ?? error), at: Date.now() }
        return resolve({ ok: false, error: String(error?.message ?? error) })
      }
      let buffer = ''
      const timer = setTimeout(() => {
        try { child.kill() } catch {}
      }, 30000)
      child.stdout.setEncoding('utf8')
      child.stdout.on('data', (chunk) => {
        buffer += chunk
        // Helper diagnostics (ERR: lines) must reach the log: a silent crash
        // surfaced only as "vd-failed" and could not be debugged at all.
        for (const raw of String(chunk).split('\n')) {
          const line = raw.trim()
          if (line.startsWith('ERR:')) logLine('vd helper error: ' + line.slice(4))
        }
      })
      child.stderr.setEncoding('utf8')
      child.stderr.on('data', (chunk) => {
        const text = String(chunk).trim()
        if (text.length > 0) logLine('vd stderr: ' + text.slice(0, 300))
      })
      child.on('error', (error) => {
        clearTimeout(timer)
        const message = String(error?.message ?? error)
        session.vd = { action, ok: false, error: message, at: Date.now() }
        resolve({ ok: false, error: message })
      })
      child.on('exit', (code) => {
        clearTimeout(timer)
        const line = buffer.split('\n').map((s) => s.trim()).find((s) => s.startsWith('JSON:'))
        let parsed = null
        if (line !== undefined) {
          try { parsed = JSON.parse(line.slice(5)) } catch {}
        }
        const result = parsed ?? { ok: false, error: code === 0 ? 'no-json' : 'vd-failed' }
        session.vd = {
          action,
          ok: result.ok === true,
          error: result.ok === true ? null : String(result.error ?? 'vd-failed'),
          at: Date.now(),
        }
        logLine('vd ' + action + ' -> ' + JSON.stringify(result))
        resolve(result)
      })
    })
  }

  function waitForFrame() {
    if (session.capture.frame !== null && Date.now() - session.capture.at < cfg.captureTimeoutMs * 2) {
      return Promise.resolve(session.capture.frame)
    }
    return new Promise((resolve, reject) => {
      const waiter = { resolve, reject, timer: 0 }
      waiter.timer = setTimeout(() => {
        const index = session.capture.waiters.indexOf(waiter)
        if (index >= 0) session.capture.waiters.splice(index, 1)
        reject(new Error(session.capture.error ?? 'capture-timeout'))
      }, cfg.captureTimeoutMs)
      session.capture.waiters.push(waiter)
      startCapture()
    })
  }

  /* -------------------------------------------------------- fullscreen */

  function resolveFullscreenReady(value) {
    const ready = session.fullscreen.ready.splice(0)
    for (const item of ready) {
      clearTimeout(item.timer)
      item.resolve(value)
    }
  }

  function startFullscreen() {
    if (session.disposed) return Promise.resolve({ mode: null, error: 'disposed' })
    if (session.fullscreen.child !== null && session.fullscreen.mode === 'window') {
      return Promise.resolve({ mode: 'window' })
    }
    if (!cfg.fullscreenEnabled) return Promise.resolve({ mode: null, error: 'disabled' })
    /* Fullscreen shows whatever the panel is currently receiving. While the
       picture is the local mirror, a big window that captures the host screen
       captures *itself*, so the view nests infinitely — the "Droste" effect the
       user reported. A real second desktop is fine: its frames are composed from
       that desktop's own windows, so the viewer never appears in its own feed. */
    const onSecondDesktop = guestIsLive() || desk2Surface().active === true
    if (!onSecondDesktop) {
      logLine('fullscreen refused: local mirror only (would self-capture)')
      return Promise.resolve({ mode: null, error: 'no-second-desktop' })
    }
    const apiBase = apiBaseUrl()
    if (apiBase === null) {
      // Without the loopback base the window has nothing to pull frames from.
      // Reporting it beats spawning a window that shows a permanent "no picture".
      logLine('fullscreen refused: loopback api port not detected')
      return Promise.resolve({ mode: null, error: 'no-api-port' })
    }
    try {
      const child = spawn(resolvePsExecutable(cfg.psExecutable), psArgs('fullscreen.ps1', [
        '-ApiBase', apiBase + '/dsh-virtual-desktop',
        '-IntervalMs', String(Math.max(33, Math.floor(cfg.captureIntervalMs / 2))),
      ]), { windowsHide: false, stdio: ['pipe', 'pipe', 'pipe'] })
      logLine('spawn fullscreen (titled window) ' + apiBase)
      session.fullscreen.child = child
      session.fullscreen.error = null
      session.fullscreen.buffer = ''
      child.stdout.setEncoding('utf8')
      child.stdout.on('data', (chunk) => {
        session.fullscreen.buffer += chunk
        let cut = session.fullscreen.buffer.indexOf('\n')
        while (cut >= 0) {
          const line = session.fullscreen.buffer.slice(0, cut).trim()
          session.fullscreen.buffer = session.fullscreen.buffer.slice(cut + 1)
          cut = session.fullscreen.buffer.indexOf('\n')
          if (line === 'READY') {
            session.fullscreen.mode = 'window'
            resolveFullscreenReady({ mode: 'window' })
          } else if (line === 'CLOSED') {
            session.fullscreen.mode = null
            session.fullscreen.child = null
            resolveFullscreenReady({ mode: null, error: 'closed' })
          } else if (line.startsWith('ERR:')) {
            session.fullscreen.error = line.slice(4)
            session.fullscreen.mode = null
            resolveFullscreenReady({ mode: null, error: session.fullscreen.error })
          }
        }
      })
      child.stderr.resume()
      child.on('exit', () => {
        if (session.fullscreen.child !== child) return
        session.fullscreen.child = null
        session.fullscreen.mode = null
        resolveFullscreenReady({ mode: null, error: session.fullscreen.error ?? 'closed' })
      })
      child.on('error', (error) => {
        session.fullscreen.error = String(error?.message ?? error)
        resolveFullscreenReady({ mode: null, error: session.fullscreen.error })
      })
      return new Promise((resolve) => {
        const item = { resolve, timer: 0 }
        item.timer = setTimeout(() => {
          const index = session.fullscreen.ready.indexOf(item)
          if (index >= 0) session.fullscreen.ready.splice(index, 1)
          resolve({ mode: null, error: 'fullscreen-timeout' })
          try { child.kill() } catch {}
        }, cfg.inputCommandTimeoutMs)
        session.fullscreen.ready.push(item)
      })
    } catch (error) {
      return Promise.resolve({ mode: null, error: String(error?.message ?? error) })
    }
  }

  function stopFullscreen() {
    const child = session.fullscreen.child
    session.fullscreen.child = null
    session.fullscreen.mode = null
    resolveFullscreenReady({ mode: null })
    if (child === null) return Promise.resolve()
    try { child.kill() } catch {}
    return waitForExit(child, cfg.inputCommandTimeoutMs)
  }

  /* ------------------------------------------------------------- input */

  function interrupt(reason, seq) {
    session.generation += 1
    session.controller = 'human'
    session.interrupt = { reason, seq: typeof seq === 'number' ? seq : session.seq, at: new Date().toISOString() }
    const child = session.activeInput
    session.activeInput = null
    if (child !== null) {
      try { child.kill() } catch {}
    }
  }

  function runInput(args, generation) {
    return new Promise((resolve) => {
      let child = null
      let settled = false
      let output = ''
      const finish = (value) => {
        if (settled) return
        settled = true
        clearTimeout(timer)
        session.activeInput = null
        resolve(value)
      }
      const timer = setTimeout(() => {
        if (child !== null) {
          try { child.kill() } catch {}
        }
        finish({ ok: false, error: 'input-timeout' })
      }, cfg.inputCommandTimeoutMs)
      try {
        child = spawn(resolvePsExecutable(cfg.psExecutable), psArgs('input.ps1', args), {
          windowsHide: true,
          stdio: ['ignore', 'pipe', 'pipe'],
        })
        session.activeInput = child
        child.stdout.setEncoding('utf8')
        child.stdout.on('data', (chunk) => { output += chunk })
        child.stderr.resume()
        child.on('error', (error) => finish({ ok: false, error: String(error?.message ?? error) }))
        child.on('exit', (code) => {
          if (generation !== session.generation) {
            finish({ ok: false, error: 'interrupted' })
            return
          }
          if (code !== 0) {
            finish({ ok: false, error: 'input-helper-failed' })
            return
          }
          try {
            const at = output.trim().split('\n').filter((line) => line.startsWith('{')).pop()
            const parsed = at === undefined ? null : JSON.parse(at)
            finish(parsed !== null && parsed.ok === true ? { ok: true } : { ok: false, error: parsed?.error ?? 'input-helper-failed' })
          } catch {
            finish({ ok: false, error: 'input-helper-format' })
          }
        })
      } catch (error) {
        finish({ ok: false, error: String(error?.message ?? error) })
      }
    })
  }

  function enqueueInput(args) {
    const generation = session.generation
    const ticket = { generation, args }
    session.inputChain = session.inputChain.then(async () => {
      if (generation !== session.generation || session.disposed) {
        return { ok: false, error: 'interrupted' }
      }
      const outcome = await runInput(ticket.args, generation)
      if (generation !== session.generation) return { ok: false, error: 'interrupted' }
      return outcome
    })
    return session.inputChain
  }

  function inputArgs(body) {
    const type = body.type
    const args = ['-Mode', type]
    const number = (value) => (typeof value === 'number' && Number.isFinite(value) ? String(value) : '0')
    if (type === 'move' || type === 'click' || type === 'scroll') {
      args.push('-X', number(body.x), '-Y', number(body.y))
    }
    if (type === 'click') {
      args.push('-Button', ['left', 'right', 'middle'].includes(body.button) ? body.button : 'left')
      args.push('-Clicks', String(Math.max(1, Math.min(5, Math.floor(Number(body.clicks) || 1)))))
    }
    if (type === 'scroll') {
      args.push('-DeltaX', number(body.deltaX), '-DeltaY', number(body.deltaY))
    }
    if (type === 'key') {
      const keys = Array.isArray(body.keys) ? body.keys.filter((key) => typeof key === 'string').slice(0, 8) : []
      args.push('-Keys', keys.join(','))
    }
    return args
  }

  // Same client request, expressed in the guest protocol. Coordinates are already
  // normalized 0..1 by the client, which is exactly what the agent expects, so no
  // screen metrics are needed here.
  function guestArgs(body) {
    const num = (value) => (typeof value === 'number' && Number.isFinite(value) ? value : 0)
    switch (body.type) {
      /* Posted mouse messages: the target window is hit-tested on the other
         screen and receives WM_*BUTTON* directly. This is the only path that
         leaves the user's own pointer alone, which is what "my mouse and the
         agent's mouse are two different mice" requires. */
      case 'post':
        return {
          cmd: 'post',
          action: ['click', 'rclick', 'dblclick', 'down', 'up', 'move', 'wheel'].includes(body.action) ? body.action : 'click',
          x: num(body.x),
          y: num(body.y),
          delta: num(body.delta),
        }
      case 'postdrag':
        return {
          cmd: 'postdrag',
          x1: num(body.x1), y1: num(body.y1), x2: num(body.x2), y2: num(body.y2),
        }
      case 'move':
        return { cmd: 'move', x: num(body.x), y: num(body.y), actor: body.source === 'ai' ? 'ai' : 'human' }
      case 'down':
      case 'up':
        /* Coordinates travel with the press: on the monitor backend the pointer
           has to be put on the target before the button goes down, and after a
           human click it is returned to where the user's hand left it. A sandbox
           agent ignores both fields and keeps using its own tracked cursor. */
        return {
          cmd: body.type,
          button: ['left', 'right', 'middle'].includes(body.button) ? body.button : 'left',
          x: num(body.x),
          y: num(body.y),
          actor: body.source === 'ai' ? 'ai' : 'human',
          restore: body.source === 'human',
        }
      case 'click':
        return {
          cmd: 'click',
          x: num(body.x),
          y: num(body.y),
          button: ['left', 'right', 'middle'].includes(body.button) ? body.button : 'left',
          clicks: Math.max(1, Math.min(3, Math.floor(Number(body.clicks) || 1))),
          actor: body.source === 'ai' ? 'ai' : 'human',
          /* One atomic round trip: put the pointer on the target, press, release
             and put it back inside the agent. Without this the pointer stayed on
             the second screen after a tap, which is the "my mouse turned into
             another mouse" the user sees. A right click is the exception: it
             opens a menu, and a menu closes the instant the pointer moves, so
             restoring 20 ms later meant the menu was never seen at all. */
          restore: body.source === 'human' && body.button !== 'right',
        }
      case 'scroll':
        return { cmd: 'scroll', x: num(body.x), y: num(body.y), delta: num(body.deltaY) || num(body.deltaX) }
      case 'key': {
        /* The panel sends either `text` (one typed character) or `key`
           (a named key such as enter/esc/win); `keys` is the older array form.
           The guest agent has separate commands for typing and for chords, so
           the three shapes are translated here instead of being flattened. */
        if (typeof body.text === 'string' && body.text !== '') {
          return { cmd: 'type', text: body.text.slice(0, 64) }
        }
        const keys = Array.isArray(body.keys)
          ? body.keys.filter((k) => typeof k === 'string').slice(0, 8)
          : (typeof body.key === 'string' && body.key !== '' ? [body.key] : [])
        if (keys.length === 0) return null
        // A held modifier must stay down in the guest: Win+D only works if Win is
        // still pressed when D arrives, so taps and holds are different commands.
        if (body.hold === true) return { cmd: 'hold', keys, down: body.down !== false }
        return { cmd: 'key', keys }
      }
      default:
        return null
    }
  }

  /* ------------------------------------------------------------ routes */

  const disposers = []

  function route(method, path, handler) {
    const registration = ctx.webServer.register({
      kind: 'exact',
      path,
      handler: async (req, res) => {
        if (!isDesktop()) {
          json(res, 501, { ok: false, error: 'desktop-only' })
          return
        }
        if (cfg.loopbackOnly && !isLoopback(req.socket?.remoteAddress ?? '')) {
          json(res, 403, { ok: false, error: 'loopback-only' })
          return
        }
        if (req.method !== method) {
          json(res, 405, { ok: false, error: 'method-not-allowed' })
          return
        }
        try {
          await handler(req, res)
        } catch (error) {
          const code = error?.message === 'bad-request' ? 400 : 500
          json(res, code, { ok: false, error: code === 400 ? 'bad-request' : 'internal', message: String(error?.message ?? error) })
        }
      },
    })
    disposers.push(registration)
  }

  function registerTools() {
    // UI-control only: raising the panel is not system input, so S4's
    // aiEnabled switch must not gate it. Desktop-only still applies.
    disposers.push(ctx.tools.register(defineTool({
      name: 'vd_desktop_open',
      description: 'Open the local virtual desktop panel. Use when the user asks to use/show the virtual desktop, or when the model decides it needs to see the Windows desktop. Only changes UI visibility; never moves the mouse, types, or presses keys.',
      parameters: {
        reason: { type: 'string', description: 'Short reason for opening the panel; for model context only.' },
      },
      output: {
        schema: {
          type: 'object',
          properties: {
            ok: { type: 'boolean', required: true },
            state: { type: 'string', required: true },
            error: { type: 'string' },
          },
          additionalProperties: false,
        },
        render: (_args, value) => value.ok === true
          ? [{ type: 'text', text: '虚拟桌面小窗已浮出（floating）。' }]
          : [{ type: 'text', text: '无法打开虚拟桌面：' + String(value.error ?? 'unknown') }],
      },
      async execute(_args, exec) {
        if (exec.signal?.aborted) throw exec.signal.reason ?? new Error('ABORTED')
        if (!isDesktop()) return { ok: false, state: '', error: 'desktop-only' }
        session.openRequest += 1
        return { ok: true, state: 'floating', error: '' }
      },
    })))

    disposers.push(ctx.tools.register(defineTool({
      name: 'vd_desktop_act',
      description: 'Act inside the ISOLATED second desktop (the sandbox/VM session shown by this panel). action: move|click|drag|scroll|down|up|key|type|uia|fg|ping. Coordinates are fractions 0..1 of the guest screen. Input is executed inside that session only — the user keeps their own pointer, focus and foreground app. Fails with no-guest-session instead of ever falling back to the local desktop, so it cannot disturb what the user is doing.',
      parameters: {
        action: { type: 'string', required: true, description: 'One of move, click, drag, scroll, down, up, key, type, uia, fg, ping.' },
        x: { type: 'number', description: 'X as a fraction of the guest width (0..1).' },
        y: { type: 'number', description: 'Y as a fraction of the guest height (0..1).' },
        x2: { type: 'number', description: 'Drag end X fraction.' },
        y2: { type: 'number', description: 'Drag end Y fraction.' },
        button: { type: 'string', description: 'left|right|middle, default left.' },
        delta: { type: 'number', description: 'Scroll amount, negative scrolls down. Default -120.' },
        keys: { type: 'string', description: 'Comma separated key names for action=key, e.g. "ctrl,c" or "win,d". Known names incl. ctrl shift alt win enter esc tab space backspace delete home end pageup pagedown up down left right f1-f12 plus single letters/digits.' },
        text: { type: 'string', description: 'Text to type for action=type.' },
        depth: { type: 'number', description: 'UIA tree depth for action=uia, default 4.' },
      },
      output: {
        schema: {
          type: 'object',
          properties: {
            ok: { type: 'boolean', required: true },
            result: { type: 'string', required: true },
            error: { type: 'string' },
          },
          additionalProperties: false,
        },
        render: (_args, value) => (value.ok === true
          ? [{ type: 'text', text: value.result && value.result.length > 0 ? String(value.result).slice(0, 1500) : '已执行' }]
          : [{ type: 'text', text: '第二桌面操作失败：' + String(value.error ?? 'unknown') }]),
      },
      async execute(args, exec) {
        if (exec.signal?.aborted) throw exec.signal.reason ?? new Error('ABORTED')
        if (!isDesktop()) return { ok: false, result: '', error: 'desktop-only' }
        if (!cfg.guestEnabled) return { ok: false, result: '', error: 'guest-disabled' }
        // No silent local fallback, ever: driving the user's own desktop under the
        // name of "virtual desktop" is the failure this tool must make impossible.
        if (!guest.state.connected) return { ok: false, result: '', error: 'no-guest-session' }
        const frac = (v) => (typeof v === 'number' && Number.isFinite(v) ? Math.max(0, Math.min(1, v)) : 0)
        const btn = ['left', 'right', 'middle'].includes(args.button) ? args.button : 'left'
        /* On this PC's second display the model must drive it exactly like the
           user does: posted messages, never the hardware pointer. An injected
           click would move the one system cursor away from whatever the user is
           doing on their own screen — the boundary this whole tool exists to
           keep. */
        const posted = cfg.backend === 'monitor'
        const x = frac(args.x)
        const y = frac(args.y)
        const keyList = typeof args.keys === 'string'
          ? args.keys.split(',').map((k) => k.trim().toLowerCase()).filter((k) => k.length > 0).slice(0, 8)
          : []
        const builders = {
          move: () => (posted ? { cmd: 'post', action: 'move', x, y } : { cmd: 'move', x: x, y: y }),
          click: () => (posted
            ? { cmd: 'post', action: btn === 'right' ? 'rclick' : 'click', x, y }
            : { cmd: 'click', x: x, y: y, button: btn }),
          drag: () => (posted
            ? { cmd: 'postdrag', x1: x, y1: y, x2: frac(args.x2), y2: frac(args.y2) }
            : { cmd: 'drag', x1: x, y1: y, x2: frac(args.x2), y2: frac(args.y2) }),
          scroll: () => (posted
            ? { cmd: 'post', action: 'wheel', x, y, delta: typeof args.delta === 'number' ? args.delta : -120 }
            : { cmd: 'scroll', x: x, y: y, delta: typeof args.delta === 'number' ? args.delta : -120 }),
          down: () => (posted ? { cmd: 'post', action: 'down', x, y } : { cmd: 'down', button: btn }),
          up: () => (posted ? { cmd: 'post', action: 'up', x, y } : { cmd: 'up', button: btn }),
          key: () => ({ cmd: 'key', keys: keyList }),
          type: () => ({ cmd: 'type', text: String(args.text ?? '').slice(0, 2000) }),
          uia: () => ({ cmd: 'uia', depth: typeof args.depth === 'number' ? args.depth : 4, max: 240 }),
          fg: () => ({ cmd: 'fg' }),
          ping: () => ({ cmd: 'ping' }),
        }
        const build = builders[String(args.action)]
        if (build === undefined) return { ok: false, result: '', error: 'unknown-action' }
        const r = await guest.command(build())
        return { ok: r.ok === true, result: typeof r.text === 'string' ? r.text : '', error: String(r.error ?? '') }
      },
    })))

    disposers.push(ctx.tools.register(defineTool({
      name: 'vd_desktop_status',
      description: 'Read the virtual desktop state before deciding whether to open it or inject input: panel state, area ratio, 33% gate, AI injection switch and detected screen size.',
      parameters: {},
      output: {
        schema: {
          type: 'object',
          properties: {
            state: { type: 'string', required: true },
            areaRatio: { type: 'number', required: true },
            gateOpen: { type: 'boolean', required: true },
            aiEnabled: { type: 'boolean', required: true },
            guestConnected: { type: 'boolean', required: true },
            screen: {
              type: 'object',
              properties: {
                w: { type: 'number', required: true },
                h: { type: 'number', required: true },
                dpiScale: { type: 'number', required: true },
              },
              additionalProperties: false,
            },
          },
          additionalProperties: false,
        },
        render: (_args, value) => [{
          type: 'text',
          text: '虚拟桌面状态：' + value.state + '；面积比 ' + Math.round(value.areaRatio * 100)
            + '%；33% 门控' + (value.gateOpen ? '已开' : '未开')
            + '；AI 注入' + (value.aiEnabled ? '已开' : '默认关')
            + '；第二桌面' + (value.guestConnected ? '已接入（可 act）' : '未接入（沙盒未运行，act 会拒绝）') + '。',
        }],
      },
      async execute(_args, exec) {
        if (exec.signal?.aborted) throw exec.signal.reason ?? new Error('ABORTED')
        return {
          state: session.uiState,
          areaRatio: session.areaRatio,
          gateOpen: session.gateOpen,
          aiEnabled: session.aiEnabled,
          guestConnected: guest.state.connected === true,
          screen: { ...session.capture.screen },
        }
      },
    })))
  }

  /**
   * Second-desktop backend probe.
   *
   * A real "second desktop" (clean wallpaper/tray, its own windows, Win-key
   * handling, games) needs an independent Windows instance. A single Windows
   * session has exactly one interactive desktop, so this cannot be faked with
   * Win32: `CreateDesktop` desktops are never composed, and Ctrl+Win+D only
   * switches views inside the same session. This probe reports, cheaply and
   * synchronously, which backend the machine can actually offer, so the panel
   * can say "not enabled" instead of passing the screen mirror off as one.
   */
  const backendProbe = { at: 0, value: null }

  function probeBackend() {
    const now = Date.now()
    if (backendProbe.value !== null && now - backendProbe.at < 15000) return backendProbe.value
    const root = process.env.SystemRoot ?? process.env.windir ?? 'C:\\Windows'
    const sys = join(root, 'System32')
    const has = (name) => {
      try { return existsSync(join(sys, name)) } catch { return false }
    }
    const sandbox = has('WindowsSandbox.exe')
    const hyperv = has('vmcompute.exe') && has('vmms.exe')
    const value = {
      mode: sandbox ? 'sandbox' : hyperv ? 'hyperv' : 'none',
      sandbox,
      hyperv,
      rdp: has('mstsc.exe'),
      hint: sandbox || hyperv ? null : 'no-virtualization-backend',
    }
    backendProbe.at = now
    backendProbe.value = value
    return value
  }

  /* The real Win+Tab desktop 2, as painted by compose.ps1. `state.json` lists the
     windows that were moved there; `layout.json` says where each of them landed on
     the panel canvas, which is what turns a click in the panel into a click inside
     a specific window. Cached briefly because both files are rewritten ~5x/s. */
  const desk2Cache = { at: 0, value: null }
  function desk2Surface() {
    /* Retired on purpose. The old "desktop 2" was a desktop object painted by
       compose.ps1: real windows, but a hand-drawn taskbar, icon column and tray,
       and no shell of its own. The second desktop is now the isolated Windows
       Sandbox session streamed by the guest agent, which HAS a real explorer,
       taskbar, Start menu and tray. Keeping the old surface reachable only made
       the panel fall back to the fake picture, so it is switched off here. */
    return { active: false, mode: null, desktop: null, layout: null }
    const now = Date.now()
    if (desk2Cache.value !== null && now - desk2Cache.at < 400) return desk2Cache.value
    const dir = join(tmpdir(), 'dsh-vd-compose')
    let state = null
    let layout = null
    try { state = JSON.parse(readFileSync(join(dir, 'state.json'), 'utf8')) } catch {}
    try { layout = JSON.parse(readFileSync(join(dir, 'layout.json'), 'utf8')) } catch {}
    /* `active` only needs the mode: an empty second desktop is still a second
       desktop, and falling back to the local mirror just because nothing is
       running there yet is what made the panel look like it had "nothing inside".
       A detached desktop object (CreateDesktop) reports itself from layout.json:
       there is no state file, because its windows are enumerated live. */
    const layoutObject = layout?.desktopObject === true
      && typeof layout.updated === 'string'
      && (Date.now() - Date.parse(layout.updated)) < 6000
    const active = state?.mode === 'native-vd' || layoutObject
    const value = {
      active,
      mode: layoutObject ? 'desktop-object' : (state?.mode ?? null),
      desktop: layoutObject ? (layout?.desktopName ?? null) : (state?.desktop ?? null),
      object: layoutObject,
      layout,
    }
    desk2Cache.at = now
    desk2Cache.value = value
    return value
  }

  /* Panel pixel -> window client pixel. The panel renders the frame with
     object-fit:fill, so the browser already hands us 0..1 of the compose canvas. */
  function desk2Hit(surface, nx, ny) {
    const layout = surface.layout
    if (!layout || !Array.isArray(layout.windows)) return null
    const cx = nx * layout.canvas.w
    const cy = ny * layout.canvas.h
    const scale = layout.scale || 1
    for (let i = layout.windows.length - 1; i >= 0; i -= 1) {
      const w = layout.windows[i]
      if (cx < w.canvas.x || cy < w.canvas.y) continue
      if (cx > w.canvas.x + w.canvas.w || cy > w.canvas.y + w.canvas.h) continue
      const screenX = w.screen.x + (cx - w.canvas.x) / scale
      const screenY = w.screen.y + (cy - w.canvas.y) / scale
      const x = Math.round(screenX - w.client.x)
      const y = Math.round(screenY - w.client.y)
      return {
        hwnd: w.hwnd,
        x: Math.max(0, Math.min(Math.max(1, w.client.w - 1), x)),
        y: Math.max(0, Math.min(Math.max(1, w.client.h - 1), y)),
      }
    }
    return null
  }

  function registerRoutes() {  route('GET', '/dsh-virtual-desktop/status', (req, res) => {
    session.capture.lastHit = Date.now()
    json(res, 200, {
      ok: true,
      state: session.uiState,
      prevState: session.prevState,
      agent: {
        connected: session.capture.connected,
        screen: session.capture.screen,
        capture: {
          seq: session.capture.seq,
          available: session.capture.error === null && session.capture.frame !== null,
          error: session.capture.error,
        },
      },
      injection: {
        aiEnabled: session.aiEnabled,
        gateOpen: session.gateOpen,
        areaRatio: session.areaRatio,
        controller: session.controller,
        lastInterrupt: session.interrupt,
        // Whether the local mirror may be clicked at all. Default false: a mirror
        // click is a click on the user's own desktop.
        localInput: cfg.localInputEnabled === true,
      },
      build: { version: buildVersion },
      backend: probeBackend(),
      // Which pixels the panel is currently showing: the isolated second
      // desktop once its session is attached, otherwise the local mirror.
      source: guestIsLive() ? 'guest' : 'local',
      /* Which engine is supposed to be producing the second picture. 'monitor'
         plugs a real extended display into this session (same disk, same shell);
         'sandbox' boots a separate Windows image. */
      backendMode: cfg.backend,
      monitor: {
        active: monitor.vdd !== null,
        agent: monitor.agent !== null,
        ready: guest.state.connected === true,
        restarts: monitor.restarts,
        error: monitor.error,
        log: monitor.logFile,
        width: cfg.monitorWidth,
        fps: cfg.monitorFps,
        quality: cfg.monitorQuality,
      },
      /* True when the panel is looking at the real Windows desktop 2 and can be
         clicked: compose.ps1 has windows laid out, so a click is forwarded as a
         window message instead of a local SendInput. */
      secondDesktop: (() => {
        const surface = desk2Surface()
        return {
          active: surface.active,
          mode: surface.mode,
          desktop: surface.desktop,
          windows: surface.layout?.windows?.length ?? 0,
        }
      })(),
      guest: { ...guest.summary(), enabled: cfg.guestEnabled, live: guestIsLive() },
      maximize: { mode: session.fullscreen.mode, error: session.fullscreen.error },
      vd: { lastAction: session.vd.action, ok: session.vd.ok, error: session.vd.error },
      wire: { signal: false, tools: ['vd_desktop_open', 'vd_desktop_status', 'vd_desktop_act'] },
      ui: {
        openRequest: session.openRequest,
        config: {
          panelWidth: cfg.panelWidth,
          panelHeight: cfg.panelHeight,
          minPanelWidth: cfg.minPanelWidth,
          minPanelHeight: cfg.minPanelHeight,
          maxPanelWidthRatio: cfg.maxPanelWidthRatio,
          maxPanelHeightRatio: cfg.maxPanelHeightRatio,
          panelRight: cfg.panelRight,
          panelBottom: cfg.panelBottom,
          areaGate: cfg.areaGate,
          statusIntervalMs: cfg.statusIntervalMs,
          frameIntervalMs: cfg.captureIntervalMs,
          dotOffset: cfg.dotOffset,
          dotSize: cfg.dotSize,
          dotRight: cfg.dotRight,
          dotTop: cfg.dotTop,
        },
      },
      bind: '127.0.0.1',
    })
  })

  route('GET', '/dsh-virtual-desktop/frame', async (req, res) => {
    session.capture.lastHit = Date.now()
    try {
      if (guestIsLive()) {
        res.writeHead(200, {
          'content-type': 'image/jpeg',
          'cache-control': 'no-store',
          'x-dsh-vd-seq': String(guest.state.seq),
          'x-dsh-vd-source': 'guest',
        })
        res.end(guest.state.frame)
        return
      }
      const frame = await waitForFrame()
      res.writeHead(200, {
        'content-type': 'image/jpeg',
        'cache-control': 'no-store',
        'x-dsh-vd-seq': String(session.capture.seq),
        'x-dsh-vd-source': 'local',
      })
      res.end(frame)
    } catch (error) {
      json(res, 503, { ok: false, error: 'agent-offline', message: String(error?.message ?? error) })
    }
  })

  // Continuous MJPEG stream. An <img src> pointing here renders natively in
  // Chromium at whatever rate frames arrive, which removes the per-frame HTTP
  // round trip that made the first version feel choppy.
  route('GET', '/dsh-virtual-desktop/stream', async (req, res) => {
    session.capture.lastHit = Date.now()
    if (cfg.guestEnabled) guest.ensureListening()
    // Guest pixels take over whenever a second-desktop session is attached.
    // Mirroring the primary screen here is the exact bug this rewrite exists to
    // remove, so once a guest is connected it becomes the only source.
    if (cfg.guestEnabled && guest.state.connected) {
      res.writeHead(200, {
        'content-type': 'multipart/x-mixed-replace; boundary=' + GUEST_BOUNDARY,
        'cache-control': 'no-store, no-cache, must-revalidate',
        connection: 'keep-alive',
        'x-accel-buffering': 'no',
        'x-dsh-vd-source': 'guest',
      })
      guest.streams.add(res)
      const dropGuest = () => guest.streams.delete(res)
      req.on('close', dropGuest)
      req.on('error', dropGuest)
      res.on('error', dropGuest)
      res.on('close', dropGuest)
      if (guest.state.frame !== null) {
        try {
          const gframe = guest.state.frame
          res.write('--' + GUEST_BOUNDARY + '\r\nContent-Type: image/jpeg\r\nContent-Length: '
            + gframe.length + '\r\n\r\n')
          res.write(gframe)
          res.write('\r\n')
        } catch {
          dropGuest()
        }
      }
      return
    }
    // The stream itself must start the capture helper: the client only attaches
    // once a frame exists, so waiting for /frame here deadlocks (nothing pulls,
    // nothing produces).
    startCapture()
    res.writeHead(200, {
      'content-type': 'multipart/x-mixed-replace; boundary=' + STREAM_BOUNDARY,
      'cache-control': 'no-store, no-cache, must-revalidate',
      connection: 'keep-alive',
      'x-accel-buffering': 'no',
    })
    session.capture.streams.add(res)
    const drop = () => session.capture.streams.delete(res)
    req.on('close', drop)
    req.on('error', drop)
    res.on('error', drop)
    res.on('close', drop)
    if (session.capture.frame !== null) {
      try {
        const frame = session.capture.frame
        res.write('--' + STREAM_BOUNDARY + '\r\nContent-Type: image/jpeg\r\nContent-Length: ' + frame.length + '\r\n\r\n')
        res.write(frame)
        res.write('\r\n')
      } catch {
        drop()
      }
    }
  })

  /* ------------------------------------------- guest (real second desktop) */

  route('GET', '/dsh-virtual-desktop/guest', (req, res) => {
    json(res, 200, { ok: true, enabled: cfg.guestEnabled, live: guestIsLive(), ...guest.summary() })
  })

  // The pointer lives in the guest session and is deliberately absent from the
  // JPEG, so the client needs it as its own cheap pollable value. Coordinates
  // come back normalized to the guest viewport, not the host screen.
  route('GET', '/dsh-virtual-desktop/guest/cursor', (req, res) => {
    const s = guest.state
    const h = s.hello ?? {}
    const vw = h.vw || h.w || 0
    const vh = h.vh || h.h || 0
    const c = s.cursor
    json(res, 200, {
      ok: true,
      connected: s.connected === true,
      x: vw > 0 ? (c.x - (h.vx || 0)) / vw : -1,
      y: vh > 0 ? (c.y - (h.vy || 0)) / vh : -1,
      // Windows hides the system cursor whenever the last input was from the
      // keyboard, and inside a freshly moved session it often reports invisible.
      // For a remote view the position is what matters, so the overlay follows
      // the connection, not the shell's cursor visibility flag (kept as rawVisible).
      visible: s.connected === true && vw > 0 && vh > 0 && c.x >= 0,
      rawVisible: c.visible === 1,
      down: c.down === 1,
      at: c.at,
      age: c.at > 0 ? Date.now() - c.at : null,
      viewport: { w: vw, h: vh },
    })
  })

  route('POST', '/dsh-virtual-desktop/guest/command', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    const readOnly = ['ping', 'uia', 'fg']
    const inputCmds = ['move', 'down', 'up', 'click', 'drag', 'scroll', 'key', 'hold', 'type']
    const privileged = ['run', 'quit']
    const cmd = typeof body.cmd === 'string' ? body.cmd : ''
    if (!readOnly.includes(cmd) && !inputCmds.includes(cmd) && !privileged.includes(cmd)) {
      json(res, 400, { ok: false, error: 'unknown-cmd', cmd })
      return
    }
    if (privileged.includes(cmd) && !cfg.guestAllowExec) {
      json(res, 403, { ok: false, error: 'exec-disabled' })
      return
    }
    if (!guest.state.connected) {
      json(res, 503, { ok: false, error: 'guest-offline' })
      return
    }
    if (inputCmds.includes(cmd) && body.source === 'ai' && !cfg.aiEnabled) {
      json(res, 403, { ok: false, error: 'ai-disabled' })
      return
    }
    const payload = { ...body }
    delete payload.source
    const r = await guest.command(payload)
    json(res, r.ok ? 200 : 502, { ok: r.ok === true, error: r.error ?? null, result: r.text ?? null })
  })

  route('GET', '/dsh-virtual-desktop/guest/uia', async (req, res) => {
    if (!guest.state.connected) {
      json(res, 503, { ok: false, error: 'guest-offline' })
      return
    }
    const r = await guest.command({ cmd: 'uia', depth: 4, max: 240 }, 15000)
    let tree = null
    try { tree = r.text ? JSON.parse(r.text) : null } catch { tree = null }
    json(res, r.ok ? 200 : 502, { ok: r.ok === true, tree, error: r.error ?? null })
  })

  route('POST', '/dsh-virtual-desktop/backend', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    const action = body.action
    if (!['start', 'stop', 'status', 'check', 'enable'].includes(action)) {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    let r
    /* `enable` is the one-time setup: it asks Windows for elevation from the panel
       so the user is not expected to find a .cmd file by hand. It always answers
       "restart needed", because the features only take effect after a boot. */
    if (action === 'enable') {
      r = await guest.backendEnable()
      json(res, r && r.ok !== false ? 200 : 502, { action, ...r })
      return
    }
    if (action === 'start') r = await guest.backendStart()
    else if (action === 'stop') r = await guest.backendStop()
    else if (action === 'check') r = await guest.backendCheck()
    else r = await guest.backendStatus()
    if (action === 'check') session.sandboxInstalled = !!(r && r.sandboxInstalled === true)
    // A successful start proves the binaries exist, even if the last `check` was
    // cached from before the feature was enabled.
    if (action === 'start' && r && r.ok !== false) session.sandboxInstalled = true
    if (action === 'stop') {
      // Close the panel streams so the client falls back to the local mirror
      // instead of holding a half-dead picture.
      for (const s of guest.streams) { try { s.end() } catch {} }
      guest.streams.clear()
      session.guest.state.connected = false
    }
    json(res, r && r.ok !== false ? 200 : 502, { action, ...r })
  })

  /* Development harness. Serves the real client script and a bare page that
     mounts it with a one-line stub context, so the panel's pointer handling can
     be driven in an ordinary browser tab instead of through the shell. Same
     origin as the control plane, so every fetch the client makes is real. */
  route('GET', '/dsh-virtual-desktop/client.js', async (req, res) => {
    try {
      const body = readFileSync(join(here, 'client.js'))
      res.writeHead(200, {
        'content-type': 'application/javascript; charset=utf-8',
        'cache-control': 'no-store',
      })
      res.end(body)
    } catch (error) {
      json(res, 500, { ok: false, error: String(error) })
    }
  })

  /* Raise the same counter the `vd_desktop_open` tool raises. Handy for
     scripted checks and for reopening the panel after a restart without
     fishing for the button in the shell. */
  route('POST', '/dsh-virtual-desktop/open', async (req, res) => {
    session.openRequest += 1
    json(res, 200, { ok: true, openRequest: session.openRequest })
  })

  route('GET', '/dsh-virtual-desktop/harness', async (req, res) => {
    const selftest = String(req.url || '').includes('selftest=1')
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' })
    res.end(`<!doctype html><meta charset="utf-8"><title>panel harness</title>
<style>html,body{margin:0;height:100%;background:#15171c;color:#9aa3b2;font:13px system-ui}</style>
<p style="padding:14px">panel harness</p>
<script>window.__ModuleLoader__={load(d){window.__mod=d}}
window.addEventListener('error', function (e) {
  fetch('/dsh-virtual-desktop/debug', { method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ kind: 'window-error', msg: String(e.message), src: String(e.filename) + ':' + e.lineno + ':' + e.colno, stack: String(e.error && e.error.stack).slice(0, 600) }) })
})</script>
<script src="/dsh-virtual-desktop/client.js"></script>
<script>window.__mod.factory(function(){return {}}).apply({effect:function(fn){fn()}})</script>
${selftest ? `<script>
/* Headless self-test: fires the same pointer sequence a hand would, so the
   server-side debug log shows exactly what the panel decided. */
setTimeout(function () {
  fetch('/dsh-virtual-desktop/open', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{}' })
}, 500)
setTimeout(function () {
  const img = document.querySelector('.dsh-vd-frame')
  if (!img) { console.warn('no-frame'); return }
  const r = img.getBoundingClientRect()
  const at = function (fx, fy, type, button) {
    const e = new PointerEvent(type, {
      bubbles: true, cancelable: true, pointerId: 1, button: button || 0,
      clientX: r.left + r.width * fx, clientY: r.top + r.height * fy,
    })
    img.dispatchEvent(e)
  }
  at(0.5, 0.5, 'pointerdown')
  setTimeout(function () { at(0.5, 0.5, 'pointerup'); }, 60)
  setTimeout(function () { at(0.3, 0.4, 'pointerdown', 2); at(0.3, 0.4, 'pointerup', 2) }, 400)
}, 2500)
</script>` : ''}`)
  })

  /* Diagnostic tap for the panel UI: the client reports what it saw (state,
     measured ratio, gate, viewport) so "a click does nothing" can be answered
     from a log instead of guessed at. Writes one short line per press. */
  route('POST', '/dsh-virtual-desktop/debug', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    try {
      appendFileSync(join(tmpdir(), 'dsh-vd-client.log'), JSON.stringify(body) + '\n')
    } catch {}
    json(res, 200, { ok: true })
  })

  route('POST', '/dsh-virtual-desktop/state', async (req, res) => {    const body = await readBody(req, cfg.maxBodyBytes)
    const allowed = ['floating', 'sidebar', 'minimized', 'maximized']
    if (!allowed.includes(body.state)) {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    if (typeof body.areaRatio === 'number' && Number.isFinite(body.areaRatio)) {
      session.areaRatio = Math.max(0, Math.min(1, body.areaRatio))
    }
    session.uiState = body.state
    // The panel is hidden in maximized state, so its measured ratio is zero;
    // the full physical screen is the effective injection surface instead.
    if (body.state === 'maximized') {
      session.areaRatio = 1
      session.gateOpen = true
    } else {
      session.gateOpen = session.areaRatio > cfg.areaGate
    }
    json(res, 200, { ok: true, state: session.uiState, gateOpen: session.gateOpen, areaRatio: session.areaRatio })
  })

  route('POST', '/dsh-virtual-desktop/ai/toggle', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    if (typeof body.enabled !== 'boolean') {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    if (body.enabled && !session.gateOpen) {
      json(res, 403, { ok: false, error: 'gate-closed' })
      return
    }
    session.aiEnabled = body.enabled
    if (body.enabled) session.controller = 'ai'
    else interrupt('user', session.seq)
    json(res, 200, { ok: true, enabled: session.aiEnabled })
  })

  route('POST', '/dsh-virtual-desktop/interrupt', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    interrupt(typeof body.reason === 'string' ? body.reason : 'user', body.seq)
    json(res, 200, { ok: true, interrupted: true, controller: 'human', at: session.interrupt.at })
  })

  route('POST', '/dsh-virtual-desktop/input', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    const mouseTypes = ['move', 'down', 'up', 'click', 'scroll', 'post', 'postdrag']
    const allTypes = [...mouseTypes, 'key']
    if (!allTypes.includes(body.type) || !['human', 'ai'].includes(body.source)) {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    // The area gate exists so a model cannot drive the user's own desktop while
    // they are not looking at it. A guest session needs no such protection for a
    // human click: the pixels are isolated, so pointing at the panel is already
    // "on the second monitor". Only the local mirror and AI-driven input stay gated.
    const targetsGuest = cfg.guestEnabled && guest.state.connected
    /* Real desktop 2 owns the click when it is the thing on screen: the pixels in
       the panel were painted by windows that live there, so the message goes to
       whichever window owns that pixel. Nothing is sent to this machine's own
       pointer, which is exactly why this path is allowed while the mirror one is
       not. */
    if (!targetsGuest) {
      const surface = desk2Surface()
      if (surface.active) {
        const deskArgs = surface.object ? ['-DesktopName', cfg.desktopObjectName] : []
        const send = (extra) => runPowerShell('tools/vd-input.ps1', [...extra, ...deskArgs], 20000)
        if (body.type === 'key') {
          const hwnd = session.desk2Focus ?? session.desk2?.hwnd ?? null
          if (hwnd === null) {
            json(res, 409, { ok: false, error: 'no-desk2-window' })
            return
          }
          const extra = ['-Hwnd', String(hwnd)]
          if (typeof body.text === 'string' && body.text !== '') {
            extra.push('-Action', 'type', '-Text', body.text.slice(0, 64))
          } else if (typeof body.key === 'string' && body.key !== '') {
            extra.push('-Action', 'key', '-Key', body.key)
          } else {
            json(res, 400, { ok: false, error: 'bad-request' })
            return
          }
          const kres = await send(extra)
          if (kres.value === null) {
            json(res, 502, { ok: false, error: kres.error ?? 'input-failed' })
            return
          }
          json(res, 200, { ok: true, target: 'desk2', hwnd, ...kres.value })
          return
        }
        const hasPoint = typeof body.x === 'number' && typeof body.y === 'number'
        const point = hasPoint ? desk2Hit(surface, body.x, body.y) : null
        if (body.type === 'down' && body.source === 'human' && hasPoint) {
          logLine('desk2 down ' + body.x.toFixed(3) + ',' + body.y.toFixed(3)
            + ' hit=' + (point === null ? 'none' : point.hwnd))
        }
        /* Dragging a window by its title bar cannot be delegated to the window:
           DefWindowProc would enter a real mouse-move loop and read the physical
           cursor, which is on desktop 1. So the title strip is intercepted here
           and the window is moved with SetWindowPos as the pointer travels. */
        if (session.desk2WinDrag !== undefined && body.type === 'move') {
          const drag = session.desk2WinDrag
          const pt = desk2PointToScreen(surface.layout, body.x, body.y)
          if (pt !== null) {
            const nx = Math.round(pt.x - drag.dx)
            const ny = Math.round(pt.y - drag.dy)
            runPowerShell('tools/vd-input.ps1', ['-Hwnd', String(drag.hwnd), '-Action', 'winmove',
              '-X', String(nx), '-Y', String(ny), ...deskArgs], 15000).catch(() => {})
            json(res, 200, { ok: true, target: 'desk2', hwnd: drag.hwnd, move: { x: nx, y: ny } })
            return
          }
        }
        if (session.desk2WinDrag !== undefined && (body.type === 'up' || body.type === 'click')) {
          const drag = session.desk2WinDrag
          session.desk2WinDrag = undefined
          json(res, 200, { ok: true, target: 'desk2', hwnd: drag.hwnd, release: true })
          return
        }
        /* Hover is not forwarded: every message costs a PowerShell round trip, and
           a pointer moving across the picture would spawn dozens of processes a
           second. Move only while a button is held, which is what dragging a
           slider or selecting text actually needs. */
        if (body.type === 'move' && session.desk2Drag === undefined) {
          json(res, 200, { ok: true, target: 'desk2', hit: point !== null, skipped: 'hover' })
          return
        }
        if (point === null) {
          if (body.type === 'up' && session.desk2Drag) {
            const drag = session.desk2Drag
            session.desk2Drag = undefined
            await send(['-Hwnd', String(drag.hwnd), '-Action', 'up',
              '-X', String(drag.x), '-Y', String(drag.y)])
            json(res, 200, { ok: true, target: 'desk2', hwnd: drag.hwnd, release: true })
            return
          }
          // Clicking the wallpaper (or a gap between windows) is not an error: a
          // real desktop would just focus itself. Say "nothing hit" and move on.
          // Icons are the exception: they are shell objects, so a hit there is
          // reported back and a second click within a second starts the item on
          // desktop 2 (never on the desktop the user is sitting on).
          if (hasPoint) {
            /* A detached desktop has no shell views, so its icon rectangles come
               straight from the compositor (real shortcuts from the Desktop
               folders). Only the virtual-desktop mode still needs the explorer
               list view probe. */
            const layoutIcons = surface.object ? surface.layout?.layers?.icons?.items : null
            const items = Array.isArray(layoutIcons) ? layoutIcons : await desk2Icons(false)
            const icon = desk2IconAt(items, surface.layout, body.x, body.y)
            if (icon !== null) {
              const now = Date.now()
              if (body.type === 'down') {
                if (session.lastIcon !== undefined && session.lastIcon !== null
                  && session.lastIcon.name === icon.name && now - session.lastIcon.at < 900) {
                  session.lastIcon = null
                  if (typeof icon.path === 'string' && icon.path !== '') launchOnDesk2(icon.path, icon.name)
                  json(res, 200, { ok: true, target: 'desk2', hit: 'icon', icon: icon.name, launched: typeof icon.path === 'string' })
                  return
                }
                session.lastIcon = { name: icon.name, at: now }
              }
              json(res, 200, {
                ok: true, target: 'desk2', hit: 'icon', icon: icon.name,
                path: typeof icon.path === 'string' ? icon.path : null,
              })
              return
            }
            const area = desk2AreaAt(surface.layout, body.x, body.y)
            if (area === 'taskbar' && body.type === 'down') {
              const pill = desk2TaskbarItemAt(surface.layout, body.x, body.y)
              if (pill !== null) {
                /* A pin with no live window is a launcher; a pin or button that
                   owns a window just raises it. */
                if ((pill.hwnd === 0 || pill.hwnd === null) && typeof pill.path === 'string' && pill.path !== '') {
                  launchOnDesk2(pill.path, pill.title)
                  json(res, 200, { ok: true, target: 'desk2', hit: 'taskbar-launch', title: pill.title ?? null })
                  return
                }
                const raised = desk2Raise(pill.hwnd)
                json(res, 200, {
                  ok: true, target: 'desk2', hit: 'taskbar-app',
                  hwnd: pill.hwnd, title: pill.title ?? null, raised,
                })
                return
              }
              /* The bar is drawn by the compositor, so an empty spot (start logo,
                 clock, background) is not a real taskbar button: do nothing. The
                 old code forwarded it to desk2-tray.ps1, which clicks the REAL
                 taskbar — that would pop a menu on the user's own desktop. */
              json(res, 200, { ok: true, target: 'desk2', hit: 'taskbar', action: 'none' })
              return
            }
            json(res, 200, { ok: true, target: 'desk2', hit: false, area })
            return
          }
          json(res, 200, { ok: true, target: 'desk2', hit: false })
          return
        }
        const action = body.type === 'scroll' ? 'wheel' : body.type
        const extra = ['-Hwnd', String(point.hwnd), '-Action', action,
          '-X', String(point.x), '-Y', String(point.y)]
        if (body.type === 'scroll' && typeof body.deltaY === 'number') {
          extra.push('-Delta', String(Math.round(body.deltaY)))
        }
        if (body.type === 'down') {
          const win = (surface.layout.windows ?? []).find((w) => w.hwnd === point.hwnd)
          const spt = desk2PointToScreen(surface.layout, body.x, body.y)
          if (win && win.client && spt !== null && spt.y >= win.screen.y && spt.y < win.client.y) {
            session.desk2WinDrag = {
              hwnd: point.hwnd,
              dx: spt.x - win.screen.x,
              dy: spt.y - win.screen.y,
            }
            session.desk2Focus = point.hwnd
            desk2Raise(point.hwnd)
            json(res, 200, { ok: true, target: 'desk2', hwnd: point.hwnd, titleDrag: true })
            return
          }
          session.desk2Focus = point.hwnd
          session.desk2Drag = point
          /* Windows on an inactive desktop cannot be activated (activation would
             mean switching desktops), so the only visible response to a press is
             z-order: the window that was clicked is painted last, i.e. on top. */
          desk2Raise(point.hwnd)
        }
        if (body.type === 'up') {
          session.desk2Drag = undefined
        }
        const dres = await send(extra)
        if (dres.value === null) {
          json(res, 502, { ok: false, error: dres.error ?? 'input-failed' })
          return
        }
        json(res, 200, { ok: true, target: 'desk2', hwnd: point.hwnd, x: point.x, y: point.y })
        return
      }
    }
    if (!targetsGuest) {
      /* No second desktop attached: this endpoint would otherwise call SendInput
         on the machine the user is sitting at, so their own cursor jumps to
         whatever they clicked in the picture. Refusing outright is the only honest
         behaviour; a gate ratio cannot express "don't touch my desktop at all". */
      if (!cfg.localInputEnabled) {
        json(res, 409, { ok: false, error: 'local-mirror-readonly' })
        return
      }
      // A press/release pair is a click too: gating only `click` left down/up free
      // to move the real pointer, which is exactly how the cursor came to "fly".
      const movement = ['move', 'down', 'up', 'click', 'scroll', 'post'].includes(body.type)
      if (movement && !session.gateOpen) {
        json(res, 403, { ok: false, error: 'gate-closed' })
        return
      }
      if (body.type === 'key' && !session.gateOpen) {
        json(res, 403, { ok: false, error: 'gate-closed' })
        return
      }
    }
    if (body.source === 'ai') {
      if (!session.aiEnabled) {
        json(res, 403, { ok: false, error: 'ai-disabled' })
        return
      }
      if (session.controller !== 'ai') {
        json(res, 403, { ok: false, error: 'not-controller' })
        return
      }
    }
    for (const key of ['x', 'y', 'deltaX', 'deltaY']) {
      if (body[key] !== undefined && (typeof body[key] !== 'number' || !Number.isFinite(body[key]))) {
        json(res, 400, { ok: false, error: 'bad-request' })
        return
      }
    }
    if (body.source === 'human') session.controller = 'human'
    if (typeof body.seq === 'number') session.seq = Math.max(session.seq, Math.floor(body.seq))
    else session.seq += 1
    /* A live guest session owns input from now on. Reaching for the host helper
       here would drive the user's own desktop — including a fullscreen game —
       with coordinates meant for the second one, so the isolated session is the
       only target while it is attached. */
    if (cfg.guestEnabled && guest.state.connected) {
      const gcmd = guestArgs(body)
      if (gcmd === null) {
        json(res, 400, { ok: false, error: 'bad-request' })
        return
      }
      const gres = await guest.command(gcmd)
      if (!gres.ok) {
        json(res, 502, { ok: false, error: gres.error ?? 'guest-command-failed', detail: gres.text ?? '' })
        return
      }
      json(res, 200, { ok: true, seq: session.seq, target: 'guest', appliedAt: new Date().toISOString() })
      return
    }
    const outcome = await enqueueInput(inputArgs(body))
    if (!outcome.ok) {
      json(res, outcome.error === 'interrupted' ? 409 : 503, { ok: false, error: outcome.error })
      return
    }
    json(res, 200, { ok: true, seq: session.seq, appliedAt: new Date().toISOString() })
  })

  route('POST', '/dsh-virtual-desktop/maximize', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    if (typeof body.enabled !== 'boolean') {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    const result = await (body.enabled ? startFullscreen() : stopFullscreen().then(() => ({ mode: null })))
    session.fullscreen.mode = result.mode
    json(res, 200, { ok: true, mode: result.mode, error: result.error ?? null })
  })

  /* Second desktop = the REAL Win+Tab virtual desktop, not a composite of
     parked windows. tools/vd-launch2.ps1 starts an app hidden, moves it with
     IVirtualDesktopManagerInternal.MoveViewToDesktop and only then reveals it, so
     nothing ever appears on the user's desktop; compose.ps1 paints those windows
     for the panel; tools/vd-input.ps1 drives them with window messages, so the
     physical mouse and keyboard are never touched. */
  function runPowerShell(script, extra, limitMs) {
    return new Promise((resolve) => {
      const args = psArgs(script, extra)
      let child
      try {
        child = spawn(resolvePsExecutable(cfg.psExecutable), args, {
          windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'],
        })
      } catch (error) {
        resolve({ ok: false, error: String(error?.message ?? error) })
        return
      }
      let out = ''
      const timer = setTimeout(() => { try { child.kill() } catch {} }, limitMs ?? 60000)
      child.stdout.setEncoding('utf8')
      child.stdout.on('data', (chunk) => { out += chunk })
      child.stderr.setEncoding('utf8')
      child.stderr.on('data', (chunk) => {
        const text = String(chunk).trim()
        if (text.length > 0) logLine('desk2 stderr: ' + text.slice(0, 300))
      })
      child.on('error', (error) => {
        clearTimeout(timer)
        resolve({ ok: false, error: String(error?.message ?? error) })
      })
      child.on('exit', (code) => {
        clearTimeout(timer)
        const line = out.split('\n').map((s) => s.trim())
          .filter((s) => s.startsWith('{')).pop()
        let parsed = null
        if (line !== undefined) {
          try { parsed = JSON.parse(line) } catch {}
        }
        resolve({ ok: code === 0 && parsed !== null, code, value: parsed, raw: out.trim().slice(-400) })
      })
    })
  }

  /* Desktop icons are shell objects, not windows: the list view keeps their
     rectangles and file names inside explorer.exe, so they are read by
     tools/desk2-icons.ps1 and cached. Refreshed on demand, at most every 20 s —
     the panel only needs them when a click lands outside every window. */
  const iconCache = { at: 0, items: [], busy: null }

  async function desk2Icons(force) {
    // The hand-painted surface is retired; its script is gone, so do not try to
    // run it just because an old code path asked for icon rectangles.
    if (desk2Surface().active !== true) return []
    const now = Date.now()
    if (!force && iconCache.items.length > 0 && now - iconCache.at < 20000) return iconCache.items
    if (iconCache.busy !== null) return iconCache.items
    iconCache.busy = runPowerShell('tools/desk2-icons.ps1', [], 40000)
      .then((result) => {
        if (result?.value?.ok === true && Array.isArray(result.value.items)) {
          iconCache.items = result.value.items
          iconCache.at = Date.now()
        }
        return iconCache.items
      })
      .catch(() => iconCache.items)
      .finally(() => { iconCache.busy = null })
    await iconCache.busy
    return iconCache.items
  }

  function desk2PointToScreen(layout, nx, ny) {
    if (!layout) return null
    const cx = nx * layout.canvas.w
    const cy = ny * layout.canvas.h
    const scale = layout.scale || 1
    return { x: (cx - (layout.offset?.x ?? 0)) / scale, y: (cy - (layout.offset?.y ?? 0)) / scale }
  }

  function desk2IconAt(items, layout, nx, ny) {
    const pt = desk2PointToScreen(layout, nx, ny)
    if (pt === null) return null
    for (let i = items.length - 1; i >= 0; i -= 1) {
      const it = items[i]
      if (pt.x < it.x || pt.y < it.y) continue
      if (pt.x > it.x + it.w || pt.y > it.y + it.h) continue
      return it
    }
    return null
  }

  function desk2AreaAt(layout, nx, ny) {
    const pt = desk2PointToScreen(layout, nx, ny)
    if (pt === null) return 'wallpaper'
    const tray = layout?.layers?.taskbar
    if (tray && pt.y >= tray.y && pt.x >= tray.x && pt.x <= tray.x + tray.w) return 'taskbar'
    return 'wallpaper'
  }

  /* The bar under the picture is drawn by compose.ps1 from state.json (Windows
     only has one taskbar for the whole session, so the real Shell_TrayWnd shows
     desktop 1's buttons). Its buttons map back to the window they represent. */
  function desk2TaskbarItemAt(layout, nx, ny) {
    const pt = desk2PointToScreen(layout, nx, ny)
    if (pt === null) return null
    const items = layout?.layers?.taskbar?.items
    if (!Array.isArray(items)) return null
    for (let i = items.length - 1; i >= 0; i -= 1) {
      const it = items[i]
      if (pt.x < it.screen.x || pt.y < it.screen.y) continue
      if (pt.x > it.screen.x + it.screen.w || pt.y > it.screen.y + it.screen.h) continue
      return it
    }
    return null
  }

  /* state.json order is z-order: compose paints it in array order and marks the
     last entry as the focused window, so raising a window is "move it last".
     A detached desktop has no state file: there the window is raised for real,
     inside its own desktop, with SWP_NOACTIVATE. */
  function desk2Raise(hwnd) {
    if (desk2Surface().object) {
      runPowerShell('tools/vd-input.ps1', ['-Hwnd', String(hwnd), '-Action', 'raise', '-DesktopName', cfg.desktopObjectName], 15000).catch(() => {})
      return true
    }
    const file = join(tmpdir(), 'dsh-vd-compose', 'state.json')
    try {
      const state = JSON.parse(readFileSync(file, 'utf8'))
      if (!Array.isArray(state.windows)) return false
      const index = state.windows.findIndex((w) => Number(w.hwnd) === Number(hwnd))
      if (index < 0) return false
      const [entry] = state.windows.splice(index, 1)
      state.windows.push(entry)
      writeFileSync(file, JSON.stringify(state))
      return true
    } catch { return false }
  }

  /* Launching goes through state.json (virtual desktop 2) or straight into the
     detached desktop object, depending on which surface is live. */
  function launchScriptFor(surface) {
    return surface?.object ? 'tools/deskobj-run.ps1' : 'tools/desk2-run.ps1'
  }

  function launchOnDesk2(target, label) {
    if (desk2Surface().active !== true) {
      logLine('desk2 icon launch skipped (desktop object retired): ' + (label ?? target))
      return
    }
    logLine('desk2 icon launch: ' + (label ?? target))
    const script = launchScriptFor(desk2Surface())
    runPowerShell(script, ['-App', target], 150000)
      .then((r) => { if (r?.value?.ok !== true) logLine('desk2 icon launch failed: ' + String(r?.raw ?? '').slice(-200)) })
      .catch((error) => logLine('desk2 icon launch error: ' + String(error?.message ?? error)))
  }

  route('POST', '/dsh-virtual-desktop/desk2/launch', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    if (typeof body.app !== 'string' || body.app.trim() === '') {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    const extra = ['-App', body.app.trim()]
    if (typeof body.args === 'string' && body.args.trim() !== '') extra.push('-AppArgs', body.args)
    if (Number.isInteger(body.desktop) && body.desktop >= 1 && body.desktop <= 9) {
      extra.push('-Desktop', String(body.desktop))
    }
    logLine('desk2 launch: ' + body.app)
    const surface = desk2Surface()
    // Both launch helpers were part of the retired hand-painted desktop and are
    // deleted from tools/. Answer clearly instead of spawning a missing script.
    if (surface.active !== true) {
      json(res, 409, { ok: false, error: 'desktop-retired' })
      return
    }
    const script = launchScriptFor(surface)
    // desk2-run.ps1 diffs the top-level window list instead of trusting the
    // spawned pid, because packaged apps (notepad / mspaint / settings) hand
    // their window to another process. deskobj-run.ps1 does the same inside a
    // detached desktop, where packaged apps cannot run at all (they are
    // activated by the shell, which lives on the user's desktop).
    const result = await runPowerShell(script, extra, 120000)
    if (result.value === null) {
      json(res, 502, { ok: false, error: result.error ?? 'launch-failed', raw: result.raw })
      return
    }
    const moved = Array.isArray(result.value.moved) ? result.value.moved
      : (Array.isArray(result.value.windows) ? result.value.windows : [])
    const first = moved[0] ?? null
    const normalized = {
      ok: result.value.ok === true,
      pid: first ? first.pid : result.value.starterPid ?? result.value.pid ?? null,
      hwnd: result.value.hwnd ?? (first ? first.hwnd : null),
      title: result.value.title ?? (first ? first.title : null),
      windows: moved,
      raw: result.value,
    }
    session.desk2 = { ...normalized, at: Date.now() }
    json(res, 200, normalized)
  })

  route('POST', '/dsh-virtual-desktop/desk2/input', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    const actions = ['click', 'move', 'down', 'up', 'type', 'key', 'wheel']
    if (!actions.includes(body.action)) {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    const hwnd = Number.isInteger(body.hwnd) ? body.hwnd : (session.desk2?.hwnd ?? null)
    if (hwnd === null) {
      json(res, 409, { ok: false, error: 'no-desk2-window' })
      return
    }
    const extra = ['-Hwnd', String(hwnd), '-Action', body.action]
    if (desk2Surface().object) extra.push('-DesktopName', cfg.desktopObjectName)
    for (const key of ['x', 'y']) {
      if (Number.isInteger(body[key])) extra.push('-' + key.toUpperCase(), String(body[key]))
    }
    if (typeof body.text === 'string') extra.push('-Text', body.text)
    if (typeof body.key === 'string') extra.push('-Key', body.key)
    if (typeof body.button === 'string') extra.push('-Button', body.button)
    if (desk2Surface().object) extra.push('-DesktopName', cfg.desktopObjectName)
    const result = await runPowerShell('tools/vd-input.ps1', extra, 30000)
    if (result.value === null) {
      json(res, 502, { ok: false, error: result.error ?? 'input-failed', raw: result.raw })
      return
    }
    json(res, 200, { ...result.value })
  })

  route('GET', '/dsh-virtual-desktop/desk2/state', async (req, res) => {
    const stateFile = join(tmpdir(), 'dsh-vd-compose', 'state.json')
    let state = null
    try {
      state = JSON.parse(readFileSync(stateFile, 'utf8'))
    } catch {}
    json(res, 200, { ok: true, last: session.desk2, state })
  })

  // Real virtual-desktop switch: enter = create + switch to a fresh desktop;
  // leave = walk back to the desktop DSH lives on. Verified by the helper.
  route('POST', '/dsh-virtual-desktop/vd', async (req, res) => {
    const body = await readBody(req, cfg.maxBodyBytes)
    if (body.action !== 'enter' && body.action !== 'leave') {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    const result = await runVd(body.action)
    json(res, 200, { ok: result.ok === true, action: body.action, error: result.error ?? null })
  })
  }

  /* ---------------------------------------------------- effect / cleanup */

  ctx.effect(() => {
    // Registration itself is an effect: unloading removes tools and routes
    // through the single serial disposer below, never concurrently.
    registerTools()
    registerRoutes()
    if (cfg.captureIdleMs > 0) {
      const watchdog = setInterval(() => {
        if (session.capture.child !== null && Date.now() - session.capture.lastHit > cfg.captureIdleMs) {
          stopCapture()
        }
      }, Math.max(1000, Math.floor(cfg.captureIdleMs / 2)))
      session.watchdog = watchdog
    }

    // The guest listener comes up with the plugin, before any session exists, so
    // a sandbox or VM that boots later can attach without touching this file
    // again. Availability is probed once, asynchronously, and never blocks load.
    if (cfg.guestEnabled) guest.ensureListening()
    /* A real second display of this session: plug it in immediately, so the
       panel has something to show the moment it opens. */
    if (cfg.backend === 'monitor' && cfg.monitorLaunchOnStart) startMonitorBackend()
    if (cfg.guestEnabled && cfg.backend === 'sandbox') {
      // `status` first: it is the probe that reports a sandbox that is already
      // running (started before this DSH process), which is what keeps the
      // connection gate open. `check` then reports whether the feature exists.
      guest.backendStatus()
        .then(() => guest.backendCheck())
        .then((r) => {
          session.guestCheck = r
          session.sandboxInstalled = r && r.sandboxInstalled === true
        })
        .catch(() => {})

      /* The gate has to follow reality: a sandbox closed from its own window, or
         started outside DSH, would otherwise leave sandboxRunning stale forever.
         Each probe costs a PowerShell spawn, so this is deliberately not a
         permanent heartbeat: it runs only while the panel is actually being
         looked at (something hit /frame or /stream recently) or while a session
         is expected to exist. A closed panel therefore costs nothing. */
      let probing = false
      session.guestProbe = setInterval(() => {
        if (probing || guest.state.connected) return
        // Pointless — and needlessly expensive — when the machine cannot have a
        // sandbox at all: the enable step has not been done, so there is nothing
        // to discover. Probing therefore waits for `check` to say the binaries
        // exist, which also keeps the idle plugin at zero process spawns.
        if (guest.state.sandboxInstalled !== true && session.sandboxInstalled !== true) return
        const panelVisible = Date.now() - session.capture.lastHit < Math.max(20000, cfg.captureIdleMs)
        if (!panelVisible && !guest.state.sandboxRunning) return
        probing = true
        guest.backendStatus().catch(() => {}).then(() => { probing = false })
      }, 12000)
    }

    // One disposer owns every ordered stop: no concurrent async teardown can
    // leave a PowerShell helper alive or kill it after the routes are gone.
    return async () => {
      session.disposed = true
      clearInterval(session.watchdog)
      clearInterval(session.guestProbe)
      interrupt('dispose', session.seq)
      try { await session.inputChain } catch {}
      stopMonitorBackend()
      guest.dispose()
      await stopFullscreen()
      await stopCapture()
      for (const item of disposers.splice(0)) disposeOne(item)
    }
  }, 'dsh-virtual-desktop: control plane and local helpers')
}
