#!/usr/bin/env node
/**
 * agent-probe.mjs — host-side listener / diagnostic for guest-agent.ps1.
 *
 * Serves two jobs:
 *   1. Let the agent be validated on the host itself, before Windows Sandbox is
 *      even enabled (run the agent with -HostOverride 127.0.0.1).
 *   2. Give a real wire decoder when the plugin misbehaves, so "no picture"
 *      stops being a mystery: it prints hello/frame/cursor/ack per packet.
 *
 * Usage:
 *   node tools/agent-probe.mjs                       # listen :47650, dump stats
 *   node tools/agent-probe.mjs --shot out.jpg        # also save the newest frame
 *   node tools/agent-probe.mjs --cmd '{"cmd":"click","x":0.5,"y":0.5}'
 *   node tools/agent-probe.mjs --cmd '{"cmd":"uia"}' --uia
 *
 * Frame/cursor/ack codec must stay byte-for-byte identical with the protocol
 * header in agent/guest-agent.ps1.
 */
import net from 'node:net'
import fs from 'node:fs'
import path from 'node:path'

const args = process.argv.slice(2)
const getOpt = (name, dflt) => {
  const i = args.indexOf(name)
  return i === -1 ? dflt : args[i + 1]
}
const PORT = Number(getOpt('--port', process.env.DSH_VD_AGENT_PORT || 47650))
const SHOT = getOpt('--shot', null)
const CMD = getOpt('--cmd', null)
const RAW = getOpt('--raw', null)
const CMD_FILE = getOpt('--cmdfile', null)
const SHOW_UIA = args.includes('--uia')
const QUIET = args.includes('--quiet')

const say = (...a) => { if (!QUIET) console.log(...a) }

// hello payload is 7 int32 (sw,sh,vl,vt,vw,vh,quality) => 4 + 28 = 32 bytes.
const HEADER = { VDHL: 32, VDCU: 20 }

function decode(buf, sink) {
  let pos = 0
  while (buf.length - pos >= 4) {
    const magic = buf.toString('latin1', pos, pos + 4)
    if (!/^VD[A-Z]{2}$/.test(magic)) { pos++; continue }
    if (magic === 'VDHL') {
      if (buf.length - pos < HEADER.VDHL) break
      const f = []
      for (let i = 0; i < 6; i++) f.push(buf.readInt32LE(pos + 4 + i * 4))
      sink({ t: 'hello', w: f[0], h: f[1], vx: f[2], vy: f[3], vw: f[4], vh: f[5], quality: buf.readInt32LE(pos + 28) })
      pos += HEADER.VDHL
      continue
    }
    if (magic === 'VDCU') {
      if (buf.length - pos < HEADER.VDCU) break
      sink({ t: 'cursor', x: buf.readInt32LE(pos + 4), y: buf.readInt32LE(pos + 8), visible: buf.readInt32LE(pos + 12), down: buf.readInt32LE(pos + 16) })
      pos += HEADER.VDCU
      continue
    }
    // frame / ack / uia all share: magic, then ints, last int = payload length
    if (buf.length - pos < 8) break
    if (magic === 'VDFR') {
      if (buf.length - pos < 20) break
      const len = buf.readInt32LE(pos + 16)
      if (len <= 0 || len > 64 * 1024 * 1024) { pos++; continue }
      if (buf.length - pos - 20 < len) break
      sink({
        t: 'frame', seq: buf.readInt32LE(pos + 4), w: buf.readInt32LE(pos + 8),
        h: buf.readInt32LE(pos + 12), len, jpeg: buf.subarray(pos + 20, pos + 20 + len),
      })
      pos += 20 + len
      continue
    }
    const id = buf.readInt32LE(pos + 4)
    if (buf.length - pos < 16) break
    const ok = buf.readInt32LE(pos + 8)
    const len = buf.readInt32LE(pos + 12)
    if (len < 0 || len > 64 * 1024 * 1024) { pos++; continue }
    if (buf.length - pos - 16 < len) break
    const text = buf.toString('utf8', pos + 16, pos + 16 + len)
    sink({ t: magic === 'VDUI' ? 'uia' : 'ack', id, ok, text })
    pos += 16 + len
  }
  return buf.subarray(pos)
}

let socket = null
const stats = { frames: 0, bytes: 0, cursors: 0, hello: null, lastCursor: null, lastFrame: null }

