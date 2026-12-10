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
.dsh-vd-frame{display:block;width:100%;height:100%;object-fit:contain;background:#000;user-select:none;-webkit-user-drag:none;touch-action:none;pointer-events:auto}
.dsh-vd-frame[hidden],.dsh-vd-empty[hidden]{display:none}
/* Guest pointer layer. A captured frame never contains the hardware cursor, so
   the second desktop would look like a mouseless picture. The agent reports the
   pointer that lives *inside* its own session as separate events, and this layer
   draws it — which is also what makes it obvious the two cursors are different. */
.dsh-vd-cursor{
  position:absolute;left:0;top:0;width:20px;height:20px;z-index:3;pointer-events:none;
  transform:translate3d(-80px,-80px,0);will-change:transform;
  filter:drop-shadow(0 1px 2px rgba(0,0,0,.65));
}
.dsh-vd-cursor svg{display:block;width:20px;height:20px}
.dsh-vd-cursor[data-down=true] svg path{fill:#ffe08a}
.dsh-vd-ripple{
  position:absolute;width:36px;height:36px;margin:-18px 0 0 -18px;border-radius:50%;
  border:2px solid rgba(255,255,255,.85);pointer-events:none;opacity:0;z-index:2;
}
.dsh-vd-ripple[data-on=true]{animation:dsh-vd-ring .36s ease-out}
@keyframes dsh-vd-ring{0%{opacity:.95;transform:scale(.3)}100%{opacity:0;transform:scale(1.5)}}
.dsh-vd-src{
  position:absolute;left:8px;top:6px;z-index:4;padding:2px 8px;border-radius:999px;
  font-size:10px;line-height:1.6;letter-spacing:.2px;pointer-events:none;opacity:0;
  transition:opacity .14s ease;background:rgba(10,12,16,.74);color:#c3ccdb;
  border:1px solid rgba(255,255,255,.14);
}
.dsh-vd-panel:hover .dsh-vd-src{opacity:1}
.dsh-vd-src[data-guest=true]{color:#7ce6b6;border-color:rgba(124,230,182,.42)}
.dsh-vd-empty{
  position:absolute;inset:0;display:flex;align-items:center;justify-content:center;
  box-sizing:border-box;padding:18px;text-align:center;line-height:1.6;
  font-size:12px;color:#9aa3b2;
  /* Never eat input: the placeholder sits directly over the picture, so making
     it click-through is what keeps a press on the desktop reaching the frame. */
  pointer-events:none;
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
/* Lit when the pixels come from the isolated session, dim when they are the
   local mirror, so the button doubles as an honest state readout. */
.dsh-vd-btn[data-on=true]{color:#7ce6b6}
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
.dsh-vd-maximg{display:block;width:100%;height:100%;object-fit:contain;background:#000}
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
      maxFail: '窗口全屏打开失败',
      interrupted: '已中断 AI 操作，控制权交还给你。',
      dotLabel: '虚拟桌面：切换最小化',
      closeLabel: '收起虚拟桌面',
      minLabel: '最小化虚拟桌面',
      maxLabel: '最大化虚拟桌面',
      guestLabel: '启动/关闭第二桌面（隔离会话）',
      restoreLabel: '还原虚拟桌面',
      exitFullscreen: '退出全屏',
      vdEnter: '已切换到虚拟桌面：你的程序都留在原桌面。',
      vdFail: '虚拟桌面切换失败',
    }

    // Plain-language reasons for a failed second-desktop start, so the toast tells
    // the user what to do instead of printing an internal token.
    const GUEST_ERRORS = {
      'sandbox-not-installed': '这台电脑还没启用沙盒，第二桌面暂时起不来：以管理员运行 tools\\enable-second-desktop.cmd，重启一次即可',
      'sandbox-script-missing': '缺少 sandbox.ps1，插件文件不完整',
      'no-json-output': '启动沙盒的脚本没有返回结果（可能被安全软件拦截）',
      'spawn-failed': '无法启动沙盒进程',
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
            panelWidth: 1120, panelHeight: 640, minPanelWidth: 240, minPanelHeight: 150,
            maxPanelWidthRatio: 0.9, maxPanelHeightRatio: 0.9, panelRight: 20, panelBottom: 104,
            // Keep the initial value in sync with the host Config default
            // (index.js areaGate = 0.25). The status poll also pushes the
            // authoritative value, but first-frame clicks happen before that.
            areaGate: 0.25, statusIntervalMs: 1000, dotOffset: 18, dotSize: 10,
            dotRight: 96, dotTop: 56,
            frameIntervalMs: 167,
          }
          let state = 'floating'
          let prevState = 'floating'
          let gateOpen = false
          /* Set on every status poll. It used to be declared inside pollStatus,
             which left the pointer handlers reading an undeclared name: every
             press threw a ReferenceError before it could post anything. */
          let remoteGuest = false
          let areaRatio = 0
          let controller = 'human'
          let aiEnabled = false
          let maximizeMode = null
          let maximizedAt = 0
          /* 'monitor' = the second desktop is a real extended display of this
             machine: hover must NOT be forwarded (there is one system cursor, and
             dragging it onto that display would take the arrow out from under the
             user's hand). 'sandbox' keeps the old hover-follow behaviour. */
          let backendMode = 'monitor'
          let pointerHeld = false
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
          /* A plain <img> starts a native drag on press-and-move, and that drag
             swallows the pointer stream: no release reached our handler, so the
             posted button stayed down and the click never became a click. */
          frame.draggable = false
          frame.alt = '本机实时桌面'
          frame.draggable = false
          // Focusable so keys can be typed into desktop 2 without a real window
          // being activated on the user's side.
          frame.tabIndex = 0
          frame.hidden = true
          panel.append(frame)

          const cursorLayer = document.createElement('div')
          cursorLayer.className = 'dsh-vd-cursor'
          cursorLayer.innerHTML = '<svg viewBox="0 0 24 24"><path d="M5 2.7l13.6 8-6 1.3 3 6.2-2.4 1.2-3-6.2-3.8 4.5z" fill="#ffffff" stroke="#0d0f13" stroke-width="1.3" stroke-linejoin="round"/></svg>'
          cursorLayer.hidden = true
          panel.append(cursorLayer)

          const ripple = document.createElement('div')
          ripple.className = 'dsh-vd-ripple'
          panel.append(ripple)

          const srcBadge = document.createElement('div')
          srcBadge.className = 'dsh-vd-src'
          srcBadge.textContent = '本机镜像'
          panel.append(srcBadge)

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
          const ICON_GUEST = '<svg viewBox="0 0 14 14" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"><rect x="1.6" y="2.4" width="10.8" height="7.4" rx="1.2"/><path d="M5 12h4M7 9.8V12"/></svg>'
          // The sandbox button is gone: desktop 2 is the real Win+Tab desktop
          // now, so there is nothing left for a second-session launcher to do.
          // Two buttons: maximize, close.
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
            // DSH renders the header "···" as an icon-only button:
            //   <button data-context-menu-trigger aria-haspopup="menu"
            //           aria-label="更多操作" class="…headerMenuButton">
            // Its textContent is empty, so text matching alone can never find
            // it. Score by the identifying attributes and keep the search
            // inside the conversation header band (top-right).
            let best = null
            for (const root of deepRoots()) {
              for (const node of root.querySelectorAll(
                '[data-context-menu-trigger],[class*="headerMenuButton"],button,[role=button],div[tabindex]',
              )) {
                if (host.contains(node) || dot.contains(node)) continue
                const rect = node.getBoundingClientRect()
                if (rect.width < 8 || rect.width > 56 || rect.height < 8 || rect.height > 40) continue
                if (rect.top < 16 || rect.top > 140) continue
                if (rect.left < window.innerWidth * 0.45 || rect.left > window.innerWidth - 8) continue
                if (rect.bottom <= 0 || rect.right <= 0) continue
                const cls = typeof node.className === 'string' ? node.className : ''
                const label = [
                  node.getAttribute('aria-label') ?? '',
                  node.getAttribute('title') ?? '',
                ].join(' ')
                const text = typeof node.textContent === 'string' ? node.textContent.trim() : ''
                let score = 0
                if (node.hasAttribute('data-context-menu-trigger')) score += 8
                if ((node.getAttribute('aria-haspopup') ?? '') === 'menu') score += 5
                if (/headerMenuButton/.test(cls)) score += 12
                if (/更多|more|actions/i.test(label)) score += 8
                if (/^(\.{2,3}|···|⋯|…)$/.test(text)) score += 6
                if (node.querySelector('svg')) score += 1
                if (score <= 0) continue
                // highest row wins; on the same row, take the rightmost one
                if (best === null
                  || score > best.score
                  || (score === best.score && rect.top < best.top - 6)
                  || (score === best.score
                    && Math.abs(rect.top - best.top) <= 6
                    && rect.left > best.left)) {
                  best = { node, score, top: rect.top, left: rect.left }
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
            if (node === null) {
              // No "···" in the current view → no dot. A fixed screen offset
              // is exactly the "dot wanders off on its own" bug; never use it.
              dot.hidden = true
              dot.dataset.anchor = 'none'
              return
            }
            const rect = node.getBoundingClientRect()
            let left = rect.left - size - 4
            let top = rect.top + rect.height / 2 - size / 2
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
          // 33 ms (≈2 frames) keeps it glued during sidebar/panel animations;
          // the anchor lookup is cached, so each tick is one getBoundingClientRect.
          function dotTicker() {
            if (stopped) return
            if (document.visibilityState === 'visible') positionDot()
            later(dotTicker, 33)
          }
          later(dotTicker, 33)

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
            // The maximized surface is a separate native titled window
            // (fullscreen.ps1), never a borderless in-app takeover. Hide the
            // in-DSH panel while maximized so the two surfaces cannot stack.
            panel.hidden = state === 'minimized' || maximized
            panel.dataset.maximized = maximized ? 'true' : 'false'
            maxlayer.hidden = true
            maxButton.innerHTML = maximized ? ICON_RESTORE : ICON_MAXIMIZE
            maxButton.title = maximized ? TEXT.restoreLabel : TEXT.maxLabel
            maxButton.setAttribute('aria-label', maximized ? TEXT.restoreLabel : TEXT.maxLabel)

            if (maximized) {
              // Nothing to lay out in DSH: the panel is hidden and the native
              // window (Sizable + WindowState=Maximized, title bar and taskbar
              // entry) is the only surface. This is the "窗口全屏" the user
              // asked for, not a borderless fullscreen inside DSH.
              panel.style.left = ''
              panel.style.top = ''
              panel.style.width = ''
              panel.style.height = ''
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
            if (next !== 'maximized') maximizedAt = 0
            // A true isolated desktop needs a separate session/VM. Switching
            // the physical Windows virtual desktop only hides DSH itself and
            // still shows this desktop's wallpaper/tray, so it is not used
            // automatically. The panel stays a mirror until a real backend
            // (Windows Sandbox / Hyper-V) is wired in.
            if (next === 'maximized') {
              maximizedAt = Date.now()
              post('dsh-virtual-desktop/maximize', { enabled: true })
                .then((result) => {
                  maximizeMode = result?.mode ?? null
                  if (maximizeMode !== 'window') {
                    // No native window → no surface. Never fall back to a
                    // borderless in-DSH takeover; return to the small panel.
                    // Naming the reason in plain words, because "点最大化没反应"
                    // otherwise looks like a dead button.
                    const why = result?.error === 'no-second-desktop'
                      ? '当前是本机镜像，全屏窗口会把屏幕套进自己（无限递归）；接入第二桌面后全屏才有效'
                      : (result?.error ?? '')
                    toast(TEXT.maxFail + (why ? '：' + why : ''))
                    applyState('floating', 'host')
                    return
                  }
                  render()
                })
                .catch(() => applyState('floating', 'host'))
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
              /* A resize must never push the panel past the DSH window's own
                 edge: the panel is a layer inside this window, and letting it
                 spill over the frame buried it under the shell's chrome. Clamp
                 the far edges first, then re-derive size from them. */
              const edgeR = window.innerWidth - 6
              const edgeB = window.innerHeight - 6
              if (left + width > edgeR) {
                if (drag.dir.includes('w')) left = Math.max(0, edgeR - width)
                else width = Math.max(uiConfig.minPanelWidth, edgeR - left)
              }
              if (top + height > edgeB) {
                if (drag.dir.includes('n')) top = Math.max(0, edgeB - height)
                else height = Math.max(uiConfig.minPanelHeight, edgeB - top)
              }
              if (left < 4) { if (drag.dir.includes('w')) { width = Math.max(uiConfig.minPanelWidth, width - (4 - left)); left = 4 } }
              if (top < 4) { if (drag.dir.includes('n')) { height = Math.max(uiConfig.minPanelHeight, height - (4 - top)); top = 4 } }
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
            if (event.button !== 0) return
            if (event.target.closest('.dsh-vd-btn,.dsh-vd-handle,.dsh-vd-toolbar')) return
            /* Pressing the picture must reach desktop 2 whatever the panel's
               size is: the 33%-of-screen gate exists only to stop stray clicks
               from being replayed onto the *local* mirror, and a real second
               desktop is not the local mirror. */
            if (inputArmed() && event.target === frame) return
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

          /* The picture is drawn with object-fit:contain, so the <img> box can be
             larger than the frame it shows: any aspect mismatch leaves letterbox
             bars. Input and the cursor overlay must map through the drawn picture,
             not the element, or every click is off by the size of those bars. */
          function pictureRect() {
            const r = frame.getBoundingClientRect()
            const iw = frame.naturalWidth || 0
            const ih = frame.naturalHeight || 0
            if (!iw || !ih || !r.width || !r.height) return r
            const scale = Math.min(r.width / iw, r.height / ih)
            const w = iw * scale
            const h = ih * scale
            return { left: r.left + (r.width - w) / 2, top: r.top + (r.height - h) / 2, width: w, height: h }
          }

          /* Typing into the second display only works while its window owns the
             session focus. When it does not, the agent refuses rather than typing
             into whatever the user has open on their own screen — say so once. */
          function reportKeyFailure(promise) {
            promise.then((res) => {
              if (res && res.ok === false && res.detail === 'monitor-not-focused') {
                toast('键盘还没进到第二桌面：先在画面里点一下要打字的窗口，再按键盘')
              }
            }).catch(() => {})
          }

          let lastPoint = { x: 0.5, y: 0.5 }

          function sendInput(type, event, forcedButton) {
            /* Only a real second desktop accepts clicks. On the local mirror the
               same gesture becomes SendInput on this machine, so the user's own
               pointer teleports to wherever they clicked in the picture. Refuse it
               here (before the round trip) and say why exactly once. */
            if (!guestLive && !localInputOk && !desk2Live) {
              if (!localInputWarned) {
                localInputWarned = true
                toast('画面是本机镜像，点击不能生效：那会把你本机的鼠标拽过去。启动第二桌面后才能在这里操作')
              }
              debugInput('not-live', { live: guestLive, localInputOk, desk2Live })
              return false
            }
            const button = forcedButton || 'left'
            /* The 25% gate has to hold here, not only in the drag-versus-click
               decision: a double click below the threshold was still reaching the
               other desktop. A release always goes out so a held button can never
               stay down. */
            if (type !== 'up' && !inputArmed()) { debugInput('gate-blocked', { type }); return false }
            /* A release has no coordinates of its own that matter — it goes out
               even when the drag ended outside the picture. */
            if (type === 'up') {
              post('dsh-virtual-desktop/input', {
                source: 'human', type: 'post', action: 'up', x: lastPoint.x, y: lastPoint.y,
              }).catch(() => {})
              return
            }
            const rect = pictureRect()
            const nx = (event.clientX - rect.left) / Math.max(1, rect.width)
            const ny = (event.clientY - rect.top) / Math.max(1, rect.height)
            /* A press on the letterbox bars has no pixel of desktop 2 under it.
               Clamping used to push those clicks onto the far edge of that screen,
               where the taskbar's show-desktop corner lives. Ignore them instead. */
            if (nx < 0 || nx > 1 || ny < 0 || ny > 1) {
              debugInput('skip-edge', { nx: Math.round(nx * 1000) / 1000, ny: Math.round(ny * 1000) / 1000 })
              return false
            }
            lastPoint = { x: nx, y: ny }
            /* On this PC's second display the message is posted to the window
               under the point and the hardware pointer is never moved: the arrow
               under the user's hand stays theirs, the agent's stays its own. */
            if (backendMode === 'monitor' && !remoteGuest) {
              const action = type === 'click'
                ? (button === 'right' ? 'rclick' : 'click')
                : (type === 'down' ? 'down' : type === 'move' ? 'move' : 'click')
              post('dsh-virtual-desktop/input', {
                source: 'human', type: 'post', action, x: nx, y: ny,
              }).catch(() => {})
              return true
            }
            post('dsh-virtual-desktop/input', { source: 'human', type, x: nx, y: ny, button }).catch(() => {})
            return true
          }

          // The size gate applies to every backend, including this PC's own
          // second display: below 25% of the window the panel is a thumbnail,
          // and a press there should move the panel rather than click the other
          // desktop behind the user's back.
          function inputArmed() {
            /* Measured again on every press instead of trusting a number cached at
               open time: the user resizes the panel far more often than the state
               machine changes, and a stale ratio either blocked clicks above the
               threshold or let them through below it. */
            const ratio = measure()
            /* A visible, non-empty panel is the only other requirement. The old
               `state === 'floating'` test could stay stuck on 'maximized' and kill
               every click while the panel was plainly on screen. */
            const rect = panel.getBoundingClientRect()
            if (rect.width < 8 || rect.height < 8) return false
            if (!(ratio > uiConfig.areaGate)) return false
            /* On this PC the picture is the machine's own second display, so the
               panel may always post input to it; the live flags only matter for
               the mirror/sandbox backends, where clicking would move the user's
               own pointer. */
            return backendMode === 'monitor' || guestLive || desk2Live || localInputOk
          }

          /* One line per input attempt, written where it can be read after the
             fact: when a click "does nothing" this says whether the panel even saw
             it, what the gate decided, and where the point mapped to. */
          function debugInput(kind, extra) {
            try {
              const rect = panel.getBoundingClientRect()
              post('dsh-virtual-desktop/debug', {
                kind, state, ratio: Math.round(areaRatio * 10000) / 10000,
                gate: uiConfig.areaGate, backend: backendMode,
                vw: window.innerWidth, vh: window.innerHeight,
                pw: Math.round(rect.width), ph: Math.round(rect.height),
                armed: (function () { try { return inputArmed() } catch { return null } })(),
                live: guestLive, desk2: desk2Live, ...extra,
              }).catch(() => {})
            } catch {}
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

          /* When the picture is not an armed second desktop, the press is left to
             bubble: it should drag/resize the panel like any other part of it, not
             be swallowed as a click on a desktop that cannot receive one. */
          /* A tap is one atomic round trip, a drag is a held button.
             Splitting every press into down/up meant the one system pointer sat
             on the second screen for as long as the user held the button — that
             is the "my arrow jumped into the other desktop" effect. A tap now
             asks the agent to move, click and come back by itself; only a real
             drag keeps the button down. */
          let press = null
          on(frame, 'contextmenu', (event) => {
            /* Right click used to be swallowed (or worse, replayed as a left
               click), so the desktop context menu never opened from the panel.
               It is forwarded as a right-button click at the same picture point;
               the agent leaves the pointer there so the menu is not dismissed the
               instant it appears. */
            event.preventDefault()
            event.stopPropagation()
            if (!inputArmed()) return
            sendInput('click', event, 'right')
          })
          on(frame, 'pointerdown', (event) => {
            debugInput('down', { button: event.button, cx: Math.round(event.clientX), cy: Math.round(event.clientY) })
            if (inputArmed()) event.stopPropagation()
            if (desk2Live || guestLive) { try { frame.focus({ preventScroll: true }) } catch {} }
            /* Keep the whole gesture on the frame even when the pointer leaves it.
               Without capture a release outside the panel never reached the `up`
               handler below, so the injected button stayed down and the pointer
               stayed parked on the second screen — the arrow that could not come
               back. */
            try { frame.setPointerCapture(event.pointerId) } catch {}
            pointerHeld = true
            press = { x: event.clientX, y: event.clientY, dragging: false, event, button: event.button, downSent: false }
            /* Press is sent the moment the button goes down, not inferred at
               release time. Inferring it meant a 6-pixel hand wobble turned the
               click into a "drag", the release sent only an `up`, and the target
               got a mouse-up with no mouse-down — nothing moved, nothing
               selected. A posted press costs nothing: the pointer never moves. */
            if (event.button === 0 && backendMode === 'monitor' && !remoteGuest && inputArmed()) {
              press.downSent = sendInput('down', event, 'left') === true
            }
            if (desk2Live || backendMode === 'monitor') paintLocalCursor(event, true)
          })
          function releasePress(event, click) {
            if (desk2Live || backendMode === 'monitor') paintLocalCursor(event, false)
            pointerHeld = false
            const held = press
            press = null
            if (!held) return
            debugInput('release', { dragging: held.dragging, downSent: held.downSent })
            if (held.downSent) { sendInput('up', event); return }
            if (click && !held.dragging) sendInput('click', event, held.button === 2 ? 'right' : 'left')
            else sendInput('up', event)
          }
          /* Document level, not frame level: a drag that ends outside the panel
             still has to lift the button and put the pointer back. */
          on(document, 'pointerup', (event) => releasePress(event, true))
          on(document, 'pointercancel', (event) => releasePress(event, false))
          on(window, 'blur', () => releasePress({ clientX: 0, clientY: 0 }, false))
          on(frame, 'pointermove', (event) => {
            // A ghost arrow under the user's hand: purely visual, it never moves
            // the system cursor. On a real second display this is the only pointer
            // feedback they get while hovering the picture.
            if (desk2Live || backendMode === 'monitor') paintLocalCursor(event, false)
            /* Hover never travels: there is one system cursor and moving it on
               hover would drag the user's arrow into the picture. A press that
               travels past a few pixels is promoted to a drag, and only then do
               moves get forwarded. */
            if (!pointerHeld) return
            if (press && !press.dragging) {
              const dx = event.clientX - press.x
              const dy = event.clientY - press.y
              if (Math.hypot(dx, dy) < 6) return
              press.dragging = true
              if (!press.downSent) sendInput('down', press.event)
            }
            const now = Date.now()
            if (now - lastMoveAt < 32) return
            lastMoveAt = now
            sendInput('move', event)
          })
          on(frame, 'pointerleave', () => {
            if (!guestLive) cursorLayer.hidden = true
          })
          /* Wheel over the picture belongs to the window under the point, exactly
             like a click: posted, so scrolling a page on desktop 2 never moves the
             arrow out of the user's hand. */
          on(frame, 'wheel', (event) => {
            if (!inputArmed()) return
            const rect = pictureRect()
            const nx = (event.clientX - rect.left) / Math.max(1, rect.width)
            const ny = (event.clientY - rect.top) / Math.max(1, rect.height)
            if (nx < 0 || nx > 1 || ny < 0 || ny > 1) return
            event.preventDefault()
            post('dsh-virtual-desktop/input', {
              source: 'human', type: 'post', action: 'wheel',
              x: nx, y: ny, delta: -event.deltaY,
            }).catch(() => {})
          }, { passive: false })

          /* Typing into desktop 2: the frame holds focus and every key becomes a
             window message (WM_CHAR / WM_KEYDOWN), so the user's own keyboard
             focus never leaves whatever they are doing on desktop 1. */
          const KEY_ALIASES = {
            Enter: 'enter', Backspace: 'back', Tab: 'tab', Escape: 'esc',
            Delete: 'delete', ' ': 'space', ArrowUp: 'up', ArrowDown: 'down',
            ArrowLeft: 'left', ArrowRight: 'right', Home: 'home', End: 'end', F5: 'f5',
          }
          on(frame, 'keydown', (event) => {
            // Both surfaces accept typing now: a sandbox session and this PC's own
            // extended display. The monitor backend refuses keys unless a window on
            // that display owns the focus, so nothing can leak to the user's screen.
            if (!desk2Live && !guestLive) return
            /* The Start menu, search, task view and the flyouts are ONE set of
               shell surfaces for the whole session: they can only appear on the
               desktop in front, which is the user's. Swallowing the key is the
               only honest option — pressing it used to open desktop 1's Start
               menu from inside the panel. */
            if (event.key === 'Meta' || event.key === 'OS') {
              event.preventDefault()
              event.stopPropagation()
              /* Held down, a Win key repeats; each repeat was another Start press
                 on the second screen, which read as a double click. */
              if (event.repeat) return
              /* Inside the sandbox the Win key belongs to that desktop: it opens
                 the sandbox's own Start menu, which the guest agent renders as a
                 frame like any other window. */
              /* On an extended display the shell's Start menu opens where it is
                 asked from: injecting VK_LWIN opens it on the user's own desktop,
                 which is the complaint. Pressing the Start button that lives on
                 that display's taskbar opens the very same menu over there, and
                 because the press is posted the user's arrow never leaves their
                 screen. This has to be checked BEFORE the guest branch: in the
                 monitor backend `guestLive` is also true (our own local agent
                 arrives over that socket), and the guest branch would inject a
                 Win key into the user's session instead of opening the menu here. */
              if (desk2Live || backendMode === 'monitor') {
                const now = Date.now()
                if (now - lastWinAt < 450) return
                lastWinAt = now
                post('dsh-virtual-desktop/input', {
                  source: 'human', type: 'post', action: 'click', x: 0.365, y: 0.985,
                }).catch(() => {})
                return
              }
              if (guestLive) {
                reportKeyFailure(post('dsh-virtual-desktop/input', { source: 'human', type: 'key', keys: ['win'] }))
                return
              }
              if (!winKeyWarned) {
                winKeyWarned = true
                toast('这是本机镜像，Win 键会打开你桌面 1 的开始菜单，所以被拦下了；启动第二桌面后按 Win 只会在第二屏弹出')
              }
              return
            }
            if (event.metaKey) {
              event.preventDefault()
              event.stopPropagation()
              return
            }
            const alias = KEY_ALIASES[event.key]
            if (alias !== undefined) {
              event.preventDefault()
              reportKeyFailure(post('dsh-virtual-desktop/input', { source: 'human', type: 'key', key: alias }))
              return
            }
            if (event.key.length === 1 && !event.ctrlKey && !event.altKey && !event.metaKey) {
              event.preventDefault()
              reportKeyFailure(post('dsh-virtual-desktop/input', { source: 'human', type: 'key', text: event.key }))
            }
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

          let guestLive = false
          // Whether the local mirror may be clicked. False unless the user turned
          // on `localInputEnabled`: clicking a mirror is clicking their own screen,
          // which drags their real cursor around — the "mouse flies" complaint.
          let localInputOk = false
          let localInputWarned = false
          /* The panel is showing the REAL Windows desktop 2 (windows moved there
             with IVirtualDesktopManagerInternal, painted by compose.ps1). Clicks
             are forwarded as window messages, so this picture *is* clickable even
             though it is not a guest session. */
          let desk2Live = false
          // Setup state, so the button can choose between "enable", "restart" and
          // "start" instead of always attempting a start that cannot work yet.
          let sandboxInstalled = null
          let sandboxRebootPending = null
          let stalledWarned = false
          let cursorTimer = null

          /* A real pointer drawn inside the picture. It follows the user's own
             mouse while it is over the frame, so "where will my click land" is
             never a guess, and the ring flashes on every press. */
          function paintLocalCursor(event, down) {
            if (!desk2Live && !guestLive) return
            const pr = panel.getBoundingClientRect()
            const x = event.clientX - pr.left - panel.clientLeft
            const y = event.clientY - pr.top - panel.clientTop
            /* On a real second display the user's pointer is the OS pointer and it
               is already drawn over this picture by Windows; painting a second
               arrow on top of it was the "my mouse and the mirror mouse are mixed
               together" they saw. Keep the click ripple, skip the duplicate arrow. */
            if (backendMode !== 'monitor') {
              cursorLayer.hidden = false
              cursorLayer.style.transform = 'translate3d(' + (x - 2).toFixed(1) + 'px,'
                + (y - 1).toFixed(1) + 'px,0)'
              cursorLayer.dataset.down = String(down)
            } else {
              /* On this PC's second display the only cursor is the user's own,
                 drawn by Windows. An extra arrow here was read as "the agent's
                 yellow mouse is stuck in the middle of my desktop" — remove it
                 entirely, presses included. */
              cursorLayer.hidden = true
            }
            if (down) {
              ripple.style.left = x.toFixed(1) + 'px'
              ripple.style.top = y.toFixed(1) + 'px'
              ripple.dataset.on = 'false'
              void ripple.offsetWidth
              ripple.dataset.on = 'true'
            }
          }
          let winKeyWarned = false
          let lastWinAt = 0

          function hideGuestCursor() {
            cursorLayer.hidden = true
            cursorLayer.dataset.down = 'false'
          }

          // The overlay pointer is the only pointer the panel shows while a guest
          // session is attached: the user's real cursor stays on their own screen,
          // so drawing it here would be a lie about where input is going.
          function paintGuestCursor(c) {
            if (!c || c.connected !== true || c.visible !== true
              || !Number.isFinite(c.x) || !Number.isFinite(c.y)) {
              hideGuestCursor()
              return
            }
            const pr = panel.getBoundingClientRect()
            const r = pictureRect()
            const x = (r.left - pr.left - panel.clientLeft) + c.x * r.width
            const y = (r.top - pr.top - panel.clientTop) + c.y * r.height
            cursorLayer.hidden = false
            cursorLayer.style.transform = 'translate3d(' + (x - 2).toFixed(1) + 'px,'
              + (y - 1).toFixed(1) + 'px,0)'
            const down = c.down === true
            if ((cursorLayer.dataset.down === 'true') !== down) {
              cursorLayer.dataset.down = String(down)
              if (down) {
                ripple.style.left = (c.x * w).toFixed(1) + 'px'
                ripple.style.top = (c.y * h).toFixed(1) + 'px'
                ripple.dataset.on = 'false'
                void ripple.offsetWidth // restart the keyframe on every press
                ripple.dataset.on = 'true'
              }
            }
          }

          function cursorLoop() {
            if (stopped) return
            /* Only an ISOLATED session needs an arrow drawn for it. On this PC's
               second display the agent's pointer is not shown at all: drawing it
               left a yellow arrow parked in the middle of the picture whenever the
               agent was idle. Re-read every pass because the backend can change. */
            const drawGuest = guestLive && backendMode !== 'monitor'
            if (drawGuest) {
              get('dsh-virtual-desktop/guest/cursor')
                .then((c) => { if (c !== null) paintGuestCursor(c) })
                .catch(() => {})
            } else if (!cursorLayer.hidden) {
              hideGuestCursor()
            }
            cursorTimer = setTimeout(cursorLoop, drawGuest ? 90 : 800)
          }
          cursorLoop()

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
              /* Deliberately NOT taking areaRatio from the server: it is the value
                 this client last reported, one round trip behind, and on a fresh
                 start it is 0 — overwriting the live measurement with it slammed
                 the gate shut a second after the panel opened, so a panel well
                 above 25% could not be clicked at all. The gate is local-only. */
              controller = status.injection?.controller ?? 'human'
              aiEnabled = status.injection?.aiEnabled === true
              localInputOk = status.injection?.localInput === true
              desk2Live = status.secondDesktop?.active === true
              if (typeof status.guest?.sandboxInstalled === 'boolean') sandboxInstalled = status.guest.sandboxInstalled
              if (typeof status.guest?.sandboxRebootPending === 'boolean') sandboxRebootPending = status.guest.sandboxRebootPending
              maximizeMode = status.maximize?.mode ?? null
              if (typeof status.backendMode === 'string') backendMode = status.backendMode
              /* Which desktop is on screen. `guest` here also covers the monitor
                 backend, because our own local-agent arrives over the same guest
                 socket; that flag routes input. Whether the arrow must be hidden
                 is a separate question — see `remoteGuest` below. */
              const isGuest = status.source === 'guest' || status.guest?.live === true
              /* On this PC's second display the arrow under the user's hand is
                 the real pointer for that screen, so it must stay visible. Only
                 an isolated remote guest hides it (its own pointer is drawn from
                 cursor events instead). */
              remoteGuest = backendMode !== 'monitor' && isGuest
              /* Recomputed every poll rather than on transitions only: the wording
                 depends on `localInputOk` / `desk2Live` too, and a badge that lies
                 about being clickable is worse than no badge. */
              const clickable = isGuest || desk2Live || localInputOk
              const objectMode = status.secondDesktop?.mode === 'desktop-object'
              const badgeText = remoteGuest ? '第二桌面'
                : (desk2Live || backendMode === 'monitor') ? (objectMode ? '独立桌面' : '桌面 2 · 真实')
                : (localInputOk ? '本机镜像' : '本机镜像 · 不可点击')
              if (isGuest !== guestLive) {
                guestLive = isGuest
                srcBadge.dataset.guest = String(remoteGuest)
                frame.alt = isGuest ? '第二桌面实时画面' : (desk2Live ? '桌面 2 实时画面' : '本机实时桌面')
                /* Only a remote session hides the local arrow: its own pointer is
                   drawn from cursor events. On this PC's second display the arrow
                   under the user's hand is the real pointer and must stay. */
                frame.style.cursor = remoteGuest ? 'none' : (clickable ? 'default' : 'not-allowed')
                if (!remoteGuest) hideGuestCursor()
                /* The MJPEG stream picks its source when the connection opens:
                   a stream attached while the panel was still showing the mirror
                   keeps sending mirror frames after the sandbox agent arrives.
                   Re-opening it is what switches the picture to the guest. */
                try { attachStream() } catch {}
              }
              if (srcBadge.textContent !== badgeText) srcBadge.textContent = badgeText
              if (srcBadge.dataset.guest !== String(remoteGuest)) srcBadge.dataset.guest = String(remoteGuest)
              if (!remoteGuest) frame.style.cursor = clickable ? 'default' : 'not-allowed'
              /* A sandbox that is running but has not attached an agent for over a
                 minute is a different problem from one that never started, and the
                 fix is on the guest side, so say it out loud once instead of
                 letting the panel show a black rectangle forever. */
              if (status.guest?.sandboxStalled && !stalledWarned) {
                stalledWarned = true
                toast('第二桌面已启动，但里面的抓屏助手 60 秒没连上来：检查 tools\\enable-second-desktop.cmd 是否建了 47650 入站规则，或在沙盒里手动运行 C:\\Agent\\guest-agent.ps1')
              } else if (isGuest && stalledWarned) {
                stalledWarned = false
              }
              // Closing the native window (its own X) brings the small panel
              // back. 2.5 s grace covers the spawn → READY handshake.
              if (state === 'maximized' && maximizeMode === null
                && maximizedAt > 0 && Date.now() - maximizedAt > 2500) {
                applyState('floating', 'native-close')
              }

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
                  // The model asked for the desktop: raise the panel. No
                  // physical desktop switch — that made DSH disappear.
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
