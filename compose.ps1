param(
    [int]$IntervalMs = 200,
    [int]$Quality = 78,
    [int]$Width = 0,
    [int]$Height = 0,
    [string]$StateFile = "$env:TEMP\dsh-vd-compose\state.json",
    [int]$Frames = 0,
    [string]$DesktopName = ''
)

# Second-desktop compositor (real-layout edition).
#
# The windows listed in state.json live on the REAL Windows desktop 2 (moved
# there with IVirtualDesktopManagerInternal.MoveViewToDesktop). DWM never
# composites an inactive desktop, so every window is asked to paint itself
# (PrintWindow) and is pasted back AT ITS REAL SCREEN POSITION AND SIZE, over the
# real wallpaper. No fake taskbar, no fake cursor, no title text: the frame is
# supposed to look like desktop 2 does, not like a mock-up of it.
#
# layout.json is written next to state.json on every frame so the HTTP layer can
# turn a click in the panel into a click inside the right window.

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$native = @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class VdCompose {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr OpenDesktop(string name, int flags, bool inherit, uint access);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr CreateDesktop(string name, IntPtr dev, IntPtr devmode, int flags, uint access, IntPtr sa);
    [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll")] public static extern bool EnumDesktopWindows(IntPtr desk, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO info, uint cb, uint flags);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);

    public static IntPtr FindClass(string cls) {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l) {
            StringBuilder sb = new StringBuilder(120); GetClassName(h, sb, 120);
            if (sb.ToString() == cls) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
    public static IntPtr FindChildOf(IntPtr parent, string cls) {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(parent, delegate(IntPtr h, IntPtr l) {
            StringBuilder sb = new StringBuilder(120); GetClassName(h, sb, 120);
            if (sb.ToString() == cls) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
    // The desktop icon view. Normally a child of Progman; with a slideshow
    // wallpaper it moves under a WorkerW, so both places are tried.
    public static IntPtr FindIconView() {
        IntPtr def = FindChildOf(FindClass("Progman"), "SHELLDLL_DefView");
        if (def != IntPtr.Zero) return FindChildOf(def, "SysListView32");
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l) {
            IntPtr d = FindChildOf(h, "SHELLDLL_DefView");
            if (d != IntPtr.Zero) {
                IntPtr lv = FindChildOf(d, "SysListView32");
                if (lv != IntPtr.Zero) { found = lv; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@
Add-Type -TypeDefinition $native

try { [System.Windows.Forms.Application]::SetHighDpiMode('PerMonitorV2') | Out-Null } catch { }
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$sw = $screen.Width
$sh = $screen.Height

# 1:1 with the monitor unless the caller asks for something else. The frame used
# to be a fixed 1280x720, and a maximized viewer had to stretch it — that is the
# "太糊了" the user saw.
if ($Width -le 0) { $Width = $sw }
if ($Height -le 0) { $Height = $sh }

[Console]::Out.WriteLine('SIZE:' + $Width + ' ' + $Height + ' 1')
[Console]::Out.WriteLine('MODE:compose')
[Console]::Out.Flush()

$jpegCodec = $null
foreach ($c in [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders()) {
    if ($c.MimeType -eq 'image/jpeg') { $jpegCodec = $c; break }
}
$encParams = New-Object System.Drawing.Imaging.EncoderParameters(1)
$encParams.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]$Quality)

$wallPath = $null
try {
    $wallPath = (Get-ItemProperty 'HKCU:\Control Panel\Desktop' -Name WallPaper -ErrorAction SilentlyContinue).WallPaper
} catch { }
$wall = $null
foreach ($cand in @($wallPath, "$env:APPDATA\Microsoft\Windows\Themes\TranscodedWallpaper")) {
    if ($wall -eq $null -and $cand -and (Test-Path -LiteralPath $cand)) {
        try { $wall = [System.Drawing.Image]::FromFile($cand) } catch { $wall = $null }
    }
}

# Uniform scale so the whole screen fits the panel canvas; the leftover band is
# filled with the wallpaper edge colour, like a letterboxed monitor.
$s = [Math]::Min($Width / $sw, $Height / $sh)
$dw = [int]($sw * $s)
$dh = [int]($sh * $s)
$ox = [int](($Width - $dw) / 2)
$oy = [int](($Height - $dh) / 2)

$stateDir = Split-Path -Parent $StateFile
$layoutFile = Join-Path $stateDir 'layout.json'
$tmpLayout = "$layoutFile.tmp"

$penEdge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(70, 0, 0, 0)), 1
$bShadow = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(90, 0, 0, 0))
$clockFont = New-Object System.Drawing.Font('Segoe UI', 11, [System.Drawing.FontStyle]::Regular)
$script:iconCache = @{}


# --- shell layers ----------------------------------------------------------
# Desktop 2 shares the shell with desktop 1: same icon view, same taskbar. DWM
# will not paint either of them for an inactive desktop, but both are ordinary
# windows that answer PrintWindow, so they are captured on a slow cadence and
# composited like everything else. Icons come back on a black field, which is
# keyed out with a colour key so the wallpaper shows through.
function Get-Layer([IntPtr]$hwnd) {
    if ($hwnd -eq [IntPtr]::Zero) { return $null }
    $r = New-Object VdCompose+RECT
    [void][VdCompose]::GetWindowRect($hwnd, [ref]$r)
    $w = $r.R - $r.L
    $h = $r.B - $r.T
    if ($w -lt 16 -or $h -lt 16) { return $null }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $sg = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $sg.GetHdc()
    try { [void][VdCompose]::PrintWindow($hwnd, $hdc, 2) } catch { }
    $sg.ReleaseHdc($hdc)
    $sg.Dispose()
    return [pscustomobject]@{ bmp = $bmp; x = $r.L; y = $r.T; w = $w; h = $h }
}

$iconsLayer = $null
$iconsAt = [DateTime]::MinValue
$trayLayer = $null
$trayAt = [DateTime]::MinValue
$keyAttr = New-Object System.Drawing.Imaging.ImageAttributes
$keyAttr.SetColorKey([System.Drawing.Color]::FromArgb(0, 0, 0), [System.Drawing.Color]::FromArgb(18, 18, 18))

# --- icon column for the detached desktop ----------------------------------
# The real desktop has no shell on a CreateDesktop object, so nothing draws
# shortcuts there. These are the user's OWN shortcuts, read from the two Desktop
# folders and rendered in the same left-hand column Windows uses; double-clicking
# one starts that shortcut inside the detached desktop (deskobj-run.ps1 resolves
# the .lnk). Nothing here is invented: each item is a real file on disk.
$script:iconItems = @()
$script:iconBitmaps = @{}
$script:iconsBuiltAt = [DateTime]::MinValue
$iconLabelFont = New-Object System.Drawing.Font('Microsoft YaHei UI', 8.5)
$iconTextBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
$iconShadowBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(170, 0, 0, 0))
$iconFormat = New-Object System.Drawing.StringFormat
$iconFormat.Alignment = [System.Drawing.StringAlignment]::Center
$iconFormat.LineAlignment = [System.Drawing.StringAlignment]::Near
$iconFormat.Trimming = [System.Drawing.StringTrimming]::EllipsisCharacter

function Get-ShellIcon([string]$path) {
    try {
        $info = New-Object VdCompose+SHFILEINFO
        $size = [System.Runtime.InteropServices.Marshal]::SizeOf([type][VdCompose+SHFILEINFO])
        $ok = [VdCompose]::SHGetFileInfo($path, 0, [ref]$info, [uint32]$size, 0x00000100)
        if ($ok -eq [IntPtr]::Zero -or $info.hIcon -eq [IntPtr]::Zero) { return $null }
        $ico = [System.Drawing.Icon]::FromHandle($info.hIcon)
        $bmp = $ico.ToBitmap()
        $ico.Dispose()
        [void][VdCompose]::DestroyIcon($info.hIcon)
        return $bmp
    } catch { return $null }
}

function Update-DesktopIcons {
    if (([DateTime]::Now - $script:iconsBuiltAt).TotalSeconds -lt 20) { return }
    $script:iconsBuiltAt = [DateTime]::Now
    $found = New-Object System.Collections.ArrayList
    foreach ($dir in @((Join-Path $env:USERPROFILE 'Desktop'), 'C:\Users\Public\Desktop')) {
        if (-not (Test-Path -LiteralPath $dir)) { continue }
        try {
            $entries = Get-ChildItem -LiteralPath $dir -Force -ErrorAction Stop
            foreach ($e in $entries) {
                if ($e.PSIsContainer) { continue }
                $ext = $e.Extension.ToLowerInvariant()
                if (@('.lnk', '.exe', '.bat', '.cmd') -notcontains $ext) { continue }
                [void]$found.Add($e)
            }
        } catch { }
    }
    $items = @()
    $cellW = 92; $cellH = 94; $perCol = 9
    $index = 0
    foreach ($f in $found) {
        $col = [Math]::Floor($index / $perCol)
        $row = $index % $perCol
        $x = 12 + $col * ($cellW + 4)
        $y = 10 + $row * $cellH
        $bm = $null
        if ($script:iconBitmaps.ContainsKey($f.FullName)) {
            $bm = $script:iconBitmaps[$f.FullName]
        } else {
            $bm = Get-ShellIcon $f.FullName
            $script:iconBitmaps[$f.FullName] = $bm
        }
        # Shortcut names are long ("Google Chrome.lnk"); Windows wraps them in two
        # lines inside the cell, so keep a little more text than one line holds.
        $label = [System.IO.Path]::GetFileNameWithoutExtension($f.Name)
        if ($label.Length -gt 16) { $label = $label.Substring(0, 15) + '…' }
        $items += [pscustomobject]@{
            name = $label; path = $f.FullName; icon = $bm
            x = $x; y = $y; w = $cellW; h = $cellH
        }
        $index++
    }
    $script:iconItems = $items
}

# --- detached desktop object ------------------------------------------------
# A desktop created with CreateDesktop has no shell: no icons, no taskbar, and
# no DWM composition. Windows there answer PrintWindow, so the frame is built
# the same way as before — only the window list comes from EnumDesktopWindows
# instead of a state file. Holding the handle here keeps the object alive for
# as long as the panel is streaming.
$deskHandle = [IntPtr]::Zero
$isDeskObject = $DesktopName -ne ''
if ($isDeskObject) {
    try {
        $deskHandle = [VdCompose]::OpenDesktop($DesktopName, 0, $false, 0x02000000)
        if ($deskHandle -eq [IntPtr]::Zero) {
            $deskHandle = [VdCompose]::CreateDesktop($DesktopName, [IntPtr]::Zero, [IntPtr]::Zero, 0, 0x02000000, [IntPtr]::Zero)
        }
    } catch { }
    if ($deskHandle -eq [IntPtr]::Zero) {
        [Console]::Out.WriteLine('ERR:desktop-object-unavailable')
        [Console]::Out.Flush()
        exit 1
    }
}

$frame = 0
while ($true) {
    $windows = @()
    if ($isDeskObject) {
        # Live windows of the detached desktop. Tool windows and shell overlays
        # (the UAC shield indicator follows the process, not the user) are dropped.
        $seen = New-Object System.Collections.ArrayList
        $cb = [VdCompose+EnumProc]{
            param($h, $l)
            try {
                if (-not [VdCompose]::IsWindowVisible($h)) { return $true }
                $ex = [VdCompose]::GetWindowLong($h, -20)
                if (($ex -band 0x00000080) -ne 0) { return $true }
                $sb = New-Object System.Text.StringBuilder 300
                [void][VdCompose]::GetWindowText($h, $sb, 300)
                $title = $sb.ToString()
                $cls = ''
                try { $csb = New-Object System.Text.StringBuilder 220; [void][VdCompose]::GetClassName($h, $csb, 220); $cls = $csb.ToString() } catch { }
                if ($cls -like '*UAC*') { return $true }
                if ($title -eq '' -and $cls -notlike '*Console*' -and $cls -notlike '*Chrome*') { return $true }
                $r = New-Object VdCompose+RECT
                [void][VdCompose]::GetWindowRect($h, [ref]$r)
                $w = $r.R - $r.L
                $hh = $r.B - $r.T
                if ($w -lt 60 -or $hh -lt 40) { return $true }
                [uint32]$procId = 0
                [void][VdCompose]::GetWindowThreadProcessId($h, [ref]$procId)
                [void]$seen.Add([pscustomobject]@{
                    hwnd = [int64]$h; pid = [int]$procId; title = $title
                    rect = [pscustomobject]@{ x = $r.L; y = $r.T; w = $w; h = $hh }
                })
            } catch { }
            return $true
        }
        try { [void][VdCompose]::EnumDesktopWindows($deskHandle, $cb, [IntPtr]::Zero) } catch { }
        $windows = @($seen)
    } else {
        try {
            if (Test-Path -LiteralPath $StateFile) {
                # -Encoding UTF8 is required: titles are Chinese and PowerShell 5.1
                # defaults to ANSI, which produces mojibake that fails ConvertFrom-Json.
                $raw = Get-Content -LiteralPath $StateFile -Raw -Encoding UTF8 -ErrorAction Stop
                $state = $raw | ConvertFrom-Json -ErrorAction Stop
                foreach ($w in $state.windows) { $windows += $w }
            }
        } catch { }
    }

    $bmp = New-Object System.Drawing.Bitmap($Width, $Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::FromArgb(10, 10, 14))

    # Wallpaper, drawn as "fill" over the whole canvas so no letterbox is visible.
    if ($wall) {
        $ws = [Math]::Max($Width / $wall.Width, $Height / $wall.Height)
        $wdw = [int]($wall.Width * $ws); $wdh = [int]($wall.Height * $ws)
        $g.DrawImage($wall, [int](($Width - $wdw) / 2), [int](($Height - $wdh) / 2), $wdw, $wdh)
    }

    if ($isDeskObject) {
        Update-DesktopIcons
        foreach ($it in $script:iconItems) {
            $ix = $ox + [int]($it.x * $s)
            $iy = $oy + [int]($it.y * $s)
            if ($it.icon -ne $null) {
                $isz = [int](32 * $s)
                $g.DrawImage($it.icon, ($ix + [int]((92 - 32) / 2 * $s)), ($iy + [int](7 * $s)), $isz, $isz)
            }
            $tw2 = [single]([int](92 * $s))
            $th2 = [single]([int](46 * $s))
            $labelY = [single]($iy + [int](43 * $s))
            $shadowRect = New-Object System.Drawing.RectangleF([single]($ix + 1), [single]($labelY + 1), $tw2, $th2)
            $g.DrawString($it.name, $iconLabelFont, $iconShadowBrush, $shadowRect, $iconFormat)
            $textRect = New-Object System.Drawing.RectangleF([single]$ix, $labelY, $tw2, $th2)
            $g.DrawString($it.name, $iconLabelFont, $iconTextBrush, $textRect, $iconFormat)
        }
    }

    # Desktop icons. A detached desktop has no shell, so there is no icon view to
    # capture — drawing the user's own icons there would be a lie.
    if (-not $isDeskObject -and ([DateTime]::Now - $iconsAt).TotalMilliseconds -gt 1800) {
        $iconsAt = [DateTime]::Now
        try {
            $lv = [VdCompose]::FindIconView()
            $shot = Get-Layer $lv
            if ($shot -ne $null) {
                if ($iconsLayer -ne $null) { $iconsLayer.bmp.Dispose() }
                $iconsLayer = $shot
            }
        } catch { }
    }
    if ($iconsLayer -ne $null) {
        $dx = $ox + [int]($iconsLayer.x * $s)
        $dy = $oy + [int]($iconsLayer.y * $s)
        $tw = [int]($iconsLayer.w * $s)
        $th = [int]($iconsLayer.h * $s)
        if ($tw -ge 1 -and $th -ge 1) {
            $dest = New-Object System.Drawing.Rectangle($dx, $dy, $tw, $th)
            $g.DrawImage($iconsLayer.bmp, $dest, 0, 0, $iconsLayer.w, $iconsLayer.h,
                [System.Drawing.GraphicsUnit]::Pixel, $keyAttr)
        }
    }

    $lay = New-Object System.Collections.ArrayList
    foreach ($w in $windows) {
        $hwnd = [IntPtr][int64]$w.hwnd
        if (-not [VdCompose]::IsWindow($hwnd)) { continue }
        if (-not [VdCompose]::IsWindowVisible($hwnd)) { continue }
        $winPid = 0
        try { $winPid = [int]$w.pid } catch { }
        if ($winPid -le 0) {
            $tmpPid = [uint32]0
            [void][VdCompose]::GetWindowThreadProcessId($hwnd, [ref]$tmpPid)
            $winPid = [int]$tmpPid
        }
        $r = New-Object VdCompose+RECT
        [void][VdCompose]::GetWindowRect($hwnd, [ref]$r)
        $ww = $r.R - $r.L
        $wh = $r.B - $r.T
        if ($ww -lt 60 -or $wh -lt 40) { continue }
        $shot = New-Object System.Drawing.Bitmap($ww, $wh)
        $sg = [System.Drawing.Graphics]::FromImage($shot)
        $hdc = $sg.GetHdc()
        [void][VdCompose]::PrintWindow($hwnd, $hdc, 2)
        $sg.ReleaseHdc($hdc)
        $sg.Dispose()

        $dx = $ox + [int]($r.L * $s)
        $dy = $oy + [int]($r.T * $s)
        $tw = [int]($ww * $s)
        $th = [int]($wh * $s)
        if ($tw -lt 1 -or $th -lt 1) { $shot.Dispose(); continue }

        # A hairline shadow keeps overlapping windows readable without pretending
        # to be a window manager.
        $g.FillRectangle($bShadow, $dx + 3, $dy + 3, $tw, $th)
        $g.DrawImage($shot, $dx, $dy, $tw, $th)
        $g.DrawRectangle($penEdge, $dx, $dy, $tw - 1, $th - 1)
        $shot.Dispose()

        $cr = New-Object VdCompose+RECT
        [void][VdCompose]::GetClientRect($hwnd, [ref]$cr)
        $pt = New-Object VdCompose+POINT
        $pt.X = 0; $pt.Y = 0
        [void][VdCompose]::ClientToScreen($hwnd, [ref]$pt)

        $title = ''
        try {
            $sb = New-Object System.Text.StringBuilder 256
            [void][VdCompose]::GetWindowText($hwnd, $sb, 256)
            $title = $sb.ToString()
        } catch { }

        [void]$lay.Add([pscustomobject]@{
            hwnd   = [int64]$hwnd
            pid    = [int]$winPid
            title  = $title
            screen = [pscustomobject]@{ x = $r.L; y = $r.T; w = $ww; h = $wh }
            canvas = [pscustomobject]@{ x = $dx; y = $dy; w = $tw; h = $th }
            client = [pscustomobject]@{ x = $pt.X; y = $pt.Y; w = $cr.R - $cr.L; h = $cr.B - $cr.T }
        })
    }

    # ---------------------------------------------------------------------
    # Taskbar. Windows only has ONE taskbar for the whole session: it belongs
    # to whichever desktop is in front, so grabbing Shell_TrayWnd gives you
    # desktop 1's buttons (the user rightly called that out). What desktop 2's
    # taskbar WOULD show is desktop 2's own windows, so the bar is drawn from
    # state.json: start button + one button per window on desktop 2 + clock.
    # ---------------------------------------------------------------------
    $trayH = 48
    $trayY = $sh - $trayH
    $trayItems = @()
    $bTray = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(246, 24, 24, 27))
    $bPill = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 44, 44, 48))
    $bPillOn = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 60, 60, 66))
    $bAccent = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 96, 205, 255))
    $bStart = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 66, 165, 245))
    $g.FillRectangle($bTray, $ox, $oy + [int]($trayY * $s), [int]($sw * $s), [int]($trayH * $s))
    $g.DrawLine($penEdge, $ox, $oy + [int]($trayY * $s), $ox + [int]($sw * $s), $oy + [int]($trayY * $s))

    # start button: four panes, left edge
    $sx = 14
    foreach ($pair in @(@(0, 0), @(8, 0), @(0, 8), @(8, 8))) {
        $g.FillRectangle($bStart, $ox + [int](($sx + $pair[0]) * $s), $oy + [int](($trayY + 18 + $pair[1]) * $s), [int](7 * $s), [int](7 * $s))
    }

    # The bar mirrors the user's own: their pinned shortcuts (read from their
    # taskbar folder) followed by any window that has no pin. A pin that is not
    # running launches inside the detached desktop; one that is running raises
    # its window. Nothing is a guess — every pin is a real .lnk on disk.
    if ($null -eq $script:pinnedApps) {
        $script:pinnedApps = @()
        try {
            $pdir = Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar'
            if (Test-Path -LiteralPath $pdir) {
                $ws = New-Object -ComObject WScript.Shell
                foreach ($lnk in @(Get-ChildItem -LiteralPath $pdir -Filter *.lnk -ErrorAction SilentlyContinue)) {
                    $tgt = ''
                    try { $tgt = $ws.CreateShortcut($lnk.FullName).TargetPath } catch { }
                    if ($tgt -eq '') { continue }
                    $script:pinnedApps += [pscustomobject]@{
                        name = $lnk.BaseName; path = $lnk.FullName; target = $tgt; icon = (Get-ShellIcon $lnk.FullName)
                    }
                }
            }
        } catch { }
    }

    $lastHwnd = [int64]0
    if ($lay.Count -gt 0) { $lastHwnd = [int64]$lay[$lay.Count - 1].hwnd }
    $buttons = @()
    foreach ($pa in $script:pinnedApps) {
        $buttons += [pscustomobject]@{ kind = 'pin'; hwnd = [int64]0; pid = 0; title = $pa.name; path = $pa.path; target = $pa.target; icon = $pa.icon; focused = $false }
    }
    foreach ($win in $lay) {
        $procId = [uint32]$win.pid
        if ($procId -eq 0) { try { [void][VdCompose]::GetWindowThreadProcessId([IntPtr][int64]$win.hwnd, [ref]$procId) } catch { } }
        $exe = ''
        try { if ($procId -gt 0) { $exe = [System.IO.Path]::GetFileName((Get-Process -Id $procId -ErrorAction Stop).Path) } } catch { }
        $hit = $null
        if ($exe -ne '') {
            foreach ($b in $buttons) {
                if ($b.kind -eq 'pin' -and [System.IO.Path]::GetFileName($b.target) -ieq $exe) { $hit = $b; break }
            }
        }
        if ($hit -ne $null) {
            $hit.hwnd = [int64]$win.hwnd
            $hit.pid = [int]$win.pid
            $hit.title = $win.title
            $hit.focused = ([int64]$win.hwnd -eq $lastHwnd)
        } else {
            $buttons += [pscustomobject]@{ kind = 'win'; hwnd = [int64]$win.hwnd; pid = [int]$win.pid; title = $win.title; path = ''; target = ''; icon = $null; focused = ([int64]$win.hwnd -eq $lastHwnd) }
        }
    }

    $cw = 44; $ch = 36; $gap = 4
    $total = $buttons.Count * ($cw + $gap) - $gap
    $px = [int](($sw - $total) / 2)
    if ($px -lt 46) { $px = 46 }
    foreach ($b in $buttons) {
        $cy = $trayY + 6
        $br = if ($b.focused) { $bPillOn } elseif ($b.hwnd -gt 0) { $bPill } else { $null }
        if ($br -ne $null) { $g.FillRectangle($br, $ox + [int]($px * $s), $oy + [int]($cy * $s), [int]($cw * $s), [int]($ch * $s)) }
        $icon = $b.icon
        if ($icon -eq $null -and $b.pid -gt 0) {
            if (-not $script:iconCache.ContainsKey($b.pid)) {
                $bmpIco = $null
                try {
                    $p = Get-Process -Id $b.pid -ErrorAction Stop
                    if ($p.Path) {
                        $ic = [System.Drawing.Icon]::ExtractAssociatedIcon($p.Path)
                        if ($ic -ne $null) { $bmpIco = $ic.ToBitmap(); $ic.Dispose() }
                    }
                } catch { }
                $script:iconCache[$b.pid] = $bmpIco
            }
            $icon = $script:iconCache[$b.pid]
        }
        if ($icon -ne $null) {
            try {
                $isz = [int](24 * $s)
                $g.DrawImage($icon, ($ox + [int]($px * $s) + [int](($cw - 24) * $s / 2)), ($oy + [int]($cy * $s) + [int](($ch - 24) * $s / 2)), $isz, $isz)
            } catch { }
        }
        if ($b.focused) {
            $g.FillRectangle($bAccent, $ox + [int](($px + 12) * $s), $oy + [int](($trayY + $ch + 7) * $s), [int](20 * $s), [int](3 * $s))
        }
        $trayItems += [pscustomobject]@{
            kind   = $b.kind
            hwnd   = [int64]$b.hwnd
            path   = $b.path
            title  = $b.title
            screen = [pscustomobject]@{ x = $px; y = $cy; w = $cw; h = $ch }
        }
        $px += ($cw + $gap)
    }

    # clock + date, right side
    try {
        $now = Get-Date
        $clockText = $now.ToString('HH:mm')
        $dateText = $now.ToString('yyyy/MM/dd')
        $clockFontSmall = New-Object System.Drawing.Font('Microsoft YaHei UI', 7.5)
        $sz1 = $g.MeasureString($clockText, $clockFont)
        $sz2 = $g.MeasureString($dateText, $clockFontSmall)
        $rx = $ox + [int](($sw - 12) * $s) - [Math]::Max($sz1.Width, $sz2.Width)
        $g.DrawString($clockText, $clockFont, [System.Drawing.Brushes]::White, $rx, ($oy + [int](($trayY + 5) * $s)))
        $g.DrawString($dateText, $clockFontSmall, [System.Drawing.Brushes]::Gainsboro, $rx, ($oy + [int](($trayY + 26) * $s)))
        $clockFontSmall.Dispose()
    } catch { }
    $bTray.Dispose(); $bPill.Dispose(); $bPillOn.Dispose(); $bAccent.Dispose(); $bStart.Dispose()

    # Layout for the click mapper. scale/offset let it convert canvas -> screen.
    $layout = [pscustomobject]@{
        version = 2
        updated = (Get-Date).ToString('o')
        canvas  = [pscustomobject]@{ w = $Width; h = $Height }
        screen  = [pscustomobject]@{ w = $sw; h = $sh }
        scale   = [Math]::Round($s, 6)
        offset  = [pscustomobject]@{ x = $ox; y = $oy }
        layers  = [pscustomobject]@{
            icons   = if ($isDeskObject) {
                [pscustomobject]@{ items = @($script:iconItems | ForEach-Object {
                    [pscustomobject]@{ name = $_.name; path = $_.path; x = $_.x; y = $_.y; w = $_.w; h = $_.h }
                }) }
            } elseif ($iconsLayer -ne $null) { [pscustomobject]@{ x = $iconsLayer.x; y = $iconsLayer.y; w = $iconsLayer.w; h = $iconsLayer.h } } else { $null }
            taskbar = [pscustomobject]@{
                x     = 0
                y     = $trayY
                w     = $sw
                h     = $trayH
                items = $trayItems
            }
        }
        windows = $lay
        desktopObject = $isDeskObject
        desktopName   = $DesktopName
    }
    try {
        $json = $layout | ConvertTo-Json -Depth 8 -Compress
        [System.IO.File]::WriteAllText($tmpLayout, $json, (New-Object System.Text.UTF8Encoding($false)))
        Move-Item -LiteralPath $tmpLayout -Destination $layoutFile -Force
    } catch { }

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, $jpegCodec, $encParams)
    $b64 = [Convert]::ToBase64String($ms.ToArray())
    $ms.Dispose()
    $g.Dispose()
    $bmp.Dispose()

    [Console]::Out.WriteLine('DATA:' + $b64)
    [Console]::Out.Flush()

    $frame++
    if ($Frames -gt 0 -and $frame -ge $Frames) { break }
    Start-Sleep -Milliseconds $IntervalMs
}
