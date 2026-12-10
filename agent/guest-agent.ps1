param(
    [int]$Port = 47650,
    [double]$Fps = 8.0,
    [int]$Quality = 55,
    [string]$HostOverride = '',
    [switch]$Once,
    [string]$Dump = ''
)

# ============================================================================
# Guest-side agent for the dsh-virtual-desktop second desktop.
# Runs INSIDE Windows Sandbox / the VM, never on the host.
# ============================================================================
# WHY IT MUST RUN IN THE GUEST
#   Host-side SendInput delivers to the host's current foreground window, which
#   is the user's game — that is the one thing this feature must never do. A
#   sandbox/VM session keeps its own active desktop even when nobody is looking
#   at it, so injection inside that session is completely real (mouse, drag,
#   keys, Win key) while the host's input queue, focus and monitor stay untouched.
#
# TRANSPORT — the agent dials OUT to the host
#   Guest->host works through the NAT gateway address without any inbound
#   firewall rule on either side. One TCP connection carries everything:
#
#     hello  "VDHL" i32 sw  i32 sh  i32 vw  i32 vh  i32 vx  i32 vy  i32 quality
#     frame  "VDFR" i32 seq i32 w   i32 h   i32 len <jpeg>
#     cursor "VDCU" i32 x   i32 y   i32 visible    i32 down
#     ack    "VDOK" i32 id  i32 ok  i32 len <utf8 error>
#     uia    "VDUI" i32 id  i32 ok  i32 len <utf8 json>
#     command "VDCT" i32 len <utf8 json>          (host -> agent)
#
#   Every integer is 4-byte little-endian, so the Node side can use
#   readInt32LE / writeInt32LE without a custom codec.
#
# CURSOR IS AN EVENT, NOT PIXELS IN THE FRAME
#   Painting the pointer dirties the frame on every 1-pixel move (the encoder
#   re-sends the whole screen for nothing), and Windows hides the system cursor
#   as soon as the last input was the keyboard, so an agent that types would
#   appear to lose its pointer. A 20-byte event per change lets the DSH front
#   end draw the cursor, motion trail and click ripples instead.
#
# A STILL SCREEN COSTS NOTHING
#   Frames are sampled and hashed before encoding; identical = no bytes out.
#   A keyframe is forced every 2s so a late joiner recovers immediately.
#
# TEST ON THE HOST FIRST (no sandbox needed):
#   1) node tools\agent-probe.mjs -Port 47650        (host side listener)
#   2) powershell -NoProfile -ExecutionPolicy Bypass -File agent\guest-agent.ps1 -HostOverride 127.0.0.1 -Once
# IN THE SANDBOX it is started by the .wsb LogOnCommand with no -HostOverride,
# so it discovers the host as its own default gateway.
# ============================================================================

$ErrorActionPreference = 'Stop'

