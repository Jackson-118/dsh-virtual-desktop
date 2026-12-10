param(
    [int]$IntervalMs = 70,
    [int]$Quality = 66,
    [double]$Scale = 0.6,
    [string]$Mode = 'hybrid',
    [string]$DesktopName = ''
)

# Local screen-capture helper for dsh-virtual-desktop.
#
# Modes
#   hybrid (default) - BitBlt the real screen (so the taskbar and every live
#                      window are pixel-accurate), then paint the *desktop
#                      layer* (wallpaper + desktop icons, captured from Progman)
#                      over the rectangle of every DSH window. Net effect: you
#                      see your real desktop where DSH is sitting, with no
#                      "DSH inside DSH" recursion, and real live content
#                      everywhere DSH does not cover.
#   screen           - plain BitBlt of the whole screen. Fastest, but DSH is
#                      part of the picture (recursion).
#
# Known, honest limitations (not bugs):
#   - Windows that sit *behind* the DSH window cannot be seen: they are covered.
#     Only the desktop layer is shown there.
#   - This is a picture. Clicking inside the panel injects a real click at the
#     matching physical coordinate, so it still lands on whatever window is on
#     top at that point (DSH, while it covers the screen).
#
# Output protocol, one line per message on stdout:
#   SIZE:<w> <h> <dpiScale>
#   MODE:<mode>
#   DATA:<base64 jpeg>
#   ERR:<message>

$ErrorActionPreference = 'Stop'

# compose mode (feature flag: create compose.on next to this file).
# Instead of mirroring this screen it renders a synthetic second desktop out of
# windows parked off-screen, so the panel shows a desktop that is not the one
# the user is sitting on. Same stdout protocol -> index.js is untouched.
# Both halves must be present: a half-copied install (flag without script, which
# is what happens when the composer is added after the package was linked) would
# otherwise kill this process on every launch and leave the panel on a
# permanent "agent offline" loop.
$composeFlag = Join-Path $PSScriptRoot 'compose.on'
$composeScript = Join-Path $PSScriptRoot 'compose.ps1'
if ((Test-Path -LiteralPath $composeFlag) -and (Test-Path -LiteralPath $composeScript)) {
    & $composeScript -IntervalMs $IntervalMs -Quality $Quality -DesktopName $DesktopName
    exit
}

