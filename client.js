/**
 * dsh-virtual-desktop · client half
 *
 * 在 DSH 自己的「设置」弹窗左栏挂一个「虚拟桌面」页签，点开后用一层覆盖在
 * 右栏内容区上的浮层显示，位置、字号、卡片样式跟 账号与余额 / 通用设置 一致。
 *
 * 关键：浮层挂在 <body> 上、不塞进 React 管的 DOM 里，也不改 DSH 页签的
 * class —— 之前那样会让「选中态」的灰底卡住不消失，还会把设置弹窗卡住。
 */
window.__ModuleLoader__.load({
  id: '@manbaout-08/dsh-virtual-desktop',
  factory(require) {
    'use strict'

    const STYLE_ID = 'dsh-virtual-desktop-style'
    const SINGLETON = '__dshVirtualDesktopMount'
    const ICON = 'dsw-icon-compare-split-outline-regular'
    const LABEL = '虚拟桌面'
    const PANEL_SELECTOR = '.AnXs9G_panel'
    const OPTIONS_SELECTOR = '.AnXs9G_options'
    const NAV_SELECTOR = '.AnXs9G_navList'

    const CSS = `
.dvd-overlay{position:fixed;background:#fff;overflow-y:auto;overflow-x:hidden;
  box-sizing:border-box;padding:0 24px 24px;z-index:2147482000}
.dvd-card{border:1px solid rgba(0,0,0,.16);border-radius:20px;background:#fff;
  padding:12px 16px;margin:8px 0 12px}
.dvd-section{display:block;padding:8px 0}
.dvd-row{display:flex;align-items:center;justify-content:space-between;gap:16px;
  min-height:40px;padding:6px 0;font-size:13px;line-height:1.5;color:#0f1115}
.dvd-row-left{display:flex;align-items:center;gap:8px;min-width:0}
.dvd-row-value{color:#6b7280;font-variant-numeric:tabular-nums}
.dvd-divider{height:1px;background:rgba(0,0,0,.06);margin:2px 0}
.dvd-state{display:inline-flex;align-items:center;gap:6px;font-size:13px;color:#6b7280}
.dvd-state::before{content:'';width:6px;height:6px;border-radius:50%;background:#c3c7cf}
.dvd-state[data-tone=ok]{color:#0f8a4d}
.dvd-state[data-tone=ok]::before{background:#22b46b}
.dvd-state[data-tone=warn]{color:#a96a12}
.dvd-state[data-tone=warn]::before{background:#e8a33d}
.dvd-state[data-tone=bad]{color:#b23b3b}
.dvd-state[data-tone=bad]::before{background:#d94a4a}

.dvd-actions{display:flex;align-items:center;gap:10px;padding:8px 0 2px}
.dvd-btn{height:34px;padding:0 16px;border-radius:12px;font-size:13px;line-height:1;cursor:pointer;
  border:1px solid #0f1115;background:#0f1115;color:#fff;transition:opacity .15s ease}
.dvd-btn:hover{opacity:.86}
.dvd-btn[data-variant=ghost]{background:#fff;color:#0f1115;border-color:rgba(0,0,0,.16)}
.dvd-btn[data-variant=ghost]:hover{background:rgba(0,0,0,.04);opacity:1}
/* f41/功能A：强制关闭 = 危险/兜底操作，弱化成白底红字，别和主按钮抢视觉 */
.dvd-btn[data-variant=danger]{background:#fff;color:#b23b3b;border-color:rgba(178,59,59,.34)}
.dvd-btn[data-variant=danger]:hover{background:rgba(178,59,59,.07);opacity:1}
.dvd-btn[disabled]{opacity:.45;cursor:default}

.dvd-seg{display:inline-flex;gap:6px}
.dvd-seg button{height:28px;padding:0 12px;border-radius:9px;border:1px solid rgba(0,0,0,.16);
  background:#fff;color:#0f1115;font-size:13px;line-height:1;cursor:pointer;transition:background .14s ease}
.dvd-seg button:hover{background:rgba(0,0,0,.04)}
.dvd-seg button[data-on=true]{background:#0f1115;border-color:#0f1115;color:#fff}

.dvd-note{font-size:12px;line-height:1.6;color:#8b8f98;padding:2px 0 8px}
.dvd-link{border:0;background:transparent;padding:0;font:inherit;font-size:12px;color:#8b8f98;
  text-decoration:underline;text-underline-offset:3px;cursor:pointer}
.dvd-link:hover{color:#0f1115}

/* 我们这一页打开时，把 DSH 原本那项选中态的灰底压掉，避免两个同时高亮 */
.AnXs9G_panel.dvd-open .AnXs9G_navCell[aria-current="true"]{background:transparent!important}
/* 我们自己的页签选中态：照抄 DSH active 的底色 */
button[data-dvd-entry="1"].dvd-nav-on{background:#ebeff4!important}

/* ---------- 右上角「更多操作」左边那颗小圆点 ---------- */
/* 颜色口径（§5.6 用户拍板，永不反）：灰(#c6c9d0)=虚拟桌面正在显示 / 绿(#25b06c)=已隐藏。
   f53（问题1）：z-index 从 2147481400 提到 2147483400 —— 用户要求「设置面板开着时圆点
   仍然可见」，而 DSH 的设置卡片/遮罩是它自己的 DOM 层，层级不受我们控制；圆点必须压在
   设置模态之上才看得见（此时它是绿色 = 虚拟桌面已随设置隐藏）。
   圆点只有 24px、钉在顶栏，抬到最高也不会挡住任何业务内容。 */
.dvd-dot{position:fixed;z-index:2147483400;width:24px;height:24px;padding:0;margin:0;border:0;
  display:flex;align-items:center;justify-content:center;border-radius:8px;background:transparent;
  cursor:pointer;-webkit-app-region:no-drag;
  opacity:1;transform:scale(1);
  /* f43-A/f44: left/top 也交给 transition —— 后台任务标签出现/消失时圆点平滑平移。
     f44: 0.28s -> 0.22s，更跟手；只 transition 几何属性，
     opacity/transform 的入场与呼吸动画保持原样。 */
  transition:background .15s ease,opacity .32s ease,transform .32s cubic-bezier(.2,.85,.25,1),
    left .22s cubic-bezier(.2,.8,.2,1),top .22s cubic-bezier(.2,.8,.2,1)}
.dvd-dot[data-appear=out]{opacity:0;transform:scale(.35)}
.dvd-dot[data-appear=in]{opacity:1;transform:scale(1)}
.dvd-dot::before{content:'';width:7px;height:7px;border-radius:50%;background:#c6c9d0;
  transition:transform .18s cubic-bezier(.2,.85,.25,1),background .18s ease,box-shadow .18s ease;
  transform:scale(1);will-change:transform}
.dvd-dot[data-fade=slow]::before{transition:transform .18s cubic-bezier(.2,.85,.25,1),background .65s ease,box-shadow .65s ease}
.dvd-dot:hover{background:rgba(0,0,0,.05)}
.dvd-dot:hover::before{transform:scale(1.4)}
.dvd-dot:active::before{transform:scale(1.2)}
.dvd-dot[data-state=off]::before{background:#25b06c;box-shadow:0 0 0 3px rgba(37,176,108,.14)}
/* f41/功能A：locked = 虚拟桌面已被另一个对话占用。红点常亮、无光晕、不呼吸；
   灰(#c6c9d0)=窗口显示中 / 绿(#25b06c)=没窗口，这两条语义一字不动。 */
.dvd-dot[data-state=locked]::before{background:#d94a4a;box-shadow:none}
.dvd-dot[data-busy=true]{opacity:.6;cursor:default}
.dvd-dot[data-busy=true]::before{animation:dvd-connect 1s ease-in-out infinite}
@keyframes dvd-connect{0%,100%{transform:scale(1);opacity:.5}50%{transform:scale(1.6);opacity:1}}
/* f53：提示气泡跟着圆点一起抬层级，否则设置模态开着时圆点可见、气泡却被遮住。 */
.dvd-tip{position:fixed;z-index:2147483401;transform:translate(-50%,6px);background:#0f1115;color:#fff;
  font-size:12px;line-height:1;padding:7px 10px;border-radius:8px;white-space:nowrap;pointer-events:none;
  opacity:0;transition:opacity .14s ease,transform .14s ease}
.dvd-tip[data-show=true]{opacity:.94;transform:translate(-50%,8px)}
`

    const QUALITY = [['high', '高清'], ['balanced', '均衡'], ['smooth', '流畅']]
    const PRIORITY = [['high', '高'], ['aboveNormal', '稍高'], ['normal', '普通'], ['belowNormal', '低']]
    const MODE = [['window', '窗口'], ['full', '全屏']]
    const NOTE_DEFAULT = '性能占用的是本机资源，优先级越高越跟手；改完点「应用」重启宿主生效。'
    // 设置面板里会触发 act() 的角色。f41 加了 force-close（占用锁死锁兜底），
    // 集中成一张表，避免点击绑定 / 首次点击重放两处漏写。
    const ROLES = ['open', 'close', 'apply', 'reverify', 'force-close']

    /* handoff §5.2 + §5.7: DSH is a WebView — when it is not the foreground
       window, the FIRST click only activates it and the `click` event never
       reaches the DOM. Capture the intent on `pointerdown` (which does arrive)
       and replay it if `click` has not shown up shortly afterwards. One shared
       helper so the dot and the settings buttons behave identically. */
    function armFirstClick(el, handler) {
      if (!el || el.dataset.firstClickArmed === '1') return
      el.dataset.firstClickArmed = '1'
      let token = 0
      el.addEventListener('pointerdown', () => {
        const mine = ++token
        setTimeout(() => {
          if (token === mine) handler()   // no click arrived → replay
        }, 450)
      }, true)
      el.addEventListener('click', () => { token += 1 }, true)  // click arrived → cancel replay
    }

    function candidates(name) {
      const list = []
      try { list.push(new URL(name, document.baseURI).href) } catch {}
      list.push('/' + name)
      try { list.push(new URL('/' + name, window.location.origin).href) } catch {}
      return list.filter((item, index) => list.indexOf(item) === index)
    }

    async function request(method, name, payload) {
      let lastError = null
      for (const url of candidates(name)) {
        let response
        try {
          response = await fetch(url, {
            method,
            headers: payload === undefined ? undefined : { 'content-type': 'application/json' },
            body: payload === undefined ? undefined : JSON.stringify(payload),
            credentials: 'same-origin',
            cache: 'no-store',
          })
        } catch (error) { lastError = error; continue }
        if (response.status === 404 || response.status === 405) continue
        const text = await response.text()
        try { return JSON.parse(text) } catch { throw new Error('宿主返回无法解析的内容') }
      }
      throw lastError ?? new Error('宿主桥接未就绪，重启 DSH 后重试')
    }

    const GET = (name) => request('GET', name)
    const POST = (name, payload) => request('POST', name, payload ?? {})

    return {
      apply(ctx) {
        ctx.effect(() => {
          if (typeof window[SINGLETON] === 'function') {
            try { window[SINGLETON]() } catch {}
            window[SINGLETON] = null
          }

          if (!document.getElementById(STYLE_ID)) {
            const style = document.createElement('style')
            style.id = STYLE_ID
            style.textContent = CSS
            document.head.appendChild(style)
          }

          const state = {
            status: null,
            settings: null,
            draft: null,
            busy: false,
            open: false,
            overlay: null,
            button: null,
            panel: null,
            pollTimer: null,
            layoutTimer: null,
          }

          /* ---------------------------------------------------- 小构件 */

          function makeRow(labelText, role) {
            const line = document.createElement('div')
            line.className = 'dvd-row'
            const left = document.createElement('span')
            left.className = 'dvd-row-left'
            left.textContent = labelText
            const value = document.createElement('span')
            value.className = 'dvd-row-value'
            if (role) value.dataset.role = role
            line.append(left, value)
            return line
          }

          function makeState(text, tone, role) {
            const span = document.createElement('span')
            span.className = 'dvd-state'
            span.textContent = text
            if (tone) span.dataset.tone = tone
            if (role) span.dataset.role = role
            return span
          }

          function makeSegmented(options, key) {
            const wrap = document.createElement('div')
            wrap.className = 'dvd-seg'
            wrap.dataset.key = key
            for (const [value, label] of options) {
              const button = document.createElement('button')
              button.type = 'button'
              button.textContent = label
              button.dataset.value = value
              button.addEventListener('click', () => {
                state.draft = { ...(state.draft ?? {}), [key]: value }
                syncSegments()
              })
              wrap.appendChild(button)
            }
            return wrap
          }

          function syncSegments() {
            const overlay = state.overlay
            const draft = state.draft
            if (!overlay || !draft) return
            for (const wrap of overlay.querySelectorAll('.dvd-seg')) {
              const current = draft[wrap.dataset.key]
              for (const button of wrap.children) button.dataset.on = String(button.dataset.value === current)
            }
          }

          /* ---------------------------------------------------- 内容区 */

          function buildOverlayBody() {
            const wrap = document.createElement('div')
            wrap.className = 'dvd-section'
            wrap.setAttribute('aria-label', LABEL)

            // 卡片一：连接状态
            const statusCard = document.createElement('div')
            statusCard.className = 'dvd-card'

            const authRow = document.createElement('div')
            authRow.className = 'dvd-row'
            const authLabel = document.createElement('span')
            authLabel.className = 'dvd-row-left'
            authLabel.textContent = '登录认证'
            authRow.append(authLabel, makeState('未知', '', 'auth'))

            const runRow = document.createElement('div')
            runRow.className = 'dvd-row'
            const runLabel = document.createElement('span')
            runLabel.className = 'dvd-row-left'
            runLabel.textContent = '虚拟桌面'
            runRow.append(runLabel, makeState('未知', '', 'run'))

            // 窗口在不在屏幕上：跟「连接」分开写，免得把「藏起来」当成「关掉了」
            const winRow = makeRow('窗口', 'win')
            const sessionRow = makeRow('子会话', 'session')
            const sizeRow = makeRow('分辨率', 'size')
            // f41/功能A：这一栏告诉用户「这台虚拟桌面现在归谁」——被别的对话占着时
            // 下面的「打开」会被拒绝，得先回那个对话关闭（或用强制关闭兜底）。
            const ownerRow = makeRow('会话归属', 'owner')

            const divider = document.createElement('div')
            divider.className = 'dvd-divider'

            const actions = document.createElement('div')
            actions.className = 'dvd-actions'
            const openButton = document.createElement('button')
            openButton.type = 'button'
            openButton.className = 'dvd-btn'
            openButton.dataset.role = 'open'
            openButton.textContent = '打开虚拟桌面'
            const closeButton = document.createElement('button')
            closeButton.type = 'button'
            closeButton.className = 'dvd-btn'
            closeButton.dataset.variant = 'ghost'
            closeButton.dataset.role = 'close'
            closeButton.textContent = '关闭'
            actions.append(openButton, closeButton)

            // f41/功能A 死锁兜底：占用它的对话被删掉/找不到时，用户在任何对话的设置里
            // 都能强制关掉宿主并释放锁。/close 故意不校验 conv（关闭=显式用户操作，
            // 不算抢锁），所以这里不需要任何会话身份。
            const forceCloseRow = document.createElement('div')
            forceCloseRow.className = 'dvd-actions'
            const forceCloseButton = document.createElement('button')
            forceCloseButton.type = 'button'
            forceCloseButton.className = 'dvd-btn'
            forceCloseButton.dataset.variant = 'danger'
            forceCloseButton.dataset.role = 'force-close'
            forceCloseButton.textContent = '强制关闭虚拟桌面'
            forceCloseRow.append(forceCloseButton)

            statusCard.append(authRow, runRow, winRow, sessionRow, sizeRow, ownerRow, divider, actions, forceCloseRow)

            // 卡片二：性能
            const perfCard = document.createElement('div')
            perfCard.className = 'dvd-card'

            const qualityRow = document.createElement('div')
            qualityRow.className = 'dvd-row'
            const qualityLabel = document.createElement('span')
            qualityLabel.className = 'dvd-row-left'
            qualityLabel.textContent = '画质'
            qualityRow.append(qualityLabel, makeSegmented(QUALITY, 'quality'))

            const priorityRow = document.createElement('div')
            priorityRow.className = 'dvd-row'
            const priorityLabel = document.createElement('span')
            priorityLabel.className = 'dvd-row-left'
            priorityLabel.textContent = '性能优先级'
            priorityRow.append(priorityLabel, makeSegmented(PRIORITY, 'priority'))

            const modeRow = document.createElement('div')
            modeRow.className = 'dvd-row'
            const modeLabel = document.createElement('span')
            modeLabel.className = 'dvd-row-left'
            modeLabel.textContent = '窗口'
            modeRow.append(modeLabel, makeSegmented(MODE, 'windowMode'))

            const note = document.createElement('div')
            note.className = 'dvd-note'
            note.dataset.role = 'note'
            note.textContent = NOTE_DEFAULT

            const perfDivider = document.createElement('div')
            perfDivider.className = 'dvd-divider'

            const perfActions = document.createElement('div')
            perfActions.className = 'dvd-actions'
            const applyButton = document.createElement('button')
            applyButton.type = 'button'
            applyButton.className = 'dvd-btn'
            applyButton.dataset.role = 'apply'
            applyButton.textContent = '应用'
            const reverify = document.createElement('button')
            reverify.type = 'button'
            reverify.className = 'dvd-link'
            reverify.dataset.role = 'reverify'
            reverify.textContent = '重新验证开机密码'
            perfActions.append(applyButton, reverify)

            perfCard.append(qualityRow, priorityRow, modeRow, note, perfDivider, perfActions)

            wrap.append(statusCard, perfCard)
            return wrap
          }

          function buildOverlay() {
            const overlay = document.createElement('div')
            overlay.className = 'dvd-overlay'
            overlay.dataset.dvdOverlay = '1'
            overlay.appendChild(buildOverlayBody())

            overlay.addEventListener('click', (event) => {
              const target = event.target.closest('[data-role]')
              if (target) {
                const role = target.dataset.role
                if (ROLES.includes(role)) {
                  event.preventDefault()
                  act(role)
                  return
                }
              }
              event.stopPropagation()
            })
            // §5.7: first click on the settings buttons can be eaten by the
            // WebView window activation. Arm every action button with a replay.
            for (const b of overlay.querySelectorAll('[data-role]')) {
              const role = b.dataset.role
              if (ROLES.includes(role)) {
                armFirstClick(b, () => act(role))
              }
            }
            // 别让点击穿透到 DSH 的「点遮罩关弹窗」逻辑
            for (const type of ['pointerdown', 'mousedown', 'mouseup', 'wheel']) {
              overlay.addEventListener(type, (event) => event.stopPropagation(), { passive: false })
            }
            return overlay
          }

          function placeOverlay() {
            const panel = findPanel()
            if (!panel || !state.overlay) return
            const options = panel.querySelector(OPTIONS_SELECTOR)
            if (!options) return
            const rect = options.getBoundingClientRect()
            const style = state.overlay.style
            style.left = Math.round(rect.left) + 'px'
            style.top = Math.round(rect.top) + 'px'
            style.width = Math.round(rect.width) + 'px'
            style.height = Math.round(rect.height) + 'px'
          }

          function renderOverlay() {
            const overlay = state.overlay
            if (!overlay) return
            const status = state.status

            const auth = overlay.querySelector('[data-role=auth]')
            if (auth) {
              auth.replaceWith(status
                ? makeState(status.authenticated ? '已认证' : '未认证', status.authenticated ? 'ok' : 'warn', 'auth')
                : makeState('未知', '', 'auth'))
            }
            const run = overlay.querySelector('[data-role=run]')
            if (run) {
              run.replaceWith(!status
                ? makeState('未知', '', 'run')
                : status.connected
                  ? makeState('已连接', 'ok', 'run')
                  : status.running
                    ? makeState('连接中', 'warn', 'run')
                    : makeState('未运行', 'bad', 'run'))
            }

            const session = overlay.querySelector('[data-role=session]')
            if (session) session.textContent = status?.childSession ? '#' + status.childSession : '—'
            const size = overlay.querySelector('[data-role=size]')
            if (size) size.textContent = status?.width ? status.width + '×' + status.height : '跟随屏幕'
            const win = overlay.querySelector('[data-role=win]')
            if (win) {
              win.replaceWith(!status
                ? makeState('未知', '', 'win')
                : !status.running
                  ? makeState('未运行', 'bad', 'win')
                  : status.visible === false
                    ? makeState('已隐藏', 'warn', 'win')
                    : makeState('显示中', 'ok', 'win'))
            }

            // f41/功能A：会话归属。status 来自 /status?conv=，occupied/ownedByMe 由服务端算。
            const ownerRow = overlay.querySelector('[data-role=owner]')
            if (ownerRow) {
              ownerRow.replaceWith(!status
                ? makeState('未知', '', 'owner')
                : status.occupied !== true
                  ? makeState('空闲', '', 'owner')
                  : status.ownedByMe === true
                    ? makeState('本对话', 'ok', 'owner')
                    : makeState('已被其他对话占用', 'bad', 'owner'))
            }

            if (state.draft) syncSegments()

            const openButton = overlay.querySelector('[data-role=open]')
            const closeButton = overlay.querySelector('[data-role=close]')
            const applyButton = overlay.querySelector('[data-role=apply]')
            const forceCloseButton = overlay.querySelector('[data-role=force-close]')
            // 被别的对话占着：按钮**不禁用**（点了才有明确文案，避免 f25「点不动」假死），
            // 只是把文案改成「已被占用」，让用户点之前就知道结果。
            const lockedByOther = !!(status && status.occupied === true && status.ownedByMe !== true)
            if (openButton) {
              openButton.disabled = state.busy || state.settings === null
              openButton.textContent = lockedByOther
                ? '打开虚拟桌面（已被占用）'
                : !status?.running
                  ? '打开虚拟桌面'
                  : status.visible === false
                    ? '显示虚拟桌面'
                    : '隐藏虚拟桌面'
            }
            if (applyButton) applyButton.disabled = state.busy || state.settings === null
            if (closeButton) closeButton.disabled = state.busy || !status?.running
            // 强制关闭只在真有东西可关时可用（运行中，或者有残留锁要释放）
            if (forceCloseButton) forceCloseButton.disabled = state.busy || (!status?.running && status?.occupied !== true)
          }

          /* ---------------------------------------------------- 通信 */

          async function refresh() {
            // f41/功能A：设置面板也要知道「这台桌面是不是被别的对话占着」
            try { state.status = await GET('dsh-virtual-desktop/status?conv=' + encodeURIComponent(getConvId())) } catch { state.status = null }
            if (state.settings === null) {
              try {
                const result = await GET('dsh-virtual-desktop/settings')
                state.settings = result.settings ?? null
                state.draft = state.settings
                  ? { quality: state.settings.quality, priority: state.settings.priority, windowMode: state.settings.windowMode }
                  : null
              } catch {}
            }
            renderOverlay()
          }

          function setNote(text) {
            const note = state.overlay?.querySelector('[data-role=note]')
            if (note) note.textContent = text
          }

          /* ---- 小屏几何（f39c：活动区仅排除系统标题栏）----
             用户澄清：需排除的只有 DSH 窗口最顶部那条系统标题栏
             （Electron 自绘"应用 编辑 菜单 — □ ×"全宽短条，约 40px 高），
             其余整个窗口全部开放给小屏。f39b 用 body.top（≈116）排除过头，
             本版删除 body.top 逻辑，改用三层降级探测标题栏底缘（视口口径）：
             1) Electron 语义级：webkitAppRegion='drag' 且宽 ≥50% 视口宽；
             2) 几何特征：视口顶部全宽短条（宽 ≥80%、高 ≤80px、top ≤12px）；
             3) 兜底：0（area=全窗，回退 f39 行为——最坏顶栏可被盖，小屏绝不消失）。
             宿主 ApplyUiArea 正常 RebaseArea，ClampToDshClient 把小屏硬夹在
             客户区内。设置打开时隐藏/关闭后出现由宿主侧
             SyncSuspend/ParkForSettings/RestoreFromSettings 处理，前端零改动。 */

          const MINI_W = 320
          const MINI_H = 180

          // f39c：探测系统标题栏底缘（视口口径），返回 { top, src }。
          // 三层降级，任何一层命中即用；只找标题栏这一条，不做内容区探测。
          function titlebarBottom() {
            const vw = window.innerWidth
            const vh = window.innerHeight
            // 候选集：documentElement 前两层子树，总数上限 60
            const root = document.documentElement
            const scan = []
            const level1 = Array.prototype.slice.call(root.children)
            for (let i = 0; i < level1.length && scan.length < 60; i++) {
              scan.push(level1[i])
              const level2 = Array.prototype.slice.call(level1[i].children)
              for (let j = 0; j < level2.length && scan.length < 60; j++) {
                scan.push(level2[j])
              }
            }
            // 第一层（首选）：Electron 语义级判据——webkitAppRegion='drag' 的可见宽块。
            // display:none 的块 computedStyle 仍可读但 rect=0，宽度条件自然过滤。
            // 属性名兼容：标准暴露名 webkitAppRegion，个别 Chromium 为 WebkitAppRegion，
            // 再兜底读 CSS 属性名 'webkit-app-region'，双读防坑。
            for (const el of scan) {
              if (!(el instanceof HTMLElement)) continue
              const cs = window.getComputedStyle(el)
              const region = cs.webkitAppRegion || cs.WebkitAppRegion
                || cs.getPropertyValue('webkit-app-region') || ''
              if (region !== 'drag') continue
              const r = el.getBoundingClientRect()
              if (r.width >= vw * 0.5 && r.height > 0 && r.bottom <= vh) {
                return { top: Math.round(r.bottom), src: 'drag' }
              }
            }
            // 第二层（降级）：几何特征——视口顶部的"全宽短条"
            for (const el of scan) {
              if (!(el instanceof HTMLElement)) continue
              const r = el.getBoundingClientRect()
              if (r.width >= vw * 0.8 && r.height > 0 && r.height <= 80 && r.top <= 12) {
                return { top: Math.round(r.bottom), src: 'geom' }
              }
            }
            // 第三层（兜底）：找不到标题栏 → 全窗开放
            return { top: 0, src: 'fallback' }
          }

          function miniGeometry() {
            // 窗口最小化时 Chromium 会把 screenX/screenY 报成 -32000，绝不能拿它算 area
            if (document.visibilityState === 'hidden' || window.screenX < -10000 || window.screenY < -10000) return null
            const w = window.innerWidth
            const h = window.innerHeight
            if (w < MINI_W + 8 || h < MINI_H + 8) return null // 窗口小到放不下小屏
            const borderX = Math.max(0, (window.outerWidth - window.innerWidth) / 2)
            // f39c：活动区顶界 = 系统标题栏底缘（三层降级探测），与 screenY 边框
            // 修正逻辑对齐；top=0 时 area 即全窗
            const tb = titlebarBottom()
            const top = tb.top
            const area = {
              x: Math.round(window.screenX + borderX),
              y: Math.round(window.screenY) + top,
              w,
              h: h - top,
              // f70：顶栏占视口的比例（千分比）。高 DPI / 页面缩放下前端视口 CSS 像素
              // 可能只有宿主窗口的 1/1.6（150% 机器实测 area 1184×772 vs DSH 1921×1232），
              // 宿主按「真实客户区 + 这个比例」重建活动区，比例不受缩放影响。
              tf: Math.round((top / Math.max(1, h)) * 1000)
            }
            // rect 仅作初始落点（area 右下角），用户随后可在 DSH 客户区内任意拖动
            const rect = {
              x: area.x + area.w - MINI_W,
              y: area.y + area.h - MINI_H,
              w: MINI_W, h: MINI_H
            }
            // f40: diag 诊断串移除——宿主 CheckUi 只读 mode/ax/ay/aw/ah/reset/x/y/w/h，diag 从不被消费
            return { area, rect }
          }

          async function ensureView(mode) {
            const g = miniGeometry()
            if (!g) return
            const payload = { mode, rect: g.rect, area: g.area, reset: true } // f40: diag 移除
            try { await POST('dsh-virtual-desktop/view', payload) } catch {}
          }

          let lastArea = ''

          // f75：只有 POST 真正成功才把 key 记为已上报；失败/被系统 modal resize loop
          // 卡住的请求不会「假装成功」而把最终尺寸吞掉。序号保证旧请求晚回来时不会
          // 把更新的几何覆盖成旧值。
          let areaReqSeq = 0
          let areaOkSeq = 0
          function syncArea() {
            if (state.status?.visible === false) return
            const g = miniGeometry()
            if (!g) return
            const key = [g.area.x, g.area.y, g.area.w, g.area.h, g.area.tf].join(',')
            if (key === lastArea) return // 窗口尺寸/位置变化才上报
            const seq = ++areaReqSeq
            const payload = { area: g.area } // f40: diag 移除，/view 协议最小化为 area-only
            POST('dsh-virtual-desktop/view', payload).then(() => {
              if (seq > areaOkSeq) { areaOkSeq = seq; lastArea = key }
            }).catch(() => {})
          }
          // 拖 DSH 边框时浏览器/插件后端可能短暂被系统 resize 循环阻塞；
          // 松手 120ms 后再补一次，确保最终宽高一定送达宿主。
          let areaSettleTimer = 0
          function queueAreaSettle() {
            clearTimeout(areaSettleTimer)
            areaSettleTimer = setTimeout(syncArea, 120)
          }
          // 以前 1 秒才同步一次，拖 DSH 窗口时小屏会明显掉队；40ms 足够跟手，也不至于刷爆本地接口
          setInterval(syncArea, 40)
          window.addEventListener('resize', () => { syncArea(); queueAreaSettle() })
          window.addEventListener('focus', syncArea)

          async function act(role) {
            if (state.busy) return
            state.busy = true
            renderOverlay()
            try {
              if (role === 'reverify') {
                await POST('dsh-virtual-desktop/auth', { action: 'reset' })
                POST('dsh-virtual-desktop/auth').catch(() => {})
                setNote('已弹出登录框，输完密码会自动继续；直接叉掉就是「用户未认证」。')
                return
              }
              if (role === 'open') {
                // f41/功能A：这台桌面归别的对话 → 一律拒绝，连「隐藏/显示」都不许。
                // 否则 B 用 /hide 就能把 A 的小屏按掉，等于变相的「抢」。
                // 只提示，不发任何请求；要解死锁请用下面的「强制关闭」。
                if (state.status?.occupied === true && state.status?.ownedByMe !== true) {
                  setNote('已在其他对话打开了虚拟桌面；回到那个对话关闭后才能在这里打开（找不到就点下面的「强制关闭虚拟桌面」）。')
                  return
                }
                // 已经连上：这个按钮就是显隐开关，绝不能再走 /open。
                // 之前已显示时误走 /open，会先写 hide.flag 把窗口藏起来，等设置关掉
                // 又自动 show，表现就是“设置里按钮写着打开、点一下反而消失”。
                if (state.status?.running) {
                  if (state.status.visible === false) {
                    await POST('dsh-virtual-desktop/show')
                    // f64：设置开着时 /show 只记下「要显示」的意图（小屏与设置互斥会先
                    // 停靠，关掉设置后立即恢复）；文案说清楚何时出现，别让用户以为没反应。
                    setNote(settingsPanelOpen()
                      ? '已恢复虚拟桌面：关闭设置面板后小屏会立即出现。'
                      : NOTE_DEFAULT)
                  } else {
                    await POST('dsh-virtual-desktop/hide')
                    setNote('虚拟桌面已隐藏；再点一次「显示虚拟桌面」就能拿回来。')
                  }
                  await refresh()
                  refreshDot()
                  return
                }
                const mode = state.status?.mode === 'big' ? 'big' : 'mini'
                await ensureView(mode)
                // f41/功能A：认主带 conv。被别的对话占着时服务端直接拒绝（不 spawn 宿主），
                // 这里把 reason 映射成用户能看懂的话，按钮不禁用 → 每次都点得出反馈。
                const result = await POST('dsh-virtual-desktop/open', { deferShow: true, convId: getConvId() })
                if (result.reason === 'occupied' || result.error === 'occupied') {
                  setNote('已在其他对话打开了虚拟桌面；回到那个对话关闭后才能在这里打开（找不到就点下面的「强制关闭虚拟桌面」）。')
                  await refresh()
                  refreshDot()
                  return
                }
                if ((result.ok === true || result.status?.connected === true) && result.deferred === true) {
                  dot.armedLocal = true
                  dot.status = { ...(result.status ?? dot.status), armed: true, visible: false }
                  dot.pendingReveal = true
                  dot.reveal = 'pending'
                  paintDot()
                }
                setNote(result.ok === true || result.status?.connected
                  ? (result.deferred === true ? '已连接，圆点变灰后小屏会出现。' : NOTE_DEFAULT)
                  : result.error === 'not-authenticated'
                    ? '用户未认证：登录框被取消或密码没通过，虚拟桌面没有打开。'
                    : '启动失败：' + (result.error ?? '未知原因'))
              } else if (role === 'close') {
                await POST('dsh-virtual-desktop/close')
                setNote(NOTE_DEFAULT)
              } else if (role === 'force-close') {
                // f41/功能A 死锁兜底：不校验会话身份，直接真关宿主 + 释放占用锁。
                // 这是「占用它的对话被删了/找不到」时唯一的出路，所以不做任何确认弹窗
                // （DSH 里没有可靠的确认框，且这一步本身可恢复：再点打开就重新拉起）。
                const result = await POST('dsh-virtual-desktop/close', { force: true, convId: getConvId() })
                setNote(result.releasedConv
                  ? '已强制关闭虚拟桌面，并释放了「' + result.releasedConv + '」持有的占用锁。'
                  : '已强制关闭虚拟桌面。')
              } else if (role === 'apply') {
                const result = await POST('dsh-virtual-desktop/settings', { settings: state.draft, restart: true })
                state.settings = result.settings ?? state.settings
                setNote('设置已保存，宿主已按新参数重启。')
              }
              await refresh()
              refreshDot()
            } catch (error) {
              setNote(String(error?.message ?? error))
            } finally {
              state.busy = false
              renderOverlay()
            }
          }

          /* ---------------------------------------------------- 页签 */

          function findPanel() {
            return document.querySelector(PANEL_SELECTOR)
          }

          function ensureEntry() {
            const panel = findPanel()
            if (!panel) {
              if (state.panel) resetAll()
              return
            }
            if (panel !== state.panel) {
              state.panel = panel
              state.button = null
            }
            const navList = panel.querySelector(NAV_SELECTOR)
            if (!navList) return
            const sample = navList.querySelector('button')
            if (!sample) return

            const extras = navList.querySelectorAll('[data-dvd-entry="1"]')
            for (let i = 1; i < extras.length; i += 1) extras[i].remove()

            let button = navList.querySelector('[data-dvd-entry="1"]')
            if (!button) {
              button = document.createElement('button')
              button.type = 'button'
              button.setAttribute('data-dvd-entry', '1')
              const iconClass = sample.querySelector('span')?.className ?? ''
              const labelClass = [...sample.querySelectorAll('span')].pop()?.className ?? ''
              // 只借非选中态的 class，绝不碰 DSH 自己的 aria-current / active
              button.className = sample.className
                .split(/\s+/)
                .filter((name) => name && !/active/i.test(name))
                .join(' ')
              button.innerHTML =
                '<span class="' + iconClass + '" aria-hidden="true">' +
                '<svg width="16" height="16" data-icon="' + ICON + '" aria-hidden="true">' +
                '<use href="#' + ICON + '"></use></svg></span>' +
                '<span class="' + labelClass + '">' + LABEL + '</span>'
              button.addEventListener('click', (event) => {
                event.preventDefault()
                event.stopPropagation()
                openOverlay()
              })
              navList.appendChild(button)
            }
            state.button = button
            if (state.open) placeOverlay()
          }

          function openOverlay() {
            const panel = findPanel()
            if (!panel) return
            if (!state.overlay) state.overlay = buildOverlay()
            panel.classList.add('dvd-open')
            state.button?.classList.add('dvd-nav-on')
            document.body.appendChild(state.overlay)
            state.open = true
            placeOverlay()
            refresh()
            startTimers()
          }

          function closeOverlay() {
            state.open = false
            state.overlay?.remove()
            state.panel?.classList.remove('dvd-open')
            state.button?.classList.remove('dvd-nav-on')
            stopTimers()
          }

          function resetAll() {
            closeOverlay()
            state.overlay = null
            state.button = null
            state.panel = null
          }

          function startTimers() {
            if (!state.pollTimer) {
              const tick = async () => {
                if (!state.open) { state.pollTimer = null; return }
                await refresh()
                state.pollTimer = setTimeout(tick, 1500)
              }
              state.pollTimer = setTimeout(tick, 0)
            }
            if (!state.layoutTimer) {
              state.layoutTimer = setInterval(() => {
                if (!state.open) { clearInterval(state.layoutTimer); state.layoutTimer = null; return }
                if (!findPanel()) { resetAll(); return }
                placeOverlay()
              }, 250)
            }
          }

          function stopTimers() {
            if (state.pollTimer) clearTimeout(state.pollTimer)
            state.pollTimer = null
            if (state.layoutTimer) clearInterval(state.layoutTimer)
            state.layoutTimer = null
          }

          // 点 DSH 自己左栏的任意页签 → 收起浮层
          function onDocumentClick(event) {
            if (!state.open) return
            const button = event.target.closest?.('button')
            if (!button) return
            if (button.getAttribute('data-dvd-entry') === '1') return
            if (!button.closest(NAV_SELECTOR)) return
            closeOverlay()
          }

          document.addEventListener('click', onDocumentClick, true)

          let scheduled = 0
          const observer = new MutationObserver(() => {
            if (scheduled) return
            scheduled = requestAnimationFrame(() => {
              scheduled = 0
              ensureEntry()
            })
          })
          observer.observe(document.body, { childList: true, subtree: true })

          ensureEntry()

          /* ---------------- 右上角小圆点：隐藏 / 打开虚拟桌面 ---------------- */

          const dot = {
            status: null, busy: false, el: null, tip: null, frame: 0, timer: null,
            armedLocal: false, reveal: 'idle', pendingReveal: false, token: 0,
            // f24: last host pid, used to re-report suspend after a host restart
            lastPid: null,
            // f43-A: 上次真正写进 style 的几何值。transition 要求目标稳定，
            // 每帧重写 left/top 会不断重置过渡，所以必须按变化阈值去重。
            lastLeft: null, lastTop: null,
            // f43-A: 「后台任务 N」避让状态，仅用于一次性诊断日志。
            bgTaskActive: false,
            // f59: 硬下限一次性诊断闸门（首次触发打一行，胶囊消失时复位）。
            floorLogged: false,
            // f46: 最终落位目标的稳定值（量化+滞回后）；transition 只追这一个目标。
            stableTarget: null
          }
          // 热重载/重复挂载时，旧实例可能还留着一颗圆点。谁最后启动谁接管，
          // 旧实例在自己的 rAF 里看到 token 变了就自行退出，绝不会再长第二颗。
          const DOT_OWNER = '__dshVdDotOwner'
          const dotOwnerToken = {}
          const takeDotOwnership = () => { window[DOT_OWNER] = dotOwnerToken }
          const ownsDot = () => window[DOT_OWNER] === dotOwnerToken
          const purgeDots = (keepEl = null, keepTip = null) => {
            for (const el of document.querySelectorAll('[data-dvd-dot="1"]')) {
              if (el !== keepEl) el.remove()
            }
            for (const el of document.querySelectorAll('.dvd-tip')) {
              if (el !== keepTip) el.remove()
            }
          }

          /* ---------- f41/功能A：会话标识（双模型兼容，§R1） ---------- */
          // 占用锁是「每个对话一把」，所以必须先能说出「我是哪个对话」。DSH 的对话
          // 架构有两种可能（静态代码定不了论：Electron 多进程 + sessions UUID 目录，
          // __ModuleLoader__ 在 asar 里），两条腿都走：
          //   模型② 单窗口切换对话：URL/hash 里带会话标识 → 直接采信（换对话即换 id）
          //   模型① 每对话独立 webContents：hash 里没有东西 → sessionStorage 天然隔离，
          //        首次生成随机 id 存进 sessionStorage，同一对话窗口多次轮询稳定
          // 两者都不可用（sessionStorage 被禁）→ 内存里兜一个 id，退化「每窗口一把锁」。
          const CONV_KEY = '__dvdConvId'
          // 只采信「真像 id」的串：UUID，或 ≥16 位且含数字的 hex 串。
          // 绝不能把 #settings / /plugin-market 这类路由名当会话 id —— 那会让所有对话
          // 共用一个 id，锁直接失效（宁可退回 sessionStorage 模型）。
          const CONV_UUID = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i
          const CONV_HEX = /(?=[0-9a-f]*\d)[0-9a-f]{16,}/i
          function convFromUrl() {
            try {
              const hash = String(window.location.hash || '').replace(/^#\/?/, '')
              const path = String(window.location.pathname || '').replace(/^\/+/, '')
              for (const part of [hash, path]) {
                if (!part) continue
                const hit = part.match(CONV_UUID) || part.match(CONV_HEX)
                if (hit) return 'url:' + hit[0].toLowerCase()
              }
            } catch {}
            return ''
          }
          function newConvId() {
            try { if (window.crypto?.randomUUID) return 'w:' + window.crypto.randomUUID() } catch {}
            const hex = []
            for (let i = 0; i < 8; i += 1) hex.push(Math.floor(Math.random() * 0x10000).toString(16).padStart(4, '0'))
            return 'w:' + hex.join('')
          }
          let convLoggedId = ''
          let convLogCount = 0
          let convMemo = ''      // sessionStorage 不可用时的内存兜底
          let convCacheKey = ''
          let convCacheId = ''
          function logConv(id, source, storage) {
            // 只在「第一次算出来 / 会话 id 变了」时打一行（换对话才有新行，不刷屏）。
            // 真机判读方法：开两个对话各看一行 —— id 不同 = 模型①（独立 webContents）；
            // 只看到一行且 hash/path 里没有会话标识 = 模型②但提取失败（锁退化为每窗口一把）。
            if (convLoggedId === id) return
            convLoggedId = id
            if (convLogCount >= 30) return
            convLogCount += 1
            try {
              console.debug('[dvd] conv id=', id, 'via=', source, 'storage=', storage,
                '| hash=', window.location.hash, '| path=', window.location.pathname, '| title=', document.title)
            } catch {}
          }
          function getConvId() {
            const key = (() => { try { return String(window.location.hash || '') + '|' + String(window.location.pathname || '') } catch { return '' } })()
            if (convCacheId && convCacheKey === key) return convCacheId
            let id = convFromUrl()
            let source = 'url'
            let storage = 'n/a'
            if (!id) {
              try {
                const stored = sessionStorage.getItem(CONV_KEY)
                storage = stored ? 'hit' : 'miss'
                if (stored) { id = stored; source = 'session' }
              } catch { storage = 'blocked' }
            }
            if (!id) {
              id = newConvId()
              source = 'generated'
              try { sessionStorage.setItem(CONV_KEY, id) } catch { source = 'ephemeral'; convMemo = convMemo || id; id = convMemo }
            }
            convCacheKey = key
            convCacheId = id
            logConv(id, source, storage)
            return id
          }
          // conv 变化（模型②同一窗口切对话）时立刻重刷状态并重画圆点，不等下一轮轮询。
          // 去重键就是 conv 本身：同一个对话每 120ms 进来直接返回，零请求；
          // refreshDot 内部已吞掉网络错误，100ms 的 status 定时器会自然兜底重试。
          let convReported = ''
          async function syncConv(force = false) {
            const conv = getConvId()
            if (!force && conv === convReported) return conv
            convReported = conv
            await refreshDot()
            return conv
          }

          /* ---------- f48: 右侧边栏展开时的圆点锚点兜底 ----------
             截图比对：侧栏关闭时 ⋮ 左侧的灰点正常；侧栏展开后圆点不见。逐行核实后
             有三条可能路径，这里一并收口，且不动 f41~f47 的任何避让参数：
             1) 旧 dotAnchor 只取全局第一个 button[aria-label="更多操作"]。侧栏展开后
                DSH 多出一套工具条，同名按钮可能排在前面（0 尺寸 → hideDot），
                或文案变化导致 querySelector 返回 null → hideDot；
             2) 无文案的左邻按「⋮ 左 160px 内最左」取。侧栏展开后模型下拉进了范围，
                被当成锚点，圆点被几何避让一路左推并跑出预期位置；
             3) 侧栏若复用设置卡片的 .AnXs9G_panel，settingsPanelOpen 会误报，
                onConversation() 判 false → page-away → 圆点被隐藏（见 §20）。
             下面只做：排除右 Dock 子树、多路径找 ⋮、候选半径收紧到同一按钮组，
             以及设置卡片的右 Dock 排除；单例/占用锁/vd_* 逻辑一概不碰。 */
          const MORE_LABEL_RE = /更多|more/i
          const SIDE_DOCK_LABEL_RE = /侧边栏|右侧栏|面板|抽屉|sidebar|panel/i
          // DSH app.asar 真实属性：右侧栏 panel 关态仍常驻 DOM 且 rect 非零，
          // 只去掉 data-sidebar-right-open 并加 aria-hidden="true"。纯几何会误判。
          const SIDEBAR_PANEL_SEL = '[data-sidebar-right-panel]'
          const SIDEBAR_OPEN_SEL = '[data-sidebar-right-panel][data-sidebar-right-open]'
          let rightDockCache = { at: -Infinity, el: null }
          // f49: dotAnchor 每帧刷新的诊断快照，只给 window.__dvdDotDebug() 读取。
          // 不持有 DOM 之外的状态、不改变锚点算法，纯旁路观测。
          let dotDebug = { at: 0, dock: null, convRight: null, topEls: [], moreEls: [] }

          function anchorLabel(el) {
            // 图标按钮的 textContent 常是「≡ / …」等字形，会遮住 aria-label；
            // 三者合并后正则才不会漏掉「更多操作」这类真正的语义标签。
            return [cleanText(el), el.getAttribute('aria-label'), el.getAttribute('title')]
              .filter(Boolean).join(' ')
          }

          // 右贴边、接近满高的大面板 = 右侧边栏。不依赖 class/hash（§6.3 教训），
          // 但必须用 DSH 的开态语义闸门挡掉「关态常驻的隐藏外壳」（QA P0）。
          function dockRectOK(r) {
            if (!(r.width > 0 && r.height > 0)) return false
            if (r.width > innerWidth * 0.92) return false
            if (r.right < innerWidth - 8 || r.height < innerHeight - 80 || r.width < 200) return false
            return r.top <= 80
          }

          // f49: 纯几何兜底专用。dockRectOK 只查「右贴边 + 接近满高 + 宽<=92%视口」，
          // 「左侧栏右缘 → 屏幕右缘」的对话区+侧栏合并容器（left≈0.2W、宽≈0.8W）
          // 同样满足：一旦被当成 dock，convRight 收缩到左侧栏右缘≈220，
          // dotAnchor 的 r.right<=convRight+2 就把真正 ⋮（right≈510）排除，
          // 锚点退而在左侧栏顶部找按钮，圆点飞到「新会话」左边（真机截图3）。
          // 真右侧栏实测 left≈0.52W，故几何路径要求 left >= 0.4W；语义路径
          // （带 data-sidebar-right-open）仍走原 dockRectOK，不受此限。
          function dockRectOKGeom(r) {
            return dockRectOK(r) && r.left >= innerWidth * 0.4
          }

          function findRightDock() {
            // 主路径：真实 DSH 属性。只有带 data-sidebar-right-open 的 panel 才算展开。
            const semantic = document.querySelector(SIDEBAR_PANEL_SEL)
            if (semantic) {
              const open = document.querySelector(SIDEBAR_OPEN_SEL)
              if (open) {
                const r = open.getBoundingClientRect()
                if (dockRectOK(r) && isVisiblePageEl(open) &&
                    open.getAttribute('aria-hidden') !== 'true') return open
              }
              // 语义节点存在却不在开态 = 侧栏确实关着。此时任何纯几何命中
              // 都是关态常驻外壳，必须返回 null（否则 convRight 收缩、圆点被隐藏）。
              return null
            }
            // 回退：DSH 改版换掉语义属性时，才用纯几何 + aria-hidden 兜底
            // （aria-hidden 是字符串，"false" 不能当真值用）。
            let best = null
            let bestArea = 0
            const nodes = document.querySelectorAll('div, section, aside')
            for (const el of nodes) {
              // body/html 和整窗容器虽然也「右贴边、接近满高」，但不是侧栏；
              // 误选它们会把对话区右边界算成 0，圆点就永远找不到锚点了。
              if (el === document.body || el === document.documentElement) continue
              if (el === dot.el || el === dot.tip) continue
              if (el.closest?.('[data-dvd-dot], .dvd-tip')) continue
              if (el.getAttribute('aria-hidden') === 'true' ||
                  el.closest?.('[aria-hidden="true"]')) continue
              const r = el.getBoundingClientRect()
              if (!dockRectOKGeom(r) || !isVisiblePageEl(el)) continue
              const area = r.width * r.height
              if (area > bestArea) { bestArea = area; best = el }
            }
            return best
          }

          function getRightDock() {
            const now = Date.now()
            const cached = rightDockCache.el
            const openNow = document.querySelector(SIDEBAR_OPEN_SEL)
            // 语义状态翻转要当帧生效，不能等 80ms 缓存过期：侧栏一关，
            // 旧 panel 仍 isConnected，缓存若沿用会把圆点继续藏在关态布局里。
            const stale = !cached || !cached.isConnected ||
              (cached.matches?.(SIDEBAR_PANEL_SEL) && !cached.hasAttribute('data-sidebar-right-open')) ||
              (openNow && openNow !== cached)
            if (stale || now - rightDockCache.at >= BG_PROBE_MS) {
              rightDockCache = { at: now, el: findRightDock() }
            }
            const el = rightDockCache.el
            if (!el || !el.isConnected) return null
            if (el.matches?.(SIDEBAR_PANEL_SEL) && !el.hasAttribute('data-sidebar-right-open')) return null
            const r = el.getBoundingClientRect()
            // f49: 语义节点沿用原闸门；几何兜底命中的节点必须落在右半屏，
            // 否则「对话区+侧栏」合并容器会把 convRight 一路拽到左侧栏右缘。
            const ok = el.matches?.(SIDEBAR_PANEL_SEL) ? dockRectOK(r) : dockRectOKGeom(r)
            if (!ok || r.right < innerWidth - 8) return null
            return el
          }

          // f48: 侧栏展开后对话区顶栏变窄，模型下拉与 ⋮ 之间的缝只有约 30px；
          // 固定 10px 净空（24+2×10=44px）塞不下，会把圆点一路推到下拉左边。
          // 只在侧栏态把净空收紧到 4px（24+2×4=32px），仍不压任何元素；
          // BG_CLEAR/BG_QUANT/BG_HYST/BG_MAX_LEFT_STEP 等 f47 参数一律不改。
          function dotClearance() {
            return getRightDock() ? 4 : BG_CLEAR
          }

          // 是否只找到 ⋮ 本体（没有左邻时才用 60px 槽位）。旧代码在 tickDot 里
          // 再次 querySelector 判定，侧栏展开/文案变化后会和 dotAnchor 用的按钮
          // 不是同一个；现在直接复用同一次判定的结果。
          let dotAnchorIsMore = false

          function dotAnchor() {
            dotAnchorIsMore = false
            // f51: 用户明确要求——打开右侧边栏时圆点立即消失，不跟随移动。
            // 右侧边栏展开 = [data-sidebar-right-panel][data-sidebar-right-open] 存在（DSH 真实属性，
            // 已在 app.asar 核实：panel 有 data-sidebar-right-panel=push/fullscreen + data-sidebar-right-open）。
            // 直接返回 null，让 tickDot 走 hideDot()（client.js 约1825 行 `if(!anchor||!dotArmed()){hideDot();return}`），
            // 全程不进入任何锚点几何计算，所以圆点不会跑到左上角。
            try {
              if (document.querySelector('[data-sidebar-right-panel][data-sidebar-right-open]')) return null
            } catch {}
            const dock = getRightDock()
            const convRight = dock ? dock.getBoundingClientRect().left - 2 : innerWidth
            const topEls = [...document.querySelectorAll('button, [role="button"], [aria-label], [title]')]
              .filter((el) => {
                // 圆点自己也带 aria-label，必须排除，否则会按「自己左边」每帧左跑。
                if (el === dot.el || el === dot.tip) return false
                if (el.closest?.('[data-dvd-dot], .dvd-tip')) return false
                // f64：设置卡片/模态层里的按钮（「打开配置文件」、关闭 X 等）不是顶栏锚点。
                if (el.closest?.(SETTINGS_PANEL_CLASS + ', [aria-modal="true"]')) return false
                if (dock && (el === dock || dock.contains?.(el))) return false
                if (!isVisiblePageEl(el)) return false
                const r = el.getBoundingClientRect()
                return r.top >= 0 && r.top < 110 && r.right <= convRight + 2 &&
                  r.width >= 12 && r.height >= 12
              })
            // f49: 每帧刷新诊断快照，window.__dvdDotDebug() 只读不写。
            dotDebug = {
              at: Date.now(), dock, convRight, topEls,
              moreEls: topEls.filter((el) => MORE_LABEL_RE.test(anchorLabel(el)))
            }
            // 1) 文案多路径：更多操作 / 更多 / More，取最靠右、尺寸像按钮的那个。
            //    f49: 必须落在对话区顶栏（right > 0.3W）—— 左侧栏「更多」菜单项
            //    right≈50 会被这刀排除，否则它会抢走 ⋮ 的锚点，把圆点带到
            //    「新会话」按钮左边（真机截图3）；对话区 ⋮/… right≈0.47W 保留。
            let more = topEls
              .filter((el) => MORE_LABEL_RE.test(anchorLabel(el)))
              .filter((el) => {
                const r = el.getBoundingClientRect()
                return r.width <= 64 && r.height <= 48 && r.right > innerWidth * 0.3
              })
              .sort((a, b) => b.getBoundingClientRect().left - a.getBoundingClientRect().left)[0] || null
            // 2) 文案变化时按几何兜底：对话区顶栏最贴右边缘的按钮就是 ⋮
            //    （侧栏工具条已被 dock 排除，不会抢这个位置）。
            if (!more) {
              more = topEls
                .filter((el) => {
                  const r = el.getBoundingClientRect()
                  return r.width <= 64 && r.height <= 48 &&
                    r.right > innerWidth * 0.3 &&
                    !SIDE_DOCK_LABEL_RE.test(anchorLabel(el)) &&
                    convRight - r.right <= 48
                })
                .sort((a, b) => b.getBoundingClientRect().left - a.getBoundingClientRect().left)[0] || null
            }
            // f78（用户 bug：点「新建会话」后的空白新对话页右上角没有圆点）：新对话刚打开
            // 还没发消息时，DSH 用居中的欢迎/输入布局，右上角只有「打开右侧边栏」等控件，
            // 没有「更多操作」⋮，上面两条锚点路径都找不到东西 → dotAnchor 返回 null →
            // tickDot 每帧 hideDot()，桌面却仍由旧对话占着显示。这里兜底取对话区右上角
            // 最靠右的可见小按钮（打开右侧边栏/新标签页等）当锚点，圆点落在它左侧，
            // 位置与普通对话顶栏一致；设置面板/右侧栏展开/离开对话页等既有闸门不变。
            // 发第一条消息后 DSH 长出带 ⋮ 的会话头，下一帧自然切回原锚点算法。
            if (!more) {
              const corner = topEls
                .filter((el) => el.matches?.('button, [role="button"]'))
                .filter((el) => {
                  const r = el.getBoundingClientRect()
                  return r.width >= 16 && r.width <= 64 && r.height >= 16 && r.height <= 48 &&
                    r.top >= 0 && r.top < 110 && r.right <= convRight + 2 && r.right > innerWidth * 0.5
                })
                .sort((a, b) => b.getBoundingClientRect().right - a.getBoundingClientRect().right)[0] || null
              if (corner) { dotAnchorIsMore = false; return corner }
              return null
            }
            const mr = more.getBoundingClientRect()
            if (!mr.width || !mr.height) { dotAnchorIsMore = true; return more }
            const sameRow = (el, tol) => {
              if (!el || el === more) return false
              if (dock && (el === dock || dock.contains?.(el))) return false
              const r = el.getBoundingClientRect()
              return r.width >= 16 && r.width <= 64 && r.height >= 16 && r.height <= 48 &&
                Math.abs((r.top + r.height / 2) - (mr.top + mr.height / 2)) <= 12 &&
                r.right <= mr.left + 2 && r.right > mr.left - tol
            }
            // 「检查更新」这类有文案的左邻优先，仍取最左（§8 否决「取最近」）。
            const labelled = topEls
              .filter((el) => /更新|update/i.test(anchorLabel(el)))
              .filter((el) => sameRow(el, 120))
              .sort((a, b) => a.getBoundingClientRect().left - b.getBoundingClientRect().left)
            if (labelled.length) return labelled[0]
            // 无文案时只在同一按钮组（⋮ 左 60px 内）取最左 —— 侧栏展开后模型下拉
            // 距 ⋮ 约 70px，不再被误当锚点把圆点推到顶栏最左边。
            const candidates = topEls
              .filter((el) => el.matches?.('button, [role="button"]'))
              .filter((el) => sameRow(el, 60))
              .sort((a, b) => a.getBoundingClientRect().left - b.getBoundingClientRect().left)
            if (candidates.length) return candidates[0]
            dotAnchorIsMore = true
            return more
          }

          /* ---------- f43-A: 避让顶栏「后台任务 N」标签 ----------
             DSH 在对话页顶栏插了一颗「后台任务 1」按钮，位置正好压在小圆点上。
             原 dotAnchor() 只认「检查更新 / 更多操作」，看不见这颗新按钮；
             这里独立找标签，找到就把圆点目标改到标签左侧，找不到就恢复原算法。 */
          const DVD_DOT_SIZE = 24
          const BG_CLEAR = 10                       // 圆点与标签/左邻之间的净空（8~12px 区间取中）
          const BG_TASK_TEXT = /^后台任务(?:\s*\d+)?$/  // 「后台任务」「后台任务 1」「后台任务3」
          const BG_PROBE_MS = 80                    // 全量扫 DOM 的节流；远小于 0.22s 过渡
          // f44: 真机放大图确认「后台任务 1」与 ⋮ 是同一排，圆点是被 dotAnchor()
          // 按「⋮ 左 60px」的旧规则直接放进了标签内部。f43-A 的按文本探测在真机
          // 上没生效（client.js 未重启 / 标签 textContent 带图标字符等原因），
          // 所以 f44 不再只靠「找到标签」：另加几何避让兜底（见 avoidTopBarOverlap）。
          const BG_TOP_BAND = 110                   // 标签探测带：视口 top 0~110px
          const TOP_AVOID_BAND = 100                // 几何兜底带：视口 top 0~100px
          const AVOID_MAX_STEPS = 3                 // 最多连续左挪 3 次
          const BG_ROW_TOL = 20                     // 左邻判定用「标签自己那排」的容差
          /* f57：用户截图反馈「圆点离『后台任务 1』胶囊太远」（实测圆点右缘与胶囊左缘
             差了约 66px，不是净空 10px）。原因是目标几何取错了对象 + 避让抓了大容器：
               · probeBgTask 命中的是胶囊**内部**的文本节点（bHt3XG_part / title 等），
                 它的 rect 与「可见胶囊边框盒」（bHt3XG_trigger 按钮）不是同一个；
               · findBgLeftNeighbor 的搜索窗 220px 会把 675px 宽的正文行/外层容器当
                 「同排左邻」，命中后按「挪到左邻左边」把圆点整段推远；
               · avoidTopBarOverlap 又把胶囊的**外层容器**（an3WzG_headerUtilities 之类，
                 盒子比可见胶囊宽出几十 px）当 blocker，再左推一次。
             这里只加两个常量：左邻搜索窗收紧到 120px（够覆盖 ⋮ / 更新 / 模型下拉这类
             真正同排左邻），并且左邻必须是「按钮级」的小元素（大容器/正文行不算）。 */
          const BG_NEIGHBOR_WINDOW = 120
          const BG_NEIGHBOR_MAX_W = 260
          const BG_NEIGHBOR_MAX_H = 48
          /* f47: 目标稳定化参数（f46 的量化/滞回保留；f46 的锁定/双确认已回退）。
             - BG_QUANT: 最终 left/top 量化到 2px 网格，抹掉亚像素抖动；
             - BG_HYST : 变化 <6px 时保持旧目标，避免候选节点/障碍缓存的几像素摇摆
                         反复改写 style、不断重启 0.22s transition；
             - DOT_WRITE_MIN: 真正写 style 的阈值提到 2px（原来是 1px）。 */
          const BG_QUANT = 2
          const BG_HYST = 6
          const DOT_WRITE_MIN = 2
          /* f47: 单帧左移硬上限。f46 的「锁定 + 单次落空沿用旧目标 + 障碍双确认」
             组合出现过「圆点一路左飞很远」的回归；这里给避让结果加最后一道保险：
             无论上游算出什么目标，圆点每帧最多左移 60px，任何失控最多表现为
             几帧快速滑行后停住，绝不会瞬移消失。
             f63: 从 60px 收紧到 24px。真机「飞到左侧栏中部」（截图1 x≈232）就是
             多帧累积：60px/帧 × 3 帧可达 180px，圆点能滑出顶栏带。24px/帧配合
             f63 的布局剧变守门员（见 LAYOUT_JUMP_PX），连续 3 帧最多 72px 且落点
             始终在锚点附近；右移仍不设限（胶囊消失回锚点原位一帧到位）。 */
          const BG_MAX_LEFT_STEP = 24
          /* f63/修复①：布局剧变守门员参数。锚点（⋮/检查更新）单帧位移超过
             LAYOUT_JUMP_PX = 布局剧变（右栏开合、顶栏重建、换页动画）——这正是
             「点右栏按钮圆点乱飘后消失」的来源：f51 的 data-sidebar-right-open
             判定要等 React 状态提交后若干帧才生效，期间顶栏被挤压、锚点大幅移动，
             圆点带着 0.22s transition 连续追赶，看起来就是乱飘。剧变当帧立刻原地
             隐藏并静默 LAYOUT_SETTLE_MS，等布局稳定后按锚点重新定位；圆点绝不
             参与连续飞行。 */
          const LAYOUT_JUMP_PX = 80
          const LAYOUT_SETTLE_MS = 300
          let layoutGuard = { lastAnchor: null, suppressUntil: 0 }
          /* f59/问题A：硬下限。真机两次截图（含本轮用户重发的两张）像素完全一致——
             圆点 left=1006、可见胶囊 left=1095，净空 65px（期望 10px），与 §29 对 f56
             的判读一字不差；本轮 dot-diag(20:33) 又恰好是「无后台任务」态，无法直接判读
             f57 是否真的到位。与其继续猜是哪一步把圆点推远，这里给 mode=1 加一道最终
             兜底：无论 probe/neighbor/avoid 哪一步算错，圆点 left 都不低于可见胶囊左缘
             减「圆点宽 + 净空 + 6px 容差」（≈ pill.left-40），从结果上封死「跑老远」。
             这不是新机制，只是给 f44/f57 已算出的目标加一条 Math.max 下界。 */
          const BG_FLOOR_SLACK = 6
          let bgProbe = { at: -Infinity, hit: null }
          let obstacleCache = { at: -Infinity, els: [], list: [] }

          // 标签左缘最近的可见按钮，圆点不能压在它上面。
          // f44: Y 基准从「锚点那排」改成「标签自己那排」——锚点可能选错元素，
          // 用它的 Y 会把标签同排的左邻（含模型下拉）误杀。
          // f46: 独立成函数，锁定命中元素后左邻失效时只重算一次。
          function findBgLeftNeighbor(el, elRect) {
            const labelCenterY = elRect.top + elRect.height / 2
            const labelLeft = elRect.left
            let neighbor = null
            let neighborRight = -Infinity
            const near = document.querySelectorAll('button, [role="button"], [aria-label], [title]')
            for (const item of near) {
              if (item === el || item.contains(el) || el.contains(item)) continue
              if (item.closest?.('[data-dvd-dot], .dvd-tip')) continue
              if (!isVisiblePageEl(item)) continue
              const nr = item.getBoundingClientRect()
              if (Math.abs((nr.top + nr.height / 2) - labelCenterY) > BG_ROW_TOL) continue
              if (nr.right > labelLeft + 1 || nr.left >= labelLeft) continue
              if (nr.right < labelLeft - BG_NEIGHBOR_WINDOW) continue
              // f57：只认「按钮级」同排左邻。正文消息行（WnIAvG_row，675×24）虽然也带
              // title/aria 属性、Y 也落在同排容差里，但它不是顶栏按钮，拿它的左缘当
              // 落位基准会把圆点从胶囊旁边一路推到屏幕中间。
              if (nr.width > BG_NEIGHBOR_MAX_W || nr.height > BG_NEIGHBOR_MAX_H) continue
              if (nr.right > neighborRight) { neighborRight = nr.right; neighbor = item }
            }
            return neighbor
          }

          /* f57：「后台任务 N」胶囊的**可见本体**。
             命中文本节点（bHt3XG_part / bHt3XG_title / 1px 的 bHt3XG_name 隐藏摘要）之后，
             向上找最近的交互容器（DSH 是 <button class="… bHt3XG_trigger">）—— 它的边框盒
             就是屏幕上那个圆角胶囊。这样圆点永远贴「看得见的胶囊」左缘，而不是贴某个
             内部文本节点（内部节点在折叠/展开动画里比胶囊窄、比胶囊偏右几十 px）。
             只在祖先仍然「像顶栏小按钮」时才上溯（高 ≤48 / 宽 ≤420），绝不爬到整条顶栏。 */
          function bgPillOf(el) {
            let cur = el
            let best = el
            for (let i = 0; i < 6 && cur; i += 1) {
              const r = cur.getBoundingClientRect()
              if (!(r.width > 0 && r.height > 0)) break
              if (r.height > 48 || r.width > 420) break
              if (cur.matches?.('button, [role="button"]')) { best = cur; break }
              const cls = typeof cur.className === 'string' ? cur.className : ''
              if (/trigger|pill|chip|badge/i.test(cls)) { best = cur; break }
              cur = cur.parentElement
            }
            return best
          }

          // 在整条顶栏带里找「后台任务 N」：textContent 精确匹配（清空白）+
          // isVisiblePageEl 可见性，避免把正文或隐藏页里的同名文案当成标签。
          // 命中多个时优先交互元素（button/role=button），再取最靠右、面积最小的
          // 那个 —— 外层 wrapper 常和按钮文本一样，取最内层才不会定位到容器上。
          // f47: 回退 f46 的「锁定命中元素」（lockedHit / bgHitStillValid）——
          // 锁定 + 单次落空沿用旧目标 + 障碍双确认三者叠加是「圆点飞走」回归的
          // 温床；80ms 节流的重扫本身已足够稳定，标签元素 rect 短暂为 0 的那一帧
          // 直接判「无标签」走锚点算法即可。
          function probeBgTask() {
            let best = null
            let bestKey = null
            const nodes = document.querySelectorAll('button, [role="button"], div, span')
            for (const el of nodes) {
              // 绝不能把插件自己的圆点/提示当成标签（元素本体 + 祖先双重排除）
              if (el === dot.el || el === dot.tip) continue
              if (el.closest?.('[data-dvd-dot], .dvd-tip')) continue
              if (!BG_TASK_TEXT.test(cleanText(el))) continue
              if (!isVisiblePageEl(el)) continue
              const r = el.getBoundingClientRect()
              if (!(r.width > 0 && r.height > 0)) continue
              // 只看视口顶部整条带；跨排允许，但不让正文里同名文案混进来
              if (r.top < 0 || r.top >= BG_TOP_BAND || r.bottom <= 0) continue
              const key = {
                interactive: !!(el.matches?.('button, [role="button"]')),
                right: r.right,
                area: r.width * r.height
              }
              const better = !bestKey ||
                (key.interactive && !bestKey.interactive) ||
                (key.interactive === bestKey.interactive &&
                  (key.right > bestKey.right + 1 ||
                    (Math.abs(key.right - bestKey.right) <= 1 && key.area < bestKey.area)))
              if (better) { bestKey = key; best = el }
            }
            if (!best) return null
            // f57：命中文本节点只是「找到胶囊」的手段，落位一律以可见胶囊本体为准。
            const pill = bgPillOf(best)
            const lr = pill.getBoundingClientRect()
            return { el: best, pillEl: pill, neighborEl: findBgLeftNeighbor(pill, lr) }
          }

          function clearBgTaskState() {
            if (!dot.bgTaskActive) return
            dot.bgTaskActive = false
            // f47: 标签真的消失后丢弃探测缓存与稳定目标，下次出现走全新一次探测/落位。
            bgProbe = { at: -Infinity, hit: null }
            dot.stableTarget = null
            // f63: 几何写入缓存一并重置 —— 标签消失后下一帧无条件按锚点原位重写
            // style（不再受旧 lastLeft/lastTop 与 DOT_WRITE_MIN 去重的耦合影响）。
            // 0.22s transition 仍然生效（transition 看的是 style 前后差，不看缓存），
            // 所以「丝滑回锚点」保留，只是省掉「差值 ≤2px 被去重跳过写帧」的边角。
            dot.lastLeft = null
            dot.lastTop = null
            // f59: 胶囊收窄/消失后复位兜底日志闸门，下次再出现还能打一行诊断。
            dot.floorLogged = false
            try { console.debug('[dvd] dot avoid background tasks: cleared -> restore anchor') } catch {}
          }

          // 返回 {left, top}（已含出屏保护）；标签不存在时返回 null。
          // f47: 回退 f46 的「单次落空沿用上一目标」—— 标签元素 rect 短暂为 0
          // （DSH 重建顶栏）时，被沿用的旧目标可能整个是错的。现在探测落空立刻
          // 返回 null（圆点走锚点算法，0.22s transition 依然丝滑）；命中缓存每帧
          // 都做结构性校验，断开 / 0 尺寸 / 跑出顶栏带当帧即放弃避让。
          function bgTaskTarget(anchorRect) {
            const now = Date.now()
            if (now - bgProbe.at >= BG_PROBE_MS) {
              bgProbe = { at: now, hit: probeBgTask() }
            }
            const hit = bgProbe.hit
            // f57：探测落空时必须清掉 bgTaskActive —— 原来直接 return null，
            // 标志会残留 true（dot-diag 里能看到 bgTaskActive:true 但已无胶囊）。
            // 只在「之前确实命中过」时清一次：clearBgTaskState 会把探测节流时间戳也复位，
            // 若无条件调用，没有胶囊的常态下每帧都会做一次全量 DOM 扫描（性能回归）。
            if (!hit)
            {
              if (dot.bgTaskActive) clearBgTaskState()
              return null
            }
            // 缓存有效期内页面可能换页/滚动，标签断开或跑出顶栏带就立刻放弃避让
            // f57：几何一律取「可见胶囊本体」（pillEl），取不到才退回命中元素。
            const pillEl = (hit.pillEl && hit.pillEl.isConnected) ? hit.pillEl : hit.el
            const r = pillEl.getBoundingClientRect()
            if (!pillEl.isConnected || !(r.width > 0 && r.height > 0) ||
                r.top < 0 || r.top >= BG_TOP_BAND || r.bottom <= 0) {
              bgProbe.hit = null
              clearBgTaskState()
              return null
            }
            if (!dot.bgTaskActive) {
              dot.bgTaskActive = true
              // f63/取证：胶囊首次出现 → 自动 dump 一次真实 DOM（queueSurvey 内部
              // 等 400ms 动画稳定后执行；一次性，surveyAuto.bg 每会话只放行一次）。
              if (!surveyAuto.bg) { surveyAuto.bg = true; queueSurvey('bg-task') }
              try {
                // 一次性诊断：同时打印标签与锚点的 Y/X。f43-A 的 avoid 在真机上
                // 没生效，下次判读这一行就能看出标签/锚点是否同排、是否命中。
                const labelY = Math.round(r.top + r.height / 2)
                const anchorY = anchorRect
                  ? Math.round(anchorRect.top + anchorRect.height / 2) : -1
                console.debug('[dvd] dot avoid background tasks: ' + cleanText(hit.el) +
                  ' @' + Math.round(r.left) + ',' + Math.round(r.width) +
                  ' | pill=' + (pillEl.tagName || '') + '.' +
                  String(pillEl.className || '').slice(-24) +
                  ' @' + Math.round(r.left) + ',' + Math.round(r.right) +
                  ' | labelY=' + labelY + ' anchorY=' + anchorY +
                  ' dY=' + (anchorY < 0 ? 'n/a' : labelY - anchorY))
              } catch {}
            }

            // 默认：贴标签左缘，留净空（f48 侧栏态收紧到 4px，其余仍 BG_CLEAR）
            const clear = dotClearance()
            let left = r.left - DVD_DOT_SIZE - clear
            const neighbor = hit.neighborEl
            if (neighbor?.isConnected) {
              const nr = neighbor.getBoundingClientRect()
              if (nr.width > 0 && nr.height > 0 && nr.right <= r.left + 1) {
                if (r.left - nr.right < DVD_DOT_SIZE + 2 * clear) {
                  // 标签与左邻之间的缝塞不下圆点：整体挪到左邻左边
                  left = nr.left - DVD_DOT_SIZE - clear
                } else {
                  // 缝够宽：仍贴标签左缘，同时保证不压左邻
                  left = Math.max(left, nr.right + clear)
                }
              }
            }
            return {
              left: Math.round(Math.max(8, left)),
              // 纵向与「标签自身」居中对齐（不是与锚点对齐），并防出屏
              top: Math.round(Math.max(8, r.top + (r.height - DVD_DOT_SIZE) / 2)),
              // f57：把胶囊本体交给 tickDot 的几何兜底（avoidTopBarOverlap），
              // 让它在 mode=1 时能识别「胶囊的外层容器」而不是把它当障碍。
              pillEl: pillEl
            }
          }

          /* ---------- f44: 几何避让兜底 ----------
             不依赖标签文案/DOM 结构。只要圆点目标矩形压住顶栏里任何可见的
             按钮/标签，就把它挪到该元素左缘 - 圆点宽 - BG_CLEAR，重测，
             最多 AVOID_MAX_STEPS 次。f43-A 只按文本找标签，真机上没跑起来，
             于是圆点按「⋮ 左 60px」的旧规则直接落进了「后台任务 1」里面。 */
          function collectTopBarObstacleEls() {
            const els = []
            const nodes = document.querySelectorAll(
              'button, [role="button"], [aria-label], [title], div, span')
            // f48: 侧栏展开后它自己的工具条也在视口 top<100 带内；那些按钮不属于
            // 对话区顶栏，不能参与「圆点压住谁」的判定，否则会把目标拽离 ⋮。
            const dock = getRightDock()
            for (const el of nodes) {
              // 排除插件自己的圆点与提示，否则会拿自己当障碍无限左挪。
              // f47 逐行核实：closest() 含元素自身 —— 圆点 button 带 data-dvd-dot、
              // 提示带 .dvd-tip，选择器都能命中；这里再加元素本体比对作第二道闸，
              // 防止 DSH 改版改掉属性/类名后「把自己当障碍」复活。
              if (el === dot.el || el === dot.tip) continue
              if (el.closest?.('[data-dvd-dot], .dvd-tip')) continue
              if (dock && (el === dock || dock.contains?.(el))) continue
              const r = el.getBoundingClientRect()
              if (!(r.width > 0 && r.height > 0)) continue
              if (r.top < 0 || r.top >= TOP_AVOID_BAND) continue
              // 顶栏背景那种大容器必然相交，左挪无意义，直接排除
              if (r.width > 320 || r.height > 64) continue
              if (!isVisiblePageEl(el)) continue
              els.push(el)
              if (els.length >= 80) break
            }
            return els
          }

          // 元素身份/顺序不变时只刷新几何 —— 缓存里那批 DOMRect
          // 是 avoidTopBarOverlap 的选择依据，重建/顺序变化会让 blocker 跳变。
          // （f47: sameObstacleEls 双确认比对已随「障碍双确认」一起回退删除。）
          function refreshObstacleRects(els) {
            const list = []
            for (const el of els) {
              if (!el.isConnected) continue
              const r = el.getBoundingClientRect()
              if (!(r.width > 0 && r.height > 0)) continue
              if (r.top < 0 || r.top >= TOP_AVOID_BAND) continue
              list.push({ el, r })
            }
            return list
          }

          function topBarObstacles() {
            const now = Date.now()
            if (now - obstacleCache.at >= BG_PROBE_MS) {
              obstacleCache.at = now
              // f47: 回退 f46 的「集合变化需连续两次探测一致才采纳」—— 双确认期间
              // 新障碍不生效、旧障碍残留，avoidTopBarOverlap 会拿着过期名单算出
              // 错误目标。80ms 的刷新节奏本身已能挡掉入场动画的单帧闪烁。
              obstacleCache.els = collectTopBarObstacleEls()
              obstacleCache.list = refreshObstacleRects(obstacleCache.els)
            }
            return obstacleCache.list
          }

          // 返回修正后的 left（top 不变）；已含出屏保护。
          // f57：pillEl 非空 = 这次目标由「后台任务 N」胶囊算出（mode 1）。
          // 此时胶囊的**外层容器**（an3WzG_headerUtilities 这类 flex 包装 div，盒子比
          // 可见胶囊宽出几十 px、本身没有可见内容）不是视觉障碍：拿它的左缘当 blocker
          // 会把圆点从胶囊旁边再左推一次（真机实测被推到 66px 开外）。
          // 只跳过「包含胶囊的祖先」与「比按钮宽得多的大容器」，真正的同排按钮仍然避让。
          function avoidTopBarOverlap(left, top, pillEl) {
            const obstacles = topBarObstacles()
            for (let step = 0; step < AVOID_MAX_STEPS; step += 1) {
              let blocker = null
              for (const o of obstacles) {
                const r = o.r
                // f47 第二道闸：名单里万一混入圆点自己/提示，直接跳过（正常情况下
                // collectTopBarObstacleEls 已排除）。把自己当障碍的后果是每帧
                // -34px 连续左飞 —— f46 回归的飞行轨迹正是这个形状。
                if (o.el === dot.el || o.el === dot.tip) continue
                if (o.el.closest?.('[data-dvd-dot], .dvd-tip')) continue
                if (pillEl) {
                  if (o.el !== pillEl && o.el.contains?.(pillEl)) continue   // 胶囊的祖先容器
                  if (o.el !== pillEl && (r.width > 200 || r.height > 56)) continue  // 顶栏大容器
                }
                // 2px 容差：贴边也算压住，避免过渡结束时看着像擦边。
                // P2 决定不改：这里刻意与 dotClearance() 脱钩 —— 侧栏态净空是 4px，
                // 若把容差也提到 4px，33px 窄缝里「左邻右缘+3」会被误判成相交，
                // 反而触发一次 40px 左推；BG_MAX_LEFT_STEP=60 已是第二道保险。
                if (left >= r.right + 2 || left + DVD_DOT_SIZE <= r.left - 2 ||
                    top >= r.bottom + 2 || top + DVD_DOT_SIZE <= r.top - 2) continue
                // 同一次左挪跨过所有当前相交元素：取最靠左的那个的左缘
                if (!blocker || r.left < blocker.r.left) blocker = o
              }
              if (!blocker) break
              // f48: 侧栏态净空收紧到 4px，否则窄顶栏里圆点会被推到下拉左边
              const next = Math.round(blocker.r.left - DVD_DOT_SIZE - dotClearance())
              if (next >= left - 1) break   // 左挪无效，别把自己卡在循环里
              left = next
              if (left <= 8) break
            }
            return Math.round(Math.max(8, left))
          }

          /* f46: 最终目标稳定化 —— 量化到 2px 网格 + 6px 滞回。
             mode=1 表示「后台任务标签避让」，mode=0 表示原锚点算法；
             mode 切换时强制采用新目标（仍走原有 0.22s transition），
             因此标签出现/消失的丝滑平移保留，到位后的 ±几像素摇摆被吃掉。 */
          function stabilizeDotTarget(left, top, mode) {
            const quantize = (v) => Math.max(8, Math.round(v / BG_QUANT) * BG_QUANT)
            const nextLeft = quantize(left)
            const nextTop = quantize(top)
            const stable = dot.stableTarget
            if (!stable || stable.mode !== mode ||
                Math.abs(nextLeft - stable.left) >= BG_HYST ||
                Math.abs(nextTop - stable.top) >= BG_HYST) {
              dot.stableTarget = { left: nextLeft, top: nextTop, mode }
            }
            return dot.stableTarget
          }

          function dotArmed() {
            return dot.armedLocal === true || dot.status?.armed === true
          }
          // f25/B: dotBlocked 不再直接等于「有 dialog」——那会把下拉菜单/浮层也当成
          // 阻断源，导致圆点假死。现只在「真正的设置卡片开着」时用它做提示分支，
          // 且不再据此把圆点 pointerEvents 设成 none（见 tickDot）。
          function dotBlocked() {
            return settingsPanelOpen()
          }

          function sleep(ms) {
            return new Promise((resolve) => setTimeout(resolve, ms))
          }

          function placeTip() {
            if (!dot.el || !dot.tip) return
            const r = dot.el.getBoundingClientRect()
            dot.tip.style.left = Math.round(r.left + r.width / 2) + 'px'
            dot.tip.style.top = Math.round(r.bottom - 2) + 'px'
          }

          // f25/B: 圆点被点但当前不能打开小屏时的可见反馈。复用 dvd-tip 节点，
          // 短暂把提示文字改成「为什么没反应」，避免圆点看起来「假死」。
          let noticeTimer = 0
          function flashNotice(message) {
            if (!dot.tip) return
            if (noticeTimer) { clearTimeout(noticeTimer); noticeTimer = 0 }
            placeTip()
            dot.tip.textContent = message
            dot.tip.dataset.show = 'true'
            noticeTimer = setTimeout(() => {
              noticeTimer = 0
              if (dot.tip) dot.tip.dataset.show = 'false'
              paintDot()   // 恢复正常提示文案
            }, 1600)
          }

          function buildDot() {
            // 复用 DOM 里已有的圆点，而不是每次删掉重建。DSH 的热重载/多份插件
            // 可能各自跑一份脚本（甚至在不同 isolated world 里），window 上的
            // token 互相看不见；只有共用同一个 DOM 节点，才不会出现两颗以上
            // 圆点互相删除、来回闪。
            let button = document.querySelector('[data-dvd-dot="1"]')
            if (!button) {
              button = document.createElement('button')
              button.type = 'button'
              button.className = 'dvd-dot'
              button.dataset.dvdDot = '1'
              button.dataset.state = 'off'
              button.dataset.appear = 'in'
              button.setAttribute('aria-label', '虚拟桌面')
            }
            let tip = document.querySelector('.dvd-tip')
            if (!tip) {
              tip = document.createElement('div')
              tip.className = 'dvd-tip'
              tip.dataset.show = 'false'
            }
            // 用 onclick/onpointerenter 属性而不是 addEventListener：多个实例
            // 复用时后写入的处理函数会覆盖前一个，不会一次点击发多次请求。
            button.onclick = (event) => {
              event.preventDefault()
              event.stopPropagation()
              onDotClick()
            }
            button.onpointerdown = (event) => event.stopPropagation()
            // §5.2: replay the click if the WebView's first-activation ate it
            armFirstClick(button, () => onDotClick())
            button.onpointerenter = () => {
              placeTip()
              tip.dataset.show = 'true'
            }
            button.onpointerleave = () => { tip.dataset.show = 'false' }
            dot.el = button
            dot.tip = tip
            if (button.parentNode !== document.body) document.body.append(button)
            if (tip.parentNode !== document.body) document.body.append(tip)
            // f43-A: 新建/接管 DOM 时清掉几何写入缓存，保证第一帧一定落位
            dot.lastLeft = null
            dot.lastTop = null
            // f46: 稳定目标也要跟着清，否则新 DOM 会沿用旧实例的落点
            dot.stableTarget = null
            purgeDots(button, tip)
          }

          function hideDot() {
            // f44: 隐藏态（page-away / 锚点失效 / 未 armed）不参与避让计算；
            // 清掉状态后，下次重现会走全新一次 probe，日志也与实际一致。
            clearBgTaskState()
            // f46: 隐藏期间不保留落点，重现时按当前布局重新稳定一次
            dot.stableTarget = null
            if (!dot.el) return
            dot.el.style.display = 'none'
            if (dot.tip) dot.tip.dataset.show = 'false'
          }

          // f41/功能A：这颗锁是不是「别人的」。occupied 由服务端按 owner.json + 宿主
          // 存活算出；ownedByMe 由服务端按本次请求带的 conv 算出。两个字段缺一不可：
          // 只判 occupied 会把「我自己占着」也染红，只判 !ownedByMe 会在空闲时误红。
          function dotLocked() {
            const status = dot.status
            return !!(status && status.occupied === true && status.ownedByMe !== true)
          }

          function paintDot() {
            if (!dot.el) return
            const status = dot.status
            // f41/功能A：优先级 locked > reveal > busy > on/off。
            // locked 是「别的对话占着这台桌面」，红点常亮、不呼吸、不参与揭示动画。
            if (dotLocked()) {
              dot.el.dataset.state = 'locked'
              dot.el.dataset.busy = 'false'
              dot.el.title = ''
              if (dot.tip && !noticeTimer) dot.tip.textContent = '已在其他对话使用'
              return
            }
            // 颜色口径（§5.6 用户拍板，f53 返工后一字不改）：
            //   live=true  → data-state='on'  → 默认灰 = 虚拟桌面正在显示
            //   live=false → data-state='off' → 绿(#25b06c) = 已隐藏/关着
            // ⚠ 灰=开、绿=关。不要反过来。
            // f53（问题1）：mini 模式下设置面板开着时，宿主把小屏 park 到屏外，
            // Status().visible 已经是 false → live=false → 圆点自然是**绿色**，
            // 与用户「打开设置那个点是绿色亮的」完全一致，不需要任何额外状态位。
            let live = !!(status && status.running && status.visible !== false)
            if (dot.reveal === 'appearing' || dot.reveal === 'green') live = false
            if (dot.reveal === 'gray') live = true
            dot.el.dataset.state = live ? 'on' : 'off'
            dot.el.dataset.busy = dot.busy ? 'true' : 'false'
            dot.el.title = ''
            // f25/B: flashNotice 正在提示时不要被 100ms 轮询的 paintDot 覆盖文案。
            // f53：绿点由「设置面板 park 出来的」时，tip 不能写「打开虚拟桌面」——
            // 那时点它只会提示「先关掉设置面板」（f25/B 语义），写「打开」会误导。
            if (dot.tip && !noticeTimer) {
              if (dot.busy) dot.tip.textContent = '正在连接虚拟桌面…'
              else if (!live && settingsPanelOpen() && status && status.running === true) dot.tip.textContent = '虚拟桌面已随设置隐藏'
              else dot.tip.textContent = live ? '隐藏虚拟桌面' : '打开虚拟桌面'
            }
          }

          // f24：设置里点「应用」会重启宿主。新进程可能丢掉 suspended.flag，
          // 而 syncSuspend 的去重键没变不会重报 —— 用 pid 变化强制重报一次，
          // 保证「设置开着时小屏一定藏着」不会因宿主重启而失效。
          // 只在「已有旧 pid 且发生变化」时触发，首次 undefined→数字 不误报。
          async function refreshDot() {
            // f41/功能A：带上 conv，服务端才能算出 ownedByMe（这把锁是不是我的）
            try { dot.status = await GET('dsh-virtual-desktop/status?conv=' + encodeURIComponent(getConvId())) } catch { dot.status = null }
            if (dot.status?.armed === true) dot.armedLocal = true
            else if (dot.status?.armed === false) dot.armedLocal = false
            const pid = Number.isFinite(dot.status?.pid) ? dot.status.pid : null
            if (pid !== null && dot.lastPid !== null && dot.lastPid !== undefined && pid !== dot.lastPid) {
              dot.lastPid = pid
              await syncSuspend(true)
              // f41/功能B：宿主重启（设置里点「应用」）时 index.js 会清掉 page-away.flag
              // （stopHost），去重键没变就不会重报 —— 强制重报一次，保证「不在对话页
              // 就不显示」不会因宿主重启而失效。
              await syncPage(true)
              // f41/功能A：宿主换了新进程，占用状态可能已经变了（比如这句「应用」
              // 是另一个对话点的），强制重刷一次占用归属。
              await syncConv(true)
            } else if (pid !== null) {
              dot.lastPid = pid
            }
            paintDot()
          }

          async function onDotClick() {
            if (dot.busy) return
            if (dot.reveal === 'appearing' || dot.reveal === 'green' || dot.reveal === 'gray') return
            // f41/功能A：这台桌面被别的对话占着 —— 点了不发任何请求，只给一句明确提示。
            // 放在 dotBlocked 之前：锁的原因比「设置开着」更根本（设置提示会误导用户
            // 以为关掉设置就能开）。绝不在这里做任何「抢过来」的动作。
            if (dotLocked()) {
              flashNotice('已在其他对话打开了虚拟桌面，请回到占用它的对话关闭')
              return
            }
            // f25/B（f53 已回退到该语义）：设置面板真的开着时不再「假死」。设置与小屏
            // 互斥（f24）——此时不该把小屏掀出来压住设置，要给用户可见反馈，而不是
            // 点了没反应。圆点即使是绿的（设置把小屏 park 了），点了也只提示：
            // 「绿 = 已隐藏」时点它本意是「打开」，而设置开着时打开会压住设置
            // （用户 f25/B 明确反对），所以这里一律提示，不做任何 POST。
            if (dotBlocked()) {
              flashNotice('先关掉设置面板，再打开虚拟桌面')
              return
            }
            dot.busy = true
            paintDot()
            const status = dot.status
            try {
              if (status && status.running && status.visible !== false) {
                dot.status = { ...status, visible: false }
                paintDot()
                await POST('dsh-virtual-desktop/hide')
              } else if (status && status.running) {
                dot.status = { ...status, visible: true }
                paintDot()
                await POST('dsh-virtual-desktop/show')
              } else {
                const mode = status?.mode === 'big' ? 'big' : 'mini'
                await ensureView(mode)
                // f41/功能A：认主必须带 conv。dotLocked() 已经拦掉了「已知被占」的情况，
                // 这里还带 conv 是为了两个对话几乎同时点开时的竞态：服务端以先到者为准，
                // 后到者拿到 occupied，下面按拒绝文案提示，绝不会把别人的桌面抢过来。
                const result = await POST('dsh-virtual-desktop/open', { convId: getConvId() })
                if (result?.reason === 'occupied' || result?.error === 'occupied') {
                  flashNotice('已在其他对话打开了虚拟桌面，请回到占用它的对话关闭')
                  await refreshDot()
                  dot.busy = false
                  paintDot()
                  return
                }
              }
            } catch {}
            await refreshDot()
            dot.busy = false
            paintDot()
            if (dot.tip?.dataset.show === 'true') placeTip()
          }


          async function beginDotReveal() {
            if (!dot.pendingReveal || dot.reveal !== 'pending') return
            if (!dotArmed()) return
            const token = ++dot.token
            dot.pendingReveal = false
            dot.reveal = 'appearing'
            // §5.5: show a "connecting" state during the ~1.2s reveal wait
            dot.busy = true
            try {
              if (!dot.el) buildDot()
              dot.el.dataset.fade = ''
              dot.el.dataset.appear = 'out'
              dot.el.style.display = 'flex'
              paintDot()
              // 先让 data-appear=out 真正生效，再加 in，否则首帧可能直接跳出来
              await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
              if (token !== dot.token) return
              dot.el.dataset.appear = 'in'
              await sleep(520)
              if (token !== dot.token || !dotArmed()) { if (token === dot.token) { dot.reveal = 'done'; paintDot() } return }
              dot.reveal = 'green'
              paintDot()
              await sleep(480)
              if (token !== dot.token || !dotArmed()) { if (token === dot.token) { dot.reveal = 'done'; paintDot() } return }
              // 圆点动画可以在设置弹窗还开着时播放；只有小屏必须等设置关掉才能掀出来
              dot.reveal = 'gray'
              dot.el.dataset.fade = 'slow'
              paintDot()
              await sleep(650)
              // f24：设置开着时小屏必须藏着。先同步「要隐藏」给宿主，再 show，
              // 避免小屏先闪一下再藏（宿主 /show 时也会二次确认设置仍开着）。
              await syncSuspend(true)
              if (!dotArmed()) { dot.reveal = 'done'; paintDot(); return }
              try { await POST('dsh-virtual-desktop/show') } catch {}
              if (token !== dot.token) return
              dot.status = { ...(dot.status ?? {}), running: true, connected: true, visible: true, armed: true }
              dot.reveal = 'done'
              paintDot()
              await refreshDot()
            } finally {
              // §5.5: every exit path clears the connecting state
              if (dot.reveal === 'done' || dot.reveal === 'idle') { dot.busy = false; paintDot() }
            }
          }

          /* ---------- f42：页面归属判定（对话页正向特征） ---------- */
          // f41 判据是顶栏那个 button[aria-label="更多操作"]。真机截图证明这个按钮
          // 在 DSH **所有**页面都存在（⋮ 就是它），所以切到插件/插件市场/自动化任务/
          // Token 统计/上下文洞察/角色卡库/更多时永远判「在对话页」，小屏不隐藏。
          // f42 改成只认**对话页独有的正向特征**（不枚举非对话页 —— 以后装了新插件
          // 或多出任何页面，只要没有对话页特征就一律隐藏，这正是用户要的语义）：
          //   A) 可见 tab：精确匹配「对话」+（「上下文」或「编队」）同时在场
          //   B) 可见输入区：placeholder / contenteditable / 空输入框提示文案里含
          //      「发消息」「调用指令」「@文件或对话」
          // 命中任一 = 对话页；一个都没有 = 离开，return false（兜底已反转，见下）。
          const CONV_TABS = ['对话', '上下文', '编队']
          const CONV_EDITOR_HINTS = ['发消息', '调用指令', '@文件或对话']
          // 侧边栏七项只用于诊断日志，不做硬判据：选中态靠 class hash / 背景色，
          // DSH 改版就失效（§14 教训）。真正决定隐藏的是「没有对话页特征」。
          const NON_CONV_NAV = ['插件', '插件市场', '自动化任务', 'Token 统计', '上下文洞察', '角色卡库', '更多']
          let pageDetectLogged = false
          let pageAwayLogged = false

          function cleanText(el) {
            return String(el?.textContent || '').replace(/\s+/g, ' ').trim()
          }
          function isVisiblePageEl(el) {
            if (!el || el.nodeType !== 1) return false
            const r = el.getBoundingClientRect()
            if (!(r.width > 0 && r.height > 0)) return false
            // SPA 常把旧页面留在 DOM 里用 translate/left:-9999 挪出视口（不是 display:none），
            // 只查尺寸会误判「还在对话页」。必须和视口有交集。
            if (r.right <= 0 || r.bottom <= 0 || r.left >= innerWidth || r.top >= innerHeight) return false
            try {
              const cs = getComputedStyle(el)
              // visibility 会继承：元素自身 computed 为 hidden 就说明祖先也隐藏了
              return cs.display !== 'none' && cs.visibility !== 'hidden' && Number(cs.opacity) > 0
            } catch { return true }
          }
          function conversationFeatures() {
            const hits = []
            const hasHint = (s) => CONV_EDITOR_HINTS.some((w) => String(s || '').includes(w))
            // A) tab：先读文本（便宜），只对极少数精确命中的元素查可见性。
            //    用「对话 + 上下文/编队」同桌，防止别处单个「对话」字样误命中。
            const tabSeen = new Set()
            const tabCandidates = document.querySelectorAll('button, [role="tab"], div, span')
            for (const el of tabCandidates) {
              const text = cleanText(el)
              if (!CONV_TABS.includes(text)) continue
              if (!isVisiblePageEl(el)) continue
              tabSeen.add(text)
              if (tabSeen.has('对话') && (tabSeen.has('上下文') || tabSeen.has('编队'))) {
                hits.push('tabs:' + [...tabSeen].join('+'))
                break
              }
            }
            // B1) 原生 placeholder / aria-label / data-placeholder（含 contenteditable）。
            if (!hits.length) {
              const inputs = document.querySelectorAll('[placeholder], [aria-label], [data-placeholder], textarea, [contenteditable]')
              for (const el of inputs) {
                const raw = [el.getAttribute('placeholder'), el.getAttribute('aria-label'),
                  el.getAttribute('data-placeholder')].filter(Boolean).join(' ')
                if (!hasHint(raw) || !isVisiblePageEl(el)) continue
                hits.push('editor:' + raw.slice(0, 40))
                break
              }
            }
            // B2) DSH 常见做法：提示文案是一个普通 span/div 盖在空输入框上，
            //     并不在 placeholder 属性里。要求同时出现「发消息」和另两段之一，
            //     且限定短文本，避免把整页容器误当成输入框。
            if (!hits.length) {
              const hints = document.querySelectorAll('span, div')
              for (const el of hints) {
                const text = cleanText(el)
                if (text.length > 160 || !text.includes('发消息')) continue
                if (!(text.includes('调用指令') || text.includes('@文件或对话'))) continue
                if (!isVisiblePageEl(el)) continue
                hits.push('editorHint:' + text.slice(0, 60))
                break
              }
            }
            return hits
          }
          function navDiagnostic() {
            const out = []
            try {
              const all = document.querySelectorAll('button, [role="button"], a, div, span')
              for (const el of all) {
                const text = cleanText(el)
                if (!NON_CONV_NAV.includes(text) || !isVisiblePageEl(el)) continue
                let state = ''
                try {
                  const cs = getComputedStyle(el)
                  state = 'bg=' + cs.backgroundColor +
                    ',aria=' + (el.getAttribute('aria-selected') ?? '-') +
                    ',cls=' + String(el.className || '').slice(0, 40)
                } catch {}
                out.push(text + '{' + state + '}')
                if (out.length >= 7) break
              }
            } catch {}
            return out
          }
          function logPageDetect(hits) {
            if (pageDetectLogged) return
            pageDetectLogged = true
            try {
              const topLabels = [...document.querySelectorAll('button, [role="button"]')]
                .map((el) => ({ el, r: el.getBoundingClientRect() }))
                .filter(({ r }) => r.width > 0 && r.height > 0 && r.top < 80)
                .map(({ el }) => (cleanText(el) || el.getAttribute('aria-label') || el.getAttribute('title') || '').slice(0, 20))
                .slice(0, 8)
              console.debug('[dvd] page detect', 'onConversation=', hits.length > 0,
                'features=', hits.length ? hits : 'none', 'nav=', navDiagnostic(),
                'hash=', window.location.hash, 'title=', document.title, 'topButtons=', topLabels)
            } catch {}
          }
          function onConversation() {
            // f53（问题1）：不再因为「设置面板开着」直接判「离开对话页」（老代码是
            // `if (settingsPanelOpen()) return false`）。那条判据会让 syncPage 把
            // page-away.flag 写盘 —— mini 模式下开设置时，tickDot 的 pageAway 分支
            // 会把圆点一起藏掉，正是用户报的「打开设置，上面那个点也被隐藏了」。
            // 设置期间的页面归属现在由 syncPage() 在源头冻结（模态开着时页面结构
            // 不可信，与「DSH 最小化」同一策略），不需要在这里判。
            const features = conversationFeatures()
            logPageDetect(features)
            // f42 兜底反转（用户明确要求）：对话页特征全无 → 判「离开对话页」，
            // 小屏和圆点一起隐藏。弃用 f41 的「找不到锚点就当作在对话页」——
            // 那会让所有插件页都露出小屏。DSH 真改版时最坏只是短暂隐藏；
            // 圆点仍在、从「更多」里点开虚拟桌面仍可用，不至于完全失能。
            return features.length > 0
          }

          // 上报去重键：null = 还没报过（第一次一定发）。失败时置回 null，下一轮重试。
          // 连续确认（f42 保留，不动）：换页时内容区可能有一两帧处于卸载/重建状态，
          // 单帧判定会让小屏在对话页里闪一下或晚一帧隐藏。同一个新结论要连续读到
          // 2 次（≈240ms）才上报；端到端 240ms + 宿主 200ms 轮询 ≈ 0.44s < 0.5s。
          // 端到端：240ms 确认 + 宿主 200ms 轮询 ≈ 0.44s，仍在验收的 0.5s 内。
          let pageAwayOn = null
          let pageAwayStreak = 0
          async function syncPage(force = false) {
            // DSH 最小化 / 切到别的应用：visibilityState=hidden。这里既不判定也不上报，
            // 保持上一次的归属结论 —— 最小化不是「离开对话页」（§3.2：owner 隐藏机制接管）。
            // 若这里硬报 page=false：用户在插件市场页最小化 DSH、再把窗口拉回来时，
            // 宿主会按 owner 恢复先把小屏掀出来，120ms 后前端才重新报 page=true 再 park
            // 一次 —— 用户看到小屏在插件页上闪一下。保持结论就没有这一帧。
            // force（宿主重启后的补报）例外：那时必须把「上一次的结论」重新写盘一次，
            // 因为 index.js 的 stopHost 会把 page-away.flag 清掉。
            const hidden = document.visibilityState === 'hidden'
            // f53（问题1）：设置面板开着时冻结页面归属结论 —— 不判、不上报。
            // 设置卡片是模态层，可能压住对话区的正向特征导致误判「离开对话页」；一旦
            // 写成 page-away.flag，宿主固然会把小屏 park（这是期望的），但 tickDot 的
            // pageAway 分支也会把圆点一起藏掉（用户明确不要）。设置期间的隐藏只由
            // suspend 一条路径负责（f24 语义不变）。
            // force（宿主重启后补报）例外：index.js 的 stopHost 会把 flag 清掉，
            // 那时必须把「上一次的结论」重写一次真相。
            if (!force && settingsPanelOpen()) return
            if (hidden && !force) return
            const away = hidden ? pageAwayOn === true : !onConversation()
            if (away === pageAwayOn) {
              pageAwayStreak = 0
              if (!force) return
            } else {
              if (!force) {
                pageAwayStreak += 1
                if (pageAwayStreak < 2) return
              }
              pageAwayStreak = 0
            }
            pageAwayOn = away
            if (away && !pageAwayLogged) {
              pageAwayLogged = true
              try { console.debug('[dvd] page away -> park mini') } catch {}
            }
            try { await POST('dsh-virtual-desktop/page', { on: away }) }
            catch { pageAwayOn = null }
          }

          function tickDot() {
            if (!ownsDot()) {
              // 新实例已经接管：旧实例立即收手。不要 remove 共用的 DOM 节点，
              // 否则新实例下一帧又得重建，视觉上就是圆点闪烁/瞬移。
              dot.el = null
              dot.tip = null
              dot.frame = 0
              if (dot.timer) clearInterval(dot.timer)
              dot.timer = null
              return
            }
            dot.frame = requestAnimationFrame(tickDot)
            // f41/功能B：不在对话页时圆点也不该出现 —— 头部锚点有可能在插件市场/
            // 自动化任务页依然残留（同一套顶栏），光靠 anchor 的尺寸判不出来。
            // 这里用 120ms 轮询得出的页面归属状态（最多 120ms 迟滞，远小于验收的 0.5s），
            // 不在每帧重复做 DOM 查询。
            // f53（问题1）：设置面板开着时不走 page-away 隐藏 —— 用户要求「开设置时
            // 圆点不隐藏、还要是绿色」。正常情况下 syncPage 已冻结归属、不会产生
            // pageAway=true；这条排除是兜底（例如上一轮遗留的 flag / 宿主重启补报）。
            if ((pageAwayOn === true || dot.status?.pageAway === true) && !settingsPanelOpen()) { hideDot(); return }
            // f64（用户 bug：打开设置后绿点跑到设置卡片里，钉在「打开配置文件」旁边）：
            // 设置弹窗打开时主顶栏被模态层盖住，锚点扫描会把设置里的按钮当作顶栏元素，
            // 圆点于是被摆进设置卡片右上角，点了还只提示「先关设置面板」。
            // 设置开着时直接隐藏圆点：开关虚拟桌面由设置里的「虚拟桌面」页签负责，
            // 关掉设置后圆点按原位置回来。（f53 的「设置开着圆点仍可见」就此作废。）
            if (settingsPanelOpen()) { hideDot(); return }
            // f63/取证：右侧栏首次展开 → 自动 dump 一次真实 DOM（一次性、限量；
            // 只读 querySelector，不影响任何定位逻辑）。
            if (!surveyAuto.side) {
              try {
                if (document.querySelector(SIDEBAR_OPEN_SEL)) {
                  surveyAuto.side = true
                  queueSurvey('sidebar-open')
                }
              } catch {}
            }
            const anchor = dotAnchor()
            if (!anchor || !dotArmed()) { hideDot(); return }
            const rect = anchor.getBoundingClientRect()
            if (rect.width === 0 || rect.height === 0) { hideDot(); return }
            /* f63/修复①（布局剧变守门员）：先算后台任务避让，再用锚点单帧位移判定
               布局剧变。注意顺序与放行条件：
               · 右栏开合会把锚点单帧推走一大段（侧栏宽度），f51 的
                 data-sidebar-right-open 判定要等 React 提交后几帧才生效 —— 这段
                 窗口期正是「点右栏按钮圆点乱飘后消失」的乱飘段。剧变当帧立即原地
                 隐藏 + 重置全部避让状态 + 静默 300ms，圆点绝不连续飞行。
               · 「后台任务 N」胶囊出现/消失也会让 ⋮ 回填/让位（锚点单帧移动约一个
                 胶囊宽），但那是期望中的丝滑平移：胶囊出现锚点**右移**（守门员只看
                 左移与纵向跳变，天然放行）；胶囊消失锚点左移但此时 wasBgTask=true 且
                 avoid=null，显式放行（wasBgTask && !avoid）。 */
            const wasBgTask = dot.bgTaskActive
            const avoid = bgTaskTarget(rect)
            const nowMs = Date.now()
            if (layoutGuard.suppressUntil > nowMs) { hideDot(); return }
            const prevAnchor = layoutGuard.lastAnchor
            if (prevAnchor) {
              const jumpedUp = Math.abs(rect.top - prevAnchor.top) > LAYOUT_JUMP_PX
              const jumpedLeft = rect.left < prevAnchor.left - LAYOUT_JUMP_PX
              if (jumpedUp || (jumpedLeft && !(wasBgTask && !avoid))) {
                clearBgTaskState()
                dot.stableTarget = null
                layoutGuard.suppressUntil = nowMs + LAYOUT_SETTLE_MS
                layoutGuard.lastAnchor = { left: rect.left, top: rect.top }
                hideDot()
                return
              }
            }
            layoutGuard.lastAnchor = { left: rect.left, top: rect.top }
            if (dot.reveal === 'pending') beginDotReveal()
            if (!dot.el) buildDot()
            dot.el.style.display = 'flex'
            // 圆点入场动画如果被 token 取消/脚本重载打断，data-appear 可能停在 out，
            // 看起来就是“按钮还在但看不见”。空闲态强制恢复可见，避免圆点消失。
            if (dot.reveal === 'idle' || dot.reveal === 'done') dot.el.dataset.appear = 'in'
            // 找不到左邻时 anchor 是「更多操作」本体，要额外留出更新按钮的槽位；
            // 找到更新按钮/≡ 时只隔 30px。f48: 用 dotAnchor 同一次判定的结果，
            // 不再在这里重新 querySelector —— 侧栏展开后两次判定可能不是同一个按钮。
            const gap = dotAnchorIsMore ? 60 : 30
            let left = Math.round(Math.max(8, rect.left - gap))
            let top = Math.round(rect.top + (rect.height - DVD_DOT_SIZE) / 2)
            // f43-A: 后台任务标签出现时改用它左侧的位置；标签消失 → 回到上面的原算法。
            // f63: avoid 计算已前移到布局剧变守门员之前（见上方注释），此处只消费结果。
            const mode = avoid ? 1 : 0
            if (avoid) { left = avoid.left; top = avoid.top }
            // f44 几何兜底：哪怕标签探测失效，只要目标矩形压住顶栏任何按钮/标签
            // 就自动左挪出净空。放在 avoid 之后，两种定位路径都受保护。
            left = avoidTopBarOverlap(left, top, avoid ? avoid.pillEl : null)
            // f47: 单帧左移硬上限 —— 以「上一次真正写入的目标」为基准。f63: 上限从
            // 60px 收紧到 24px（BG_MAX_LEFT_STEP），连续左飞最多 3 帧 72px，配合上方
            // 布局剧变守门员，「飞到左侧栏中部」的多帧累积轨迹被彻底封死。
            // （右移不设限：标签消失后丝滑回锚点原位仍然是一帧到位。）
            if (dot.lastLeft != null && left < dot.lastLeft - BG_MAX_LEFT_STEP) {
              left = dot.lastLeft - BG_MAX_LEFT_STEP
            }
            /* f59/问题A：最终硬下限（上面所有步骤之后、稳定化之前）。mode=1 时圆点
               必须贴可见胶囊左缘；任何上游误算都不许把它推到 pill.left-40 以左。
              有真实左邻时跳过本兜底（那时「挪到左邻左边」是正确落位，强制下限反而会压住
             左邻）。right 方向不设限，胶囊消失回锚点原位仍是一帧到位。 */
            if (mode === 1 && avoid && avoid.pillEl && avoid.pillEl.isConnected &&
                !(avoid.neighborEl && avoid.neighborEl.isConnected)) {
              try {
                const pr = avoid.pillEl.getBoundingClientRect()
                if (pr.width > 0 && pr.height > 0) {
                  const floor = Math.round(pr.left - DVD_DOT_SIZE - dotClearance() - BG_FLOOR_SLACK)
                  if (left < floor) {
                    // 一次性诊断（只在真正触发兜底那帧打，不刷屏）：给出胶囊/目标/兜底后
                    // 三个 left，下一轮真机若仍跑远，发这一行即可定位是哪一步误算。
                    if (dot.floorLogged !== true) {
                      dot.floorLogged = true
                      try {
                        console.debug('[dvd] dot f59 floor: pill.left=' + Math.round(pr.left) +
                          ' preFloor=' + Math.round(left) + ' floor=' + floor +
                          ' clearance=' + dotClearance())
                      } catch {}
                    }
                    left = floor
                  }
                }
              } catch {}
            }
            // f46 保留的稳定化：兜底之后再做一次统一量化（2px 网格 + 6px 滞回），
            // 把探测节点摇摆和障碍缓存刷新的几像素差异都挡在 style 写入之前。
            const stable = stabilizeDotTarget(left, top, mode)
            left = stable.left
            top = stable.top
            // transition 去重：只在目标变化 ≥2px 时才写 style。若每帧都写同一个值，
            // CSS transition 会被不断从当前插值位置重新启动，圆点永远平滑不到目标。
            if (dot.lastLeft == null || Math.abs(left - dot.lastLeft) >= DOT_WRITE_MIN) {
              dot.el.style.left = left + 'px'
              dot.lastLeft = left
            }
            if (dot.lastTop == null || Math.abs(top - dot.lastTop) >= DOT_WRITE_MIN) {
              dot.el.style.top = top + 'px'
              dot.lastTop = top
            }
            // f25/B: 圆点永远可点（除入场揭示动画期间外）。之前把 dotBlocked()（有
            // dialog）也算进来，任何浮层/下拉一出现圆点就被 pointerEvents:none 点不动，
            // 而且没有任何反馈——这就是用户说的「圆点点不动」。设置真的开着时，
            // onDotClick 里会给出「先关设置」的可见提示，而不是把圆点焊死。
            dot.el.style.pointerEvents = (dot.reveal !== 'idle' && dot.reveal !== 'done') ? 'none' : ''
            if (dot.tip?.dataset.show === 'true') placeTip()
          }

          function startDot() {
            takeDotOwnership()
            paintDot()
            refreshDot()
            if (!dot.timer) dot.timer = setInterval(refreshDot, 100)
            if (!dot.frame) dot.frame = requestAnimationFrame(tickDot)
          }

          function stopDot() {
            if (ownsDot()) window[DOT_OWNER] = null
            dot.token += 1
            dot.pendingReveal = false
            dot.reveal = 'done'
            if (dot.frame) cancelAnimationFrame(dot.frame)
            dot.frame = 0
            if (dot.timer) clearInterval(dot.timer)
            dot.timer = null
            dot.el?.remove()
            dot.tip?.remove()
            dot.el = null
            dot.tip = null
          }

          // 设置卡片本体判定（f25）：只认「真正的设置面板」，不再把任意
          // [role=dialog] / [aria-modal] / 可见的「打开配置文件」按钮当成设置开着。
          // 之前判定过宽，DSH 的下拉菜单、命令面板、附件预览、tooltip 一旦命中，
          // 就会误报 suspend=on（小屏莫名消失，问题 A），同时 dotBlocked 让圆点
          // pointerEvents=none 点不动（问题 B）。
          // 现做法：优先命中稳定 class `.AnXs9G_panel`（尺寸合理、在屏内、且不是
          // 小浮层）；class hash 变了就靠「打开配置文件」按钮上溯到面板本体，并要求
          // 本体是一块「像设置卡片的矩形」（>=420×300，且不超出整窗），以此排除下拉
          // 菜单/浮层。多个特征同时满足才算设置真的开着。
          // 注意：路径2 依赖 DSH 原生文案「打开配置文件」，若 DSH 改文案/去按钮，
          // 路径2 会变成死代码（class hash 改了也兜不住）；届时按 §6.3 重校锚点。
          const SETTINGS_PANEL_CLASS = '.AnXs9G_panel'
          // f25/建议3：一次性诊断日志。真机排查时看 console 就能确认路径2 是否还活着。
          let settingsHit1Logged = false
          let settingsHit2Logged = false
          function looksLikeSettingsCard(r) {
            // 设置卡片是居中大卡：足够大（下限用来挡下拉/浮层），且「不超出视口」。
            // f25/建议1：上界必须是 <= innerWidth/innerHeight（只判没超出），不能是
            // < innerWidth-16。设置卡片接近铺满 DSH 窗口（如非最大化 1366×768、卡片按
            // 视口高度撑开）时，老的「小于视口」上界会漏判 → settingsPanelOpen=false →
            // 小屏不藏又压回设置（f24 bug1 回归）。而这个上界对防误判零收益：
            // `.AnXs9G_panel` 一存在即代表设置开着，与多大无关；路径2 命中大容器也只是
            // true（语义正确，无害）。所以放宽成「不超出视口」。
            // 不写死 820×700，兼容不同窗口尺寸与 DSH 改版；关键是与浮层区分开。
            // f48: 右侧边栏若复用了设置卡片的 class，它右贴边且接近满高，不是居中
            // 的设置卡片。误判会让 onConversation() 返回 false → page-away →
            // 圆点被隐藏（用户「开侧栏圆点就没了」的路径之一）。居中卡片不会命中
            // 这条右 Dock 几何，f24/f25 的设置互斥保持不变。
            if (r.right >= innerWidth - 8 && r.height >= innerHeight - 80 && r.width >= 200) return false
            return r.width >= 420 && r.height >= 300 &&
              r.width <= innerWidth && r.height <= innerHeight &&
              r.bottom > 0 && r.top < innerHeight && r.right > 0 && r.left < innerWidth
          }
          // f53：100ms 缓存。tickDot 现在每帧都要问「设置开着吗」（决定圆点要不要走
          // page-away 隐藏、要不要亮绿），而路径2 会全量扫 button 列表；60fps 下重复扫
          // 没有意义。设置开关的观感延迟 <=100ms，用户不可感知。
          // 判定逻辑本身一行未改，仍在本函数下方（settingsPanelOpenUncached）。
          let settingsOpenAt = 0
          let settingsOpenVal = false
          function settingsPanelOpen() {
            const now = Date.now()
            if (now - settingsOpenAt < 100) return settingsOpenVal
            settingsOpenAt = now
            settingsOpenVal = settingsPanelOpenUncached()
            return settingsOpenVal
          }
          function settingsPanelOpenUncached() {
            // 1) 稳定 class 直接命中
            for (const el of document.querySelectorAll(SETTINGS_PANEL_CLASS)) {
              if (looksLikeSettingsCard(el.getBoundingClientRect())) {
                if (!settingsHit1Logged) {
                  settingsHit1Logged = true
                  try {
                    const r = el.getBoundingClientRect()
                    console.debug('[dvd] settings open via class', SETTINGS_PANEL_CLASS,
                      'className=', el.className, 'size=', Math.round(r.width) + '×' + Math.round(r.height))
                  } catch {}
                }
                return true
              }
            }
            // 2) class hash 变了：从「打开配置文件」按钮上溯到面板本体。
            //    注意必须按钮自己可见、且上溯到的本体是「设置卡片尺寸」，
            //    单纯按钮可见（比如出现在下拉菜单里）不算。
            //    依赖 DSH 文案「打开配置文件」，改版需按 §6.3 重校。
            const buttons = document.querySelectorAll('button, [role="button"]')
            for (const b of buttons) {
              if ((b.textContent || '').trim() !== '打开配置文件') continue
              const br = b.getBoundingClientRect()
              if (!(br.width > 0 && br.height > 0 && br.bottom > 0 && br.top < innerHeight)) continue
              let el = b
              while (el && el !== document.body) {
                const r = el.getBoundingClientRect()
                if (looksLikeSettingsCard(r)) {
                  if (!settingsHit2Logged) {
                    settingsHit2Logged = true
                    try {
                      console.debug('[dvd] settings open via button-ancestor',
                        'className=', el.className, 'size=', Math.round(r.width) + '×' + Math.round(r.height))
                    } catch {}
                  }
                  return true
                }
                el = el.parentElement
              }
            }
            return false
          }

          // 设置卡片的矩形。宿主会把它从小屏窗口的 Region 里挖掉，视觉上就是
          // 「设置在图层上面，小屏在后面还露着」，而不是把整块小屏隐藏。
          // 关键：这里必须报「相对 DSH 客户区」的坐标（rel:1）。Chromium 的
          // window.screenX/screenY 在拖窗时会滞后一帧，用它们拼出来的屏幕矩形
          // 会让宿主把洞挖在卡片旁边，小屏边缘就像被白色截断/卡住。宿主用真实的
          // 顶层窗口 ClientToScreen 还原屏幕坐标，洞就能精确贴住设置卡片。
          function settingsPanelRect() {
            const visible = (r) => r.width > 200 && r.height > 160 && r.bottom > 0 && r.top < innerHeight
            const toLocal = (r) => ({
              x: Math.round(r.left),
              y: Math.round(r.top),
              w: Math.round(r.width),
              h: Math.round(r.height),
              rel: 1,
            })
            const direct = document.querySelector('.AnXs9G_panel')
            if (direct) {
              const r = direct.getBoundingClientRect()
              if (visible(r)) return toLocal(r)
            }
            // class hash 变了也没关系：从「打开配置文件」往上找设置卡片本体。
            const button = Array.from(document.querySelectorAll('button, [role="button"]'))
              .find((b) => (b.textContent || '').trim() === '打开配置文件')
            let el = button
            while (el && el !== document.body) {
              const r = el.getBoundingClientRect()
              if (visible(r) && r.width < innerWidth - 24 && r.height < innerHeight - 24) return toLocal(r)
              el = el.parentElement
            }
            // 最后兜底：设置卡片固定居中，约 820×700；宁可多挖一点，也不让小屏压住设置。
            const w = Math.min(828, innerWidth - 24)
            const h = Math.min(704, innerHeight - 24)
            return {
              x: Math.round((innerWidth - w) / 2),
              y: Math.round((innerHeight - h) / 2),
              w: Math.round(w),
              h: Math.round(h),
              rel: 1,
            }
          }

          // f24/f25：设置面板与小屏互斥 —— 只有「真正的设置卡片」打开才让小屏藏起来，
          // 关掉就完整恢复 320×180 实时画面。大窗沿用原让位行为。
          // f25 关键：判定从 anyDialogOpen（过宽，会误伤下拉/浮层）收紧到
          // settingsPanelOpen（只认设置卡片本体），避免非设置场景误发生 park。
          // panel 字段继续上报只为兼容旧宿主；新宿主不再据此给小屏挖洞。
          let suspendOn = null
          let suspendMode = null
          let suspendPanel = ''
          async function syncSuspend(force = false) {
            const open = settingsPanelOpen()
            const mode = (dot.status?.mode || state.status?.mode) === 'big' ? 'big' : 'mini'
            const panel = open && mode === 'mini' ? settingsPanelRect() : null
            const panelKey = panel ? `${panel.x},${panel.y},${panel.w},${panel.h}` : ''
            if (!force && open === suspendOn && mode === suspendMode && panelKey === suspendPanel) return
            suspendOn = open
            suspendMode = mode
            suspendPanel = panelKey
            const want = open
            try { await POST('dsh-virtual-desktop/suspend', { on: want, panel }) }
            catch { suspendOn = null; suspendMode = null; suspendPanel = '' }
          }
          // f41/功能B：页面归属探测并进同一个 120ms 轮询（去重后才发请求），
          // 不额外开定时器 —— 设置互斥与页面归属本来就是同一条 park 路径。
          // 顺序很重要：先 syncPage 再 syncSuspend。关掉设置回到对话页时，
          // 若先报 suspend=off，page-away.flag 还在盘上，宿主会继续 park 到下一轮
          // 轮询才恢复（白多 200ms 延迟，f24/f25 调好的「关设置立刻回来」被拖慢）。
          // 先清页面归属，两个 flag 在同一个宿主轮询里一起消失，恢复一步到位。
          // f41/功能A：会话归属轮询。conv 变了（模型②同窗口切对话）就立刻重刷状态，
          // 让圆点在 120ms 内从「绿/灰」变「红」或者反过来，不用等用户在别的对话里操作。
          // 放在 syncPage 之后、syncSuspend 之前：先确定「我是哪个对话 + 这台桌面归谁」，
          // 再决定藏不藏，避免同一轮里两个判断打架。
          const pollTimer = setInterval(() => { syncPage(); syncConv(); syncSuspend() }, 120)
          syncPage()
          syncConv()
          syncSuspend()

          startDot()

          /* ---------- f49: 圆点锚点诊断（只在用户主动调用时运行，不自动打日志） ----------
             console 直接执行：__dvdDotDebug()
             表格视图：console.table(__dvdDotDebug().moreCandidates)
             字段逐项 try/catch，任何一项异常都不影响其它项返回。
             只读副作用：调用 dotAnchor() 刷新一次快照（每帧本来就会跑，不改落位）。 */
          window.__dvdDotDebug = function dvdDotDebug() {
            const wrap = (fn, fallback) => {
              try { return fn() } catch (error) {
                return fallback !== undefined ? fallback : { error: String(error) }
              }
            }
            const rectOut = (r) => r ? {
              left: Math.round(r.left), top: Math.round(r.top),
              right: Math.round(r.right), bottom: Math.round(r.bottom),
              width: Math.round(r.width), height: Math.round(r.height)
            } : null
            const elOut = (el, withHtml) => {
              if (!el) return null
              const r = el.getBoundingClientRect()
              const out = {
                tagName: el.tagName || '',
                className: typeof el.className === 'string' ? el.className.slice(0, 160) : '',
                ariaLabel: el.getAttribute?.('aria-label') || '',
                title: el.getAttribute?.('title') || '',
                ariaHidden: el.getAttribute('aria-hidden'),
                sidebarRightOpen: el.getAttribute('data-sidebar-right-open'),
                label: cleanText(el).slice(0, 80),
                left: Math.round(r.left),
                rect: rectOut(r)
              }
              if (withHtml) out.outerHTML = String(el.outerHTML || '').slice(0, 200)
              return out
            }
            // 触发一次刷新，拿到与 tickDot 同一帧逻辑下的锚点与候选集。
            const anchorEl = wrap(() => dotAnchor(), null)
            const snap = dotDebug || {}
            const dockEl = wrap(() => getRightDock(), null)
            return {
              at: new Date().toISOString(),
              viewport: wrap(() => ({ innerWidth, innerHeight, dpr: window.devicePixelRatio || 1 }), null),
              dock: wrap(() => dockEl ? Object.assign({ hit: true }, elOut(dockEl, true)) : {
                hit: false,
                semanticPanelExists: !!document.querySelector(SIDEBAR_PANEL_SEL),
                semanticPanelOpen: !!document.querySelector(SIDEBAR_OPEN_SEL),
                rawPanel: elOut(document.querySelector(SIDEBAR_PANEL_SEL), true)
              }, { error: 'dock probe failed' }),
              convRight: snap.convRight,
              anchor: wrap(() => elOut(anchorEl, true), null),
              dotAnchorIsMore,
              moreCandidates: wrap(() => (snap.moreEls || [])
                .map((el) => elOut(el, false)).sort((a, b) => a.left - b.left), []),
              topElsCount: (snap.topEls || []).length,
              topElsSorted: wrap(() => (snap.topEls || [])
                .map((el) => elOut(el, false)).sort((a, b) => a.left - b.left), []),
              obstacles: wrap(() => topBarObstacles()
                .map((o) => elOut(o.el, false)).sort((a, b) => a.left - b.left), []),
              clearance: wrap(() => dotClearance(), null),
              // f57：胶囊避让的可核对快照。下一轮真机只要 Read dot-diag.json 的 bg 段就能
              // 确认「圆点贴的是可见胶囊左缘、净空 = clearance」，不用再猜内部节点。
              bg: wrap(() => {
                const hit = bgProbe.hit
                if (!hit) return { active: dot.bgTaskActive }
                const pillEl = (hit.pillEl && hit.pillEl.isConnected) ? hit.pillEl : hit.el
                const pr = pillEl.getBoundingClientRect()
                const nEl = hit.neighborEl
                return {
                  active: dot.bgTaskActive,
                  hitTag: hit.el.tagName || '',
                  hitClass: String(hit.el.className || '').slice(0, 80),
                  hitText: cleanText(hit.el).slice(0, 40),
                  hitRect: rectOut(hit.el.getBoundingClientRect()),
                  pillTag: pillEl.tagName || '',
                  pillClass: String(pillEl.className || '').slice(0, 80),
                  pillRect: rectOut(pr),
                  neighbor: nEl && nEl.isConnected ? {
                    className: String(nEl.className || '').slice(0, 80),
                    rect: rectOut(nEl.getBoundingClientRect())
                  } : null,
                  expectLeft: Math.round(pr.left - DVD_DOT_SIZE - dotClearance()),
                  // f59/问题A：可核对的 f59 硬下限 + 是否真的触发过兜底。真机若仍跑远，
                  // 对比 floorLeft 与 circle.rect.left 即可判断兜底是否生效。
                  floorLeft: Math.round(pr.left - DVD_DOT_SIZE - dotClearance() - BG_FLOOR_SLACK),
                  floorFired: dot.floorLogged === true
                }
              }, null),
              circle: wrap(() => {
                const el = dot.el
                if (!el) return null
                return {
                  styleLeft: el.style.left || '', styleTop: el.style.top || '',
                  display: el.style.display || '', rect: rectOut(el.getBoundingClientRect()),
                  lastLeft: dot.lastLeft, lastTop: dot.lastTop,
                  stableTarget: dot.stableTarget, bgTaskActive: dot.bgTaskActive
                }
              }, null),
              finalLeft: dot.lastLeft,
              finalTop: dot.lastTop,
              armed: wrap(() => dotArmed(), null),
              pageAwayOn
            }
          }

          /* ---------- f50: 自动诊断落盘（纯只读，绝不改任何定位逻辑） ----------
             每 2s 把 __dvdDotDebug() 的 16 字段快照 + ts 时间戳 POST 给宿主，
             由 index.js 覆盖写到 %TEMP%\vd\dot-diag.json。用户零操作：
             重启 DSH + 开侧栏，主理人 Read 该文件即可拿到真实 DOM 数据。
             整段 try/catch 全包、fetch 失败静默吞掉，绝不影响插件功能。 */
          let diagTimer = null
          const writeDiag = () => {
            try {
              const snapshot = window.__dvdDotDebug()
              if (!snapshot || typeof snapshot !== 'object') return
              snapshot.ts = new Date().toISOString()
              // POST 返回 Promise，显式 catch 避免未处理拒绝；同步异常由外层 try 吞掉。
              void POST('dsh-virtual-desktop/diag', snapshot).catch(() => {})
            } catch {}
          }
          diagTimer = setInterval(writeDiag, 2000)
          writeDiag()

          /* ---------- f63: 运行时 DOM 取证（__dvdSurvey） ----------
             DSH 主界面是从远程 origin 加载的 Web 应用（asar 里没有主界面 DOM 源码），
             静态逆向拿不到真实结构 —— 本函数在 DSH 渲染进程内直接采集「顶栏 /
             后台任务胶囊 / 右侧栏 / 圆点自身」四段真实 DOM，经
             POST dsh-virtual-desktop/survey 落盘 %TEMP%\vd\dom-survey.json，
             供按真实类名精化圆点避让参数。这是长线基建：以后 DSH 改版都能复用。
             硬约束：纯只读（不改任何元素、不触发任何点击）、一次性限量输出。
             触发方式（三选一，可叠加）：
               1) console / CDP 执行 window.__dvdSurvey('manual')
               2) 「后台任务 N」胶囊首次出现 → 自动一次（surveyAuto.bg，每会话一次）
               3) 右侧栏首次展开 → 自动一次（surveyAuto.side，每会话一次）
             输出限量：顶栏按钮 ≤40 条、⋮ 相关 HTML 各 ≤4KB、胶囊 HTML ≤2KB、
             祖先链 ≤8 层、侧栏候选 ≤20 条，整体 JSON < 30KB。 */

          const surveyAuto = { bg: false, side: false }
          let surveyPendingTrigger = ''
          let surveyTimer = null

          // 排程一次 dump：400ms 后执行（等入场动画/布局稳定，rect 才有判读价值）。
          // 排程期间重复触发只更新 trigger 标记，不叠加定时器、不重复采集。
          function queueSurvey(trigger) {
            surveyPendingTrigger = trigger
            if (surveyTimer) return
            surveyTimer = setTimeout(() => {
              surveyTimer = null
              try { void __dvdSurveyRun(surveyPendingTrigger || 'auto') } catch {}
            }, 400)
          }

          function __dvdSurveyRun(trigger) {
            try {
              // 通用小工具：rect 取整、元素摘要、祖先链（只读）
              const rectOut = (r) => ({
                left: Math.round(r.left), top: Math.round(r.top),
                right: Math.round(r.right), bottom: Math.round(r.bottom),
                width: Math.round(r.width), height: Math.round(r.height),
              })
              const brief = (el, textLen = 20) => {
                if (!el || el.nodeType !== 1) return null
                const r = el.getBoundingClientRect()
                return {
                  tag: el.tagName || '',
                  cls: typeof el.className === 'string' ? el.className.slice(0, 160) : '',
                  aria: el.getAttribute?.('aria-label') || '',
                  title: el.getAttribute?.('title') || '',
                  text: cleanText(el).slice(0, textLen),
                  rect: rectOut(r),
                }
              }
              const chainOf = (el, depth) => {
                const chain = []
                let cur = el?.parentElement
                for (let i = 0; i < depth && cur && cur !== document.body; i += 1) {
                  chain.push({
                    tag: cur.tagName || '',
                    cls: typeof cur.className === 'string' ? cur.className.slice(0, 160) : '',
                    rect: rectOut(cur.getBoundingClientRect()),
                  })
                  cur = cur.parentElement
                }
                return chain
              }

              // ① 顶栏：与 dotAnchor 同一采样带（top<110、对话区内、排除圆点/侧栏）
              const dock = getRightDock()
              const convRight = dock ? dock.getBoundingClientRect().left - 2 : innerWidth
              const topRaw = [...document.querySelectorAll('button, [role="button"], [aria-label], [title]')]
                .filter((el) => {
                  if (el === dot.el || el === dot.tip) return false
                  if (el.closest?.('[data-dvd-dot], .dvd-tip')) return false
                  if (dock && (el === dock || dock.contains?.(el))) return false
                  if (!isVisiblePageEl(el)) return false
                  const r = el.getBoundingClientRect()
                  return r.top >= 0 && r.top < 110 && r.right <= convRight + 2 &&
                    r.width >= 12 && r.height >= 12
                })
              const row = topRaw.slice(0, 40).map((el) => brief(el))
              // ⋮（更多操作）：文案路径优先，几何兜底取最靠右
              const sized = (el) => {
                const r = el.getBoundingClientRect()
                return r.width <= 64 && r.height <= 48 && r.right > innerWidth * 0.3
              }
              const moreEl =
                topRaw.filter((el) => MORE_LABEL_RE.test(anchorLabel(el))).filter(sized)
                  .sort((a, b) => b.getBoundingClientRect().left - a.getBoundingClientRect().left)[0] ||
                topRaw.filter(sized)
                  .sort((a, b) => b.getBoundingClientRect().right - a.getBoundingClientRect().right)[0] ||
                null
              const more = moreEl ? {
                self: brief(moreEl),
                parentHtml: String(moreEl.parentElement?.outerHTML || '').slice(0, 4096),
                grandHtml: String(moreEl.parentElement?.parentElement?.outerHTML || '').slice(0, 4096),
                ancestors: chainOf(moreEl, 3),
              } : null

              // ② 「后台任务 N」胶囊：可见本体 outerHTML + 祖先链 class+rect
              const hit = (bgProbe.hit && bgProbe.hit.el?.isConnected) ? bgProbe.hit : probeBgTask()
              let bgTask
              if (!hit) {
                bgTask = { found: false, active: dot.bgTaskActive }
              } else {
                const pillEl = (hit.pillEl && hit.pillEl.isConnected) ? hit.pillEl : bgPillOf(hit.el)
                bgTask = {
                  found: true,
                  active: dot.bgTaskActive,
                  hitEl: brief(hit.el),
                  pill: {
                    ...brief(pillEl, 40),
                    html: String(pillEl?.outerHTML || '').slice(0, 2048),
                  },
                  ancestors: chainOf(pillEl, 8),
                  neighbor: hit.neighborEl && hit.neighborEl.isConnected ? brief(hit.neighborEl) : null,
                }
              }

              // ③ 右侧栏：语义面板开态/关态 + 侧栏相关候选按钮（▯）特征
              const panelEl = document.querySelector(SIDEBAR_PANEL_SEL)
              const openEl = document.querySelector(SIDEBAR_OPEN_SEL)
              const toggles = []
              for (const el of document.querySelectorAll('button, [role="button"], [aria-label], [title]')) {
                if (toggles.length >= 20) break
                if (el === dot.el || el === dot.tip) continue
                if (el.closest?.('[data-dvd-dot], .dvd-tip')) continue
                const label = anchorLabel(el)
                const ds = [...(el.attributes || [])]
                  .filter((a) => String(a.name).indexOf('data-sidebar-right') === 0)
                  .map((a) => a.name + '=' + a.value)
                const r = el.getBoundingClientRect()
                if (!SIDE_DOCK_LABEL_RE.test(label) && ds.length === 0) continue
                if (r.width === 0 && r.height === 0 && ds.length === 0) continue
                toggles.push({ ...brief(el), dataSidebar: ds, visible: isVisiblePageEl(el) })
              }
              const sidebar = {
                semanticPanelExists: !!panelEl,
                semanticOpen: !!openEl,
                panel: openEl ? brief(openEl, 0) : null,
                panelAttrs: panelEl
                  ? [...panelEl.attributes].map((a) => a.name + '=' + a.value).slice(0, 12)
                  : [],
                toggles,
              }

              // ④ 圆点自身状态 + 布局剧变守门员当前值
              const dotSection = {
                exists: !!dot.el,
                styleLeft: dot.el?.style.left || '',
                styleTop: dot.el?.style.top || '',
                display: dot.el?.style.display || '',
                lastLeft: dot.lastLeft,
                lastTop: dot.lastTop,
                bgTaskActive: dot.bgTaskActive,
                stableTarget: dot.stableTarget,
                armed: dotArmed(),
                layoutSuppressMsLeft: Math.max(0, layoutGuard.suppressUntil - Date.now()),
                rect: dot.el ? rectOut(dot.el.getBoundingClientRect()) : null,
              }

              const payload = {
                ts: new Date().toISOString(),
                trigger,
                viewport: { w: innerWidth, h: innerHeight, dpr: window.devicePixelRatio || 1 },
                hash: String(window.location.hash || ''),
                title: document.title,
                pageAwayOn,
                settingsOpen: settingsPanelOpen(),
                topbar: { row, more },
                bgTask,
                sidebar,
                dot: dotSection,
              }
              try {
                console.debug('[dvd] f63 survey done trigger=' + trigger +
                  ' → %TEMP%\\vd\\dom-survey.json (row=' + row.length +
                  ', bgFound=' + !!bgTask.found + ', sideOpen=' + sidebar.semanticOpen + ')')
              } catch {}
              void POST('dsh-virtual-desktop/survey', payload).catch(() => {})
              return payload
            } catch (error) {
              try { console.debug('[dvd] f63 survey failed: ' + String(error)) } catch {}
              return { error: String(error) }
            }
          }

          // console / CDP 入口：window.__dvdSurvey('manual')。返回 payload 摘要，
          // 同时落盘；任何异常不影响其它功能。
          window.__dvdSurvey = function dvdSurvey(trigger) {
            return __dvdSurveyRun(typeof trigger === 'string' && trigger ? trigger : 'manual')
          }

          const cleanup = () => {
            observer.disconnect()
            stopTimers()
            stopDot()
            clearInterval(pollTimer)
            if (diagTimer) clearInterval(diagTimer)
            if (surveyTimer) { clearTimeout(surveyTimer); surveyTimer = null }
            document.removeEventListener('click', onDocumentClick, true)
            state.button?.remove()
            resetAll()
            document.getElementById(STYLE_ID)?.remove()
            if (window[SINGLETON] === cleanup) window[SINGLETON] = null
          }
          window[SINGLETON] = cleanup
          return cleanup
        }, 'dsh-virtual-desktop: settings section')
      },
    }
  },
})