$native = @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class VdGuest {
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    public struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public MOUSEINPUT mi; [FieldOffset(8)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] public struct POINTAPI { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINTAPI pt; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] i, int size);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorInfo(out CURSORINFO p);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);

    const uint MF_MOVE = 0x0001, MF_LDOWN = 0x0002, MF_LUP = 0x0004, MF_RDOWN = 0x0008,
               MF_RUP = 0x0010, MF_MDOWN = 0x0020, MF_MUP = 0x0040, MF_WHEEL = 0x0800,
               MF_ABS = 0x8000;
    const uint KF_UP = 0x0002, KF_UNICODE = 0x0004;

    public static void Dpi() { try { SetProcessDPIAware(); } catch { } }
    public static int VirtWidth() { return GetSystemMetrics(78); }   // SM_CXVIRTUALSCREEN
    public static int VirtHeight() { return GetSystemMetrics(79); }
    public static int VirtLeft() { return GetSystemMetrics(76); }    // SM_XVIRTUALSCREEN
    public static int VirtTop() { return GetSystemMetrics(77); }

    static INPUT Mouse(uint flags, int dx, int dy, uint data) {
        INPUT i = new INPUT();
        i.type = 0; i.mi.dx = dx; i.mi.dy = dy; i.mi.mouseData = data; i.mi.dwFlags = flags;
        return i;
    }
    static INPUT KeyVk(ushort vk, uint flags) {
        INPUT i = new INPUT();
        i.type = 1; i.ki.wVk = vk; i.ki.wScan = 0; i.ki.dwFlags = flags;
        return i;
    }
    static INPUT KeyUnicode(ushort ch, uint flags) {
        INPUT i = new INPUT();
        i.type = 1; i.ki.wVk = 0; i.ki.wScan = ch; i.ki.dwFlags = flags | KF_UNICODE;
        return i;
    }
    static uint Send(INPUT[] a) { return SendInput((uint)a.Length, a, Marshal.SizeOf(typeof(INPUT))); }

    public static bool MoveAbs(int x, int y) {
        int vl = VirtLeft(), vt = VirtTop();
        double vw = (double)VirtWidth(), vh = (double)VirtHeight();
        if (vw < 1) vw = 1; if (vh < 1) vh = 1;
        int vx = (int)((((double)x - vl) / vw) * 65535.0);
        int vy = (int)((((double)y - vt) / vh) * 65535.0);
        if (vx < 0) vx = 0; if (vx > 65535) vx = 65535;
        if (vy < 0) vy = 0; if (vy > 65535) vy = 65535;
        return Send(new INPUT[] { Mouse(MF_MOVE | MF_ABS, vx, vy, 0) }) == 1;
    }
    public static bool MoveRaw(int x, int y) { return SetCursorPos(x, y); }

    public static bool Btn(string b, bool down) {
        uint f;
        if (b == "right") f = down ? MF_RDOWN : MF_RUP;
        else if (b == "middle") f = down ? MF_MDOWN : MF_MUP;
        else f = down ? MF_LDOWN : MF_LUP;
        return Send(new INPUT[] { Mouse(f, 0, 0, 0) }) == 1;
    }
    public static bool Wheel(int delta) { return Send(new INPUT[] { Mouse(MF_WHEEL, 0, 0, unchecked((uint)delta)) }) == 1; }

    // Press a chord, then release it in reverse order: ctrl+c, win+d, alt+tab.
    public static bool Chord(int[] vks) {
        INPUT[] dn = new INPUT[vks.Length];
        for (int n = 0; n < vks.Length; n++) dn[n] = KeyVk((ushort)vks[n], 0);
        bool ok = Send(dn) == (uint)vks.Length;
        INPUT[] up = new INPUT[vks.Length];
        for (int n = 0; n < vks.Length; n++) up[n] = KeyVk((ushort)vks[vks.Length - 1 - n], KF_UP);
        return Send(up) == (uint)vks.Length && ok;
    }
    public static bool Hold(int[] vks, bool down) {
        INPUT[] a = new INPUT[vks.Length];
        for (int n = 0; n < vks.Length; n++) a[n] = KeyVk((ushort)vks[n], down ? 0u : KF_UP);
        return Send(a) == (uint)vks.Length;
    }
    // Unicode injection, so Chinese text types correctly instead of being
    // dropped by the key-name table.
    public static bool Type(string text) {
        if (string.IsNullOrEmpty(text)) return true;
        foreach (char ch in text) {
            INPUT[] pair = new INPUT[] { KeyUnicode((ushort)ch, 0), KeyUnicode((ushort)ch, KF_UP) };
            if (Send(pair) != 2) return false;
        }
        return true;
    }

    // [x, y, visible, leftButtonDown] — visible is read from the system cursor
    // flags, so an agent that only typed still reports where it is.
    public static int[] Cursor() {
        CURSORINFO ci = new CURSORINFO();
        ci.cbSize = Marshal.SizeOf(typeof(CURSORINFO));
        if (!GetCursorInfo(out ci)) return new int[] { -1, -1, 0, 0 };
        int down = (GetAsyncKeyState(0x01) & 0x8000) != 0 ? 1 : 0;
        return new int[] { ci.pt.X, ci.pt.Y, ci.flags == 1 ? 1 : 0, down };
    }

    public static string Foreground() {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return "";
        System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
        GetWindowText(h, sb, 512);
        RECT r; GetWindowRect(h, out r);
        uint pid; GetWindowThreadProcessId(h, out pid);
        return sb.ToString() + "|" + pid + "|" + r.Left + "," + r.Top + "," + r.Right + "," + r.Bottom;
    }

    // Coarse sampling hash: cheap enough to run every frame, stable enough that
    // an unchanged screen never reaches the encoder.
    public static long SampleHash(Bitmap bmp) {
        Rectangle r = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData d = bmp.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try {
            int stepX = Math.Max(1, bmp.Width / 24);
            int stepY = Math.Max(1, bmp.Height / 24);
            int rowLen = bmp.Width * 4;
            byte[] rowBuf = new byte[rowLen];
            long h = 1469598103934665603L;
            for (int y = 0; y < bmp.Height; y += stepY) {
                System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(d.Scan0, y * d.Stride), rowBuf, 0, rowLen);
                for (int x = 0; x + 2 < rowLen; x += stepX * 4) {
                    h ^= rowBuf[x]; h *= 1099511628211L;
                    h ^= rowBuf[x + 1]; h *= 1099511628211L;
                    h ^= rowBuf[x + 2]; h *= 1099511628211L;
                }
            }
            return h;
        } finally { bmp.UnlockBits(d); }
    }
}
'@

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
# Add-Type compiles against the default reference set, which excludes
# System.Drawing even after -AssemblyName loaded it into the session, so the
# bitmap types used by SampleHash must be referenced explicitly.
Add-Type -TypeDefinition $native -ReferencedAssemblies (
    [System.Drawing.Bitmap].Assembly.Location,
    [System.Windows.Forms.Screen].Assembly.Location
) -ErrorAction Stop

