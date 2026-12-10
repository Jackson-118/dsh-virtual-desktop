/**
 * guest-link.mjs — host side of the real second desktop.
 *
 * WHY THIS EXISTS
 *   The panel used to mirror the primary screen, which is not a second desktop:
 *   same windows, same tray, same Wallpaper Engine. A separate Windows session
 *   (Windows Sandbox or a VM) is the only way to get a desktop that shares
 *   nothing with the one the user is playing on. The agent inside that session
 *   dials OUT to this listener, so:
 *
 *     - frames, cursor state and UIA trees arrive over one TCP socket
 *     - input commands are executed INSIDE the guest session
 *     - the host never calls SendInput, so the user's game keeps focus, input
 *       and pixels untouched
 *
 * PROTOCOL (little-endian int32, identical to agent/guest-agent.ps1)
 *     hello  "VDHL" sw sh vl vt vw vh quality            (32 bytes)
 *     frame  "VDFR" seq w h len <jpeg>                   (20 + len)
 *     cursor "VDCU" x y visible down                      (20 bytes)
 *     ack    "VDOK" id ok len <utf8>                     (16 + len)
 *     uia    "VDUI" id ok len <utf8 json>                (16 + len)
 *     cmd    "VDCT" len <utf8 json>                      (8 + len)
 *
 * The cursor is a separate event and is NOT drawn into the frame. Painting it
 * into the picture would dirty every frame on a 1 px move and cost encoder
 * bandwidth, and Windows hides the system cursor whenever the last input was
 * from the keyboard. The client draws it as an overlay instead.
 */
import net from 'node:net'
import { spawn } from 'node:child_process'
import { existsSync } from 'node:fs'

const PACK = { VDHL: 32, VDCU: 20 }
const MAX_FRAME = 32 * 1024 * 1024
const FPS_WINDOW = 2000

function parseFrame(buf, pos, sink) {
  /** Decode one packet at pos; returns new pos or -1 when incomplete. */
  const magic = buf.toString('latin1', pos, pos + 4)
  if (magic === 'VDFR') {
    if (buf.length - pos < 20) return -1
    const len = buf.readInt32LE(pos + 16)
    if (len <= 0 || len > MAX_FRAME) return -2
    if (buf.length - pos - 20 < len) return -1
    sink({
      t: 'frame',
      seq: buf.readInt32LE(pos + 4),
      w: buf.readInt32LE(pos + 8),
      h: buf.readInt32LE(pos + 12),
      len,
      jpeg: buf.subarray(pos + 20, pos + 20 + len),
    })
    return pos + 20 + len
  }
  if (magic === 'VDHL') {
    if (buf.length - pos < PACK.VDHL) return -1
    sink({
      t: 'hello',
      w: buf.readInt32LE(pos + 4), h: buf.readInt32LE(pos + 8),
      vx: buf.readInt32LE(pos + 12), vy: buf.readInt32LE(pos + 16),
      vw: buf.readInt32LE(pos + 20), vh: buf.readInt32LE(pos + 24),
      quality: buf.readInt32LE(pos + 28),
    })
    return pos + PACK.VDHL
  }
  if (magic === 'VDCU') {
    if (buf.length - pos < PACK.VDCU) return -1
    sink({
      t: 'cursor',
      x: buf.readInt32LE(pos + 4), y: buf.readInt32LE(pos + 8),
      visible: buf.readInt32LE(pos + 12), down: buf.readInt32LE(pos + 16),
    })
    return pos + PACK.VDCU
  }
  if (magic === 'VDOK' || magic === 'VDUI') {
    if (buf.length - pos < 16) return -1
    const len = buf.readInt32LE(pos + 12)
    if (len < 0 || len > MAX_FRAME) return -2
    if (buf.length - pos - 16 < len) return -1
    sink({
      t: magic === 'VDUI' ? 'uia' : 'ack',
      id: buf.readInt32LE(pos + 4),
      ok: buf.readInt32LE(pos + 8) === 1,
      text: buf.toString('utf8', pos + 16, pos + 16 + len),
    })
    return pos + 16 + len
  }
  return -3
}

