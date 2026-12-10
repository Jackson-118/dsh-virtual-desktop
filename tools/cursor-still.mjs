/* Proof for "clicking the mirror moved my real mouse".
   Reads the OS cursor position, dispatches a real pointerdown/up at the centre
   of the picture through CDP, then reads the cursor again. A correct refusal
   leaves it exactly where it was. */
import { execFileSync } from 'node:child_process'

const opt = (name, fallback) => {
  const i = process.argv.indexOf(name)
  return i > -1 && process.argv[i + 1] ? process.argv[i + 1] : fallback
}
const CDP = opt('--cdp', 'http://127.0.0.1:9333')

function cursorPos() {
  const ps = `Add-Type -AssemblyName System.Windows.Forms; $p=[System.Windows.Forms.Cursor]::Position; "$($p.X),$($p.Y)"`
  return execFileSync('powershell.exe', ['-NoProfile', '-Command', ps], { encoding: 'utf8' }).trim()
}

async function cdp(path, expr) {
  const targets = await (await fetch(CDP + '/json')).json()
  const page = targets.find((t) => t.type === 'page' && /DeepSeek|DSH|harness/i.test(t.url + t.title)) ?? targets.find((t) => t.type === 'page')
  if (!page) throw new Error('no page target')
  const ws = new WebSocket(page.webSocketDebuggerUrl)
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = () => rej(new Error('ws failed')) })
  const id = Math.floor(Math.random() * 1e6)
  const done = new Promise((res) => {
    ws.onmessage = (e) => {
      const msg = JSON.parse(e.data)
      if (msg.id === id) res(msg.result)
    }
  })
  ws.send(JSON.stringify({ id, method: 'Runtime.evaluate', params: { expression: expr, awaitPromise: true, returnByValue: true } }))
  const result = await done
  ws.close()
  return result?.result?.value
}

const before = cursorPos()
const dispatched = await cdp('/dsh', `(() => {
  const img = [...document.querySelectorAll('img')].find((i) => (i.src || '').includes('/dsh-virtual-desktop/'))
  if (!img) return 'no-picture'
  const r = img.getBoundingClientRect()
  const x = r.left + r.width / 2
  const y = r.top + r.height / 2
  const send = (type, buttons) => img.dispatchEvent(new PointerEvent(type, {
    bubbles: true, cancelable: true, clientX: x, clientY: y, button: 0, buttons, pointerType: 'mouse', isPrimary: true,
  }))
  send('pointermove', 0)
  send('pointerdown', 1)
  send('pointerup', 0)
  return 'dispatched'
})()`)

await new Promise((r) => setTimeout(r, 700))
const after = cursorPos()
const [bx, by] = before.split(',').map(Number)
const [ax, ay] = after.split(',').map(Number)
console.log(`[cursor] dispatched=${dispatched} before=${before} after=${after}`)
console.log(`RESULT:${JSON.stringify({ moved: bx !== ax || by !== ay, before, after })}`)