$script:LogPath = Join-Path $env:TEMP 'dsh-guest-agent.log'
function Write-AgentLog([string]$m) {
    try {
        # A repeated failure must not turn the log into a 100 MB file.
        if ((Test-Path -LiteralPath $script:LogPath) -and (Get-Item -LiteralPath $script:LogPath).Length -gt 200000) {
            Clear-Content -LiteralPath $script:LogPath
        }
        Add-Content -LiteralPath $script:LogPath -Value ((Get-Date).ToString('HH:mm:ss.fff') + ' ' + $m) -Encoding UTF8
    } catch {}
}

$script:MAGIC = @{
    'VDHL' = [System.Text.Encoding]::ASCII.GetBytes('VDHL')
    'VDFR' = [System.Text.Encoding]::ASCII.GetBytes('VDFR')
    'VDCU' = [System.Text.Encoding]::ASCII.GetBytes('VDCU')
    'VDOK' = [System.Text.Encoding]::ASCII.GetBytes('VDOK')
    'VDUI' = [System.Text.Encoding]::ASCII.GetBytes('VDUI')
}

# NOTE: parameters are resolved through PowerShell's DYNAMIC scope and variable
# names are CASE-INSENSITIVE. Any local named $magic would shadow the $MAGIC
# lookup table below (that exact collision broke every ack reply). Read the
# table through $script: and never name a parameter $magic.
function Write-Magic([string]$tag) {
    $bytes = $script:MAGIC[$tag]
    if (-not $bytes) { throw ('unknown-magic:' + $tag) }
    $script:Stream.Write($bytes, 0, $bytes.Length)
}

# ---------------------------------------------------------------- key table
$KEY_MAP = [System.Collections.Generic.Dictionary[string,int]]::new()
'ctrl','shift','alt','win','cmd','enter','return','esc','escape','tab','space','backspace',
'delete','insert','home','end','pageup','pagedown','up','down','left','right','printscreen',
'menu','f1','f2','f3','f4','f5','f6','f7','f8','f9','f10','f11','f12' | ForEach-Object { $KEY_MAP[$_] = -1 }
@{
    'ctrl' = 17; 'shift' = 16; 'alt' = 18; 'win' = 91; 'cmd' = 91; 'menu' = 93;
    'enter' = 13; 'return' = 13; 'esc' = 27; 'escape' = 27; 'tab' = 9; 'space' = 32;
    'backspace' = 8; 'delete' = 46; 'insert' = 45; 'home' = 36; 'end' = 35;
    'pageup' = 33; 'pagedown' = 34; 'up' = 38; 'down' = 40; 'left' = 37; 'right' = 39;
    'printscreen' = 44;
    'f1' = 112; 'f2' = 113; 'f3' = 114; 'f4' = 115; 'f5' = 116; 'f6' = 117; 'f7' = 118;
    'f8' = 119; 'f9' = 120; 'f10' = 121; 'f11' = 122; 'f12' = 123
}.GetEnumerator() | ForEach-Object { $KEY_MAP[$_.Key] = $_.Value }