const server = net.createServer((sock) => {
  socket = sock
  sock.setNoDelay(true)
  let acc = Buffer.alloc(0)
  console.log('[probe] agent connected from ' + sock.remoteAddress + ':' + sock.remotePort)
  sock.on('data', (chunk) => {
    // --raw keeps an untouched copy of the byte stream for header forensics.
    if (RAW) fs.appendFileSync(RAW, chunk)
    acc = decode(Buffer.concat([acc, chunk]), (p) => {
      if (p.t === 'hello') {
        stats.hello = p
        console.log('[hello] screen ' + p.w + 'x' + p.h + ' virtual ' + p.vw + 'x' + p.vh
          + ' at ' + p.vx + ',' + p.vy + ' q=' + p.quality)
      } else if (p.t === 'frame') {
        stats.frames++
        stats.bytes += p.len
        stats.lastFrame = p
        if (stats.frames % 20 === 1) console.log('[frame] #' + p.seq + ' ' + p.w + 'x' + p.h + ' ' + p.len + 'B')
      } else if (p.t === 'cursor') {
        stats.cursors++
        stats.lastCursor = p
      } else if (p.t === 'ack') {
        console.log('[ack] id=' + p.id + ' ok=' + p.ok + (p.text ? ' ' + p.text : ''))
      } else if (p.t === 'uia') {
        let j = null
        try { j = JSON.parse(p.text) } catch { }
        if (!j) { console.log('[uia] unparsable: ' + p.text.slice(0, 200)); return }
        console.log('[uia] foreground=' + j.fg + ' nodes=' + j.count + (j.trunc ? ' (truncated)' : ''))
        if (SHOW_UIA) {
          for (const n of (j.nodes || []).slice(0, 40)) {
            console.log('   ' + n.t.padEnd(11) + ' ' + String(n.x).padStart(5) + ',' + String(n.y).padStart(5)
              + ' ' + String(n.w).padStart(5) + 'x' + String(n.h).padStart(4)
              + '  ' + (n.n || '').slice(0, 46))
          }
        }
      }
    })
  })
  sock.on('close', () => { console.log('[probe] agent disconnected'); socket = null })
  sock.on('error', (e) => console.log('[probe] socket error ' + e.message))
})

server.listen(PORT, '0.0.0.0', () => {
  console.log('[probe] listening on 0.0.0.0:' + PORT)
  console.log('[probe] start the agent:  powershell -NoProfile -ExecutionPolicy Bypass -File '
    + path.resolve('agent/guest-agent.ps1') + ' -HostOverride 127.0.0.1')
})

if (CMD) {
  const send = () => {
    if (!socket) { setTimeout(send, 300); return }
    const body = Buffer.from(CMD, 'utf8')
    const head = Buffer.alloc(8)
    head.write('VDCT', 0, 'latin1')
    head.writeInt32LE(body.length, 4)
    socket.write(Buffer.concat([head, body]))
    console.log('[probe] sent ' + CMD)
  }
  send()
}

// --cmdfile drains a text file of one JSON command per line, so a sequence of
// commands can be pushed into a running agent across several tool calls.
if (CMD_FILE) {
  let consumed = 0
  setInterval(() => {
    if (!socket) return
    let text = ''
    try { text = fs.readFileSync(CMD_FILE, 'utf8') } catch { return }
    if (text.length <= consumed) return
    const lines = text.slice(consumed).split('\n').map((l) => l.trim()).filter(Boolean)
    consumed = text.length
    for (const line of lines) {
      const body = Buffer.from(line, 'utf8')
      const head = Buffer.alloc(8)
      head.write('VDCT', 0, 'latin1')
      head.writeInt32LE(body.length, 4)
      socket.write(Buffer.concat([head, body]))
      console.log('[probe] >> ' + line)
    }
  }, 250)
}

const report = () => {
  console.log('[stats] frames=' + stats.frames + ' avg='
    + (stats.frames ? Math.round(stats.bytes / stats.frames) : 0) + 'B  cursors=' + stats.cursors
    + (stats.lastCursor ? '  cursor=' + stats.lastCursor.x + ',' + stats.lastCursor.y : ''))
  // Refresh the sample frame continuously, so a plain Ctrl-C never loses it.
  if (SHOT && stats.lastFrame) {
    try { fs.writeFileSync(SHOT, stats.lastFrame.jpeg) } catch { }
  }
}
setInterval(report, 2000)

process.on('SIGINT', () => {
  report()
  if (SHOT && stats.lastFrame) {
    fs.writeFileSync(SHOT, stats.lastFrame.jpeg)
    console.log('[probe] saved ' + SHOT + ' (' + stats.lastFrame.len + 'B)')
  }
  process.exit(0)
})
