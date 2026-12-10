/**
 * Client half of dsh-virtual-desktop.
 *
 * Draws everything itself as fixed-position DOM (with a deep-shadow-root probe
 * for the right-hand top-right icon row), so no unverified slot name is
 * required. The live screen is an <img> polling a loopback JPEG route; there
 * is no WebRTC data plane in this version. The host registers two UI-control
 * model tools (vd_desktop_open / vd_desktop_status).
 */
window.__ModuleLoader__.load({
  id: '@manbaout-08/dsh-virtual-desktop',
  factory(require) {
    'use strict'

    const CSS = `
.dsh-vd-style-host{position:fixed;left:0;top:0;width:0;height:0;pointer-events:none;z-index:2147483646}
.dsh-vd-panel{
  position:fixed;z-index:2147483000;box-sizing:border-box;overflow:hidden;
  border:0;border-radius:14px;
  pointer-events:auto;cursor:default;
  /* Opaque on purpose: a translucent layer let chat text bleed through the
     "screen", which looked like the panel sat behind the conversation. */
  background:#14161b;
  box-shadow:0 3px 10px rgba(0,0,0,.28),0 18px 44px rgba(0,0,0,.42);
  color:#e9ecf2;
  font-family:var(--dsw-font-family,'Microsoft YaHei UI','Segoe UI',system-ui,sans-serif);
  -webkit-app-region:no-drag;touch-action:none;
}
.dsh-vd-panel[data-maximized=true]{border-radius:0;box-shadow:none}
.dsh-vd-frame{display:block;width:100%;height:100%;object-fit:fill;user-select:none;-webkit-user-drag:none;pointer-events:auto}
.dsh-vd-frame[hidden],.dsh-vd-empty[hidden]{display:none}
.dsh-vd-empty{
  position:absolute;inset:0;display:flex;align-items:center;justify-content:center;
  box-sizing:border-box;padding:18px;text-align:center;line-height:1.6;
  font-size:12px;color:#9aa3b2;
  background:repeating-linear-gradient(45deg,rgba(255,255,255,.045) 0 9px,transparent 9px 18px);
}
.dsh-vd-strip{
  position:absolute;left:0;right:0;top:0;height:18px;cursor:move;
  opacity:0;transition:opacity .14s ease;
  background:transparent;
}
.dsh-vd-panel:hover .dsh-vd-strip,.dsh-vd-panel:focus-within .dsh-vd-strip{opacity:1}
.dsh-vd-toolbar{
  position:absolute;right:10px;top:9px;display:flex;gap:6px;
  opacity:0;pointer-events:none;transition:opacity .14s ease;
}
.dsh-vd-panel:hover .dsh-vd-toolbar,.dsh-vd-toolbar:focus-within{opacity:1;pointer-events:auto}
.dsh-vd-btn{
  width:28px;height:28px;margin:0;padding:0;box-sizing:border-box;
  display:flex;align-items:center;justify-content:center;
  border:0;border-radius:6px;background:transparent;color:#fff;
  font-family:inherit;font-size:14px;line-height:1;cursor:default;
  text-shadow:0 1px 3px rgba(0,0,0,.85);
}
.dsh-vd-btn svg{display:block;width:13px;height:13px;pointer-events:none}
.dsh-vd-btn:hover{background:rgba(255,255,255,.14)}
/* Fullscreen needs an always-visible exit: the hover toolbar is not enough
   when the panel covers the whole window. Pinned to the right edge, vertical
   centre, as asked. */
.dsh-vd-maxexit{
  position:absolute;right:0;top:50%;transform:translateY(-50%);
  width:38px;height:64px;box-sizing:border-box;
  border:0;border-radius:12px 0 0 12px;
  display:none;align-items:center;justify-content:center;
  background:rgba(18,20,26,.82);color:#fff;cursor:default;
  opacity:.6;transition:opacity .16s ease,background-color .16s ease;
}
.dsh-vd-panel[data-maximized=true] .dsh-vd-maxexit{display:flex}
.dsh-vd-maxexit:hover{opacity:1;background:rgba(34,38,48,.96)}
.dsh-vd-maxexit svg{width:16px;height:16px;pointer-events:none}
.dsh-vd-btn:focus-visible{outline:2px solid #4d6bfe;outline-offset:1px}
.dsh-vd-handle{position:absolute;z-index:3;opacity:0;transition:opacity .14s ease;pointer-events:auto}
.dsh-vd-panel:hover .dsh-vd-handle{opacity:1}
.dsh-vd-handle[data-dir=n],.dsh-vd-handle[data-dir=s]{left:10px;right:10px;height:10px;cursor:ns-resize}
.dsh-vd-handle[data-dir=n]{top:0}.dsh-vd-handle[data-dir=s]{bottom:0}
.dsh-vd-handle[data-dir=w],.dsh-vd-handle[data-dir=e]{top:10px;bottom:10px;width:10px;cursor:ew-resize}
.dsh-vd-handle[data-dir=w]{left:0}.dsh-vd-handle[data-dir=e]{right:0}
.dsh-vd-handle[data-dir=ne],.dsh-vd-handle[data-dir=nw],.dsh-vd-handle[data-dir=se],.dsh-vd-handle[data-dir=sw]{width:18px;height:18px}
.dsh-vd-handle[data-dir=ne]{right:0;top:0;cursor:nesw-resize}
.dsh-vd-handle[data-dir=nw]{left:0;top:0;cursor:nwse-resize}
.dsh-vd-handle[data-dir=se]{right:0;bottom:0;cursor:nwse-resize}
.dsh-vd-handle[data-dir=sw]{left:0;bottom:0;cursor:nesw-resize}
.dsh-vd-dot{
  position:fixed;z-index:2147483001;box-sizing:border-box;margin:0;padding:0;
  border:0;border-radius:50%;cursor:default;-webkit-app-region:no-drag;
  background:#8b9099;box-shadow:0 0 0 2px rgba(255,255,255,.22);
  transition:background-color .16s ease,transform .12s ease,opacity .16s ease;
}
.dsh-vd-dot:hover{transform:scale(1.18)}
.dsh-vd-dot[data-minimized=true]{background:#31c48d;box-shadow:0 0 0 3px rgba(49,196,141,.22)}
.dsh-vd-dot:focus-visible{outline:2px solid #4d6bfe;outline-offset:2px}
.dsh-vd-maxlayer{
  position:fixed;inset:0;z-index:2147483002;background:#000;
}
.dsh-vd-maxlayer[hidden],.dsh-vd-panel[hidden],.dsh-vd-dot[hidden]{display:none}
.dsh-vd-maximg{display:block;width:100%;height:100%;object-fit:fill}
.dsh-vd-maxclose{
  position:absolute;right:16px;top:16px;width:32px;height:32px;border:0;border-radius:8px;
  background:rgba(24,28,36,.72);color:#fff;font-size:17px;line-height:1;cursor:default;
}
.dsh-vd-toast{
  position:fixed;left:50%;bottom:64px;transform:translateX(-50%);
  z-index:2147483003;max-width:min(420px,86vw);box-sizing:border-box;
  padding:8px 14px;border-radius:8px;background:rgba(24,28,36,.9);color:#f5f7fa;
  font-family:var(--dsw-font-family,'Microsoft YaHei UI','Segoe UI',system-ui,sans-serif);
  font-size:12px;line-height:1.5;pointer-events:none;
}
@media (prefers-reduced-motion:reduce){
  .dsh-vd-dot,.dsh-vd-btn,.dsh-vd-strip,.dsh-vd-toolbar,.dsh-vd-handle{transition:none!important}
}
`

    const TEXT = {
      noCapture: '本机抓屏不可用：未检测到可用的 PowerShell 抓屏助手，未显示任何模拟桌面画面。',
      areaLow: '面积不足：把小屏拖大一点（超过 33%）才可最大化。',
      areaReady: '面积已足够，可以最大化了。',
      fullscreenLayer: '独立全屏窗口不可用，已退回 DSH 内的全屏图层。',
      interrupted: '已中断 AI 操作，控制权交还给你。',
      dotLabel: '虚拟桌面：切换最小化',
      closeLabel: '收起虚拟桌面',
      minLabel: '最小化虚拟桌面',
      maxLabel: '最大化虚拟桌面',
      restoreLabel: '还原虚拟桌面',
      exitFullscreen: '退出全屏',
      vdEnter: '已切换到虚拟桌面：你的程序都留在原桌面。',
      vdFail: '虚拟桌面切换失败',
    }

    function candidates(name) {
      const list = []
      try { list.push(new URL(name, document.baseURI).href) } catch {}
      list.push('/' + name)
      try { list.push(new URL('/' + name, window.location.origin).href) } catch {}
      return list.filter((item, index) => list.indexOf(item) === index)
    }

    function parse(response) {
      return response.text().then((text) => {
        let data = null
        try { data = JSON.parse(text) } catch {}
        if (data === null) {
          const fault = new Error(response.ok ? '宿主返回了无法解析的内容' : 'HTTP ' + response.status)
          fault.status = response.status
          throw fault
        }
        return data
      })
    }

    async function get(name) {
      for (const url of candidates(name)) {
        let response
        try {
          response = await fetch(url, { credentials: 'same-origin', cache: 'no-store' })
        } catch {
          continue
        }
        if (response.status === 404 || response.status === 405) continue
        return await parse(response)
      }
      throw new Error('宿主桥接未就绪，请重启 DSH 后重试')
    }

    async function post(name, payload) {
      for (const url of candidates(name)) {
        let response
        try {
          response = await fetch(url, {
            method: 'POST',
            headers: { 'content-type': 'application/json' },
            body: JSON.stringify(payload),
            credentials: 'same-origin',
            cache: 'no-store',
          })
        } catch {
          continue
        }
        if (response.status === 404 || response.status === 405) continue
        return await parse(response)
      }
      throw new Error('宿主桥接未就绪，请重启 DSH 后重试')
    }

    function deepRoots() {
      const roots = [document]
      const walk = (root) => {
        for (const node of root.querySelectorAll('*')) {
          const shadow = node.shadowRoot
          if (shadow === null || shadow === undefined) continue
          roots.push(shadow)
          walk(shadow)
        }
      }
      walk(document)
      return roots
    }

    return {
      apply(ctx) {
        ctx.effect(() => {
          // The shell can mount this client module once per chat pane, which
          // used to leave N panels and N green dots on screen. Enforce a single
          // live instance: mounting again disposes the previous one first.
          const SINGLETON = '__dshVirtualDesktopMount'
          if (typeof window[SINGLETON] === 'function') {
            try { window[SINGLETON]() } catch {}
            window[SINGLETON] = null
          }

          const timers = new Set()
          const listeners = []
          const later = (fn, ms) => {
            const id = setTimeout(() => {
              timers.delete(id)
              fn()
            }, ms)
            timers.add(id)
            return id
          }
          const on = (target, type, fn, options) => {
            target.addEventListener(type, fn, options)
            listeners.push(() => target.removeEventListener(type, fn, options))
          }

          const ensureStyle = () => {
            let style = document.getElementById('dsh-virtual-desktop-style')
            if (style === null) {
              style = document.createElement('style')
              style.id = 'dsh-virtual-desktop-style'
              style.textContent = CSS
              document.head.append(style)
            }
            return style
          }
          ensureStyle()

          let uiConfig = {
            panelWidth: 420, panelHeight: 262, minPanelWidth: 240, minPanelHeight: 150,
            maxPanelWidthRatio: 0.9, maxPanelHeightRatio: 0.9, panelRight: 20, panelBottom: 104,
            areaGate: 0.33, statusIntervalMs: 1000, dotOffset: 18, dotSize: 10,
            dotRight: 96, dotTop: 56,
            frameIntervalMs: 167,
          }
          let state = 'floating'
          let prevState = 'floating'
          let gateOpen = false
          let areaRatio = 0
          let controller = 'human'
          let aiEnabled = false
          let maximizeMode = null
          let lastLocalChange = 0
          let lastOpenRequest = -1
          let stopped = false
          let frameObjectUrl = null
          let frameBusy = false
          let lastMoveAt = 0
          let drag = null

          const host = document.createElement('div')
          host.id = 'dsh-virtual-desktop-host'
          host.className = 'dsh-vd-style-host'
          document.body.append(host)

          const panel = document.createElement('div')
          panel.className = 'dsh-vd-panel'
          panel.setAttribute('role', 'group')
          panel.setAttribute('aria-label', '虚拟桌面')
          host.append(panel)

          const frame = document.createElement('img')
          frame.className = 'dsh-vd-frame'
          frame.alt = '本机实时桌面'
          frame.draggable = false
          frame.hidden = true
          panel.append(frame)

          const empty = document.createElement('div')
          empty.className = 'dsh-vd-empty'
          empty.textContent = TEXT.noCapture
          panel.append(empty)

          const strip = document.createElement('div')
          strip.className = 'dsh-vd-strip'
          panel.append(strip)

          const toolbar = document.createElement('div')
          toolbar.className = 'dsh-vd-toolbar'
          panel.append(toolbar)

          // Vector icons instead of font glyphs: glyphs sit off-centre because
          // of font metrics, which is exactly the "按钮不在背景正中" complaint.
          const ICON_MAXIMIZE = '<svg viewBox="0 0 14 14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><rect x="2.4" y="2.4" width="9.2" height="9.2" rx="1.4"/></svg>'
          const ICON_RESTORE = '<svg viewBox="0 0 14 14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="4.4" width="7.6" height="7.6" rx="1.3"/><path d="M4.6 4.4V3.1a1.1 1.1 0 0 1 1.1-1.1h4.6a1.1 1.1 0 0 1 1.1 1.1v4.6a1.1 1.1 0 0 1-1.1 1.1h-1.3"/></svg>'
          const ICON_CLOSE = '<svg viewBox="0 0 14 14" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round"><path d="M3.4 3.4l7.2 7.2M10.6 3.4l-7.2 7.2"/></svg>'

          function makeButton(label, icon) {
            const button = document.createElement('button')
            button.type = 'button'
            button.className = 'dsh-vd-btn'
            button.innerHTML = icon
            button.setAttribute('aria-label', label)
            button.title = label
            button.addEventListener('pointerdown', (event) => event.stopPropagation())
            return button
          }

          const closeButton = makeButton(TEXT.closeLabel, ICON_CLOSE)
          const maxButton = makeButton(TEXT.maxLabel, ICON_MAXIMIZE)
          closeButton.addEventListener('click', (event) => {
            event.stopPropagation()
            transition('close')
          })
          maxButton.addEventListener('click', (event) => {
            event.stopPropagation()
            transition('max')
          })
          // Two buttons only: maximize on the left, close on the right.
          toolbar.append(maxButton, closeButton)

          // Always-visible exit for the maximized state (right edge, middle).
          const maxExit = document.createElement('button')
          maxExit.type = 'button'
          maxExit.className = 'dsh-vd-maxexit'
          maxExit.innerHTML = ICON_CLOSE
          maxExit.title = TEXT.exitFullscreen
          maxExit.setAttribute('aria-label', TEXT.exitFullscreen)
          maxExit.addEventListener('pointerdown', (event) => event.stopPropagation())
          on(maxExit, 'click', (event) => {
            event.stopPropagation()
            transition('close')
          })
          panel.append(maxExit)

          for (const dir of ['n', 's', 'e', 'w', 'ne', 'nw', 'se', 'sw']) {
            const handle = document.createElement('div')
            handle.className = 'dsh-vd-handle'
            handle.dataset.dir = dir
            handle.addEventListener('pointerdown', (event) => {
              if (state !== 'floating') return
              event.stopPropagation()
              event.preventDefault()
              startDrag(event, 'resize', dir)
            })
            panel.append(handle)
          }

          const dot = document.createElement('button')
          dot.type = 'button'
          dot.className = 'dsh-vd-dot'
          dot.setAttribute('aria-label', TEXT.dotLabel)
          dot.dataset.minimized = 'false'
          document.body.append(dot)
          on(dot, 'click', (event) => {
            event.stopPropagation()
            transition('dot')
          })

          const maxlayer = document.createElement('div')
          maxlayer.className = 'dsh-vd-maxlayer'
          maxlayer.hidden = true
          const maximg = document.createElement('img')
          maximg.className = 'dsh-vd-maximg'
          maximg.alt = '本机实时桌面（全屏）'
          const maxclose = document.createElement('button')
          maxclose.type = 'button'
          maxclose.className = 'dsh-vd-maxclose'
          maxclose.textContent = '×'
          maxclose.setAttribute('aria-label', TEXT.closeLabel)
          maxlayer.append(maximg, maxclose)
          document.body.append(maxlayer)
          on(maxclose, 'click', () => transition('close'))

          function toast(message) {
            const old = document.querySelector('.dsh-vd-toast')
            if (old !== null) old.remove()
            const node = document.createElement('div')
            node.className = 'dsh-vd-toast'
            node.textContent = message
            document.body.append(node)
            later(() => node.remove(), 2400)
          }

          function placePanel() {
            panel.style.width = Math.round(uiConfig.panelWidth) + 'px'
            panel.style.height = Math.round(uiConfig.panelHeight) + 'px'
            panel.style.left = Math.round(Math.max(0, window.innerWidth - uiConfig.panelRight - uiConfig.panelWidth)) + 'px'
            panel.style.top = Math.round(Math.max(0, window.innerHeight - uiConfig.panelBottom - uiConfig.panelHeight)) + 'px'
            panel.dataset.moved = 'false'
            measure()
          }

          function measure() {
            const rect = panel.getBoundingClientRect()
            const viewport = Math.max(1, window.innerWidth * window.innerHeight)
            areaRatio = Math.max(0, Math.min(1, (rect.width * rect.height) / viewport))
            // The 33% ratio gates mouse interaction INSIDE the panel only.
            // Maximizing is always available, so this flag never blocks it.
            gateOpen = areaRatio > uiConfig.areaGate
            return areaRatio
          }

          // The dot is BOUND to the header "···" button: it sits immediately to
          // its left, vertically centred on it, and follows that same element
          // when the layout shifts (sidebar toggle, window resize). Binding to
          // the element — rather than to a window offset, or re-picking the
          // "rightmost ···" every second — is what stops it from sliding to a
          // different spot.
          let dotTarget = null

          function findMoreButton() {
            if (dotTarget !== null && dotTarget.isConnected) return dotTarget
            dotTarget = null
            const morePattern = /^(\.{2,3}|···|⋯|…)$/
            let best = null
            for (const root of deepRoots()) {
              for (const node of root.querySelectorAll('button,[role=button],div[tabindex]')) {
                if (host.contains(node) || dot.contains(node)) continue
                const text = typeof node.textContent === 'string' ? node.textContent.trim() : ''
                if (!morePattern.test(text)) continue
                const rect = node.getBoundingClientRect()
                if (rect.width < 8 || rect.width > 48 || rect.height < 8 || rect.height > 40) continue
                if (rect.top < 20 || rect.top > 130) continue
                if (rect.left < 0 || rect.left > window.innerWidth - 8) continue
                // highest row wins; on the same row, take the rightmost one
                if (best === null
                  || rect.top < best.top - 6
                  || (Math.abs(rect.top - best.top) <= 6 && rect.left > best.left)) {
                  best = { node, top: rect.top, left: rect.left }
                }
              }
            }
            if (best !== null) dotTarget = best.node
            return dotTarget
          }

          let chatViewCache = { at: 0, value: false }

          // Only show the dot on the chat/conversation view, never on the
          // plugins / marketplace / settings pages.
          function isChatView() {
            const now = Date.now()
            if (now - chatViewCache.at < 800) return chatViewCache.value
            const pattern = /发消息|描述你想要构建|ask anything|message/i
            let found = false
            for (const root of deepRoots()) {
              for (const node of root.querySelectorAll('textarea,input,[contenteditable=true]')) {
                const hint = [
                  node.getAttribute('placeholder') ?? '', node.getAttribute('aria-label') ?? '',
                ].join(' ')
                if (!pattern.test(hint)) continue
                const rect = node.getBoundingClientRect()
                if (rect.width > 120 && rect.height > 20 && rect.top >= 0 && rect.top < window.innerHeight) {
                  found = true
                  break
                }
              }
              if (found) break
            }
            chatViewCache = { at: now, value: found }
            return found
          }

          function positionDot() {
            const size = uiConfig.dotSize
            dot.style.width = size + 'px'
            dot.style.height = size + 'px'
            if (!isChatView()) {
              dot.hidden = true
              return
            }
            dot.hidden = false
            const node = findMoreButton()
            let left
            let top
            if (node !== null) {
              const rect = node.getBoundingClientRect()
              left = rect.left - size - 6
              top = rect.top + rect.height / 2 - size / 2
            } else {
              left = window.innerWidth - Math.max(12, uiConfig.dotRight) - size
              top = Math.max(8, uiConfig.dotTop)
            }
            // Never sit on top of another header icon: shift left until clear.
            const cy = top + size / 2
            const blockers = []
            for (const root of deepRoots()) {
              for (const other of root.querySelectorAll('button,[role=button],div[tabindex]')) {
                if (other === node || host.contains(other) || dot.contains(other)) continue
                const r = other.getBoundingClientRect()
                if (r.width < 8 || r.width > 48 || r.height < 8 || r.height > 40) continue
                if (r.top < 20 || r.top > 130) continue
                blockers.push(r)
              }
            }
            for (const r of blockers) {
              const ocy = r.top + r.height / 2
              const hit = left < r.right + 2 && left + size > r.left - 2 && Math.abs(cy - ocy) < (size + r.height) / 2
              if (hit) left = r.left - size - 8
            }
            dot.style.left = Math.round(Math.max(4, Math.min(window.innerWidth - size - 4, left))) + 'px'
            dot.style.top = Math.round(Math.max(4, Math.min(window.innerHeight - size - 4, top))) + 'px'
            dot.dataset.anchor = node === null ? 'fallback' : 'more-button'
          }

          // Follow the anchor continuously so a layout animation moves the dot
          // together with the "···" instead of leaving it behind and snapping.
          function dotTicker() {
            if (stopped) return
            if (document.visibilityState === 'visible') positionDot()
            later(dotTicker, 120)
          }
          later(dotTicker, 120)

          let floatGeometry = null

          // Real virtual-desktop lifecycle: opening the panel switches Windows
          // to the dedicated desktop, hiding it walks back home. The helper
          // verifies every switch; a failure is shown, never pretended away.
          let vdActive = false

          function ensureVdEnter() {
            if (vdActive) return
            vdActive = true
            post('dsh-virtual-desktop/vd', { action: 'enter' })
              .then((result) => {
                if (result === null || result.ok !== true) {
                  vdActive = false
                  toast(TEXT.vdFail + (result?.error ? '（' + result.error + '）' : ''))
                } else {
                  toast(TEXT.vdEnter)
                }
              })
              .catch(() => { vdActive = false })
          }

          function ensureVdLeave() {
            if (!vdActive) return
            vdActive = false
            post('dsh-virtual-desktop/vd', { action: 'leave' }).catch(() => {})
          }

          function render() {
            const maximized = state === 'maximized'
            panel.hidden = state === 'minimized'
            panel.dataset.maximized = maximized ? 'true' : 'false'
            maxlayer.hidden = true
            maxButton.innerHTML = maximized ? ICON_RESTORE : ICON_MAXIMIZE
            maxButton.title = maximized ? TEXT.restoreLabel : TEXT.maxLabel
            maxButton.setAttribute('aria-label', maximized ? TEXT.restoreLabel : TEXT.maxLabel)

            if (maximized) {
              // Maximize fills the DSH window (the app's own frame stays
              // visible, so the window can still be moved/closed), it is not an
              // OS-level fullscreen takeover.
              panel.style.left = '0px'
              panel.style.top = '0px'
              panel.style.width = window.innerWidth + 'px'
              panel.style.height = window.innerHeight + 'px'
            } else if (floatGeometry !== null) {
              panel.style.left = floatGeometry.left + 'px'
              panel.style.top = floatGeometry.top + 'px'
              panel.style.width = floatGeometry.width + 'px'
              panel.style.height = floatGeometry.height + 'px'
            } else if (panel.dataset.moved !== 'true') {
              placePanel()
            }
            dot.dataset.minimized = state === 'minimized' ? 'true' : 'false'
            positionDot()
            measure()
          }

          async function reportState() {
            try {
              const result = await post('dsh-virtual-desktop/state', { state, areaRatio, source: 'client' })
              if (result !== null && typeof result.gateOpen === 'boolean') gateOpen = result.gateOpen
            } catch {}
          }

          function applyState(next, trigger) {
            if (next === state && trigger !== 'panel') return
            const from = state
            if (next === 'maximized' && from !== 'maximized') {
              const rect = panel.getBoundingClientRect()
              floatGeometry = {
                left: Math.round(rect.left),
                top: Math.round(rect.top),
                width: Math.round(rect.width),
                height: Math.round(rect.height),
              }
            }
            state = next
            lastLocalChange = Date.now()
            render()
            // render() consumes the saved geometry to restore the floating
            // position; only then is it safe to drop it.
            if (from === 'maximized' && next !== 'maximized') floatGeometry = null
            // The real desktop follows the panel: visible = on the virtual
            // desktop, hidden = back home. Maximizing also needs the viewer
            // window, which the host spawns as a normal titled window.
            if (next === 'minimized') ensureVdLeave()
            if (from === 'minimized' && next === 'floating') ensureVdEnter()
            if (next === 'maximized') {
              ensureVdEnter()
              post('dsh-virtual-desktop/maximize', { enabled: true })
                .then((result) => { maximizeMode = result?.mode ?? null; render() })
                .catch(() => {})
            }
            if (from === 'maximized' && next !== 'maximized') {
              post('dsh-virtual-desktop/maximize', { enabled: false }).catch(() => {})
            }
            reportState()
          }

          /** Three states only: floating / minimized / maximized.
           *
           * There is deliberately NO "sidebar" state: the close button always
           * minimizes (the green dot turns on), and clicking the dot is the one
           * and only way to bring the panel back. A state the dot cannot leave
           * is exactly the bug where "clicking the green dot does nothing".
           */
          function transition(trigger) {
            if (state === 'floating') {
              if (trigger === 'hover') return
              if (trigger === 'close') return applyState('minimized', trigger)
              if (trigger === 'dot') return applyState('minimized', trigger)
              if (trigger === 'max') return applyState('maximized', trigger)
              if (trigger === 'panel') return
            } else if (state === 'minimized') {
              if (trigger === 'dot' || trigger === 'panel' || trigger === 'open') {
                return applyState('floating', trigger)
              }
              return
            } else if (state === 'maximized') {
              // Closing the fullscreen window returns to the corner panel.
              if (trigger === 'close') return applyState('floating', trigger)
              if (trigger === 'dot') return applyState('minimized', trigger)
              if (trigger === 'max') return applyState('floating', trigger)
            }
          }

          function startDrag(event, kind, dir) {
            const rect = panel.getBoundingClientRect()
            drag = {
              kind, dir, id: event.pointerId,
              x: event.clientX, y: event.clientY,
              left: rect.left, top: rect.top, width: rect.width, height: rect.height,
              wasOpen: gateOpen,
            }
            try { panel.setPointerCapture(event.pointerId) } catch {}
          }

          function onMove(event) {
            if (drag === null || event.pointerId !== drag.id) return
            const dx = event.clientX - drag.x
            const dy = event.clientY - drag.y
            const maxW = Math.max(uiConfig.minPanelWidth, window.innerWidth * uiConfig.maxPanelWidthRatio)
            const maxH = Math.max(uiConfig.minPanelHeight, window.innerHeight * uiConfig.maxPanelHeightRatio)
            if (drag.kind === 'move') {
              const left = Math.max(0, Math.min(window.innerWidth - drag.width, drag.left + dx))
              const top = Math.max(0, Math.min(window.innerHeight - drag.height, drag.top + dy))
              panel.style.left = Math.round(left) + 'px'
              panel.style.top = Math.round(top) + 'px'
              panel.dataset.moved = 'true'
            } else {
              let left = drag.left
              let top = drag.top
              let width = drag.width
              let height = drag.height
              if (drag.dir.includes('e')) width = Math.max(uiConfig.minPanelWidth, Math.min(maxW, drag.width + dx))
              if (drag.dir.includes('s')) height = Math.max(uiConfig.minPanelHeight, Math.min(maxH, drag.height + dy))
              if (drag.dir.includes('w')) {
                width = Math.max(uiConfig.minPanelWidth, Math.min(maxW, drag.width - dx))
                left = drag.left + drag.width - width
              }
              if (drag.dir.includes('n')) {
                height = Math.max(uiConfig.minPanelHeight, Math.min(maxH, drag.height - dy))
                top = drag.top + drag.height - height
              }
              panel.style.left = Math.round(left) + 'px'
              panel.style.top = Math.round(top) + 'px'
              panel.style.width = Math.round(width) + 'px'
              panel.style.height = Math.round(height) + 'px'
              panel.dataset.moved = 'true'
            }
            measure()
            positionDot()
          }

          function endDrag(event) {
            if (drag === null || event.pointerId !== drag.id) return
            drag = null
            measure()
            reportState()
            positionDot()
          }

          on(panel, 'pointerdown', (event) => {
            if (state !== 'floating' || drag !== null) return
            if (event.target.closest('.dsh-vd-btn,.dsh-vd-handle,.dsh-vd-toolbar')) return
            if (gateOpen && event.target === frame) return
            event.preventDefault()
            startDrag(event, 'move', null)
          })
          on(document, 'pointermove', onMove)
          on(document, 'pointerup', endDrag)
          on(document, 'pointercancel', endDrag)
          on(window, 'resize', () => {
            if (panel.dataset.moved !== 'true') placePanel()
            else measure()
            positionDot()
          })

          // The header icon row can be rebuilt by the shell at any time, so the
          // dot is re-anchored on the status cadence instead of being wired once.
          function watchPanelButton() {
            positionDot()
          }

          function sendInput(type, event) {
            const rect = frame.getBoundingClientRect()
            const x = Math.max(0, Math.min(1, (event.clientX - rect.left) / Math.max(1, rect.width)))
            const y = Math.max(0, Math.min(1, (event.clientY - rect.top) / Math.max(1, rect.height)))
            post('dsh-virtual-desktop/input', { source: 'human', type, x, y, button: 'left' }).catch(() => {})
          }

          function onHumanInput(event) {
            if (controller !== 'ai' && !aiEnabled) return
            if (event.type === 'pointerdown' && !panel.contains(event.target)) return
            post('dsh-virtual-desktop/interrupt', { reason: 'human-input' }).catch(() => {})
            controller = 'human'
            aiEnabled = false
            toast(TEXT.interrupted)
          }

          on(document, 'pointerdown', onHumanInput, true)
          on(document, 'keydown', onHumanInput, true)

          on(frame, 'pointerdown', (event) => {
            if (!gateOpen || state !== 'floating') return
            event.stopPropagation()
            sendInput('down', event)
          })
          on(frame, 'pointerup', (event) => {
            if (!gateOpen || state !== 'floating') return
            sendInput('up', event)
          })
          on(frame, 'pointermove', (event) => {
            if (!gateOpen || state !== 'floating') return
            const now = Date.now()
            if (now - lastMoveAt < 32) return
            lastMoveAt = now
            sendInput('move', event)
          })

          // Continuous MJPEG stream instead of per-frame polling: the browser
          // decodes whatever arrives, so motion looks native instead of stepping
          // at the HTTP round-trip rate.
          const STREAM_PATH = '/dsh-virtual-desktop/stream'
          let streamAttachedAt = 0
          let streamBroken = false
          let pollTimer = null

          function attachStream() {
            if (streamBroken) { startPollFallback(); return }
            const url = STREAM_PATH + '?t=' + Date.now()
            frame.hidden = false
            empty.hidden = true
            frame.src = url
            streamAttachedAt = Date.now()
          }

          // If the browser refuses the MJPEG stream (older shell build, a proxy
          // that buffers it, a CSP we cannot see), fall back to single-frame
          // polling so the panel still shows a picture instead of a placeholder.
          function startPollFallback() {
            if (pollTimer !== null) return
            const tick = async () => {
              if (stopped) return
              try {
                const response = await fetch(STREAM_PATH.replace('/stream', '/frame') + '?t=' + Date.now(), {
                  credentials: 'same-origin', cache: 'no-store',
                })
                if (!response.ok) throw new Error('frame ' + response.status)
                const blob = await response.blob()
                if (blob.size === 0) throw new Error('empty frame')
                const next = URL.createObjectURL(blob)
                if (frameObjectUrl !== null) URL.revokeObjectURL(frameObjectUrl)
                frameObjectUrl = next
                frame.src = next
                frame.hidden = false
                empty.hidden = true
              } catch {
                // keep the last good frame; the status poll owns the message
              }
              pollTimer = later(tick, 120)
            }
            pollTimer = later(tick, 0)
          }

          function showPlaceholder(detail) {
            frame.hidden = true
            empty.hidden = false
            const extra = typeof detail === 'string' && detail.length > 0 ? '（' + detail + '）' : ''
            empty.textContent = TEXT.noCapture + extra
          }

          on(frame, 'error', () => {
            streamBroken = true
            showPlaceholder('stream-failed')
            startPollFallback()
          })

          let lastCaptureSeq = -1
          let lastCaptureAt = 0
          let streamOn = false

          async function pollStatus() {
            if (stopped) return
            try {
              const status = await get('dsh-virtual-desktop/status')
              if (status === null || status.ok !== true) throw new Error('bad-status')
              const incoming = status.ui?.config
              if (incoming !== undefined && typeof incoming === 'object') {
                const next = { ...uiConfig }
                for (const key of Object.keys(uiConfig)) {
                  if (typeof incoming[key] === typeof uiConfig[key]) next[key] = incoming[key]
                }
                uiConfig = next
              }
              gateOpen = status.injection?.gateOpen === true
              areaRatio = typeof status.injection?.areaRatio === 'number' ? status.injection.areaRatio : areaRatio
              controller = status.injection?.controller ?? 'human'
              aiEnabled = status.injection?.aiEnabled === true
              maximizeMode = status.maximize?.mode ?? null

              // Frame pipeline: keep the MJPEG stream attached while the host is
              // producing frames, reattach when it goes quiet, show an explicit
              // placeholder when capture is genuinely unavailable.
              // The host nests frame state under `agent.capture`; also accept a
              // flat `capture` so either shape works.
              const capture = status.agent?.capture ?? status.capture
              const captureError = typeof capture?.error === 'string' ? capture.error : ''
              if (capture === undefined || capture === null) {
                streamOn = false
                showPlaceholder('no-status')
              } else if (captureError.length > 0) {
                streamOn = false
                showPlaceholder(captureError)
                if (streamBroken) startPollFallback()
              } else {
                // No error yet but possibly no frame yet: attach anyway, because
                // opening the stream is what starts the capture helper.
                const seq = typeof capture.seq === 'number' ? capture.seq : 0
                if (seq !== lastCaptureSeq) {
                  lastCaptureSeq = seq
                  lastCaptureAt = Date.now()
                }
                const stale = streamOn && Date.now() - lastCaptureAt > 6000
                if (!streamOn || stale) {
                  streamOn = true
                  if (!streamBroken) attachStream()
                }
              }

              const remote = status.state
              if (remote !== state && Date.now() - lastLocalChange > 3000) {
                state = remote === 'floating' || remote === 'minimized' || remote === 'maximized'
                  ? remote
                  : (remote === 'sidebar' ? 'minimized' : state)
              }
              // A model call to vd_desktop_open bumps a monotonic counter.
              // Comparing the counter (not a boolean) means two calls in a row
              // still raise the panel, and a stale first poll cannot retrigger.
              const requested = status.ui?.openRequest
              if (typeof requested === 'number' && requested !== lastOpenRequest) {
                lastOpenRequest = requested
                if (requested > 0) {
                  // The model asked for the desktop: switch to the real
                  // virtual desktop even when the panel is already visible.
                  ensureVdEnter()
                  applyState('floating', 'host')
                }
              }
            } catch {}
            watchPanelButton()
            render()
            later(pollStatus, Math.max(250, uiConfig.statusIntervalMs))
          }

          placePanel()
          render()
          showPlaceholder()
          later(pollStatus, 0)

          const cleanup = () => {
            stopped = true
            for (const id of timers) clearTimeout(id)
            timers.clear()
            for (const remove of listeners.splice(0)) remove()
            if (frameObjectUrl !== null) {
              URL.revokeObjectURL(frameObjectUrl)
              frameObjectUrl = null
            }
            panel.remove()
            dot.remove()
            maxlayer.remove()
            host.remove()
            document.querySelector('.dsh-vd-toast')?.remove()
            document.getElementById('dsh-virtual-desktop-style')?.remove()
            if (window[SINGLETON] === cleanup) window[SINGLETON] = null
          }
          window[SINGLETON] = cleanup
          return cleanup
        }, 'dsh-virtual-desktop: virtual desktop panel')
      },
    }
  },
})
