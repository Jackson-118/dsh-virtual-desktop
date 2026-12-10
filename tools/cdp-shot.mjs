import fs from "node:fs";
import path from "node:path";

const arg = (k, d) => {
  const i = process.argv.indexOf("--" + k);
  return i > 0 ? process.argv[i + 1] : d;
};

const port = Number(arg("port", 9222));
const outDir = arg("out", process.cwd());
const count = Number(arg("count", 1));
const interval = Number(arg("interval", 250));
const prefix = arg("prefix", "b");

async function targets() {
  const r = await fetch(`http://127.0.0.1:${port}/json/list`);
  return await r.json();
}

function send(ws, id, method, params) {
  ws.send(JSON.stringify({ id, method, params: params || {} }));
}

const shots = [];
let ws;
let id = 0;
const pending = new Map();

function once(method, params) {
  return new Promise((resolve, reject) => {
    const myId = ++id;
    pending.set(myId, { resolve, reject });
    send(ws, myId, method, params);
  });
}

async function main() {
  let list = [];
  for (let i = 0; i < 40; i++) {
    try { list = await targets(); } catch { list = []; }
    if (list.some((t) => t.type === "page" && t.webSocketDebuggerUrl)) break;
    await new Promise((r) => setTimeout(r, 250));
  }
  const page = list.find((t) => t.type === "page" && t.webSocketDebuggerUrl);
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
  await once("Page.bringToFront").catch(() => {});
  fs.mkdirSync(outDir, { recursive: true });
  for (let i = 0; i < count; i++) {
    const res = await once("Page.captureScreenshot", { format: "png", fromSurface: true });
    const file = path.join(outDir, `${prefix}-${String(i).padStart(3, "0")}.png`);
    fs.writeFileSync(file, Buffer.from(res.data, "base64"));
    shots.push(file);
    if (i < count - 1) await new Promise((r) => setTimeout(r, interval));
  }
  ws.close();
  console.log(JSON.stringify({ ok: true, shots, title: page.title }));
}

main().catch((e) => { console.error("ERR " + e.message); process.exit(1); });