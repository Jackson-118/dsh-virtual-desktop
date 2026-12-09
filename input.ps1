param(
    [Parameter(Mandatory = $true)]
    [string]$Mode,
    [double]$X = 0,
    [double]$Y = 0,
    [string]$Button = 'left',
    [int]$Clicks = 1,
    [int]$DeltaX = 0,
    [int]$DeltaY = 0,
    [string]$Keys = ''
)

# Local input injection helper for dsh-virtual-desktop.
# Coordinates are normalised 0..1; conversion to physical pixels happens here.
# Refuses to inject when the foreground window is elevated (UIPI boundary).
# Targets the 64-bit desktop host.

$ErrorActionPreference = 'Stop'

$source = @'
using System;
using System.Runtime.InteropServices;

public static class VdNativeInput {
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT {
        public int dx; public int dy; public uint mouseData;
        public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT {
        public ushort wVk; public ushort wScan; public uint dwFlags;
        public uint time; public IntPtr dwExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT {
        public uint uMsg; public ushort wParamL; public ushort wParamH;
    }
    [StructLayout(LayoutKind.Explicit)]
    public struct INPUT {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
        [FieldOffset(8)] public HARDWAREINPUT hi;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool OpenProcessToken(IntPtr handle, uint desired, out IntPtr token);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    const uint MOUSEEVENTF_WHEEL = 0x0800;

    public static void EnableDpi() { try { SetProcessDPIAware(); } catch { } }

    public static bool MoveTo(int x, int y) { return SetCursorPos(x, y); }

    static bool MouseEvent(uint flags, uint data) {
        INPUT input = new INPUT();
        input.type = 0;
        input.mi.dwFlags = flags;
        input.mi.mouseData = data;
        return SendInput(1, new INPUT[] { input }, Marshal.SizeOf(typeof(INPUT))) == 1;
    }

    public static bool ButtonDown(string button) {
        if (button == "right") return MouseEvent(MOUSEEVENTF_RIGHTDOWN, 0);
        if (button == "middle") return MouseEvent(MOUSEEVENTF_MIDDLEDOWN, 0);
        return MouseEvent(MOUSEEVENTF_LEFTDOWN, 0);
    }

    public static bool ButtonUp(string button) {
        if (button == "right") return MouseEvent(MOUSEEVENTF_RIGHTUP, 0);
        if (button == "middle") return MouseEvent(MOUSEEVENTF_MIDDLEUP, 0);
        return MouseEvent(MOUSEEVENTF_LEFTUP, 0);
    }

    public static bool Wheel(int deltaY) {
        return MouseEvent(MOUSEEVENTF_WHEEL, unchecked((uint)deltaY));
    }

    static bool KeyEvent(ushort vk, bool up) {
        INPUT input = new INPUT();
        input.type = 1;
        input.ki.wVk = vk;
        input.ki.dwFlags = up ? (uint)2 : (uint)0;
        return SendInput(1, new INPUT[] { input }, Marshal.SizeOf(typeof(INPUT))) == 1;
    }

    public static bool Press(int[] codes) {
        bool ok = true;
        foreach (int code in codes) ok = KeyEvent((ushort)code, false) && ok;
        for (int i = codes.Length - 1; i >= 0; i--) ok = KeyEvent((ushort)codes[i], true) && ok;
        return ok;
    }

    public static bool IsForegroundElevated() {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        if (pid == 0) return false;
        IntPtr proc = OpenProcess(0x1000, false, pid);
        if (proc == IntPtr.Zero) return false;
        IntPtr token;
        if (!OpenProcessToken(proc, 0x0008, out token)) { CloseHandle(proc); return false; }
        int elevation = 0;
        int returned = 0;
        bool ok = GetTokenInformation(token, 20, out elevation, 4, out returned);
        CloseHandle(token);
        CloseHandle(proc);
        return ok && elevation != 0;
    }
}
'@

function Write-Result {
    param([bool]$Ok, [string]$Reason = '')
    if ($Ok) {
        [Console]::Out.WriteLine('{"ok":true}')
    } else {
        [Console]::Out.WriteLine('{"ok":false,"error":"' + $Reason + '"}')
    }
    [Console]::Out.Flush()
}

try {
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    Add-Type -TypeDefinition $source -ErrorAction Stop
    [VdNativeInput]::EnableDpi()

    if ([VdNativeInput]::IsForegroundElevated()) {
        Write-Result -Ok $false -Reason 'elevated-target'
        exit 0
    }

    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $px = [int]($bounds.X + [Math]::Round($X * $bounds.Width))
    $py = [int]($bounds.Y + [Math]::Round($Y * $bounds.Height))
    $px = [Math]::Max($bounds.X, [Math]::Min($bounds.Right - 1, $px))
    $py = [Math]::Max($bounds.Y, [Math]::Min($bounds.Bottom - 1, $py))

    if ($Mode -eq 'move') {
        [void][VdNativeInput]::MoveTo($px, $py)
        Write-Result -Ok $true
        exit 0
    }

    if ($Mode -eq 'scroll') {
        [void][VdNativeInput]::MoveTo($px, $py)
        [void][VdNativeInput]::Wheel($DeltaY)
        Write-Result -Ok $true
        exit 0
    }

    if ($Mode -eq 'down' -or $Mode -eq 'up') {
        if ($Mode -eq 'down') { [void][VdNativeInput]::ButtonDown($Button) }
        else { [void][VdNativeInput]::ButtonUp($Button) }
        Write-Result -Ok $true
        exit 0
    }

    if ($Mode -eq 'click') {
        [void][VdNativeInput]::MoveTo($px, $py)
        $times = [Math]::Max(1, [Math]::Min(5, $Clicks))
        for ($i = 0; $i -lt $times; $i++) {
            [void][VdNativeInput]::ButtonDown($Button)
            [void][VdNativeInput]::ButtonUp($Button)
            Start-Sleep -Milliseconds 40
        }
        Write-Result -Ok $true
        exit 0
    }

    if ($Mode -eq 'key') {
        $map = @{
            'ctrl' = 17; 'shift' = 16; 'alt' = 18; 'win' = 91;
            'enter' = 13; 'return' = 13; 'esc' = 27; 'escape' = 27;
            'tab' = 9; 'space' = 32; 'backspace' = 8; 'delete' = 46;
            'insert' = 45; 'home' = 36; 'end' = 35; 'pageup' = 33; 'pagedown' = 34;
            'up' = 38; 'down' = 40; 'left' = 37; 'right' = 39;
            'f1' = 112; 'f2' = 113; 'f3' = 114; 'f4' = 115; 'f5' = 116; 'f6' = 117;
            'f7' = 118; 'f8' = 119; 'f9' = 120; 'f10' = 121; 'f11' = 122; 'f12' = 123
        }
        $codes = New-Object System.Collections.Generic.List[int]
        foreach ($item in $Keys.Split(',')) {
            $name = $item.Trim().ToLowerInvariant()
            if ([string]::IsNullOrWhiteSpace($name)) { continue }
            if ($name.Length -eq 1) {
                $code = [int][char]($name.ToUpperInvariant()[0])
                if ($code -ge 65 -and $code -le 90) { $codes.Add($code); continue }
                if ($code -ge 48 -and $code -le 57) { $codes.Add($code); continue }
            }
            if ($map.ContainsKey($name)) { $codes.Add([int]$map[$name]); continue }
            Write-Result -Ok $false -Reason 'unsupported-key'
            exit 0
        }
        if ($codes.Count -eq 0) {
            Write-Result -Ok $false -Reason 'empty-keys'
            exit 0
        }
        [void][VdNativeInput]::Press($codes.ToArray())
        Write-Result -Ok $true
        exit 0
    }

    Write-Result -Ok $false -Reason 'unsupported-mode'
} catch {
    Write-Result -Ok $false -Reason 'helper-error'
}