function Resolve-KeyCodes([object[]]$names) {
    $codes = [System.Collections.Generic.List[int]]::new()
    foreach ($item in $names) {
        $name = ([string]$item).Trim().ToLowerInvariant()
        if ($name -eq '') { continue }
        if ($name.Length -eq 1) {
            $ch = $name.ToUpperInvariant()[0]
            $code = [int]$ch
            if (($code -ge 65 -and $code -le 90) -or ($code -ge 48 -and $code -le 57)) { $codes.Add($code); continue }
        }
        if ($KEY_MAP.ContainsKey($name)) { $codes.Add([int]$KEY_MAP[$name]); continue }
        throw ("unknown-key:" + $name)
    }
    if ($codes.Count -eq 0) { throw 'empty-keys' }
    return $codes.ToArray()
}

# ---------------------------------------------------------------- UIA tree
$script:UiaLoaded = $false
function Ensure-Uia {
    if ($script:UiaLoaded) { return }
    Add-Type -AssemblyName UIAutomationClient -ErrorAction Stop
    Add-Type -AssemblyName UIAutomationTypes -ErrorAction Stop
    $script:UiaLoaded = $true
}

# The model needs element bounds it can trust, not pixel guesses: vision says
# "this is a dialog", UIA says "the OK button is at x,y and it is clickable".
function Get-GuestUia([int]$maxDepth, [int]$maxNodes) {
    Ensure-Uia
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $nodes = [System.Collections.Generic.List[object]]::new()
    $typeNames = 'Button|Edit|ComboBox|MenuItem|CheckBox|RadioButton|TabItem|ListItem|Hyperlink|Window|Pane|Document|Tree|DataGrid|Slider|ProgressBar' -split '\|'

    $visit = {
        param($el, $depth, $path)
        if ($nodes.Count -ge $maxNodes) { return }
        try {
            $ct = $el.Current.ControlType
            $name = $el.Current.Name
            $id = $el.Current.AutomationId
            $cls = $el.Current.ClassName
            $enabled = $el.Current.IsEnabled
            $offscreen = $el.Current.IsOffscreen
            $ctName = $ct.ProgrammaticName -replace '^ControlType\.', ''
            $keep = ($depth -le 1) -or ($typeNames -contains $ctName) -or ($name -and $name.Length -gt 0)
            if ($keep -and -not $offscreen) {
                $r = $el.Current.BoundingRectangle
                $ok = $true
                if ([double]::IsNaN($r.Width)) { $ok = $false }
                if ($ok -and ($r.Width -le 0 -or $r.Height -le 0)) { $ok = $false }
                if ($ok) {
                    $nodes.Add([pscustomobject]@{
                        n = $name
                        t = $ctName
                        a = $id
                        c = $cls
                        e = [bool]$enabled
                        x = [int]$r.X
                        y = [int]$r.Y
                        w = [int]$r.Width
                        h = [int]$r.Height
                        p = $path
                        d = $depth
                    })
                }
            }
        } catch { }
        if ($depth -ge $maxDepth) { return }
        try {
            $child = $walker.GetFirstChild($el)
            $i = 0
            while ($null -ne $child -and $nodes.Count -lt $maxNodes) {
                $visit.Invoke($child, ($depth + 1), ($path + '/' + $i)) | Out-Null
                $child = $walker.GetNextSibling($child)
                $i++
            }
        } catch { }
    }

    $visit.Invoke($root, 0, '') | Out-Null
    $fg = [VdGuest]::Foreground()
    return [pscustomobject]@{
        fg    = $fg
        count = $nodes.Count
        trunc = ($nodes.Count -ge $maxNodes)
        nodes = $nodes
    }
}