$native = @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class VdNative {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder s, int max);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string title);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    public static List<IntPtr> TopLevel() {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => {
            if (IsWindowVisible(h) && !IsIconic(h)) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }
    public static string TitleOf(IntPtr h) {
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }
    public static uint PidOf(IntPtr h) { uint p; GetWindowThreadProcessId(h, out p); return p; }
    public static RECT RectOf(IntPtr h) { RECT r; GetWindowRect(h, out r); return r; }
    // Progman owns the desktop layer: wallpaper plus desktop icons.
    public static IntPtr DesktopLayer() {
        var p = FindWindowW("Progman", null);
        if (p != IntPtr.Zero) return p;
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            if (FindWindowExW(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@

try {
    Add-Type -TypeDefinition $native -ErrorAction Stop
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    [void][VdNative]::SetProcessDPIAware()

    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $screenW = [Math]::Max(1, $bounds.Width)
    $screenH = [Math]::Max(1, $bounds.Height)
    $originX = $bounds.Left
    $originY = $bounds.Top

    $dpi = 1.0
    try {
        $g0 = [System.Drawing.Graphics]::FromHwnd([IntPtr]::Zero)
        $dpi = [Math]::Max(0.5, [double]$g0.DpiX / 96.0)
        $g0.Dispose()
    } catch { $dpi = 1.0 }

    [Console]::Out.WriteLine('SIZE:' + $screenW + ' ' + $screenH + ' ' + $dpi.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    [Console]::Out.Flush()

    $useHybrid = ($Mode -ne 'screen')
    [Console]::Out.WriteLine('MODE:' + $(if ($useHybrid) { 'hybrid' } else { 'screen' }))
    [Console]::Out.Flush()

    $width = [Math]::Max(1, [int]($screenW * $Scale))
    $height = [Math]::Max(1, [int]($screenH * $Scale))

    $jpegCodec = $null
    foreach ($codec in [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders()) {
        if ($codec.MimeType -eq 'image/jpeg') { $jpegCodec = $codec; break }
    }
    if ($null -eq $jpegCodec) { throw 'jpeg-codec-unavailable' }

    $encoderParams = New-Object System.Drawing.Imaging.EncoderParameters(1)
    $encoderParams.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]$Quality)

    $full = New-Object System.Drawing.Bitmap($screenW, $screenH)
    $fullG = [System.Drawing.Graphics]::FromImage($full)
    $fullG.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::Low

    $small = New-Object System.Drawing.Bitmap($width, $height)
    $smallG = [System.Drawing.Graphics]::FromImage($small)
    $smallG.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $smallG.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Half

    # The desktop layer is nearly static, so capture it once and refresh slowly.
    $desktop = $null
    $desktopAt = 0
    function Update-DesktopLayer {
        $h = [VdNative]::DesktopLayer()
        if ($h -eq [IntPtr]::Zero) { return }
        $r = [VdNative]::RectOf($h)
        $w = $r.Right - $r.Left
        $ht = $r.Bottom - $r.Top
        if ($w -le 0 -or $ht -le 0) { return }
        $bmp = New-Object System.Drawing.Bitmap($w, $ht)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        try {
            if (-not [VdNative]::PrintWindow($h, $hdc, 2)) { $g.ReleaseHdc($hdc); $g.Dispose(); $bmp.Dispose(); return }
        } finally {
            try { $g.ReleaseHdc($hdc) } catch { }
        }
        $g.Dispose()
        if ($null -ne $script:desktop) { $script:desktop.Dispose() }
        $script:desktop = $bmp
        $script:desktopOrigin = @{ X = $r.Left; Y = $r.Top }
        $script:desktopAt = [Environment]::TickCount
    }

    $dshPids = @()
    $pidsAt = 0
    function Refresh-DshPids {
        $script:dshPids = @(Get-Process -ErrorAction SilentlyContinue |
            Where-Object { $_.ProcessName -match 'Harness' -or $_.ProcessName -match 'deepseek' } |
            ForEach-Object { [uint32]$_.Id })
        $script:pidsAt = [Environment]::TickCount
    }
    Refresh-DshPids

    if ($useHybrid) { Update-DesktopLayer }

    while ($true) {
        $frameStart = [Environment]::TickCount

        # 1. the real screen: taskbar, live windows, everything
        $fullG.CopyFromScreen($originX, $originY, 0, 0, $full.Size)

        if ($useHybrid) {
            if (($frameStart - $pidsAt) -gt 4000) { Refresh-DshPids }
            if ($null -eq $desktop -or ($frameStart - $desktopAt) -gt 3000) { Update-DesktopLayer }

            if ($null -ne $desktop) {
                # 2. paint the desktop layer over every DSH window, so the panel
                #    never shows DSH inside DSH.
                foreach ($h in [VdNative]::TopLevel()) {
                    $ownerPid = [VdNative]::PidOf($h)
                    if ($dshPids -notcontains $ownerPid) { continue }
                    $r = [VdNative]::RectOf($h)
                    $w = $r.Right - $r.Left
                    $ht = $r.Bottom - $r.Top
                    if ($w -lt 200 -or $ht -lt 200) { continue }
                    $srcX = $r.Left - $script:desktopOrigin.X
                    $srcY = $r.Top - $script:desktopOrigin.Y
                    $srcRect = New-Object System.Drawing.Rectangle($srcX, $srcY, $w, $ht)
                    $dstRect = New-Object System.Drawing.Rectangle($r.Left, $r.Top, $w, $ht)
                    try {
                        $fullG.DrawImage($script:desktop, $dstRect, $srcRect, [System.Drawing.GraphicsUnit]::Pixel)
                    } catch { }
                }
            }
        }

        $smallG.DrawImage($full, 0, 0, $width, $height)

        $stream = New-Object System.IO.MemoryStream
        try {
            $small.Save($stream, $jpegCodec, $encoderParams)
            [Console]::Out.WriteLine('DATA:' + [Convert]::ToBase64String($stream.ToArray()))
            [Console]::Out.Flush()
        } finally {
            $stream.Dispose()
        }

        $spent = [Environment]::TickCount - $frameStart
        $wait = $IntervalMs - $spent
        if ($wait -lt 15) { $wait = 15 }
        Start-Sleep -Milliseconds $wait
    }
} catch {
    [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
    [Console]::Out.Flush()
    exit 1
} finally {
    try {
        if ($null -ne $smallG) { $smallG.Dispose() }
        if ($null -ne $small) { $small.Dispose() }
        if ($null -ne $fullG) { $fullG.Dispose() }
        if ($null -ne $full) { $full.Dispose() }
        if ($null -ne $script:desktop) { $script:desktop.Dispose() }
    } catch { }
}
