param(
    [int]$IntervalMs = 167,
    [int]$Quality = 72,
    [double]$Scale = 0.85
)

# Local screen-compositing helper for dsh-virtual-desktop.
#
# Goal: show the REAL desktop that sits behind the DSH window, instead of a
# nested "DSH inside DSH" recursion. CopyFromScreen cannot do this because DSH
# covers the physical screen; SetWindowDisplayAffinity cannot exclude a window
# owned by another process (verified: ERROR_ACCESS_DENIED). So we composite:
#   1. paint the desktop wallpaper (Progman) as the background;
#   2. enumerate top-level visible windows, skip every DSH process window;
#   3. PrintWindow each remaining window at its physical rect, back to front;
#   4. downscale and emit one base64 JPEG per line.
#
# NOTE / limitation: PrintWindow cannot capture GPU-composited surfaces
# (some games, hardware-accelerated video). Those appear blank. Office,
# browsers, Explorer and normal windows capture fine. Mouse clicks injected
# at physical coordinates still land on the DSH window while it covers the
# screen; seeing the desktop here does not make its windows click-through.

$ErrorActionPreference = 'Stop'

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
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int max);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    public static List<IntPtr> VisibleTopLevel() {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => {
            if (IsWindowVisible(h) && !IsIconic(h)) {
                var sb = new StringBuilder(512);
                GetWindowText(h, sb, sb.Capacity);
                if (sb.Length > 0) list.Add(h);
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
    public static uint PidOf(IntPtr h) { uint p; GetWindowThreadProcessId(h, out p); return p; }
    public static RECT RectOf(IntPtr h) { RECT r; GetWindowRect(h, out r); return r; }
}
'@

try {
    Add-Type -TypeDefinition $native -ErrorAction Stop
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    [void][VdNative]::SetProcessDPIAware()

    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $dpi = 1.0
    try {
        $g0 = [System.Drawing.Graphics]::FromHwnd([IntPtr]::Zero)
        $dpi = [Math]::Max(0.5, [double]$g0.DpiX / 96.0)
        $g0.Dispose()
    } catch { $dpi = 1.0 }

    [Console]::Out.WriteLine('SIZE:' + $bounds.Width + ' ' + $bounds.Height + ' ' + $dpi.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    [Console]::Out.Flush()

    $width = [Math]::Max(1, [int]($bounds.Width * $Scale))
    $height = [Math]::Max(1, [int]($bounds.Height * $Scale))

    $jpegCodec = $null
    foreach ($codec in [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders()) {
        if ($codec.MimeType -eq 'image/jpeg') { $jpegCodec = $codec; break }
    }
    if ($null -eq $jpegCodec) { throw 'jpeg-codec-unavailable' }
    $encoderParams = New-Object System.Drawing.Imaging.EncoderParameters(1)
    $encoderParams.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter([System.Drawing.Imaging.Encoder]::Quality, [long]$Quality)

    # PIDs of DSH processes — every window owned by them is excluded.
    $dshPids = @(Get-Process | Where-Object { $_.ProcessName -match 'Harness' -or $_.ProcessName -match 'deepseek' } | ForEach-Object { [uint32]$_.Id })

    $full = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
    $fullG = [System.Drawing.Graphics]::FromImage($full)
    $fullG.Clear([System.Drawing.Color]::FromArgb(28, 30, 36))

    $small = New-Object System.Drawing.Bitmap($width, $height)
    $smallG = [System.Drawing.Graphics]::FromImage($small)
    $smallG.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    $progbman = [IntPtr]::Zero
    try {
        [Console]::Out.WriteLine('MODE:composite')
        [Console]::Out.Flush()
        while ($true) {
            # background = desktop wallpaper window
            $handles = [VdNative]::VisibleTopLevel()
            foreach ($h in $handles) {
                $sb = New-Object System.Text.StringBuilder 512
                [void][VdNative]::GetWindowText($h, $sb, $sb.Capacity)
                if ($sb.ToString() -eq 'Program Manager') { $progbman = $h; break }
            }
            if ($progbman -ne [IntPtr]::Zero) {
                $wr = [VdNative]::RectOf($progbman)
                $ww = [Math]::Max(1, $wr.Right - $wr.Left)
                $wh = [Math]::Max(1, $wr.Bottom - $wr.Top)
                $wbp = New-Object System.Drawing.Bitmap($ww, $wh)
                $wbg = [System.Drawing.Graphics]::FromImage($wbp)
                try {
                    if ([VdNative]::PrintWindow($progbman, $wbg.GetHdc(), 2)) {
                        $fullG.DrawImage($wbp, $wr.Left, $wr.Top, $ww, $wh)
                    }
                } finally {
                    $wbg.ReleaseHdc()
                    $wbg.Dispose()
                    $wbp.Dispose()
                }
            }

            # EnumWindows returns topmost-first; paint reversed so the
            # foreground app ends up on top of the composited image.
            $paint = New-Object System.Collections.Generic.List[System.IntPtr]
            foreach ($h in $handles) {
                if ($h -eq $progbman) { continue }
                $pid = [VdNative]::PidOf($h)
                if ($dshPids -contains $pid) { continue }
                $paint.Add($h)
            }
            for ($i = $paint.Count - 1; $i -ge 0; $i--) {
                $h = $paint[$i]
                $wr = [VdNative]::RectOf($h)
                $ww = [Math]::Max(1, $wr.Right - $wr.Left)
                $wh = [Math]::Max(1, $wr.Bottom - $wr.Top)
                $sb2 = New-Object System.Text.StringBuilder 512
                [void][VdNative]::GetWindowText($h, $sb2, $sb2.Capacity)
                $wbp = New-Object System.Drawing.Bitmap($ww, $wh)
                $wbg = [System.Drawing.Graphics]::FromImage($wbp)
                try {
                    $hdc = $wbg.GetHdc()
                    try {
                        if ([VdNative]::PrintWindow($h, $hdc, 2)) {
                            $fullG.DrawImage($wbp, $wr.Left, $wr.Top, $ww, $wh)
                        }
                    } finally { $wbg.ReleaseHdc() }
                } catch {
                } finally {
                    $wbg.Dispose()
                    $wbp.Dispose()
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
            Start-Sleep -Milliseconds ([Math]::Max(33, $IntervalMs))
        }
    } finally {
        $smallG.Dispose(); $fullG.Dispose()
        $small.Dispose(); $full.Dispose()
        $encoderParams.Dispose()
    }
} catch {
    [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
    [Console]::Out.Flush()
    exit 1
}