# ---------------------------------------------------------------- commands
function Invoke-GuestCommand([string]$json) {
    # A malformed or partially received command must not tear down the stream:
    # the host would otherwise lose the picture for the 2 s reconnect cycle.
    try {
        $o = $json | ConvertFrom-Json
    } catch {
        Write-AgentLog ('bad-json ' + $_.Exception.Message)
        return $false
    }
    if ($null -eq $o) { return $false }
    $id = 0
    if ($o.PSObject.Properties['id']) { $id = [int]$o.id }
    $cmd = [string]$o.cmd
    $ok = $true
    $err = ''
    try {
        switch ($cmd) {
            'ping' { }
            'move' {
                $x = [int]([double]$o.x * $script:Screen.Width) + $script:Screen.X
                $y = [int]([double]$o.y * $script:Screen.Height) + $script:Screen.Y
                if ($o.PSObject.Properties['raw'] -and $o.raw) { [void][VdGuest]::MoveRaw($x, $y) }
                else { [void][VdGuest]::MoveAbs($x, $y) }
            }
            'down' { [void][VdGuest]::Btn([string]$o.button, $true) }
            'up' { [void][VdGuest]::Btn([string]$o.button, $false) }
            'click' {
                if ($o.PSObject.Properties['x']) {
                    $x = [int]([double]$o.x * $script:Screen.Width) + $script:Screen.X
                    $y = [int]([double]$o.y * $script:Screen.Height) + $script:Screen.Y
                    [void][VdGuest]::MoveAbs($x, $y)
                    Start-Sleep -Milliseconds 12
                }
                $b = if ($o.PSObject.Properties['button']) { [string]$o.button } else { 'left' }
                $times = if ($o.PSObject.Properties['clicks']) { [int]$o.clicks } else { 1 }
                if ($times -lt 1) { $times = 1 }
                if ($times -gt 3) { $times = 3 }
                for ($i = 0; $i -lt $times; $i++) {
                    [void][VdGuest]::Btn($b, $true)
                    Start-Sleep -Milliseconds 30
                    [void][VdGuest]::Btn($b, $false)
                    Start-Sleep -Milliseconds 30
                }
            }
            'drag' {
                $x1 = [int]([double]$o.x1 * $script:Screen.Width) + $script:Screen.X
                $y1 = [int]([double]$o.y1 * $script:Screen.Height) + $script:Screen.Y
                $x2 = [int]([double]$o.x2 * $script:Screen.Width) + $script:Screen.X
                $y2 = [int]([double]$o.y2 * $script:Screen.Height) + $script:Screen.Y
                [void][VdGuest]::MoveAbs($x1, $y1)
                Start-Sleep -Milliseconds 20
                [void][VdGuest]::Btn('left', $true)
                $steps = if ($o.PSObject.Properties['steps']) { [int]$o.steps } else { 12 }
                if ($steps -lt 2) { $steps = 2 }
                if ($steps -gt 40) { $steps = 40 }
                for ($s = 1; $s -le $steps; $s++) {
                    $t = $s / $steps
                    $cx = [int]($x1 + ($x2 - $x1) * $t)
                    $cy = [int]($y1 + ($y2 - $y1) * $t)
                    [void][VdGuest]::MoveAbs($cx, $cy)
                    Start-Sleep -Milliseconds 8
                }
                Start-Sleep -Milliseconds 20
                [void][VdGuest]::Btn('left', $false)
            }
            'scroll' {
                if ($o.PSObject.Properties['x']) {
                    $x = [int]([double]$o.x * $script:Screen.Width) + $script:Screen.X
                    $y = [int]([double]$o.y * $script:Screen.Height) + $script:Screen.Y
                    [void][VdGuest]::MoveAbs($x, $y)
                }
                $d = [int]$o.delta
                if ($d -eq 0) { $d = -120 }
                [void][VdGuest]::Wheel($d)
            }
            'key' {
                $keys = @()
                if ($o.PSObject.Properties['keys']) { $keys = @($o.keys) }
                elseif ($o.PSObject.Properties['combo']) { $keys = @(([string]$o.combo) -split '\+') }
                [void][VdGuest]::Chord((Resolve-KeyCodes $keys))
            }
            'hold' {
                $down = [bool]$o.down
                [void][VdGuest]::Hold((Resolve-KeyCodes @($o.keys)), $down)
            }
            'type' {
                if ($o.PSObject.Properties['text']) { [void][VdGuest]::Type([string]$o.text) }
            }
            'uia' {
                $depth = if ($o.PSObject.Properties['depth']) { [int]$o.depth } else { 4 }
                $cap = if ($o.PSObject.Properties['max']) { [int]$o.max } else { 260 }
                $tree = Get-GuestUia $depth $cap
                $payload = ($tree | ConvertTo-Json -Depth 6 -Compress)
                Send-Reply 'VDUI' $id $true $payload
                return $true
            }
            'fg' {
                Send-Reply 'VDUI' $id $true (([pscustomobject]@{ fg = [VdGuest]::Foreground() }) | ConvertTo-Json -Compress)
                return $true
            }
            'run' {
                $p = [string]$o.path
                if ($p -eq '') { throw 'empty-path' }
                $a = if ($o.PSObject.Properties['args']) { [string]$o.args } else { $null }
                if ($a) { Start-Process -FilePath $p -ArgumentList $a } else { Start-Process -FilePath $p }
            }
            'quit' { $script:Stop = $true }
            default { throw ('unknown-cmd:' + $cmd) }
        }
    } catch {
        $ok = $false
        $err = $_.Exception.Message
        Write-AgentLog ("cmd-fail " + $cmd + " " + $err)
    }
    Send-Reply 'VDOK' $id $ok $err
    return $ok
}

