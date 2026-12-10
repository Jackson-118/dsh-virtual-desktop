param(
  [Parameter(Mandatory = $true)][int64]$Hwnd,
  [Parameter(Mandatory = $true)][ValidateSet('click', 'move', 'down', 'up', 'type', 'key', 'wheel', 'winmove', 'raise')][string]$Action,
  [int]$X = 0,
  [int]$Y = 0,
  [string]$Text = "",
  [string]$Key = "",
  [string]$Button = "left",
  [int]$Delta = -120,
  [string]$DesktopName = ""
)

# Input into a window that lives on the second desktop, WITHOUT touching the
# physical mouse or keyboard. Everything is a window message (PostMessage), so
# the user's cursor never moves and their foreground window never changes.
#
# Coordinates are CLIENT coordinates of the target window (0,0 = top-left of its
# client area). For `type` the message goes to the deepest text child, because a
# frame window ignores WM_CHAR.

$ErrorActionPreference = 'Stop'

$native = @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class VdInput {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  // Opening the desktop is what makes its windows addressable from here:
  // IsWindow reports false for a handle that lives on a desktop this process
  // has no handle to, even though PostMessage would accept it.
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr OpenDesktop(string name, int flags, bool inherit, uint access);
  [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr h);
  [DllImport("user32.dll")] public static extern bool EnumDesktopWindows(IntPtr desk, EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
  [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr h, ref POINT p);
  [DllImport("user32.dll")] public static extern IntPtr ChildWindowFromPointEx(IntPtr h, POINT p, uint flags);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);

  // Move a window on the second desktop. SWP_NOSIZE | SWP_NOZORDER |
  // SWP_NOACTIVATE: only the position changes, nothing is raised or focused, so
  // the desktop the user is sitting on is not disturbed.
  public static bool MoveTo(IntPtr h, int x, int y) {
    return SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
  }
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

  public static string ClassOf(IntPtr h) {
    StringBuilder c = new StringBuilder(200); GetClassName(h, c, 200); return c.ToString();
  }

  // Deepest child that looks like a text editor, else the window itself.
  public static IntPtr TextTarget(IntPtr h) {
    IntPtr best = h;
    EnumChildWindows(h, delegate(IntPtr c, IntPtr l) {
      string cn = ClassOf(c);
      if (cn.IndexOf("RichEdit", StringComparison.OrdinalIgnoreCase) >= 0 ||
          cn.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0 ||
          cn.IndexOf("Scintilla", StringComparison.OrdinalIgnoreCase) >= 0 ||
          cn.IndexOf("RICHEDIT", StringComparison.OrdinalIgnoreCase) >= 0) {
        best = c;
      }
      return true;
    }, IntPtr.Zero);
    return best;
  }

  public static IntPtr LParam(int x, int y) { return (IntPtr)((y << 16) | (x & 0xFFFF)); }
  public static IntPtr WheelParam(int delta) { return (IntPtr)((delta << 16) & 0xFFFF0000); }

  public static bool Click(IntPtr h, int x, int y, bool right) {
    POINT p; p.X = x; p.Y = y;
    IntPtr t = HitTest(h, ref p);
    IntPtr lp = LParam(p.X, p.Y);
    PostMessage(t, 0x0200, IntPtr.Zero, lp);           // WM_MOUSEMOVE
    System.Threading.Thread.Sleep(10);
    if (right) {
      PostMessage(t, 0x0204, (IntPtr)2, lp);           // WM_RBUTTONDOWN
      System.Threading.Thread.Sleep(10);
      PostMessage(t, 0x0205, IntPtr.Zero, lp);         // WM_RBUTTONUP
    } else {
      PostMessage(t, 0x0201, (IntPtr)1, lp);           // WM_LBUTTONDOWN
      System.Threading.Thread.Sleep(10);
      PostMessage(t, 0x0202, IntPtr.Zero, lp);         // WM_LBUTTONUP
    }
    return true;
  }

  // A frame window does not forward mouse messages to its children, so a click
  // at the button's coordinates would land on the frame and do nothing. Walk
  // down to the deepest child under the point and translate the point into that
  // child's client space - that is what a real cursor would hit.
  public static IntPtr HitTest(IntPtr h, ref POINT p) {
    IntPtr cur = h;
    while (true) {
      IntPtr child = ChildWindowFromPointEx(cur, p, 0x0001 | 0x0002); // SKIPINVISIBLE | SKIPDISABLED
      if (child == IntPtr.Zero || child == cur) return cur;
      POINT s = p;
      ClientToScreen(cur, ref s);
      ScreenToClient(child, ref s);
      p = s;
      cur = child;
    }
  }

  public static string Down(IntPtr h, int x, int y) {
    POINT p; p.X = x; p.Y = y;
    IntPtr t = HitTest(h, ref p);
    PostMessage(t, 0x0201, (IntPtr)1, LParam(p.X, p.Y));
    return "0x" + t.ToInt64().ToString("X");
  }

  public static string Up(IntPtr h, int x, int y) {
    POINT p; p.X = x; p.Y = y;
    IntPtr t = HitTest(h, ref p);
    PostMessage(t, 0x0202, IntPtr.Zero, LParam(p.X, p.Y));
    return "0x" + t.ToInt64().ToString("X");
  }

  public static string MovePointer(IntPtr h, int x, int y) {
    POINT p; p.X = x; p.Y = y;
    IntPtr t = HitTest(h, ref p);
    PostMessage(t, 0x0200, IntPtr.Zero, LParam(p.X, p.Y));
    return "0x" + t.ToInt64().ToString("X");
  }

  public static int TypeText(IntPtr h, string text) {
    IntPtr t = TextTarget(h);
    int n = 0;
    foreach (char ch in text) {
      if (ch == '\n') { PostMessage(t, 0x0102, (IntPtr)13, (IntPtr)1); }
      else if (ch == '\t') { PostMessage(t, 0x0102, (IntPtr)9, (IntPtr)1); }
      else { PostMessage(t, 0x0102, (IntPtr)ch, (IntPtr)1); }
      n++;
      System.Threading.Thread.Sleep(6);
    }
    return n;
  }

  public static void KeyPress(IntPtr h, uint vk) {
    IntPtr t = TextTarget(h);
    PostMessage(t, 0x0100, (IntPtr)vk, (IntPtr)1);       // WM_KEYDOWN
    System.Threading.Thread.Sleep(12);
    PostMessage(t, 0x0101, (IntPtr)vk, (IntPtr)(1 | 0xC0000000)); // WM_KEYUP
    if (vk == 0x0D || vk == 0x09 || vk == 0x08) {
      PostMessage(t, 0x0102, (IntPtr)vk, (IntPtr)1);     // WM_CHAR for editing keys
    }
  }

  public static string ClientSize(IntPtr h) {
    RECT r; if (!GetClientRect(h, out r)) return "";
    return (r.R - r.L) + "x" + (r.B - r.T);
  }
}
"@
Add-Type -TypeDefinition $native

