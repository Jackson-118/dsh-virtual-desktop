param(
    [string]$ApiBase = '',
    [int]$IntervalMs = 45,
    [switch]$NoMaximize
)

# Native viewer window for the second desktop.
#
# Two decisions here come straight from what was asked for:
#
#  1. "窗口全屏，不是无边框全屏" — this is an ordinary WinForms window: title bar,
#     minimize/maximize/close buttons, taskbar entry, opened in the Maximized
#     state. It behaves like any maximized program, not a borderless overlay.
#
#  2. The picture is whatever the host route /stream serves, which is the guest
#     session as soon as a sandbox/VM agent is attached. Every click, key and
#     shortcut is posted to the host, which runs it INSIDE the guest. This file
#     never calls SendInput, so the desktop the user is working on keeps its own
#     pointer and focus.
#
# stdout protocol: READY once the first frame is painted, CLOSED on exit,
# ERR:<message> on failure.

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ApiBase)) {
    [Console]::Out.WriteLine('ERR:no-api-base')
    [Console]::Out.Flush()
    exit 1
}

$BASE = $ApiBase.TrimEnd('/')
$STREAM_URL = $BASE + '/stream'
$CURSOR_URL = $BASE + '/guest/cursor'
$STATUS_URL = $BASE + '/status'
$INPUT_URL = $BASE + '/input'

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$src = @'
using System;
using System.Runtime.InteropServices;
public static class VdFsNative {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandleW(string name);
    [StructLayout(LayoutKind.Sequential)] public struct KBDLLHOOKSTRUCT {
        public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo;
    }
    public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
}
'@
Add-Type -TypeDefinition $src

# -------------------------------------------------------------- key naming

$KEY_NAMES = @{}
$KEY_NAMES['LWin'] = 'win'; $KEY_NAMES['RWin'] = 'win'
$KEY_NAMES['ControlKey'] = 'ctrl'; $KEY_NAMES['ShiftKey'] = 'shift'; $KEY_NAMES['Menu'] = 'alt'
$KEY_NAMES['Return'] = 'enter'; $KEY_NAMES['Escape'] = 'esc'; $KEY_NAMES['Tab'] = 'tab'
$KEY_NAMES['Space'] = 'space'; $KEY_NAMES['Back'] = 'backspace'; $KEY_NAMES['Delete'] = 'delete'
$KEY_NAMES['Insert'] = 'insert'; $KEY_NAMES['Home'] = 'home'; $KEY_NAMES['End'] = 'end'
$KEY_NAMES['PageUp'] = 'pageup'; $KEY_NAMES['PageDown'] = 'pagedown'
$KEY_NAMES['Up'] = 'up'; $KEY_NAMES['Down'] = 'down'; $KEY_NAMES['Left'] = 'left'; $KEY_NAMES['Right'] = 'right'
$KEY_NAMES['Apps'] = 'menu'; $KEY_NAMES['Snapshot'] = 'printscreen'
$KEY_NAMES['Capital'] = ''; $KEY_NAMES['NumLock'] = ''
1..12 | ForEach-Object { $KEY_NAMES['F' + $_] = 'f' + $_ }

function Get-KeyWord($keyData) {
    $name = [string]$keyData
    if ($KEY_NAMES.ContainsKey($name)) { return [string]$KEY_NAMES[$name] }
    if ($name.StartsWith('Key') -and $name.Length -eq 4) { return $name.Substring(3).ToLowerInvariant() }
    if ($name.StartsWith('D') -and $name.Length -eq 2 -and $name[1] -ge '0' -and $name[1] -le '9') {
        return $name.Substring(1)
    }
    return ''
}

# ------------------------------------------------------------ api plumbing
#
# A loopback POST costs a couple of milliseconds, but doing one per mouse move
# on the UI thread would still show up as stutter, so input is drained by a
# worker runspace and the UI only ever enqueues.

$script:apiQueue = New-Object System.Collections.Concurrent.ConcurrentQueue[string]
$script:apiThread = $null

