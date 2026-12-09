# Changelog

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