$w = [IntPtr]$Hwnd
$deskHandle = [IntPtr]::Zero
if ($DesktopName -ne '') {
  $deskHandle = [VdInput]::OpenDesktop($DesktopName, 0, $false, 0x000F01FF)
  if ($deskHandle -ne [IntPtr]::Zero) {
    # Enumerating once is what makes the desktop's window handles addressable
    # from this process: user32 resolves them while walking the desktop, and
    # until then every IsWindow/GetClientRect/PostMessage answers 1400 here.
    $noop = [VdInput+EnumProc]{ param($hw, $l) return $true }
    [void][VdInput]::EnumDesktopWindows($deskHandle, $noop, [IntPtr]::Zero)
  }
}
if ($deskHandle -eq [IntPtr]::Zero -and -not [VdInput]::IsWindow($w)) {
  '{"ok":false,"error":"bad-hwnd"}'
  exit 2
}

$vkMap = @{
  'enter' = 0x0D; 'tab' = 0x09; 'esc' = 0x1B; 'escape' = 0x1B; 'back' = 0x08
  'backspace' = 0x08; 'delete' = 0x2E; 'del' = 0x2E; 'space' = 0x20
  'up' = 0x26; 'down' = 0x28; 'left' = 0x25; 'right' = 0x27
  'home' = 0x24; 'end' = 0x23; 'f5' = 0x74
}

$detail = ''
switch ($Action) {
  'click' { [void][VdInput]::Click($w, $X, $Y, ($Button -eq 'right')); $detail = "click $X,$Y" }
  'down' { $t = [VdInput]::Down($w, $X, $Y); $detail = "down $X,$Y -> $t" }
  'up' { $t = [VdInput]::Up($w, $X, $Y); $detail = "up $X,$Y -> $t" }
  'move' { $t = [VdInput]::MovePointer($w, $X, $Y); $detail = "move $X,$Y -> $t" }
  'wheel' {
    $p = New-Object VdInput+POINT
    $p.X = $X; $p.Y = $Y
    [void][VdInput]::ClientToScreen($w, [ref]$p)
    $lp = [VdInput]::LParam($p.X, $p.Y)
    [void][VdInput]::PostMessage($w, 0x020A, [VdInput]::WheelParam($Delta), $lp)
    $detail = "wheel $Delta at $X,$Y"
  }
  'type' { $n = [VdInput]::TypeText($w, $Text); $detail = "typed $n chars" }
  'winmove' {
    [void][VdInput]::MoveTo($w, $X, $Y)
    $detail = "winmove $X,$Y"
  }
  'raise' {
    # HWND_TOP inside its own desktop; SWP_NOMOVE | NOSIZE | NOACTIVATE so
    # nothing on the user's desktop is disturbed.
    [void][VdInput]::SetWindowPos($w, [IntPtr]::Zero, 0, 0, 0, 0, 0x0001 -bor 0x0002 -bor 0x0010)
    $detail = 'raise'
  }
  'key' {
    $k = $Key.ToLower()
    if ($vkMap.ContainsKey($k)) { [VdInput]::KeyPress($w, [uint32]$vkMap[$k]); $detail = "key $k" }
    else { '{"ok":false,"error":"unknown-key"}'; exit 3 }
  }
}

Start-Sleep -Milliseconds 60
[pscustomobject]@{
  ok     = $true
  hwnd   = $Hwnd
  action = $Action
  detail = $detail
  client = [VdInput]::ClientSize($w)
  target = [VdInput]::ClassOf([VdInput]::TextTarget($w))
} | ConvertTo-Json -Compress
