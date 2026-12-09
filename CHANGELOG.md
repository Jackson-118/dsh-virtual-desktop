# Changelog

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