function Post-InputJson([string]$json) {
    try {
        Add-Content -LiteralPath (Join-Path $env:TEMP 'vd-fs-events.log') -Encoding UTF8 `
            -Value ((Get-Date).ToString('HH:mm:ss.fff') + ' send ' + $json)
    } catch { }
    # Posting inline instead of through the worker runspace: the queue's worker
    # never drained (clicks were enqueued and silently dropped), and a loopback
    # POST costs a few milliseconds — far cheaper than an input path that lies.
    [void](Invoke-ApiPostRaw $INPUT_URL $json)
}

function Invoke-ApiPostRaw([string]$url, [string]$json) {
    try {
        $req = [System.Net.WebRequest]::Create($url)
        $req.Method = 'POST'
        $req.ContentType = 'application/json'
        # No proxy: a machine-wide proxy turns a loopback POST into a failed
        # outbound request, which is silent unless asked.
        try { $req.Proxy = $null } catch { }
        $req.Timeout = 2500
        $req.ReadWriteTimeout = 2500
        $req.KeepAlive = $false
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
        $req.ContentLength = $bytes.Length
        $st = $req.GetRequestStream()
        try { $st.Write($bytes, 0, $bytes.Length) } finally { $st.Close() }
        $resp = $req.GetResponse()
        try { $resp.Close() } catch { }
        return $true
    } catch {
        try {
            Add-Content -LiteralPath (Join-Path $env:TEMP 'vd-fs-events.log') -Encoding UTF8 `
                -Value ((Get-Date).ToString('HH:mm:ss.fff') + ' post-failed ' + $_.Exception.Message)
        } catch { }
        return $false
    }
}

function Get-JsonAt([string]$url) {
    try {
        $req = [System.Net.WebRequest]::Create($url)
        $req.Method = 'GET'
        $req.Timeout = 2000
        $req.ReadWriteTimeout = 2000
        $req.KeepAlive = $false
        $resp = $req.GetResponse()
        try {
            $sr = New-Object System.IO.StreamReader($resp.GetResponseStream())
            $txt = $sr.ReadToEnd()
            $sr.Close()
        } finally { $resp.Close() }
        return ($txt | ConvertFrom-Json)
    } catch { return $null }
}

# ---------------------------------------------------------- MJPEG reader
#
# Runs on its own thread. Boundaries are parsed off the raw stream (never a
# StreamReader over the whole body, which would block until the socket closes)
# and each JPEG is read as an exact byte count. Only the newest frame is kept:
# queueing history would just add latency to a live view.

$script:frameQueue = New-Object System.Collections.Concurrent.ConcurrentQueue[object]
$script:readerState = @{ up = $false; stop = $false; error = 'init' }
$script:framePs = $null
$script:frameRs = $null

$frameLoop = {
    $q = $FRAME_QUEUE
    $state = $READER_STATE
    try {
        while (-not $state.stop) {
            $req = [System.Net.WebRequest]::Create($STREAM_URL2)
            $req.Method = 'GET'
            $req.Timeout = 15000
            $req.ReadWriteTimeout = 15000
            $req.KeepAlive = $false
            $resp = $req.GetResponse()
            $rs = $resp.GetResponseStream()
            $state.up = $true
            $state.error = ''
            $lineBuf = New-Object System.Text.StringBuilder
            $wantLen = 0
            $curLen = 0
            $declaredLen = 0
            $awaitBlank = $false
            $pending = New-Object byte[] 0
            while (-not $state.stop) {
                $b = $rs.ReadByte()
                if ($b -lt 0) { break }
                if ($curLen -lt $wantLen) {
                    if ($pending.Length -lt $wantLen) { $pending = New-Object byte[] $wantLen }
                    $pending[$curLen] = [byte]$b
                    $curLen++
                    if ($curLen -eq $wantLen) {
                        $copy = New-Object byte[] $wantLen
                        [Array]::Copy($pending, $copy, $wantLen)
                        [void]$q.Enqueue($copy)
                        while ($q.Count -gt 2) {
                            $old = $null
                            [void]$q.TryDequeue([ref]$old)
                        }
                        $wantLen = 0; $curLen = 0
                    }
                    continue
                }
                if ($b -eq 10) {
                    $line = $lineBuf.ToString().Trim()
                    [void]$lineBuf.Clear()
                    if ($awaitBlank) {
                        # The CRLF that separates headers from the body is not
                        # picture data: reading N bytes from the wrong offset
                        # shifted every frame by two bytes and made GDI+ reject it.
                        if ($line -eq '') {
                            $wantLen = $declaredLen
                            $curLen = 0
                            $awaitBlank = $false
                        }
                    } elseif ($line -match 'Content-Length:\s*(\d+)') {
                        $declaredLen = [int]$Matches[1]
                        if ($declaredLen -gt 0 -and $declaredLen -le 33554432) {
                            $awaitBlank = $true
                        }
                    }
                } elseif ($b -ne 13) {
                    [void]$lineBuf.Append([char]$b)
                }
            }
            $state.up = $false
            try { $rs.Close() } catch { }
            try { $resp.Close() } catch { }
            if (-not $state.stop) { $state.error = 'stream-ended, retrying' }
            Start-Sleep -Milliseconds 700
        }
    } catch {
        $state.up = $false
        $state.error = $_.Exception.Message
    }
}

