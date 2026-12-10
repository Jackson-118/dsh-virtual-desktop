// Keeps one CDP connection open and republishes the page as a JPEG on disk.
// Chromium draws through the GPU compositor, so GDI (PrintWindow/BitBlt) gives
// a white or black rectangle for it — measured, not assumed. CDP is the only
// channel that returns real pixels for a window that is parked off-screen.
import fs from "node:fs";

const arg = (k, d) => {
  const i = process.argv.indexOf("--" + k);
  return i > 0 ? process.argv[i + 1] : d;
};

const port = Number(arg("port", 9222));
const out = arg("out", process.cwd() + "/frame.jpg");
const interval = Number(arg("interval", 140));
const quality = Number(arg("quality", 72));

let ws;
let id = 0;
const pending = new Map();

function once(method, params) {
  return new Promise((resolve, reject) => {
    const myId = ++id;
    pending.set(myId, { resolve, reject });
    ws.send(JSON.stringify({ id: myId, method, params: params || {} }));
  });
}

async function findPage() {
  for (let i = 0; i < 60; i++) {
    try {
      const r = await fetch(`http://127.0.0.1:${port}/json/list`);
      const list = await r.json();
      const page = list.find((t) => t.type === "page" && t.webSocketDebuggerUrl);
      if (page) return page;
    } catch {}
    await new Promise((r) => setTimeout(r, 300));
  }
  return null;
}

async function main() {
  const page = await findPage();
  if (!page) { console.error("no-page-target"); process.exit(2); }
  ws = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
  ws.onmessage = (ev) => {
    const msg = JSON.parse(ev.data);
    if (msg.id && pending.has(msg.id)) {
      const p = pending.get(msg.id);
      pending.delete(msg.id);
      if (msg.error) p.reject(new Error(JSON.stringify(msg.error)));
      else p.resolve(msg.result);
    }
  };
  await once("Page.enable");
  let n = 0;
  for (;;) {
    try {
      const res = await once("Page.captureScreenshot", { format: "jpeg", quality, fromSurface: true });
      const tmp = out + ".tmp";
      fs.writeFileSync(tmp, Buffer.from(res.data, "base64"));
      fs.renameSync(tmp, out);
      n++;
      if (n % 25 === 0) console.log(JSON.stringify({ ok: true, frames: n }));
    } catch (e) {
      console.error("shot-failed " + e.message);
    }
    await new Promise((r) => setTimeout(r, interval));
  }
}

main().catch((e) => { console.error("ERR " + e.message); process.exit(1); });