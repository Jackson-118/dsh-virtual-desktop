# Changelog

## 0.1.0 (real second desktop)

- **The virtual desktop is now a REAL Windows virtual desktop**, not a mirror of the current screen. Opening the panel runs `virtualdesktop.ps1`, which creates + switches to a fresh desktop via the shell's own shortcuts (Ctrl+Win+D) and walks back home (Ctrl+Win+Left) when the panel hides. Your apps, tray tools and wallpaper-per-app state stay untouched on the original desktop; the AI opens things on the new one. Every switch is verified through the DOCUMENTED `IVirtualDesktopManager` COM interface (own-window GUID reads verified on this machine); a switch that cannot be verified is reported as `error: switch-not-verified`, never pretended. No undocumented COM vtables are touched, so explorer cannot be crashed by an interface drift.
- **Maximize is a normal titled window again** (`fullscreen.ps1` rewritten): standard Sizable border with Minimize/Maximize/Close and a taskbar entry, opened maximized — "窗口全屏", not a borderless takeover. The picture inside excludes DSH windows and its own rectangle (desktop layer painted there), so it never shows itself inside itself.
- Green dot: bound to the header `···` element with **collision avoidance** — it shifts left instead of ever sitting on top of another header icon, and follows the `···` through sidebar toggles at 120ms cadence.
- `/status` now reports `vd: {lastAction, ok, error}`; new route `POST /vd {action: enter|leave}`; placeholder and toasts carry the real helper error.
- Honest limits: shell-shortcut switching could not be exercised from the agent sandbox (simulated input is filtered there — the helper correctly reported `switch-not-verified` in the route test); it must be confirmed once on the real machine. Desktop identity reads (documented COM) ARE verified on this machine.

## 0.1.0 (picture actually flows)

- **Fixed: the panel could never show a picture.** Two independent bugs stacked:
  1. The client read `status.capture`, but the host reports frames at `status.agent.capture` — so the client concluded "no capture" forever and never opened the stream.
  2. `publishStreamFrame()` was defined *inside* `registerRoutes()`, while the frame decoder that calls it lives in `startCapture()` at apply scope. Every frame threw a `ReferenceError`, which the decoder's `catch` swallowed into `error: 'frame-decode-failed'`, so the stream stayed silent even though the helper was producing frames.
  Verified end-to-end over real HTTP: 67 MJPEG frames in 6s, `/status` then reports `available: true`.
- Green dot is **bound to the header `···` element** (immediately to its left, vertically centred) and re-measured every 120ms, so it follows that element through sidebar toggles and window resizes instead of sitting at a window-fixed offset.
- Maximized state gets an **always-visible exit button** pinned to the right edge, vertically centred — the hover toolbar alone was not enough when the panel covers the whole window.

## 0.1.0 (visual + maximize + diagnostics round)

- **Panel no longer looks like it sits behind the conversation.** The panel background came from `--dsw-alias-bg-layer-1`, which is translucent in the light theme, so chat text showed through the "screen" and read as "文字盖在窗口上面". The panel now paints an opaque `#14161b` frame with its own text colours, and the host wrapper carries `z-index: 2147483646`.
- **Maximize now fills the DSH window**, not the OS screen: the app frame (and its own close button) stays visible, the panel goes `inset: 0`, the icon switches to a restore glyph, and close returns to the floating corner. The WinForms fullscreen takeover is no longer started by the client.
- **Buttons are vector icons**, centred with flexbox — font glyphs (`×`, `□`) sat off-centre inside their hover background, which is what "不在黑色背景中心" was.
- **Green dot is now truly fixed**: a constant offset from the top-right corner (`dotRight` / `dotTop`), no more probing of `···` or the panel button, so opening the sidebar cannot make it slide.
- **Frame delivery has a fallback**: if the browser rejects the MJPEG stream, the client switches to single-frame polling automatically, and the placeholder now prints the host's real `capture.error` instead of a generic sentence.
- **Capture is diagnosable**: the host resolves an absolute `powershell.exe` path (an Electron child does not always inherit a PATH containing it) and appends spawn args, helper `ERR:` lines, stderr and exit codes to `%TEMP%\dsh-virtual-desktop.log`.

## 0.1.0 (single-instance fix)

