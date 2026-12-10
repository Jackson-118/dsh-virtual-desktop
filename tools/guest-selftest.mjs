/**
 * guest-selftest.mjs — drives the real guest-link code path against a real
 * agent, without DSH and without the sandbox. Proves listener, decoder, frame
 * cache, cursor events, command round trip and UIA all work together.
 *
 *   node tools/guest-selftest.mjs [--port 47651] [--host 127.0.0.1]
 */
import { spawn } from 'node:child_process'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { createGuestLink } from '../guest-link.mjs'

const here = dirname(fileURLToPath(import.meta.url))
const pluginDir = join(here, '..')
const args = process.argv.slice(2)
const opt = (n, d) => { const i = args.indexOf(n); return i === -1 ? d : args[i + 1] }
const PORT = Number(opt('--port', 47651))
const HOST = opt('--host', '127.0.0.1')

const log = (...a) => console.log('[selftest]', ...a)
const link = createGuestLink({
  port: PORT,
  bindAll: false,
  pluginDir,
  sandboxScript: join(pluginDir, 'sandbox.ps1'),
  memoryMB: 2048,
  fps: 10,
  quality: 50,
  // This harness deliberately attaches a host-local agent to test the channel, so
  // it opts out of both production gates (loopback refusal + sandbox expectation).
  allowLoopback: true,
  guestExpected: () => true,
  log,
})

link.ensureListening()
await new Promise((r) => setTimeout(r, 400))
log('listening =', link.state.listening, link.state.lastListenError ?? '')

const agent = spawn('powershell.exe', [
  '-NoProfile', '-ExecutionPolicy', 'Bypass',
  '-File', join(pluginDir, 'agent', 'guest-agent.ps1'),
  '-HostOverride', HOST, '-Port', String(PORT), '-Fps', '10', '-Quality', '50',
], { windowsHide: true })
agent.on('error', (e) => log('agent spawn error', e.message))

const wait = (ms) => new Promise((r) => setTimeout(r, ms))
await wait(3500)

const s1 = link.summary()
log('after 3.5s: connected=' + s1.connected + ' seq=' + s1.seq + ' fps=' + s1.fps
  + ' frameBytes=' + s1.frameBytes + ' cursor=' + s1.cursor.x + ',' + s1.cursor.y
  + ' hello=' + JSON.stringify(s1.hello))

const ping = await link.command({ cmd: 'ping' })
log('ping ->', JSON.stringify(ping))

const fg = await link.command({ cmd: 'fg' })
log('fg ->', JSON.stringify(fg).slice(0, 160))

const uia = await link.command({ cmd: 'uia', depth: 2, max: 40 }, 15000)
let nodes = 0
try { nodes = JSON.parse(uia.text).nodes.length } catch {}
log('uia -> ok=' + uia.ok + ' nodes=' + nodes + (uia.text ? ' bytes=' + uia.text.length : ' err=' + uia.error))

await wait(1500)
const s2 = link.summary()
log('final: seq=' + s2.seq + ' fps=' + s2.fps + ' avg=' + s2.avgFrameBytes + 'B commands=' + JSON.stringify(s2.commands))

const pass = s2.seq > 5 && ping.ok === true && nodes > 0
log(pass ? 'RESULT: PASS' : 'RESULT: FAIL')

try { agent.kill() } catch {}
link.dispose()
process.exit(pass ? 0 : 1)