try {
    # A dedicated runspace, not a raw Thread: PowerShell ScriptBlocks are bound to
    # their runspace and touching the pipeline from a hand-made thread deadlocks or
    # loses scope, which is what an earlier revision of this file did.
    $script:frameRs = [RunspaceFactory]::CreateRunspace()
    $script:frameRs.ApartmentState = 'MTA'
    $script:frameRs.ThreadOptions = 'ReuseThread'
    $script:frameRs.Open()
    $script:frameRs.SessionStateProxy.SetVariable('FRAME_QUEUE', $script:frameQueue)
    $script:frameRs.SessionStateProxy.SetVariable('READER_STATE', $script:readerState)
    $script:frameRs.SessionStateProxy.SetVariable('STREAM_URL2', $STREAM_URL)
    $script:framePs = [PowerShell]::Create()
    $script:framePs.Runspace = $script:frameRs
    [void]$script:framePs.AddScript($frameLoop).BeginInvoke()
} catch {
    $script:readerState.error = 'reader-spawn-failed: ' + $_.Exception.Message
}

$form = $null
$picture = $null

try {
    [void][VdFsNative]::SetProcessDPIAware()

    $form = New-Object System.Windows.Forms.Form
    $form.Text = '第二桌面 · Virtual Desktop'
    $form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::Sizable
    $form.MaximizeBox = $true
    $form.MinimizeBox = $true
    $form.ShowInTaskbar = $true
    $form.KeyPreview = $true
    $form.StartPosition = [System.Windows.Forms.FormStartPosition]::CenterScreen
    $form.Size = New-Object System.Drawing.Size(1280, 800)
    if (-not $NoMaximize) { $form.WindowState = [System.Windows.Forms.FormWindowState]::Maximized }
    $form.BackColor = [System.Drawing.Color]::FromArgb(14, 16, 20)

    # A maximized window keeps its title bar. The old code switched to a
    # borderless top-most takeover on every maximize, which is exactly what the
    # user rejected: "最大化全屏，有上边框". Maximizing is now plain Windows
    # maximizing, with the system border, caption and taskbar button intact.
    $script:immersive = $false
    $script:savedBounds = $null
    $script:savedBorder = $null

    function Set-Immersive([bool]$on) {
        # Kept as a named no-op so any leftover call site cannot resurrect the
        # borderless takeover. Maximizing must stay a normal titled window.
        return
    }

    $picture = New-Object System.Windows.Forms.PictureBox
    $picture.Dock = [System.Windows.Forms.DockStyle]::Fill
    $picture.SizeMode = [System.Windows.Forms.PictureBoxSizeMode]::Zoom
    $form.Controls.Add($picture)

    $statusStrip = New-Object System.Windows.Forms.StatusStrip
    $statusLabel = New-Object System.Windows.Forms.ToolStripStatusLabel
    $statusLabel.Text = '连接中…'
    [void]$statusStrip.Items.Add($statusLabel)
    [void]$form.Controls.Add($statusStrip)

    $form.Add_Resize({
        if ($form.WindowState -eq [System.Windows.Forms.FormWindowState]::Maximized -and -not $script:immersive) {
            Set-Immersive $true
        }
    })

    $script:guestLive = $false
    $script:desk2Live = $false
    $script:cursorData = $null
    $script:lastStatusTick = 0
    $script:lastCursorTick = 0
    $script:lastFrameTick = 0
    $script:displayBmp = $null
    $script:ready = $false
    $script:active = $false
    $script:heldModifiers = New-Object System.Collections.Generic.List[string]
    $script:winHeldRemote = $false
    $script:physCursorHidden = $false
    $script:lastMoveTick = 0
    $script:hookHandle = [IntPtr]::Zero
    $script:hookRef = $null

    function Draw-GuestPointer([System.Drawing.Graphics]$g, [double]$px, [double]$py, [bool]$pressed) {
        $pts = @(
            (New-Object System.Drawing.PointF([single]$px, [single]$py)),
            (New-Object System.Drawing.PointF([single]($px + 14), [single]($py + 6.5))),
            (New-Object System.Drawing.PointF([single]($px + 6.5), [single]($py + 8.5))),
            (New-Object System.Drawing.PointF([single]($px + 11), [single]($py + 18))),
            (New-Object System.Drawing.PointF([single]($px + 7.5), [single]($py + 19.5))),
            (New-Object System.Drawing.PointF([single]($px + 4), [single]($py + 10.5))),
            (New-Object System.Drawing.PointF([single]$px, [single]($py + 16)))
        )
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        if ($pressed) {
            [void]$g.FillPolygon([System.Drawing.Brushes]::Khaki, $pts)
        } else {
            [void]$g.FillPolygon([System.Drawing.Brushes]::White, $pts)
        }
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(235, 10, 12, 16), 1.4)
        [void]$g.DrawPolygon($pen, $pts)
        $pen.Dispose()
    }

    # ---------------------------------------------------------- input pump

    $apiLoop = {
        $q = $API_QUEUE
        $url = $API_URL
        while ($true) {
            $json = ''
            if ($q.TryDequeue([ref]$json)) {
                if ($json -eq 'QUIT') { break }
                try {
                    $req = [System.Net.WebRequest]::Create($url)
                    $req.Method = 'POST'
                    $req.ContentType = 'application/json'
                    $req.Timeout = 2500
                    $req.ReadWriteTimeout = 2500
                    $req.KeepAlive = $false
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
                    $req.ContentLength = $bytes.Length
                    $st = $req.GetRequestStream()
                    try { $st.Write($bytes, 0, $bytes.Length) } finally { $st.Close() }
                    $resp = $req.GetResponse()
                    try { $resp.Close() } catch { }
                } catch {
                    try {
                        Add-Content -LiteralPath (Join-Path $env:TEMP 'vd-fs-events.log') -Encoding UTF8 `
                            -Value ((Get-Date).ToString('HH:mm:ss.fff') + ' post-failed ' + $_.Exception.Message)
                    } catch { }
                }
            } else {
                Start-Sleep -Milliseconds 4
            }
        }
    }
    try {
        $script:apiRs = [RunspaceFactory]::CreateRunspace()
        $script:apiRs.ApartmentState = 'MTA'
        $script:apiRs.ThreadOptions = 'ReuseThread'
        $script:apiRs.Open()
        $script:apiRs.SessionStateProxy.SetVariable('API_QUEUE', $script:apiQueue)
        $script:apiRs.SessionStateProxy.SetVariable('API_URL', $INPUT_URL)
        $script:apiPs = [PowerShell]::Create()
        $script:apiPs.Runspace = $script:apiRs
        [void]$script.apiPs.AddScript($apiLoop).BeginInvoke()
    } catch { }

    # ------------------------------------------------------------- painting

    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = [Math]::Max(30, $IntervalMs)

    $timer.Add_Tick({
        try {
            $best = $null
            $item = $null
            while ($script:frameQueue.TryDequeue([ref]$item)) { $best = $item }
            if ($best -ne $null) {
                $pw = $picture.ClientSize.Width
                $ph = $picture.ClientSize.Height
                if ($pw -gt 3 -and $ph -gt 3) {
                    $ms = New-Object System.IO.MemoryStream(,[byte[]]$best)
                    $shot = [System.Drawing.Image]::FromStream($ms)
                    # Letterbox instead of stretch: 1520x823 into a 16:9 window was
                    # squashed vertically, and the taskbar row ended up outside the
                    # visible picture. Keep the source aspect, centre it, paint the
                    # bars black, and remember the drawn rectangle for input.
                    $sw = [double]$shot.Width
                    $sh = [double]$shot.Height
                    $scale = [Math]::Min($pw / $sw, $ph / $sh)
                    $dw = $sw * $scale
                    $dh = $sh * $scale
                    $ox = ($pw - $dw) / 2.0
                    $oy = ($ph - $dh) / 2.0
                    $script:frameW = $sw
                    $script:frameH = $sh
                    $script:drawX = $ox
                    $script:drawY = $oy
                    $script:drawW = $dw
                    $script:drawH = $dh
                    $out = New-Object System.Drawing.Bitmap($pw, $ph)
                    $og = [System.Drawing.Graphics]::FromImage($out)
                    $og.Clear([System.Drawing.Color]::Black)
                    $og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    [void]$og.DrawImage($shot, [single]$ox, [single]$oy, [single]$dw, [single]$dh)
                    $shot.Dispose()
                    $ms.Dispose()
                    if ($script:guestLive -and $script:cursorData -ne $null -and $script:cursorData.visible) {
                        Draw-GuestPointer $og ($ox + $script:cursorData.x * $dw) ($oy + $script:cursorData.y * $dh) ([bool]$script:cursorData.down)
                    }
                    $og.Dispose()
                    $previous = $script:displayBmp
                    $script:displayBmp = $out
                    $picture.Image = $out
                    if ($previous -ne $null) { $previous.Dispose() }
                    $script:lastFrameTick = [Environment]::TickCount
                    if (-not $script:ready) {
                        $script:ready = $true
                        [Console]::Out.WriteLine('READY')
                        [Console]::Out.Flush()
                    }
                }
            }

            $tick = [Environment]::TickCount
            if ($tick - $script:lastStatusTick -gt 1500) {
                $script:lastStatusTick = $tick
                $statusJson = Get-JsonAt $STATUS_URL
                $liveNow = ($statusJson -ne $null -and ($statusJson.source -eq 'guest' -or $statusJson.guest.live -eq $true))
                $desk2Now = ($statusJson -ne $null -and $statusJson.secondDesktop -ne $null -and $statusJson.secondDesktop.active -eq $true)
                $script:desk2Live = $desk2Now
                if ($liveNow -ne $script:guestLive) {
                    $script:guestLive = $liveNow
                    # Cursors::Hide() only suppresses the arrow while no mouse move
                    # follows, and Windows restores it on the next move, which is how
                    # two pointers ended up on screen at once. Assigning None to the
                    # picture is absolute: the arrow simply does not exist over the
                    # second desktop, leaving only the one drawn from guest events.
                    # Only a remote session hides the local arrow. On a real second
                    # display the user is aiming at their own screen through a
                    # window, so the arrow has to stay — hiding it left them
                    # clicking blind and made the pointer "disappear".
                    if ($liveNow -and -not $desk2Now) {
                        $picture.Cursor = [System.Windows.Forms.Cursors]::None
                        if ($script:physCursorHidden) { [System.Windows.Forms.Cursor]::Show(); $script:physCursorHidden = $false }
                    } else {
                        $picture.Cursor = [System.Windows.Forms.Cursors]::Default
                    }
                }
                $label = '本机镜像（未接入第二桌面）'
                if ($desk2Now) { $label = '桌面 2 · 真实（点击/拖动只落在桌面 2）' }
                $fpsTxt = ''
                if ($statusJson -ne $null -and $statusJson.guest -ne $null) {
                    $fpsTxt = ' · ' + $statusJson.guest.fps + 'fps'
                    if ($liveNow) { $label = '第二桌面' + $fpsTxt + ' · 所有输入只作用于隔离会话' }
                }
                if (-not $script:readerState.up) { $label = '等待画面：' + $script:readerState.error }
                $statusLabel.Text = $label
            }

            if ($script:guestLive -and $tick - $script:lastCursorTick -gt 90) {
                $script:lastCursorTick = $tick
                $cursorJson = Get-JsonAt $CURSOR_URL
                if ($cursorJson -ne $null -and $cursorJson.connected -eq $true) { $script:cursorData = $cursorJson }
            }
        } catch {
            [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
            [Console]::Out.Flush()
        }
    })

    # -------------------------------------------------------------- pointer

    function Get-Frac($pt) {
        $fw = $picture.ClientSize.Width
        $fh = $picture.ClientSize.Height
        if ($fw -lt 2) { $fw = 2 }
        if ($fh -lt 2) { $fh = 2 }
        # The picture is letterboxed inside the control, so the guest rectangle is
        # not the control rectangle. Map through the rect the painter stored.
        $dw = $script:drawW
        $dh = $script:drawH
        $ox = $script:drawX
        $oy = $script:drawY
        if ($dw -eq $null -or $dh -eq $null -or $dw -lt 2 -or $dh -lt 2) {
            $dw = $fw
            $dh = $fh
            $ox = 0.0
            $oy = 0.0
        }
        $x = ($pt.X - $ox) / $dw
        $y = ($pt.Y - $oy) / $dh
        # A press in the letterbox bars has no pixel of desktop 2 under it. Clamping
        # it to the edge used to land on the far side of that screen's taskbar — the
        # "show desktop" corner — and collapsed the whole session. Drop it instead.
        if ($x -lt 0 -or $x -gt 1 -or $y -lt 0 -or $y -gt 1) { return $null }
        return , @($x, $y)
    }

    # `$this.Location` inside a mouse handler is where the control sits, not where
    # the pointer is — using it sent every click to 0,0 (the top-left corner), which
    # is why nothing in the maximized window could be clicked.
    function Get-CursorFrac {
        $pt = $picture.PointToClient([System.Windows.Forms.Cursor]::Position)
        return Get-Frac $pt
    }

    # Hover must never travel. This window shows another screen, but there is only
    # one system pointer in the session: posting a move on every mouse-move pulled
    # the user's arrow out of this window and onto the second screen, which is the
    # "my mouse became another mouse" they described. Moves are only forwarded
    # while a drag is actually in progress.
    $script:press = $null
    $picture.Add_MouseMove({
        if ($script:press -ne $null -and -not $script:press.dragging) {
            $dx = [System.Windows.Forms.Cursor]::Position.X - $script:press.x
            $dy = [System.Windows.Forms.Cursor]::Position.Y - $script:press.y
            if ([Math]::Sqrt($dx * $dx + $dy * $dy) -lt 6) { return }
            # Past the threshold this is a drag: press at the origin, then the
            # moves below carry it. Posted, so the system pointer never leaves
            # the user's own screen.
            $script:press.dragging = $true
            Post-InputJson ('{"type":"post","source":"human","action":"down","x":' + ('{0:0.0000}' -f $script:press.fx) + ',"y":' + ('{0:0.0000}' -f $script:press.fy) + '}')
        }
        if ($script:press -eq $null -or -not $script:press.dragging) { return }
        $mt = [Environment]::TickCount
        if ($mt - $script:lastMoveTick -lt 33) { return }
        $script:lastMoveTick = $mt
        $f = Get-CursorFrac
        if ($f -eq $null) { return }
        Post-InputJson ('{"type":"post","source":"human","action":"move","x":' + ('{0:0.0000}' -f $f[0]) + ',"y":' + ('{0:0.0000}' -f $f[1]) + '}')
    })
    $picture.Add_MouseDown({
        $btn = 'left'
        if ([string]$this.Button -eq 'Right') { $btn = 'right' }
        if ([string]$this.Button -eq 'Middle') { $btn = 'middle' }
        $f = Get-CursorFrac
        if ($f -eq $null) { return }
        # A tap becomes one atomic click inside the agent; the button is only held
        # down here once the pointer actually travels, i.e. when it is a drag.
        $script:press = @{ x = [System.Windows.Forms.Cursor]::Position.X; y = [System.Windows.Forms.Cursor]::Position.Y; dragging = $false; fx = $f[0]; fy = $f[1]; btn = $btn }
    })
    $picture.Add_MouseUp({
        $f = Get-CursorFrac
        if ($f -eq $null) { return }
        $held = $script:press
        $script:press = $null
        if ($held -ne $null -and -not $held.dragging) {
            # Right button goes out as `rclick`, which posts WM_RBUTTONDOWN/UP at
            # the same point: the context menu opens where the user aimed and the
            # pointer stays theirs. Sending plain "click" here made every right
            # click a left click, so 刷新 / 新建 never appeared.
            $act = 'click'
            if ($held.btn -eq 'right') { $act = 'rclick' }
            Post-InputJson ('{"type":"post","source":"human","action":"' + $act + '","x":' + ('{0:0.0000}' -f $f[0]) + ',"y":' + ('{0:0.0000}' -f $f[1]) + '}')
            return
        }
        Post-InputJson ('{"type":"post","source":"human","action":"up","x":' + ('{0:0.0000}' -f $f[0]) + ',"y":' + ('{0:0.0000}' -f $f[1]) + '}')
    })
    $picture.Add_MouseWheel({
        $f = Get-CursorFrac
        if ($f -eq $null) { return }
        $delta = 0 - [int]$this.Delta
        Post-InputJson ('{"type":"post","source":"human","action":"wheel","x":' + ('{0:0.0000}' -f $f[0]) + ',"y":' + ('{0:0.0000}' -f $f[1]) + ',"delta":' + $delta + '}')
    })

    # ------------------------------------------------------------- keyboard

    $form.Add_KeyDown({
        if (-not ($script:guestLive -or $script:desk2Live)) { return }
        $codeName = [string]$this.KeyCode
        if ($codeName -eq 'F11') {
            Set-Immersive (-not $script:immersive)
            return
        }
        if ($codeName -eq 'LWin' -or $codeName -eq 'RWin') {
            # VK_LWIN belongs to the session's own shell: injecting it opened the
            # Start menu on the user's desktop, not on desktop 2. Pressing the
            # Start button that lives on desktop 2's taskbar opens the same menu
            # over there, and the atomic click leaves the user's pointer alone.
            if ($script:desk2Live -and -not $script:guestLive) {
                # Posted, not injected: `click` used to move the system pointer to
                # desktop 2 for a frame, which is the flicker the user saw. The
                # Start button on desktop 2's taskbar is where the menu belongs.
                Post-InputJson '{"type":"post","source":"human","action":"click","x":0.365,"y":0.985}'
            }
            return
        }
        $word = Get-KeyWord $this.KeyCode
        if ($word -eq '') { return }
        if ($word -eq 'ctrl' -or $word -eq 'shift' -or $word -eq 'alt') {
            if (-not $script:heldModifiers.Contains($word)) { [void]$script:heldModifiers.Add($word) }
            return
        }
        if ($script:desk2Live -and -not $script:guestLive) {
            # desktop 2 accepts one key at a time (WM_KEYDOWN to the focused
            # window). Printable characters are left to KeyPress, which turns them
            # into WM_CHAR — sending both would type everything twice.
            if ($word -notin @('enter', 'esc', 'tab', 'back', 'delete', 'up', 'down', 'left', 'right', 'home', 'end', 'f5')) { return }
            Post-InputJson ('{"type":"key","source":"human","key":"' + $word + '"}')
            return
        }
        $parts = @()
        foreach ($m in $script:heldModifiers) { $parts += '"' + $m + '"' }
        $parts += '"' + $word + '"'
        Post-InputJson ('{"type":"key","source":"human","keys":[' + ($parts -join ',') + ']}')
    })

    # Printable characters travel as text: the target window converts them with
    # WM_CHAR, which is also the only way to get case and punctuation right.
    $form.Add_KeyPress({
        if (-not ($script:desk2Live -and -not $script:guestLive)) { return }
        $ch = $this.KeyChar
        if ([int]$ch -lt 32) { return }
        $text = [string]$ch
        if ($text -eq '"') { $text = '\"' }
        Post-InputJson ('{"type":"key","source":"human","text":"' + $text + '"}')
    })

    $form.Add_KeyUp({
        $word = Get-KeyWord $this.KeyCode
        if ($word -eq '') { return }
        [void]$script:heldModifiers.Remove($word)
    })

    # ------------------------------------------ low-level Win-key forwarder
    #
    # Win+D, Win+E, Win+Tab and friends are eaten by the shell before any window
    # gets them, so KeyDown alone can never forward them. WH_KEYBOARD_LL on this
    # UI thread sees them first: while this window is active the event is
    # swallowed locally (no host Start menu, no Snap) and the same key is pressed
    # inside the guest instead, held down until the physical key is released.
    # Deactivating the window restores normal host behaviour.

    $hookBlock = {
        param([int]$nCode, [IntPtr]$wParam, [IntPtr]$lParam)
        if ($nCode -ge 0 -and $script:active -and ($script:guestLive -or $script:desk2Live)) {
            $info = [System.Runtime.InteropServices.Marshal]::PtrToStructure($lParam, [type][VdFsNative+KBDLLHOOKSTRUCT])
            $vk = [int]$info.vkCode
            if ($vk -eq 91 -or $vk -eq 92) {
                # Desktop 2 has no Start menu of its own: the shell surfaces exist
                # once per session and can only open on the desktop in front. So
                # the key is swallowed here instead of lighting up desktop 1.
                if ($script:desk2Live -and -not $script:guestLive) { return [IntPtr]1 }
                $msgKind = [int]$wParam
                if ($msgKind -eq 256 -or $msgKind -eq 260) {
                    if (-not $script:winHeldRemote) {
                        [void](Invoke-ApiPostRaw $INPUT_URL '{"type":"key","source":"human","keys":["win"],"hold":true,"down":true}')
                        $script:winHeldRemote = $true
                    }
                } elseif ($msgKind -eq 257 -or $msgKind -eq 261) {
                    if ($script:winHeldRemote) {
                        [void](Invoke-ApiPostRaw $INPUT_URL '{"type":"key","source":"human","keys":["win"],"hold":true,"down":false}')
                        $script:winHeldRemote = $false
                    }
                }
                return [IntPtr]1
            }
        }
        return [VdFsNative]::CallNextHookEx($script:hookHandle, $nCode, $wParam, $lParam)
    }

    $form.Add_Activated({
        $script:active = $true
        if ($script:hookHandle -eq [IntPtr]::Zero) {
            try {
                if ($script:hookRef -eq $null) { $script:hookRef = [VdFsNative+HookProc]$hookBlock }
                $modName = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.ModuleName
                $mod = [VdFsNative]::GetModuleHandleW($modName)
                $script:hookHandle = [VdFsNative]::SetWindowsHookExW(13, $script:hookRef, $mod, 0)
            } catch {
                [Console]::Out.WriteLine('ERR:hook: ' + $_.Exception.Message)
                [Console]::Out.Flush()
            }
        }
    })
    $form.Add_Deactivate({
        $script:active = $false
        if ($script:winHeldRemote) {
            Post-InputJson '{"type":"key","source":"human","keys":["win"],"hold":true,"down":false}'
            $script:winHeldRemote = $false
        }
        foreach ($m in @($script:heldModifiers)) {
            Post-InputJson ('{"type":"key","source":"human","keys":["' + $m + '"],"hold":true,"down":false}')
        }
        $script:heldModifiers.Clear()
    })

    $form.Add_FormClosed({
        try {
            $timer.Stop()
            $script:readerState.stop = $true
            Post-InputJson 'QUIT'
            Start-Sleep -Milliseconds 150
            try { if ($script:framePs) { $script:framePs.Stop(); $script:framePs.Dispose() } } catch { }
            try { if ($script:frameRs) { $script:frameRs.Dispose() } } catch { }
            try { if ($script:apiPs) { $script:apiPs.Stop(); $script:apiPs.Dispose() } } catch { }
            try { if ($script:apiRs) { $script:apiRs.Dispose() } } catch { }
            if ($script:hookHandle -ne [IntPtr]::Zero) { [void][VdFsNative]::UnhookWindowsHookEx($script:hookHandle) }
            if ($script:physCursorHidden) { [System.Windows.Forms.Cursor]::Show() }
            [Console]::Out.WriteLine('CLOSED')
            [Console]::Out.Flush()
        } catch { }
    })

    [Console]::Out.WriteLine('READY')
    [Console]::Out.Flush()
    $timer.Start()
    [void]$form.Show()
    # A plain maximized window does not steal the foreground on its own: without
    # this it opened behind the browser and looked like "最大化没反应". The
    # TopMost on/off pair raises it once without pinning it above everything.
    $form.Activate()
    $form.TopMost = $true
    $form.TopMost = $false
    [void]$form.Focus()
    [System.Windows.Forms.Application]::DoEvents()
    [System.Windows.Forms.Application]::Run($form)
} catch {
    [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
    [Console]::Out.Flush()
    try { $form.Close() } catch { }
    exit 1
}
