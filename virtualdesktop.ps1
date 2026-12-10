param(
    [string]$Action = 'enter',        # enter | leave | home-check | guid
    [int]$TargetPid = 0,              # process id whose window marks the HOME desktop
    [int]$MaxSteps = 16
)

# Real Windows virtual-desktop switching for dsh-virtual-desktop.
#
# Safety design (no undocumented COM):
#   - Desktop create/switch/close uses the shell's own shortcuts via SendInput
#     (Ctrl+Win+D, Ctrl+Win+Arrow). These are the same keys a user presses.
#   - Desktop identity and verification use the DOCUMENTED IVirtualDesktopManager
#     COM interface (IsWindowOnCurrentVirtualDesktop / GetWindowDesktopId /
#     MoveWindowToDesktop), which is stable across Windows builds.
#   - Every switch is verified afterwards; a failed switch is reported as an
#     error instead of being pretended away.
#
# exit / leave walks left until the window that owns $TargetPid is on the
# current desktop again (max $MaxSteps tries), so we return to the desktop the
# user actually came from even if they already had several desktops.

$ErrorActionPreference = 'Stop'

$src = @'
using System;
using System.Runtime.InteropServices;
public static class VdReal {
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const ushort VK_LWIN = 0x5B, VK_CONTROL = 0x11, VK_D = 0x44, VK_LEFT = 0x25, VK_RIGHT = 0x27;

    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, System.Text.StringBuilder s, int max);

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IVirtualDesktopManager {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out bool onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }
    static IVirtualDesktopManager _m;
    public static IVirtualDesktopManager Manager() {
        if (_m == null) {
            var type = Type.GetTypeFromCLSID(new Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A"));
            _m = (IVirtualDesktopManager)(object)Activator.CreateInstance(type);
        }
        return _m;
    }
    public static void Combo(params ushort[] vks) {
        foreach (var vk in vks) keybd_event((byte)vk, 0, 0, UIntPtr.Zero);
        for (var i = vks.Length - 1; i >= 0; i--) keybd_event((byte)vks[i], 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }
    public static bool OnCurrent(IntPtr h) {
        bool on; var m = Manager(); m.IsWindowOnCurrentVirtualDesktop(h, out on); return on;
    }
    public static Guid GuidOf(IntPtr h) {
        Guid g; var m = Manager(); m.GetWindowDesktopId(h, out g); return g;
    }
    public static int Move(IntPtr h, ref Guid g) {
        var m = Manager(); return m.MoveWindowToDesktop(h, ref g);
    }
    // any visible, non-cloaked window that sits on the current desktop
    public static IntPtr AnyWindowOnCurrent(Func<IntPtr,bool> skip) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            if (!IsWindowVisible(h)) return true;
            if (skip(h)) return true;
            bool on = OnCurrent(h);
            if (!on) return true;
            found = h; return false;
        }, IntPtr.Zero);
        return found;
    }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();

    // The foreground window is by definition on the current desktop; enumeration
    // alone fails when only shell surfaces (Progman, XAML taskbar) are visible,
    // because IsWindowOnCurrentVirtualDesktop rejects those.
    public static Guid CurrentGuid(Func<IntPtr,bool> skip) {
        var fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && !skip(fg)) {
            bool on; var m = Manager();
            if (m.IsWindowOnCurrentVirtualDesktop(fg, out on) == 0 && on) {
                return GuidOf(fg);
            }
        }
        var h = AnyWindowOnCurrent(skip);
        if (h == IntPtr.Zero) return Guid.Empty;
        return GuidOf(h);
    }
}
'@

Add-Type -TypeDefinition $src

function Write-Json($obj) {
    [Console]::Out.WriteLine('JSON:' + ($obj | ConvertTo-Json -Compress))
    [Console]::Out.Flush()
}

function Get-DshWindows {
    # DSH's top-level windows belong to the Electron main process, not to the
    # node service that runs this plugin, so match by process name.
    $script:dshPids = @(Get-Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ProcessName -match 'Harness' -or $_.ProcessName -match 'deepseek' } |
        ForEach-Object { [uint32]$_.Id })
    $list = New-Object System.Collections.Generic.List[IntPtr]
    [VdReal]::EnumWindows({ param($h, $l)
        if ([VdReal]::IsWindowVisible($h)) {
            $p = 0
            [void][VdReal]::GetWindowThreadProcessId($h, [ref]$p)
            if ($script:dshPids -contains $p) { $list.Add($h) }
        }
        return $true
    }, [IntPtr]::Zero) | Out-Null
    return $list
}

try {
    if ($Action -eq 'enter') {
        # Record the desktop we are leaving, then create + switch.
        $homeGuid = [Guid]::Empty
        $dshWindows = Get-DshWindows
        foreach ($h in $dshWindows) {
            $g = [VdReal]::GuidOf($h)
            if ($g -ne [Guid]::Empty) { $homeGuid = $g; break }
        }
        [VdReal]::Combo([VdReal]::VK_CONTROL, [VdReal]::VK_LWIN, [VdReal]::VK_D)
        Start-Sleep -Milliseconds 1400
        # verification: at least one DSH window must NOT be on the current desktop now
        $switched = $false
        foreach ($h in $dshWindows) {
            if (-not [VdReal]::OnCurrent($h)) { $switched = $true; break }
        }
        Write-Json @{ ok = $switched; action = 'enter'; switched = $switched; home = $homeGuid.ToString(); error = $(if (-not $switched) { 'switch-not-verified' } else { $null }) }
        if (-not $switched) { exit 2 }
        exit 0
    }

    if ($Action -eq 'leave') {
        # Walk left until a window of the home process is on the current desktop.
        $dshWindows = Get-DshWindows
        if ($dshWindows.Count -eq 0) { Write-Json @{ ok = $false; error = 'home-window-not-found' }; exit 1 }
        $home = $dshWindows[0]
        $back = [VdReal]::OnCurrent($home)
        $steps = 0
        while (-not $back -and $steps -lt $MaxSteps) {
            [VdReal]::Combo([VdReal]::VK_CONTROL, [VdReal]::VK_LWIN, [VdReal]::VK_LEFT)
            Start-Sleep -Milliseconds 900
            $back = [VdReal]::OnCurrent($home)
            $steps += 1
        }
        Write-Json @{ ok = $back; action = 'leave'; back = $back; steps = $steps; error = $(if (-not $back) { 'switch-back-not-verified' } else { $null }) }
        if (-not $back) { exit 2 }
        exit 0
    }

    if ($Action -eq 'guid') {
        # current desktop GUID via any window on it (skipping our own process)
        $mine = [System.Diagnostics.Process]::GetCurrentProcess().Id
        $g = [VdReal]::CurrentGuid({ param($h) $p = 0; [void][VdReal]::GetWindowThreadProcessId($h, [ref]$p); $p -eq $mine })
        Write-Json @{ ok = ($g -ne [Guid]::Empty); guid = $g.ToString() }
        exit 0
    }

    Write-Json @{ ok = $false; error = 'unknown-action' }
    exit 1
} catch {
    [Console]::Out.WriteLine('ERR:' + $_.Exception.Message)
    [Console]::Out.Flush()
    exit 1
}
