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
import { spawn } from 'node:child_process'
import { appendFileSync, existsSync, statSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { defineTool } from '@deepseek-ai/dsh-tools'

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
  captureQuality: field('number', 62, 20, 100),
  captureScale: field('number', 0.5, 0.25, 1),
  captureMode: field('string', 'hybrid', 0, 0),
  captureTimeoutMs: field('number', 5000, 500, 30000),
  captureIdleMs: field('number', 30000, 5000, 600000),
  inputCommandTimeoutMs: field('number', 5000, 500, 30000),
  panelWidth: field('number', 420, 200, 2400),
  panelHeight: field('number', 262, 140, 1600),
  minPanelWidth: field('number', 240, 160, 1200),
  minPanelHeight: field('number', 150, 100, 900),
  maxPanelWidthRatio: field('number', 0.9, 0.3, 1),
  maxPanelHeightRatio: field('number', 0.9, 0.3, 1),
  panelRight: field('number', 20, 0, 400),
  panelBottom: field('number', 104, 0, 400),
  areaGate: field('number', 0.33, 0.05, 1),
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
    inputChain: Promise.resolve(),
    generation: 0,
    activeInput: null,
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
      child.stdout.on('data', (chunk) => { buffer += chunk })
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
    try {
      const child = spawn(resolvePsExecutable(cfg.psExecutable), psArgs('fullscreen.ps1', [
        '-IntervalMs', String(Math.max(33, Math.floor(cfg.captureIntervalMs / 2))),
        '-Maximized',
      ]), { windowsHide: false, stdio: ['pipe', 'pipe', 'pipe'] })
      logLine('spawn fullscreen (titled window)')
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
            + '；AI 注入' + (value.aiEnabled ? '已开' : '默认关') + '。',
        }],
      },
      async execute(_args, exec) {
        if (exec.signal?.aborted) throw exec.signal.reason ?? new Error('ABORTED')
        return {
          state: session.uiState,
          areaRatio: session.areaRatio,
          gateOpen: session.gateOpen,
          aiEnabled: session.aiEnabled,
          screen: { ...session.capture.screen },
        }
      },
    })))
  }

  function registerRoutes() {
  route('GET', '/dsh-virtual-desktop/status', (req, res) => {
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
      },
      build: { version: buildVersion },
      maximize: { mode: session.fullscreen.mode, error: session.fullscreen.error },
      vd: { lastAction: session.vd.action, ok: session.vd.ok, error: session.vd.error },
      wire: { signal: false, tools: ['vd_desktop_open', 'vd_desktop_status'] },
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
      const frame = await waitForFrame()
      res.writeHead(200, {
        'content-type': 'image/jpeg',
        'cache-control': 'no-store',
        'x-dsh-vd-seq': String(session.capture.seq),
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
    const mouseTypes = ['move', 'down', 'up', 'click', 'scroll']
    const allTypes = [...mouseTypes, 'key']
    if (!allTypes.includes(body.type) || !['human', 'ai'].includes(body.source)) {
      json(res, 400, { ok: false, error: 'bad-request' })
      return
    }
    if ((body.type === 'move' || body.type === 'click' || body.type === 'scroll') && !session.gateOpen) {
      json(res, 403, { ok: false, error: 'gate-closed' })
      return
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

    // One disposer owns every ordered stop: no concurrent async teardown can
    // leave a PowerShell helper alive or kill it after the routes are gone.
    return async () => {
      session.disposed = true
      clearInterval(session.watchdog)
      interrupt('dispose', session.seq)
      try { await session.inputChain } catch {}
      await stopFullscreen()
      await stopCapture()
      for (const item of disposers.splice(0)) disposeOne(item)
    }
  }, 'dsh-virtual-desktop: control plane and local helpers')
}