function Send-Reply([string]$tag, [int]$id, [bool]$ok, [string]$text) {
    Write-Magic $tag
    $script:Bw.Write([int]$id)
    $script:Bw.Write([int]($(if ($ok) { 1 } else { 0 })))
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
    $script:Bw.Write([int]$bytes.Length)
    if ($bytes.Length) { $script:Stream.Write($bytes, 0, $bytes.Length) }
    $script:Bw.Flush()
}

# ---------------------------------------------------------------- host addr
function Resolve-HostAddress {
    if ($HostOverride) { return $HostOverride }
    try {
        $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
            Sort-Object RouteMetric | Select-Object -First 1
        if ($route -and $route.NextHop) { return $route.NextHop }
    } catch { Write-AgentLog ('route-fail ' + $_.Exception.Message) }
    try {
        $ip = [System.Net.Dns]::GetHostAddresses([System.Net.Dns]::GetHostName()) |
            Where-Object { $_.AddressFamily -eq 'InterNetwork' -and $_.IPAddress -ne '127.0.0.1' } |
            Select-Object -First 1
        if ($ip) {
            $p = $ip.Address -split '\.'
            return ($p[0] + '.' + $p[1] + '.' + $p[2] + '.1')
        }
    } catch { Write-AgentLog ('fallback-fail ' + $_.Exception.Message) }
    return '127.0.0.1'
}

$jpegCodec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() |
    Where-Object { $_.MimeType -eq 'image/jpeg' } | Select-Object -First 1
$encParams = New-Object System.Drawing.Imaging.EncoderParameters(1)
$encParams.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter(
    [System.Drawing.Imaging.Encoder]::Quality, [long]$Quality)

function ConvertTo-GuestJpeg([System.Drawing.Bitmap]$bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, $jpegCodec, $encParams)
    $b = $ms.ToArray()
    $ms.Dispose()
    # The leading comma keeps this a single-byte[] item. Returning it bare makes
    # PowerShell unroll it into Object[], and BinaryWriter.Write(Object[]) then
    # binds to Write(byte) and emits ONE byte — the frame header claims 190 KB
    # while the wire carries 1, so the peer never sees a complete frame.
    return , $b
}