export function createGuestLink(options) {
  const {
    port = 47650,
    bindAll = true,
    sandboxScript,
    pluginDir,
    psExecutable = 'powershell.exe',
    memoryMB = 3072,
    fps = 12,
    quality = 55,
    commandTimeoutMs = 8000,
    log = () => {},
    boundary = 'dshvdguest',
    // Debug-only escape hatch: an agent running on the host can drive the real
    // desktop, so loopback peers are refused unless the caller opts in.
    allowLoopback = false,
    /* The mirror image of allowLoopback: with the monitor backend the only
       legitimate agent is this PC's own (127.0.0.1). A leftover Windows Sandbox
       guest keeps dialling in after the user switched backends, and because a new
       connection replaces the current one, that stale session would steal the
       panel every few seconds. Refuse non-loopback peers there. */
    allowRemote = true,
    // A connection is only accepted while a real guest session is expected to
    // exist. Without this gate any local process can dial in, and the panel then
    // shows — and lets the model drive — the ordinary desktop under the label
    // "second desktop", which is precisely the confusion this feature caused once.
    guestExpected = () => false,
  } = options

  const state = {
    listening: false,
    lastListenError: null,
    connected: false,
    peer: null,
    hello: null,
    frame: null,
    seq: 0,
    bytes: 0,
    frameAt: 0,
    stamps: [],
    fps: 0,
    cursor: { x: -1, y: -1, visible: 0, down: 0, at: 0 },
    lastAck: null,
    lastUia: null,
    streams: new Set(),
    sandboxPid: 0,
    sandboxRunning: false,
    sandboxStartedAt: 0,
    rejected: 0,
    sandboxState: null,
    sandboxError: null,
    commandsSent: 0,
    commandsFailed: 0,
  }

  let server = null
  let socket = null
  let buffer = Buffer.alloc(0)
  let nextId = 1
  const pending = new Map()

  /* ------------------------------------------------------------ listener */

  function consume(chunk) {
    buffer = buffer.length === 0 ? chunk : Buffer.concat([buffer, chunk])
    let pos = 0
    let guard = 0
    while (buffer.length - pos >= 4 && guard++ < 5000) {
      const before = pos
      const r = parseFrame(buffer, pos, deliver)
      if (r === -1) break
      if (r === -2) { state.protocolError = 'bad length at ' + pos; pos += 4; continue }
      if (r === -3) { pos += 1; continue }
      if (r <= before) { pos = before + 1; continue }
      pos = r
    }
    buffer = pos > 0 ? buffer.subarray(pos) : buffer
    if (buffer.length > 96 * 1024 * 1024) {
      // A stuck decoder must not eat the machine.
      log('guest stream buffer overflow, resyncing')
      buffer = Buffer.alloc(0)
    }
  }

  function deliver(ev) {
    if (ev.t === 'hello') {
      state.hello = { w: ev.w, h: ev.h, vx: ev.vx, vy: ev.vy, vw: ev.vw, vh: ev.vh, quality: ev.quality }
      state.stamps = []
      log('guest hello ' + ev.w + 'x' + ev.h + ' q=' + ev.quality)
      return
    }
    if (ev.t === 'frame') {
      state.frame = Buffer.from(ev.jpeg)
      state.seq = ev.seq
      state.bytes += ev.len
      state.frameAt = Date.now()
      const cut = state.frameAt - FPS_WINDOW
      state.stamps.push(state.frameAt)
      while (state.stamps.length > 2 && state.stamps[0] < cut) state.stamps.shift()
      const span = state.stamps[state.stamps.length - 1] - state.stamps[0]
      if (span > 200) state.fps = Math.round(((state.stamps.length - 1) / span) * 1000)
      pushToStreams(state.frame)
      return
    }
    if (ev.t === 'cursor') {
      state.cursor = { x: ev.x, y: ev.y, visible: ev.visible, down: ev.down, at: Date.now() }
      return
    }
    if (ev.t === 'ack' || ev.t === 'uia') {
      const wait = pending.get(ev.id)
      if (wait) {
        pending.delete(ev.id)
        clearTimeout(wait.timer)
        wait.resolve({ ok: ev.ok, text: ev.text, t: ev.t })
      } else {
        log('guest ' + ev.t + ' for unknown id ' + ev.id)
      }
      if (ev.t === 'ack') state.lastAck = { id: ev.id, ok: ev.ok, text: ev.text, at: Date.now() }
      if (ev.t === 'uia') state.lastUia = { ok: ev.ok, text: ev.text, at: Date.now() }
    }
  }

  function pushToStreams(jpeg) {
    if (!state.streams.size) return
    const head = Buffer.from(
      '--' + boundary + '\r\nContent-Type: image/jpeg\r\nContent-Length: '
      + jpeg.length + '\r\n\r\n', 'ascii')
    for (const res of [...state.streams]) {
      try {
        res.write(head)
        res.write(jpeg)
        res.write('\r\n')
      } catch {
        state.streams.delete(res)
      }
    }
  }

  function ensureListening() {
    if (state.listening) return { ok: true }
    try {
      server = net.createServer((sock) => {
        const peer = sock.remoteAddress + ':' + sock.remotePort
        let expected = false
        try { expected = guestExpected() === true } catch { expected = false }
        // Refuse a host-local agent by default: accepting it would let panel input
        // land on the user's own desktop, the one failure mode this feature exists
        // to prevent. The sandbox connects from its NAT subnet, so it passes.
        const loopback = /^(127\.|::1$|::ffff:127\.)/.test(String(sock.remoteAddress))
        if (!allowLoopback && (loopback || !expected)) {
          state.rejected = (state.rejected ?? 0) + 1
          log('guest refused from ' + peer + (loopback ? ' (loopback peer)' : ' (no sandbox session running)')
            + '; start the second desktop, or set guestAllowLocalDebug for channel debugging')
          try { sock.destroy() } catch {}
          return
        }
        if (!allowRemote && !loopback) {
          state.rejected = (state.rejected ?? 0) + 1
          log('guest refused from ' + peer + ' (monitor backend only accepts this PC)')
          try { sock.destroy() } catch {}
          return
        }
        // One guest at a time: a newer agent replaces a stale socket instead of
        // two sessions fighting over the panel.
        if (socket) {
          try { socket.destroy() } catch {}
        }
        socket = sock
        buffer = Buffer.alloc(0)
        state.connected = true
        state.peer = peer
        state.connectedAt = Date.now()
        sock.setNoDelay(true)
        log('guest connected from ' + state.peer)
        sock.on('data', consume)
        sock.on('end', () => { state.connected = false; log('guest ended') })
        sock.on('close', () => {
          if (socket === sock) socket = null
          state.connected = Boolean(socket)
        })
        sock.on('error', (e) => { log('guest socket error ' + e.message) })
      })
      server.on('error', (e) => {
        state.lastListenError = e.code + ': ' + e.message
        state.listening = false
        log('guest listen error ' + state.lastListenError)
      })
      // 0.0.0.0 is required: the sandbox reaches the host through its NAT
      // gateway address, not through 127.0.0.1.
      server.listen(port, bindAll ? '0.0.0.0' : '127.0.0.1', () => { state.listening = true })
      state.lastListenError = null
      return { ok: true }
    } catch (error) {
      state.lastListenError = String(error?.message ?? error)
      return { ok: false, error: state.lastListenError }
    }
  }

  /* ------------------------------------------------------------- commands */

  function command(obj, timeoutMs = commandTimeoutMs) {
    if (!socket || socket.destroyed) {
      state.commandsFailed += 1
      return Promise.resolve({ ok: false, error: 'guest-offline' })
    }
    const id = nextId++
    const payload = JSON.stringify({ ...obj, id })
    const body = Buffer.from(payload, 'utf8')
    const head = Buffer.alloc(8)
    head.write('VDCT', 0, 'latin1')
    head.writeInt32LE(body.length, 4)
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        pending.delete(id)
        state.commandsFailed += 1
        resolve({ ok: false, error: 'timeout', cmd: obj.cmd })
      }, timeoutMs)
      pending.set(id, { resolve, timer })
      try {
        socket.write(Buffer.concat([head, body]))
        state.commandsSent += 1
      } catch (error) {
        pending.delete(id)
        clearTimeout(timer)
        state.commandsFailed += 1
        resolve({ ok: false, error: 'write-failed: ' + String(error?.message ?? error) })
      }
    })
  }

  /* ------------------------------------------------------ sandbox control */

  function runSandbox(action, extra = []) {
    return new Promise((resolve) => {
      if (!sandboxScript || !existsSync(sandboxScript)) {
        resolve({ ok: false, error: 'sandbox-script-missing', path: sandboxScript })
        return
      }
      const args = [
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', sandboxScript,
        '-Action', action, '-Json', '-Port', String(port),
        '-MemoryMB', String(memoryMB), '-Fps', String(fps), '-Quality', String(quality),
        ...extra,
      ]
      let out = ''
      let err = ''
      let child
      try {
        child = spawn(psExecutable, args, { windowsHide: true, cwd: pluginDir })
      } catch (error) {
        resolve({ ok: false, error: 'spawn-failed: ' + String(error?.message ?? error) })
        return
      }
      const finish = (code) => {
        const line = out.trim().split('\n').filter((l) => l.trim().startsWith('{')).pop()
        let parsed = null
        try { parsed = line ? JSON.parse(line) : null } catch { parsed = null }
        if (parsed) { resolve(parsed); return }
        resolve({
          ok: false,
          error: 'no-json-output',
          code,
          stdout: out.trim().slice(-400),
          stderr: err.trim().slice(-400),
        })
      }
      child.stdout.on('data', (d) => { out += d.toString() })
      child.stderr.on('data', (d) => { err += d.toString() })
      child.on('error', (e) => { state.sandboxError = e.message; resolve({ ok: false, error: e.message }) })
      child.on('close', finish)
      setTimeout(() => { try { if (child.exitCode === null) child.kill() } catch {} }, 25000)
    })
  }

  async function backendStatus() {
    const r = await runSandbox('status')
    state.sandboxState = r
    if (r && typeof r.running === 'boolean') markRunning(r.running)
    return r
  }

  /* Track when the session came up so a sandbox that boots but never attaches an
     agent can be reported as stalled. Without this, the worst remaining failure
     (agent inside the sandbox cannot reach the host) is indistinguishable from
     "not started yet", and the panel just sits there with no explanation. */
  function markRunning(running) {
    if (running === true) {
      if (!state.sandboxRunning) state.sandboxStartedAt = Date.now()
      state.sandboxRunning = true
    } else {
      state.sandboxRunning = false
      state.sandboxStartedAt = 0
    }
  }

  async function backendStart() {
    ensureListening()
    const r = await runSandbox('start', ['-Firewall'])
    if (r && r.pid) state.sandboxPid = Number(r.pid)
    if (r && r.error) state.sandboxError = r.error
    // Set before the agent can possibly call in: the sandbox boots in seconds and
    // its first connection would otherwise be refused by the expectation gate.
    if (r && r.ok !== false) markRunning(true)
    return r
  }

  async function backendStop() {
    const r = await runSandbox('stop')
    state.sandboxPid = 0
    markRunning(false)
    return r
  }

  async function backendCheck() {
    const r = await runSandbox('check')
    state.sandboxState = r
    return r
  }

  /* One-time enablement, requested from the panel.
     Elevation cannot be inherited — it has to be a new, elevated process with the
     user's consent — so this asks Windows for exactly that and returns as soon as
     the prompt is up. The answer is only real after a restart, which is why the
     result says so instead of pretending the sandbox is now available. */
  function backendEnable() {
    return new Promise((resolve) => {
      // The one-time feature enable script ships at the package root; the
      // tools/ copy is the dev-time original and stays as a fallback.
      const candidates = [
        join(pluginDir, 'enable-second-desktop.ps1'),
        join(pluginDir, 'tools', 'enable-second-desktop.ps1'),
      ]
      const script = candidates.find((p) => existsSync(p))
      if (!sandboxScript || !existsSync(sandboxScript)) {
        resolve({ ok: false, error: 'sandbox-script-missing', path: sandboxScript })
        return
      }
      if (!script) {
        resolve({ ok: false, error: 'enable-script-missing', path: candidates })
        return
      }
      const inner = "Start-Process -FilePath '" + psExecutable + "' -ArgumentList "
        + "'-NoProfile','-ExecutionPolicy','Bypass','-File','" + script + "','-Sandbox'"
        + ' -Verb RunAs'
      let child
      try {
        child = spawn(psExecutable, [
          '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', inner,
        ], { windowsHide: true })
      } catch (error) {
        resolve({ ok: false, error: 'spawn-failed: ' + String(error?.message ?? error) })
        return
      }
      let err = ''
      child.stderr.on('data', (d) => { err += d.toString() })
      child.on('error', (e) => resolve({ ok: false, error: e.message }))
      child.on('close', () => {
        if (err.trim()) {
          resolve({ ok: false, error: 'elevation-failed', detail: err.trim().slice(-300) })
          return
        }
        resolve({
          ok: true,
          elevationRequested: true,
          needsRestart: true,
          hint: 'Confirm the UAC prompt, wait for the script to finish, then restart Windows once.',
        })
      })
      setTimeout(() => { try { if (child.exitCode === null) child.kill() } catch {} }, 8000)
    })
  }

  /* --------------------------------------------------------------- report */

  function summary() {
    return {
      listening: state.listening,
      listenError: state.lastListenError,
      connected: state.connected,
      peer: state.peer,
      hello: state.hello,
      seq: state.seq,
      frameAgeMs: state.frameAt ? Date.now() - state.frameAt : null,
      frameBytes: state.frame ? state.frame.length : 0,
      fps: state.fps,
      avgFrameBytes: state.seq ? Math.round(state.bytes / state.seq) : 0,
      cursor: state.cursor,
      lastAck: state.lastAck,
      uiaNodes: (() => {
        if (!state.lastUia || !state.lastUia.ok) return null
        try { return JSON.parse(state.lastUia.text).nodes?.length ?? null } catch { return null }
      })(),
      commands: { sent: state.commandsSent, failed: state.commandsFailed },
      // Non-zero means something tried to attach as the second desktop while no
      // sandbox was running; the log names the peer.
      rejected: state.rejected,
      streams: state.streams.size,
      sandboxPid: state.sandboxPid,
      sandboxRunning: state.sandboxRunning,
      sandboxInstalled: state.sandboxState ? state.sandboxState.sandboxInstalled === true : null,
      sandboxRebootPending: state.sandboxState ? state.sandboxState.rebootPending === true : null,
      sandboxUptimeMs: state.sandboxStartedAt ? Date.now() - state.sandboxStartedAt : 0,
      sandboxStalled: state.sandboxRunning && !state.connected
        && state.sandboxStartedAt > 0 && (Date.now() - state.sandboxStartedAt) > 60000,
      sandbox: state.sandboxState,
      config: { port, bindAll, memoryMB, fps, quality },
    }
  }

  function dispose() {
    for (const res of state.streams) { try { res.end() } catch {} }
    state.streams.clear()
    for (const { resolve, timer } of pending.values()) { clearTimeout(timer); resolve({ ok: false, error: 'disposed' }) }
    pending.clear()
    if (socket) { try { socket.destroy() } catch {} socket = null }
    if (server) { try { server.close() } catch {} server = null }
    state.listening = false
    state.connected = false
  }

  return {
    state,
    ensureListening,
    command,
    summary,
    dispose,
    streams: state.streams,
    get frame() { return state.frame },
    backendStatus,
    backendStart,
    backendStop,
    backendEnable,
    backendCheck,
  }
}
