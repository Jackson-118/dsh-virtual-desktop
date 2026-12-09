# Changelog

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