# ---------------------------------------------------------------- main loop
# Local debugging only. The sandbox guest normally connects to the host and
# never touches disk; passing -Dump writes the first encoded frame to disk so
# the capture/encode path can be checked independently of the TCP link.
if ($Dump) {
    try {
        Add-Type -AssemblyName System.Drawing
        $d = New-Object System.Drawing.Bitmap 1920, 1080
        $dg = [System.Drawing.Graphics]::FromImage($d)
        $ds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $dg.CopyFromScreen($ds.X, $ds.Y, 0, 0, $d.Size)
        $dj = ConvertTo-GuestJpeg $d
        [System.IO.File]::WriteAllBytes($Dump, $dj)
        Write-Host ('dumped ' + $dj.Length + ' bytes to ' + $Dump)
        $dg.Dispose(); $d.Dispose()
    } catch {
        Write-Host ('dump-fail ' + $_.Exception.Message)
    }
    return
}

$hostIp = Resolve-HostAddress
Write-AgentLog ('start host=' + $hostIp + ' port=' + $Port + ' fps=' + $Fps + ' q=' + $Quality)

$script:Stop = $false
$seq = 0

while (-not $script:Stop) {
    $client = $null
    try {
        $client = New-Object System.Net.Sockets.TcpClient
        $client.Connect($hostIp, $Port)
        $client.NoDelay = $true
        $script:Stream = $client.GetStream()
        $script:Bw = New-Object System.IO.BinaryWriter($script:Stream)

        $script:Screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $script:SeqOut = 0
        $script:LinkDown = $false
        Write-Magic 'VDHL'
        $script:Bw.Write([int]$script:Screen.Width)
        $script:Bw.Write([int]$script:Screen.Height)
        $script:Bw.Write([int][VdGuest]::VirtLeft())
        $script:Bw.Write([int][VdGuest]::VirtTop())
        $script:Bw.Write([int][VdGuest]::VirtWidth())
        $script:Bw.Write([int][VdGuest]::VirtHeight())
        $script:Bw.Write([int]$Quality)
        $script:Bw.Flush()
        Write-AgentLog ('connected screen=' + $script:Screen.Width + 'x' + $script:Screen.Height)

        $interval = [int](1000 / $Fps)
        if ($interval -lt 40) { $interval = 40 }
        $frame = New-Object System.Drawing.Bitmap($script:Screen.Width, $script:Screen.Height)
        $gfx = [System.Drawing.Graphics]::FromImage($frame)
        $lastHash = [long]0
        $lastKey = 0
        $lastCursor = @(-9, -9, -9, -9)
        $rxBuf = New-Object byte[] 65536
        $rx = New-Object System.IO.MemoryStream
        $script:Stream.ReadTimeout = $interval

        try {
            $gfx.CopyFromScreen($script:Screen.X, $script:Screen.Y, 0, 0, $frame.Size)
        } catch {
            Write-AgentLog ('capture-fail ' + $_.Exception.Message)
            Send-Reply 'VDOK' 0 $false 'capture-unavailable'
        }

        # A dead link must break out and reconnect, not spin and fill the log.
        while (-not $script:Stop -and -not $script:LinkDown) {
            $t0 = [Environment]::TickCount

            # ---- commands in ----
            try {
                while ($script:Stream.DataAvailable) {
                    $n = $script:Stream.Read($rxBuf, 0, $rxBuf.Length)
                    if ($n -le 0) { throw 'peer-closed' }
                    $rx.Write($rxBuf, 0, $n)
                }
            } catch [System.TimeoutException] { } catch {
                $script:LinkDown = $true
                Write-AgentLog ('read-fail ' + $_.Exception.Message)
                break
            }

            $all = $rx.ToArray()
            $pos = 0
            while ($all.Length - $pos -ge 8) {
                # Renamed from $magic: in script scope that assignment overwrote
                # the $MAGIC lookup table (case-insensitive), breaking every
                # subsequent write.
                $headTag = [System.Text.Encoding]::ASCII.GetString($all[$pos..($pos + 3)])
                if ($headTag -ne 'VDCT') { $pos++; continue }
                $clen = [BitConverter]::ToInt32($all, $pos + 4)
                if ($clen -le 0 -or $clen -gt 262144) { $pos++; continue }
                if ($all.Length - $pos - 8 -lt $clen) { break }
                $payload = [System.Text.Encoding]::UTF8.GetString($all, $pos + 8, $clen)
                $pos += 8 + $clen
                try { Invoke-GuestCommand $payload | Out-Null } catch {
                    Write-AgentLog ('cmd-crash ' + $_.Exception.Message)
                }
            }
            if ($pos -gt 0) {
                $rx.SetLength(0)
                if ($all.Length - $pos -gt 0) { $rx.Write($all, $pos, $all.Length - $pos) }
            }

            # ---- frame out, only when the pixels moved ----
            try {
                $gfx.CopyFromScreen($script:Screen.X, $script:Screen.Y, 0, 0, $frame.Size)
                $hash = [VdGuest]::SampleHash($frame)
                $now = [Environment]::TickCount
                if ($script:SeqOut -lt 3) {
                    Write-AgentLog ('check hash=' + $hash + ' last=' + $lastHash + ' now=' + $now + ' lastKey=' + $lastKey)
                }
                if ($hash -ne $lastHash -or ($now - $lastKey) -gt 2000) {
                    $lastHash = $hash
                    $lastKey = $now
                    $script:SeqOut = $script:SeqOut + 1
                    $jpg = ConvertTo-GuestJpeg $frame
                    Write-Magic 'VDFR'
                    $script:Bw.Write([int]$script:SeqOut)
                    $script:Bw.Write([int]$frame.Width)
                    $script:Bw.Write([int]$frame.Height)
                    $script:Bw.Write([int]$jpg.Length)
                    # Three-argument Stream.Write: unambiguous, unlike
                    # BinaryWriter.Write(array) which can bind to a scalar overload.
                    $script:Stream.Write($jpg, 0, $jpg.Length)
                    $script:Bw.Flush()
                    $script:WriteFails = 0
                    Write-AgentLog ('frame-out ' + $script:SeqOut + ' ' + $jpg.Length + 'B')
                }
            } catch {
                # "Screen not capturable" must keep running (host shows a
                # placeholder), "socket is gone" must reconnect. Matching the
                # message text cannot work: exception strings are localized, and a
                # Chinese host reports a reset link as 无法将数据写入传输连接. The
                # exception type plus a consecutive-failure count is language free,
                # and it is what actually let the agent recover after a host restart.
                $msg = $_.Exception.Message
                $isIo = ($_.Exception -is [System.IO.IOException]) -or
                    ($_.Exception.GetType().Name -match 'Socket|Network|IO') -or
                    ($_.Exception.InnerException -is [System.Net.Sockets.SocketException])
                if ($null -eq $script:WriteFails) { $script:WriteFails = 0 }
                if ($isIo) {
                    $script:WriteFails++
                    if ($script:WriteFails -ge 3) {
                        $script:WriteFails = 0
                        $script:LinkDown = $true
                        Write-AgentLog 'link-down after repeated write failures'
                    }
                } else {
                    $script:WriteFails = 0
                }
                Write-AgentLog ('frame-fail ' + $msg)
            }

            $c = [VdGuest]::Cursor()
            if ($c[0] -ne $lastCursor[0] -or $c[1] -ne $lastCursor[1] -or
                $c[2] -ne $lastCursor[2] -or $c[3] -ne $lastCursor[3]) {
                $lastCursor = $c
                Write-Magic 'VDCU'
                $script:Bw.Write([int]$c[0])
                $script:Bw.Write([int]$c[1])
                $script:Bw.Write([int]$c[2])
                $script:Bw.Write([int]$c[3])
                $script:Bw.Flush()
            }

            if ($Once) {
                # Give the kernel time to push a large frame out: closing right
                # after Flush makes Windows RST and the peer loses the tail.
                Start-Sleep -Milliseconds 800
                break
            }
            $spent = [Environment]::TickCount - $t0
            if ($spent -lt $interval) { Start-Sleep -Milliseconds ($interval - $spent) }
        }
        $gfx.Dispose(); $frame.Dispose(); $rx.Dispose()
    } catch {
        # ScriptStackTrace names the failing line, which the bare message never does.
        Write-AgentLog ('conn-fail ' + $_.Exception.Message + ' @ ' + $_.ScriptStackTrace)
    } finally {
        try { if ($client) { $client.Close() } } catch {}
    }
    if ($Once) { break }
    Start-Sleep -Seconds 2
}
Write-AgentLog 'stopped'