- **Fixed: N panels and N green dots.** The shell mounts the client module once per chat pane, so `apply()` ran several times and every mount appended its own panel and dot (5 dots were visible). The client is now a singleton keyed on `window.__dshVirtualDesktopMount`: a new mount disposes the previous instance before drawing anything.
- Green dot anchors to the **rightmost** `···` in the header band, so it stays with the icon row that also holds the sidebar panel button, instead of being dropped by a window-width filter when the sidebar is open.
- Default panel size/offset in the client now matches the host config (420×262, 104px above the composer).
- Verified: the installed copy spawns `capture.ps1` with the exact host arguments and produces frames (first frame 1.3s, ~10-16 fps measured), so the earlier "本机抓屏不可用" placeholder was the pre-restart build that still had the `$pid` bug.

## 0.1.0 (interaction + smoothness fix round)

- **Fixed: capture helper died on startup.** `$pid = ...` overwrote a read-only PowerShell automatic variable, so `capture.ps1` printed `ERR:` and exited immediately — the panel only ever showed the "capture unavailable" placeholder. Renamed to `$ownerPid`.
- **Fixed: the panel could not be dragged.** `.dsh-vd-panel` inherited `pointer-events: none` from its zero-size host, so only the resize handles (which set `pointer-events: auto`) received input. The panel now sets `pointer-events: auto`.
- **Fixed: the green dot was a dead end.** Close used to move the panel to a `sidebar` state that the dot could only push further into `minimized`. The `sidebar` state is gone: close = minimize (dot turns green), dot = restore. Three states only.
- **Smoother:** replaced per-frame `/frame` polling (~6 fps) with a `multipart/x-mixed-replace` MJPEG stream (`/stream`) that an `<img>` decodes continuously — measured ~16 fps end to end.
- **Capture rewritten (hybrid):** full-screen `CopyFromScreen` (real taskbar, real live windows) with every DSH window rectangle repainted by the desktop layer (wallpaper + desktop icons captured from Progman), so there is no "DSH inside DSH" recursion. `captureMode: screen` restores the plain full-screen capture.
- Capture helper now auto-restarts with capped backoff (0.5s → 8s) instead of staying dead until DSH restarts.
- Panel raised to the top layer (it was being covered by the composer/taskbar) and moved above the input box by default; default size 420×262.
- Green dot: sticky anchor next to the header `···`, so a header re-render no longer throws it at the sidebar; still chat-view only.
- README states plainly that this is a mirror of the real desktop, not an isolated desktop: AI actions land on the real desktop, and windows hidden behind DSH are not visible in the panel.

## 0.1.0 (UI + composite-capture revision)

- Capture now composites the desktop BEHIND the DSH window via `PrintWindow` (wallpaper + all non-DSH top-level windows), instead of `CopyFromScreen` which produced a recursive "DSH inside DSH" image. `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` was rejected for cross-process use (`ERROR_ACCESS_DENIED`), so it is not used.
- Known capture limit: GPU-composited surfaces (some games/hardware video) may appear blank under `PrintWindow`.
- Known interaction limit: the DSH window still covers the physical screen, so clicks injected at physical coordinates land on DSH while it is foreground; the composite view is for seeing the desktop, not click-through operation of background windows.
- UI: removed the minimize button; toolbar is maximize (left) + close (right), transparent background, larger glyphs.
- UI: maximize is always available; the 33% ratio now gates only mouse interaction inside the panel (no blocking toast).
- UI: the green dot is anchored to the LEFT of the chat header "..." button, aligned with that row, and is shown only on the chat view.
- UI: panel z-index lowered so it stops covering unrelated DSH UI; resize handles enlarged and made reliably draggable.

## 0.1.0

- First release. Bundled host + web client under `@manbaout-08/dsh-virtual-desktop`.
- Loopback-only control plane: `status`, `frame`, `state`, `ai/toggle`, `interrupt`, `input`, `maximize`.
- Live JPEG frames from a local PowerShell `CopyFromScreen` helper; no WebRTC data plane in this version.
- Four-state panel (`floating` / `sidebar` / `minimized` / `maximized`) with drag, eight resize handles and the 33% area gate.
- Self-drawn sidebar green dot with deep-shadow-root panel-button probing and a visible fallback position.
- Input injection via PowerShell `SendInput` / `SetCursorPos`, with serial queue, generation-based Interrupt and an elevated-foreground guard.
- Standalone borderless fullscreen WinForms window, with an in-DSH fullscreen layer fallback.
- Two UI-control model tools registered: `vd_desktop_open` (bumps `openRequest`; client polls `/status` and raises the panel) and `vd_desktop_status`. Neither injects input, so S4 does not gate them.
- Mouse/keyboard injection tools are deferred; `aiEnabled` starts false and `/input` remains for human input under the S3 gate.
