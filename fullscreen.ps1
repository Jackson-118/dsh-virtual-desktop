param(
    [int]$IntervalMs = 50,
    [switch]$Maximized
)

# Normal (titled) viewer window for dsh-virtual-desktop.
#
# The user asked for "窗口全屏，不是无边框全屏": this is a standard WinForms
# window — Sizable border, Minimize/Maximize/Close boxes, taskbar entry — so
# maximizing behaves exactly like maximizing any other window. It opens in the
# maximized state by default.
#
# Content: a live view of the CURRENT desktop (the virtual desktop the plugin
# switched to). Every window owned by a DSH process and by this helper itself
# is replaced with the desktop layer (wallpaper + icons) before painting, so
# showing the desktop never shows a window inside itself.
#
# Output protocol (stdout): READY after the first frame, CLOSED when the user
# closes the window, ERR:<message> on failure.

$ErrorActionPreference = 'Stop'

$src = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class VdFsNative {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowExW(IntPtr p, IntPtr a, string cls, string t);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    public static List<IntPtr> TopLevel() {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => { if (IsWindowVisible(h) && !IsIconic(h)) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }
    public static RECT RectOf(IntPtr h) { RECT r; GetWindowRect(h, out r); return r; }
    public static uint PidOf(IntPtr h) { uint p; GetWindowThreadProcessId(h, out p); return p; }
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
    Add-Type -TypeDefinition $src -ErrorAction Stop
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    [void][VdFsNative]::SetProcessDPIAware()

    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $ownPid = [System.Diagnostics.Process]::GetCurrentProcess().Id
    $script:desktopBmp = $null
    $script:desktopOrigin = @{ X = 0; Y = 0 }
    $script:excludePids = New-Object System.Collections.Generic.List[uint32]
    $script:exclAt = 0

    function Update-DesktopLayer {
        $h = [VdFsNative]::DesktopLayer()
        if ($h -eq [IntPtr]::Zero) { return }
        $r = [VdFsNative]::RectOf($h)
        $w = $r.Right - $r.Left
        $ht = $r.Bottom - $r.Top
        if ($w -le 0 -or $ht -le 0) { return }
        $bmp = New-Object System.Drawing.Bitmap($w, $ht)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        try {
            if (-not [VdFsNative]::PrintWindow($h, $hdc, 2)) {
                $g.ReleaseHdc($hdc); $g.Dispose(); $bmp.Dispose(); return
            }
        } finally { try { $g.ReleaseHdc($hdc) } catch { } }
        $g.Dispose()
        if ($script:desktopBmp -ne $null) { $script:desktopBmp.Dispose() }
        $script:desktopBmp = $bmp
        $script:desktopOrigin = @{ X = $r.Left; Y = $r.Top }
    }

    function Refresh-Exclusions {
        $script:excludePids.Clear()
        Get-Process -ErrorAction SilentlyContinue |
            Where-Object { $_.ProcessName -match 'Harness' -or $_.ProcessName -match 'deepseek' } |
            ForEach-Object { [void]$script:excludePids.Add([uint32]$_.Id) }
        [void]$script:excludePids.Add([uint32]$ownPid)
        $script:exclAt = [Environment]::TickCount
    }

    Update-DesktopLayer
    Refresh-Exclusions

    $form = New-Object System.Windows.Forms.Form
    $form.Text = '虚拟桌面'
    $form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::Sizable
    $form.MaximizeBox = $true
    $form.MinimizeBox = $true
    $form.StartPosition = [System.Windows.Forms.FormStartPosition]::CenterScreen
    $form.ShowInTaskbar = $true
    $form.Size = New-Object System.Drawing.Size(960, 600)
    if ($Maximized) { $form.WindowState = [System.Windows.Forms.WindowState]::Maximized }
    $form.BackColor = [System.Drawing.Color]::FromArgb(16, 18, 22)

    $picture = New-Object System.Windows.Forms.PictureBox
    $picture.Dock = [System.Windows.Forms.DockStyle]::Fill
    $picture.SizeMode = [System.Windows.Forms.PictureBoxSizeMode]::StretchImage
    $form.Controls.Add($picture)

    $full = New-Object System.Drawing.Bitmap($screen.Width, $screen.Height)
    $fullG = [System.Drawing.Graphics]::FromImage($full)
    $script:frame = $null
    $script:ready = $false

    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = [Math]::Max(33, $IntervalMs)

    $timer.Add_Tick({
        try {
            if ([Environment]::TickCount - $script:exclAt -gt 4000) { Refresh-Exclusions }
            if ($script:desktopBmp -eq $null) { Update-DesktopLayer }

            $fullG.CopyFromScreen($screen.Left, $screen.Top, 0, 0, $full.Size)

            if ($script:desktopBmp -ne $null) {
                foreach ($h in [VdFsNative]::TopLevel()) {
                    $p = [VdFsNative]::PidOf($h)
                    if ($script:excludePids -contains $p) {
                        $r = [VdFsNative]::RectOf($h)
                        $w = $r.Right - $r.Left
                        $ht = $r.Bottom - $r.Top
                        if ($w -lt 200 -or $ht -lt 200) { continue }
                        $sx = $r.Left - $script:desktopOrigin.X
                        $sy = $r.Top - $script:desktopOrigin.Y
                        $srcRect = New-Object System.Drawing.Rectangle($sx, $sy, $w, $ht)
                        $dstRect = New-Object System.Drawing.Rectangle($r.Left, $r.Top, $w, $ht)
                        try {
                            $fullG.DrawImage($script:desktopBmp, $dstRect, $srcRect, [System.Drawing.GraphicsUnit]::Pixel)
                        } catch { }
                    }
                }
            }

            if ($script:frame -ne $null -and $script:frame -ne $full) { $script:frame.Dispose() }
            $script:frame = $full
            $picture.Image = $script:frame
            if (-not $script:ready) {
                $script:ready = $true
                [Console]::Out.WriteLine('READY')
                [Console]::Out.Flush()
            }
        } catch {
            [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
            [Console]::Out.Flush()
        }
    })

    $form.Add_FormClosed({
        try {
            $timer.Stop()
            [Console]::Out.WriteLine('CLOSED')
            [Console]::Out.Flush()
        } catch { }
    })

    [Console]::Out.WriteLine('READY')
    [Console]::Out.Flush()
    $timer.Start()
    [void]$form.Show()
    [System.Windows.Forms.Application]::Run($form)
} catch {
    [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
    [Console]::Out.Flush()
    exit 1
}
