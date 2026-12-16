// guestkey.cs — 在子会话里接收宿主发来的按键指令，用 SendInput 注入到子会话桌面。
// 只允许在子会话运行；控制台会话启动会立刻退出。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

static class GuestKey
{
    // f41-T03a 构建版本戳：宿主把同一串写进 %APPDATA%\dsh-virtual-desktop\guestkey.version，
    // guestkey.log 启动行可见，用来判断子会话里跑的是不是带自动化命令的新版
    //（旧版对新命令静默忽略，靠 PING 探活 + 版本戳定位"没生效"）。
    // f59/问题C：新增 EDGE 命令（子会话内启动独立 profile 的 Edge）→ 版本戳升级。
    // f60/点图标：新增 FIXEDGE 命令（把子会话 Edge .lnk 改成独立 profile 参数，宿主
    // 连线后自动发一次）→ 版本戳升级到 f60-edge。
    // f61/公共桌面兜底：新增 WMI 事件型 Edge 启动守卫（Public Desktop 那份 .lnk 因
    // ACL 写不动，只能拦它的启动参数）→ 版本戳升级到 f61-edge。
    // f62/残留兜底：f61 真机日志铁证 EDGEGUARD 无提权必失败（ManagementException，
    // Win32_ProcessStartTrace 需管理员），守卫代码保留、失败文案注明 requires admin；
    // FIXEDGE 对 patch 被拒的 .lnk 加删除兜底（仅当用户桌面存在同名已含
    // --user-data-dir= 的副本才删）→ 版本戳升级到 f62-edge。
    // f63/图标重建兜底：f62 真机事件链——Public Desktop 那份坏 .lnk 已被 f62 删除，
    // 用户又在虚拟桌面手动删除用户桌面的 Edge .lnk 并清空回收站 → 主/虚拟桌面两边
    // 都没有 Edge 图标（lead 临时用「开始菜单母本复制回用户桌面」恢复，证明复制母本
    // 可行）。FIXEDGE 扫描结束后新增重建分支：用户桌面完全没有 Edge .lnk 时，从
    // Start Menu\Programs 的母本复制一份回用户桌面；母本没带 --user-data-dir= 就对
    // 副本执行既有 patch 逻辑 → 版本戳升级到 f63-edge。
    // 副作用（如实记录，f60 已拍板接受）：主/子会话是同一 Windows 用户、桌面目录
    // 共享 —— 重建的 .lnk 会同时出现在主桌面和虚拟桌面，参数走 EdgeVD 独立 profile。
    // 子会话里在跑的旧 guestkey 对新命令静默忽略，用户必须「重登一次虚拟桌面」才会
    // 拉起这份新 guestkey；宿主会在重启时按此 tag 自动补部署到 DEPLOY 目录。
    const string BuildTag = "f80-multi";
    const string PipeName = "dsvd_input";
    static readonly string Dir = Path.Combine(Path.GetTempPath(), "vd");
    static readonly string LogPath = Path.Combine(Dir, "guestkey.log");

    /// <summary>f71：运行中 guestkey 的版本/进程标记（%TEMP%\vd\guestkey.runtime.&lt;sid&gt;）。
    /// 宿主不能只信磁盘上的 guestkey.version —— 旧子会话里的老 guestkey 进程还活着，
    /// 重装插件后接回同一子会话，弹窗守卫永远不生效。宿主启动时用「进程 + 此标记」
    /// 判断子会话是否真的跑着新版，不匹配就注销旧子会话重建。</summary>
    public static string RuntimeMarkerPath(int sid) { return Path.Combine(Dir, "guestkey.runtime." + sid); }
    static void WriteRuntimeMarker(uint sid)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            int pid = Process.GetCurrentProcess().Id;
            File.WriteAllText(RuntimeMarkerPath((int)sid), BuildTag + "|" + pid + "|" + sid + "|" + DateTime.Now.Ticks);
        }
        catch { }
    }

    /// <summary>f72：子里实际生效的 DPI 自检（%TEMP%\vd\guestkey.dpi.&lt;sid&gt;）。
    /// guestkey 不碰 UIAutomation，保持 DPI-unaware，GDI 的 DESKTOPHORZRES/HORZRES
    /// 比值就是子会话真实缩放：150% 子会话 = 2560/1707 → pct=150。宿主连上后读它核对。</summary>
    static void WriteSessionDpi(int sid)
    {
        try
        {
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return;
            int pw = GetDeviceCaps(hdc, 118), lw = GetDeviceCaps(hdc, 8);
            int ph = GetDeviceCaps(hdc, 117), lh = GetDeviceCaps(hdc, 10);
            ReleaseDC(IntPtr.Zero, hdc);
            if (pw <= 0 || lw <= 0) return;
            int pct = (int)Math.Round(pw * 100.0 / lw);
            File.WriteAllText(Path.Combine(Dir, "guestkey.dpi." + sid),
                "pct=" + pct + " logical=" + lw + "x" + lh + " phys=" + pw + "x" + ph);
        }
        catch { }
    }

    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
    // f66：子会话桌面「系统错误对话框」自动关。见 StartDesktopDialogGuard 注释块。
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr hParent, EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }

    // ------------------------------------------------------------------
    // f41-T03a：自动化注入（鼠标 / 滚轮 / Unicode 文本 / 虚拟键）常量
    // 协议契约见 docs/f41-design.md §3.5，坐标一律 0~65535 归一化绝对值。
    // ------------------------------------------------------------------
    const uint INPUT_MOUSE = 0;
    const uint INPUT_KEYBOARD = 1;

    const uint MOUSEEVENTF_MOVE = 0x0001;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    const uint MOUSEEVENTF_WHEEL = 0x0800;
    const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const uint KEYEVENTF_UNICODE = 0x0004;

    /// <summary>滚轮一格的标准增量（WHEEL_DELTA）。</summary>
    const int WHEEL_DELTA = 120;
    /// <summary>单次 SendInput 最多投递的 UTF-16 单元数（= 200*2 条 INPUT），防长文本撞系统上限。</summary>
    const int MaxTypeUnitsPerCall = 200;

    // ------------------------------------------------------------------
    // f43：真正退出虚拟桌面时的子会话清理（KILLAPPS）。保守口径：只结束
    // 「本会话 + 有可见标题窗口 + 身份明确 + 非白名单」的进程；任何一项
    // 拿不到或拿不准一律跳过，宁可漏关也绝不误杀系统进程导致子会话崩溃。
    // ------------------------------------------------------------------
    const string KillDonePrefix = "KILLAPPS_DONE";
    static NamedPipeServerStream CommandPipe; // 当前管道实例，仅用于 KILLAPPS 回执

    // f61/公共桌面兜底：WMI 进程启动事件守卫的引用与重启冷却（详见下方 f61 注释块）。
    static System.Management.ManagementEventWatcher edgeGuardWatcher = null; // 持引用，防 GC 停事件
    static DateTime edgeGuardLastLaunch = DateTime.MinValue;                 // 重启冷却，防自激循环

    /// <summary>系统/宿主关键进程白名单（ProcessName 小写、无扩展名）。</summary>
    static readonly string[] KillAppWhitelist = new string[]
    {
        // 桌面外壳与宿主/输入代理本身
        "explorer", "guestkey", "dsvd", "deepseek harness", "credwpf", "launch_session", "layout", "cap",
        // 会话与系统关键进程
        "csrss", "winlogon", "services", "lsass", "svchost", "dwm", "system", "smss", "wininit",
        "userinit", "logonui", "fontdrvhost", "sihost", "ctfmon", "taskhostw", "runtimebroker",
        "searchindexer", "searchhost", "searchapp", "startmenuexperiencehost", "shellinfrastructure",
        "shellexperiencehost", "applicationframehost", "textinputhost", "conhost", "audiodg",
        "spoolsv", "dllhost", "wmiprvse", "rdpclip", "wudfhost", "smartscreen", "lockapp",
        "systemsettings", "securityhealthservice", "taskmgr", "mmc", "regedit", "osk",
        "magnify", "narrator", "sethc", "utilman"
    };

    /// <summary>位于 Windows 目录、但确实属于用户应用的少数可执行文件（记事本/计算器/画图等）。</summary>
    static readonly string[] KillAppUserExeNames = new string[]
    {
        "notepad", "calc", "mspaint", "wordpad", "write", "charmap", "cmd",
        "powershell", "powershell_ise"
    };

    static void Log(string s)
    {
        try { Directory.CreateDirectory(Dir); File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff ") + s + "\r\n"); } catch { }
    }

    static void Key(ushort vk, bool up)
    {
        var ins = new INPUT[1];
        ins[0].type = 1;
        ins[0].U.ki.wVk = vk;
        ins[0].U.ki.wScan = 0;
        ins[0].U.ki.dwFlags = up ? 2u : 0u;
        uint ret = SendInput(1, ins, Marshal.SizeOf(typeof(INPUT)));
        IntPtr fg = GetForegroundWindow();
        var cb = new System.Text.StringBuilder(128); GetClassName(fg, cb, 128);
        var tb = new System.Text.StringBuilder(128); GetWindowText(fg, tb, 128);
        Log("send vk=" + vk + " up=" + up + " ret=" + ret + " err=" + Marshal.GetLastWin32Error() + " fg=" + fg.ToString("X") + " cls=" + cb + " title=" + tb);
    }

    static void Handle(string cmd)
    {
        Log("cmd " + cmd);
        if (cmd == "WIN") Key(0x5B, false);
        else if (cmd == "WINUP") Key(0x5B, true);
        else if (cmd == "ALTDOWN") Key(0x12, false);
        else if (cmd == "ALTUP") Key(0x12, true);
        else if (cmd == "TABDOWN") Key(0x09, false);
        else if (cmd == "TABUP") Key(0x09, true);
        else if (cmd == "F4DOWN") Key(0x73, false);
        else if (cmd == "F4UP") Key(0x73, true);
        else if (cmd == "ALTTAB")
        {
            Key(0x12, false); Key(0x09, false); Key(0x09, true); Key(0x12, true);
        }
        // ---- f41-T03a 起：以上 10 条既有命令（含 PING 的空操作语义）零改动，新命令走追加分支 ----
        else Automation(cmd);
    }

    // ==================================================================
    // f41-T03a：自动化注入命令实现
    //   管道协议（宿主 dsvd.cs 批量 WriteLine，UTF-8 无 BOM，一行一条）：
    //     M  <nx> <ny>        移动光标到归一化绝对坐标
    //     MC <nx> <ny> <b>    移动 + 按下 + 抬起（b: 0 左 1 右 2 中；双击由宿主连发两次）
    //     MD <nx> <ny> <b>    移动 + 按下（拖拽起点）
    //     MU <nx> <ny> <b>    移动 + 抬起（拖拽终点）
    //     W  <nx> <ny> <d>    移动 + 滚轮（d=格数，正=向上，一格 120）
    //     TX <utf8 文本>      逐字符 KEYEVENTF_UNICODE 按下/抬起（行内禁止 \n）
    //     KD <vk>             虚拟键按下
    //     KU <vk>             虚拟键抬起
    //     KILLAPPS            f43 退出清理：结束本会话用户应用，回一行 KILLAPPS_DONE N
    //     EDGE                f59 启动独立 profile 的 Edge（子会话内 Process.Start）
    //     FIXEDGE             f60 修正子会话 Edge 快捷方式参数（点图标也走独立 profile）
    //   f61 的 Edge 守卫不是管道命令：它在 Main() 里独立启动 WMI 事件订阅，
    //   只兜底公共桌面那份写不动的 .lnk，不改变上面任何命令的协议与语义。
    //   未知命令只记日志、不注入，与旧版 guestkey 的静默忽略语义一致。
    // ==================================================================

    /// <summary>把一批 INPUT 一次性投递给当前子会话桌面，失败只记日志不抛出。</summary>
    /// <param name="ins">待投递的输入事件序列（顺序即执行顺序）。</param>
    /// <param name="tag">日志用命令标记，如 "MC"/"TX"/"KD"。</param>
    static void SendEvents(INPUT[] ins, string tag)
    {
        if (ins == null || ins.Length == 0) return;
        uint ret = SendInput((uint)ins.Length, ins, Marshal.SizeOf(typeof(INPUT)));
        if (ret != (uint)ins.Length)
            Log("automation " + tag + " sendinput ret=" + ret + " want=" + ins.Length + " err=" + Marshal.GetLastWin32Error());
    }

    /// <summary>构造一条鼠标 INPUT。</summary>
    static INPUT MouseInput(int nx, int ny, uint flags, int mouseData)
    {
        var one = new INPUT();
        one.type = INPUT_MOUSE;
        one.U.mi.dx = nx;
        one.U.mi.dy = ny;
        one.U.mi.mouseData = unchecked((uint)mouseData);
        one.U.mi.dwFlags = flags;
        one.U.mi.time = 0;
        one.U.mi.extra = IntPtr.Zero;
        return one;
    }

    /// <summary>构造一条键盘 INPUT（wVk=0 且带 KEYEVENTF_UNICODE 时 wScan 即 UTF-16 码元）。</summary>
    static INPUT KeyInput(ushort vk, ushort scan, uint flags)
    {
        var one = new INPUT();
        one.type = INPUT_KEYBOARD;
        one.U.ki.wVk = vk;
        one.U.ki.wScan = scan;
        one.U.ki.dwFlags = flags;
        one.U.ki.time = 0;
        one.U.ki.extra = IntPtr.Zero;
        return one;
    }

    /// <summary>坐标钳制到 0~65535（归一化绝对值域），越界不报错直接夹紧。</summary>
    static int ClampCoord(int v)
    {
        if (v < 0) return 0;
        if (v > 65535) return 65535;
        return v;
    }

    /// <summary>区域无关的整数解析（宿主只发 ASCII 数字，不接受千分位等宽松格式）。</summary>
    static bool TryInt(string s, out int v)
    {
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>按钮序号 → SendInput 标志（0 左 1 右 2 中；其它值按左键，并记日志）。</summary>
    static uint ButtonFlag(int b, bool down)
    {
        switch (b)
        {
            case 1: return down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
            case 2: return down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
            default:
                if (b != 0) Log("automation unknown button b=" + b + " -> left");
                return down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
        }
    }

    /// <summary>该虚拟键是否需要 KEYEVENTF_EXTENDEDKEY（方向键/编辑键/Win/右修饰键等）。</summary>
    static bool IsExtendedKey(int vk)
    {
        switch (vk)
        {
            case 0x21: case 0x22: case 0x23: case 0x24: case 0x25: case 0x26: case 0x27: case 0x28:
            case 0x2C: case 0x2D: case 0x2E:
            case 0x5B: case 0x5C: case 0x5D:
            case 0x6F: case 0x90:
            case 0xA3: case 0xA5:
                return true;
            default:
                return false;
        }
    }

    /// <summary>M：移动光标（MOUSEEVENTF_MOVE|ABSOLUTE）。</summary>
    static void DoMove(int nx, int ny)
    {
        var ins = new INPUT[1];
        ins[0] = MouseInput(nx, ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
        SendEvents(ins, "M");
    }

    /// <summary>MD/MU：移动 + 单键按下或抬起（拖拽用，分开两次调用即可构成拖动）。</summary>
    static void DoButton(int nx, int ny, int b, bool down)
    {
        var ins = new INPUT[2];
        ins[0] = MouseInput(nx, ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
        ins[1] = MouseInput(nx, ny, ButtonFlag(b, down) | MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
        SendEvents(ins, down ? "MD" : "MU");
    }

    /// <summary>MC：移动 + 按下 + 抬起，三条事件同一次 SendInput 投递，保证原子顺序。</summary>
    static void DoClick(int nx, int ny, int b)
    {
        var ins = new INPUT[3];
        ins[0] = MouseInput(nx, ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
        ins[1] = MouseInput(nx, ny, ButtonFlag(b, true) | MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
        ins[2] = MouseInput(nx, ny, ButtonFlag(b, false) | MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
        SendEvents(ins, "MC");
    }

    /// <summary>W：移动 + 滚轮，d 为正向上、负为向下，按 WHEEL_DELTA 换算增量。</summary>
    static void DoWheel(int nx, int ny, int d)
    {
        var ins = new INPUT[2];
        ins[0] = MouseInput(nx, ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
        ins[1] = MouseInput(nx, ny, MOUSEEVENTF_WHEEL, d * WHEEL_DELTA);
        SendEvents(ins, "W");
    }

    /// <summary>f79 DRAG：MD → 分步移动（每步 delayMs）→ MU。用于滑块/物体/窗口的真实拖拽。</summary>
    static void DoDrag(int nx1, int ny1, int nx2, int ny2, int b, int steps, int delayMs)
    {
        if (steps < 4) steps = 4;
        if (steps > 80) steps = 80;
        if (delayMs < 5) delayMs = 5;
        if (delayMs > 60) delayMs = 60;
        DoButton(nx1, ny1, b, true);
        for (int i = 1; i <= steps; i++)
        {
            Thread.Sleep(delayMs);
            float t = i / (float)steps;
            int mx = ClampCoord((int)Math.Round(nx1 + (nx2 - nx1) * t));
            int my = ClampCoord((int)Math.Round(ny1 + (ny2 - ny1) * t));
            var ins = new INPUT[1];
            ins[0] = MouseInput(mx, my, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0);
            SendEvents(ins, "M");
        }
        DoButton(nx2, ny2, b, false);
    }

    /// <summary>
    /// TX：逐字符 Unicode 注入（KEYEVENTF_UNICODE 的 wScan = UTF-16 码元）。
    /// 代理对（emoji 等）按码元逐个投递，Windows 会自行重组，故分片时不得切断代理对。
    /// </summary>
    static void DoType(string text)
    {
        if (string.IsNullOrEmpty(text)) { Log("automation TX empty"); return; }
        int i = 0;
        while (i < text.Length)
        {
            int len = Math.Min(MaxTypeUnitsPerCall, text.Length - i);
            // 分片尾若落在高位代理上，回退一个码元，避免把代理对拆到两次 SendInput 里
            if (i + len < text.Length && len > 1 && char.IsHighSurrogate(text[i + len - 1])) len--;
            var ins = new INPUT[len * 2];
            for (int k = 0; k < len; k++)
            {
                ushort unit = text[i + k];
                ins[2 * k] = KeyInput(0, unit, KEYEVENTF_UNICODE);
                ins[2 * k + 1] = KeyInput(0, unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
            }
            SendEvents(ins, "TX");
            i += len;
        }
        Log("automation TX units=" + text.Length);
    }

    /// <summary>KD/KU：虚拟键按下 / 抬起（组合键由宿主拆成多行批量投递）。</summary>
    static void DoVirtualKey(int vk, bool down)
    {
        if (vk <= 0 || vk > 0xFF) { Log("automation " + (down ? "KD" : "KU") + " bad vk=" + vk); return; }
        uint flags = down ? 0u : KEYEVENTF_KEYUP;
        if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        var ins = new INPUT[1];
        ins[0] = KeyInput((ushort)vk, 0, flags);
        SendEvents(ins, down ? "KD" : "KU");
    }

    /// <summary>名字是否命中给定白名单（大小写不敏感，名字不带扩展名）。</summary>
    static bool InList(string name, string[] list)
    {
        if (string.IsNullOrEmpty(name) || list == null) return false;
        foreach (string s in list)
            if (string.Equals(name, s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 结束当前子会话中的用户应用。返回实际结束数量，skipped 返回所有因保守规则跳过的数量。
    /// 判定链：本会话 + 自己排除 + 有可见标题窗口 + 非白名单 + 路径可读 + 非 Windows 系统目录
    /// （Windows 目录下的记事本/计算器/画图等列入 KillAppUserExeNames 才允许结束）。
    /// </summary>
    static int KillChildApps(out int skipped)
    {
        int killed = 0;
        skipped = 0;
        int meId = Process.GetCurrentProcess().Id;
        int meSession = Process.GetCurrentProcess().SessionId;
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? string.Empty;
        Process[] all = Process.GetProcesses();
        foreach (Process p in all)
        {
            try
            {
                if (p.SessionId != meSession || p.Id == meId) { skipped++; continue; }
                if (p.MainWindowHandle == IntPtr.Zero) { skipped++; continue; }
                string name = p.ProcessName ?? string.Empty;
                if (name.Length == 0 || InList(name, KillAppWhitelist)) { skipped++; continue; }
                string title = p.MainWindowTitle ?? string.Empty;
                if (title.Length == 0) { skipped++; continue; }
                string exe = string.Empty;
                try { exe = p.MainModule.FileName ?? string.Empty; } catch { }
                if (exe.Length == 0) { skipped++; continue; }  // 身份不明，保守跳过
                if (winDir.Length > 0 && exe.StartsWith(winDir + "\\", StringComparison.OrdinalIgnoreCase)
                    && !InList(name, KillAppUserExeNames)) { skipped++; continue; }
                try
                {
                    p.Kill();
                    killed++;
                    Log("automation KILLAPPS kill pid=" + p.Id + " name=" + name + " title=" + title);
                }
                catch (Exception e)
                {
                    skipped++;
                    Log("automation KILLAPPS kill failed pid=" + p.Id + " name=" + name + " " + e.GetType().Name);
                }
            }
            catch (Exception e)
            {
                skipped++;
                Log("automation KILLAPPS inspect failed " + e.GetType().Name + " " + e.Message);
            }
            finally
            {
                try { p.Dispose(); } catch { }
            }
        }
        return killed;
    }

    /// <summary>KILLAPPS 执行完回一行确认，宿主收到后才允许 Disconnect。</summary>
    static void ReplyKillApps(int killed)
    {
        try
        {
            NamedPipeServerStream pipe = CommandPipe;
            if (pipe == null || !pipe.IsConnected) { Log("automation KILLAPPS reply no pipe"); return; }
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(KillDonePrefix + " " + killed + "\r\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
        }
        catch (Exception e) { Log("automation KILLAPPS reply failed " + e.GetType().Name + " " + e.Message); }
    }

    /// <summary>KILLAPPS 命令入口：清理 + 日志 + 管道确认一次完成。</summary>
    static void DoKillApps()
    {
        int skipped = 0;
        int killed = KillChildApps(out skipped);
        Log("automation KILLAPPS killed=" + killed + " skipped=" + skipped);
        ReplyKillApps(killed);
    }

    /// <summary>
    /// f59/问题C：子会话里启动一份带**独立个人资料**的 Edge。
    /// 真因（f57 §29.4 证据链）：主会话 Edge 持有默认 User Data\lockfile 的独占锁，
    /// 子会话（同一 Windows 用户、不同 session）里点 Edge 拿不到锁 → Chromium 的
    /// ProcessSingleton 跨会话找不到消息窗口 → 静默退出，表现为「打不开」。
    /// 带 --user-data-dir=&lt;LOCALAPPDATA&gt;\EdgeVD 就是另一份 profile / 另一把锁，
    /// 与真实桌面的 Edge 完全隔离，永不抢锁；--no-first-run 跳过首次运行向导。
    ///
    /// 关键点：本进程跑在子会话里，Process.Start 起的浏览器**天然属于子会话**，
    /// 用户真实桌面的 Edge 一个字节都不碰。路径只从 Environment / 固定安装路径读取，
    /// 不接受管道参数，杜绝命令注入。启动失败只记日志，绝不让管道处理器抛异常退出。
    /// </summary>
    static void DoOpenEdge()
    {
        try
        {
            // 1) 解析 msedge.exe：只用文件系统路径（§29.4 已在 App Paths 核实到
            //    C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe）。
            //    刻意不引 Microsoft.Win32.Registry —— 保持本文件既有 /r: 引用集不变，
            //    避免「改了引用却没法实编验证」的风险（csc 在本机被安全策略拦截）。
            string exe = "";
            string[] cands = new string[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Microsoft", "Edge", "Application", "msedge.exe")
            };
            foreach (string c in cands)
            {
                if (!string.IsNullOrEmpty(c) && File.Exists(c)) { exe = c; break; }
            }
            if (exe.Length == 0) { Log("automation EDGE failed: msedge.exe not found"); return; }

            // 2) 独立 profile 目录：%LOCALAPPDATA%\EdgeVD（子会话与主桌面同用户 → 同一路径，
            //    但和默认 Microsoft\Edge\User Data 是两份，互不抢锁）。
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) { Log("automation EDGE failed: no LOCALAPPDATA"); return; }
            string profile = Path.Combine(local, "EdgeVD");
            try { Directory.CreateDirectory(profile); } catch (Exception de) { Log("automation EDGE mkdir warn " + de.Message); }

            // 3) 启动：UseShellExecute=true 让 Windows 正常创建子会话进程（与用户 Win+R
            //    敲命令等价）；参数全部是常量，只有 profile 路径来自本机环境。
            var psi = new ProcessStartInfo(exe, "--user-data-dir=\"" + profile + "\" --no-first-run");
            psi.UseShellExecute = true;
            psi.WorkingDirectory = local;
            Process started = Process.Start(psi);
            Log("automation EDGE started pid=" + (started != null ? started.Id.ToString() : "?") +
                " exe=" + exe + " profile=" + profile);
        }
        catch (Exception e) { Log("automation EDGE failed " + e.GetType().Name + " " + e.Message); }
    }

    /// <summary>
    /// f60/点图标：把子会话里所有指向 msedge.exe 的快捷方式（Public Desktop / 用户
    /// Desktop / Start Menu / Quick Launch / 任务栏固定项）的 Arguments 改成
    /// --user-data-dir=&lt;LOCALAPPDATA&gt;\EdgeVD --no-first-run，让「手动点图标」这条
    /// 启动路径与 f59 的 vd_open_edge 走同一份独立个人资料，不再与主会话 Edge 抢
    /// 默认 User Data\lockfile（f57 §29.4 已核实真因）。
    ///
    /// 关键性质：
    ///  1) 幂等：Arguments 已含 --user-data-dir= 的 .lnk 直接跳过，重复执行无害 ——
    ///     Edge 升级重建快捷方式后，宿主下次连线再跑一次即可自愈；
    ///  2) 白名单：只扫标准快捷方式目录、只改 TargetPath 以 msedge.exe 结尾的 .lnk，
    ///     任何一个改不动都只记日志，绝不让管道处理器抛异常退出；
    ///  3) 零新增引用：WScript.Shell COM 用 Type.GetTypeFromProgID + 反射调用，
    ///     BindingFlags/ReleaseComObject 都在既有 mscorlib 引用集里（csc 在本机被
    ///     安全策略拦截，必须保证 /r: 与 f59 完全一致，无法实编验证）；
    ///  4) 一次性配置修正：不改注册表、不注入输入、不启停任何进程。
    ///
    /// 已知取舍（如实记录）：主/子会话是同一 Windows 用户，快捷方式目录共享 ——
    /// 因此真实桌面以后点 Edge 图标也会走这份 EdgeVD 独立 profile；但**正在运行的
    /// 主会话 Edge 进程与其默认 profile 一字节不碰**（本函数只重写 .lnk 文本）。
    /// 原始 Arguments 写进 guestkey.log（oldArgs='...'），可手工改回。
    ///  5) f63/图标重建兜底：扫描结束后若用户桌面**完全没有** Edge .lnk（任何文件名
    ///     含 edge 的 .lnk 都算，防覆盖用户自定义快捷方式），从 Start Menu\Programs
    ///     的母本复制一份回用户桌面（母本没参数则对副本执行与扫描相同的参数修正）。
    ///     失败只记日志，绝不影响扫描与既有逻辑；副作用见文件头 f63 注释。
    /// </summary>
    static void DoFixEdgeShortcuts()
    {
        string profile = "";
        string args = "";
        try
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) { Log("automation FIXEDGE failed: no LOCALAPPDATA"); return; }
            profile = Path.Combine(local, "EdgeVD");
            try { Directory.CreateDirectory(profile); } catch (Exception de) { Log("automation FIXEDGE mkdir warn " + de.Message); }
            args = "--user-data-dir=\"" + profile + "\" --no-first-run";
        }
        catch (Exception e) { Log("automation FIXEDGE failed early " + e.GetType().Name + " " + e.Message); return; }

        Type shellType = null;
        object shell = null;
        try
        {
            shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) { Log("automation FIXEDGE failed: WScript.Shell COM unavailable"); return; }
            shell = Activator.CreateInstance(shellType);
        }
        catch (Exception e) { Log("automation FIXEDGE failed COM " + e.GetType().Name + " " + e.Message); return; }
        if (shell == null) { Log("automation FIXEDGE failed: WScript.Shell COM null"); return; }

        // 候选目录：只取「当前用户 + Public」的标准快捷方式位置，不递归到无关目录。
        var dirs = new System.Collections.Generic.List<string>();
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) ?? string.Empty;
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) ?? string.Empty;
        AddIfDir(dirs, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddIfDir(dirs, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        if (roaming.Length > 0)
        {
            AddIfDir(dirs, Path.Combine(roaming, "Microsoft", "Windows", "Start Menu", "Programs"));
            AddIfDir(dirs, Path.Combine(roaming, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"));
            AddIfDir(dirs, Path.Combine(roaming, "Microsoft", "Internet Explorer", "Quick Launch"));
        }
        if (common.Length > 0)
            AddIfDir(dirs, Path.Combine(common, "Microsoft", "Windows", "Start Menu", "Programs"));

        int scanned = 0, patched = 0, skipped = 0, failed = 0;
        // f63/图标重建：Start Menu\Programs 母本候选（扫描时顺带收集）与固定路径。
        // masterPatched = 已带 --user-data-dir= 的母本（首选）；masterPlain = 尚无参数
        // 的母本（复制后走下方同款 patch）。取母本「二选一取稳的」落成三级回退：
        // 扫描收集的带参母本 > 固定路径 roamingSM\Microsoft Edge.lnk > 扫描收集的无参母本。
        string roamingSM = roaming.Length > 0 ? Path.Combine(roaming, "Microsoft", "Windows", "Start Menu", "Programs") : "";
        string commonSM = common.Length > 0 ? Path.Combine(common, "Microsoft", "Windows", "Start Menu", "Programs") : "";
        string masterPatched = "";
        string masterPlain = "";
        System.Reflection.BindingFlags mf = System.Reflection.BindingFlags.InvokeMethod;
        System.Reflection.BindingFlags gp = System.Reflection.BindingFlags.GetProperty;
        System.Reflection.BindingFlags sp = System.Reflection.BindingFlags.SetProperty;
        foreach (string dir in dirs)
        {
            string[] lnks;
            try { lnks = Directory.GetFiles(dir, "*.lnk", SearchOption.TopDirectoryOnly); }
            catch (Exception e) { Log("automation FIXEDGE scan failed dir=" + dir + " " + e.GetType().Name); continue; }
            foreach (string lnk in lnks)
            {
                scanned++;
                object sc = null;
                string target = ""; // f62: 提到 try 外，patch 抛异常后 catch 里仍可判白名单
                try
                {
                    // CreateShortcut 对已存在的 .lnk 是「打开并载入」，Save 才写回。
                    sc = shellType.InvokeMember("CreateShortcut", mf, null, shell, new object[] { lnk });
                    try { object tv = shellType.InvokeMember("TargetPath", gp, null, sc, null); target = tv == null ? "" : tv.ToString(); } catch { }
                    if (string.IsNullOrEmpty(target) ||
                        !target.EndsWith("msedge.exe", StringComparison.OrdinalIgnoreCase)) { skipped++; continue; }
                    string cur = "";
                    try { object cv = shellType.InvokeMember("Arguments", gp, null, sc, null); cur = cv == null ? "" : cv.ToString(); } catch { }
                    if (cur.IndexOf("--user-data-dir=", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // f63：Start Menu 命中且已带独立 profile 参数 → 首选重建母本。
                        if (IsEdgeMasterDir(dir, roamingSM, commonSM) && masterPatched.Length == 0) masterPatched = lnk;
                        skipped++; continue;
                    }
                    // f63：Start Menu 命中但尚无参数 → 备选母本（复制成功后对副本补参数）。
                    if (IsEdgeMasterDir(dir, roamingSM, commonSM) && masterPlain.Length == 0) masterPlain = lnk;
                    shellType.InvokeMember("Arguments", sp, null, sc, new object[] { args });
                    shellType.InvokeMember("Save", mf, null, sc, null);
                    patched++;
                    // f63：patch 成功后它就带参数了 → 同样算首选母本候选。
                    if (IsEdgeMasterDir(dir, roamingSM, commonSM) && masterPatched.Length == 0) masterPatched = lnk;
                    Log("automation FIXEDGE patched " + lnk + " oldArgs='" + cur + "' newArgs='" + args + "'");
                }
                catch (Exception e)
                {
                    failed++;
                    Log("automation FIXEDGE patch failed " + lnk + " " + e.GetType().Name + " " + e.Message);
                    // f62 兜底：patch 失败（真机铁证 = Public Desktop 那份 ACL 对
                    // INTERACTIVE 只读，UnauthorizedAccessException/TargetInvocationException）
                    // 时，用户对该 .lnk 仍有 Delete 权限。守卫条件见 TryDeleteDeniedEdgeLnk：
                    // 仅 msedge.exe 白名单内、且用户桌面存在同名已含 --user-data-dir=
                    // 的可用副本才删；删不掉只记日志，绝不影响后续扫描。
                    TryDeleteDeniedEdgeLnk(shellType, shell, mf, gp, lnk, target);
                }
                finally { try { if (sc != null && Marshal.IsComObject(sc)) Marshal.ReleaseComObject(sc); } catch { } }
            }
        }

        // ==================================================================
        // f63/图标重建兜底：真实事件链——f62 删掉 Public Desktop 那份坏 .lnk 后，
        // 用户在虚拟桌面手动删除用户桌面的 Edge .lnk 并清空回收站 → 主/虚拟桌面
        // 两边都没有 Edge 图标（lead 临时用「开始菜单母本复制回用户桌面」恢复，
        // 证明复制母本可行且简单）。本分支让 guestkey 以后自动重建，用户不用再找 lead。
        //
        // 触发条件（保守守卫）：扫描结束后用户桌面目录里**没有任何文件名含 edge**
        // 的 .lnk —— 只要存在（包括用户自定义/改过名的 Edge 快捷方式）就绝不重建、
        // 绝不覆盖。重建文件名固定与母本同名：Microsoft Edge.lnk。
        // 母本优先级：扫描收集的带 --user-data-dir= 的 Start Menu 命中 >
        // 固定路径 roamingSM\Microsoft Edge.lnk（f60 已 patch 的那份）>
        // 扫描收集的无参数 Start Menu 命中（复制后对副本执行与扫描循环同款的
        // 参数修正——同一 WScript.Shell COM 反射，代码不变、仅换个目标路径）。
        //
        // 副作用（如实记录，f60 已拍板接受）：主/子会话是同一 Windows 用户、桌面
        // 目录共享 —— 重建的 .lnk 会同时出现在主桌面和虚拟桌面，参数走 EdgeVD
        // 独立 profile。任何一步失败只记日志，绝不影响扫描结果与既有逻辑。
        // ==================================================================
        int recreated = 0;
        try
        {
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) ?? string.Empty;
            if (desk.Length == 0 || !Directory.Exists(desk))
            {
                Log("automation FIXEDGE recreate skipped: no user desktop");
            }
            else
            {
                // 守卫：用户桌面存在任何文件名含 edge 的 .lnk（大小写不敏感）都不重建。
                bool hasEdgeLnk = false;
                string[] deskLnks = Directory.GetFiles(desk, "*.lnk", SearchOption.TopDirectoryOnly);
                foreach (string dl in deskLnks)
                {
                    if (Path.GetFileName(dl).IndexOf("edge", StringComparison.OrdinalIgnoreCase) >= 0) { hasEdgeLnk = true; break; }
                }
                if (hasEdgeLnk)
                {
                    Log("automation FIXEDGE recreate skipped: user desktop still has an Edge .lnk");
                }
                else
                {
                    string master = masterPatched;
                    if (master.Length == 0)
                    {
                        string fixedMaster = roamingSM.Length > 0 ? Path.Combine(roamingSM, "Microsoft Edge.lnk") : "";
                        if (fixedMaster.Length > 0 && File.Exists(fixedMaster)) master = fixedMaster;
                    }
                    if (master.Length == 0) master = masterPlain;
                    if (master.Length == 0)
                    {
                        Log("automation FIXEDGE recreate skipped: no Start Menu master .lnk found");
                    }
                    else
                    {
                        string target = Path.Combine(desk, "Microsoft Edge.lnk");
                        if (File.Exists(target))
                        {
                            Log("automation FIXEDGE recreate skipped: target already exists '" + target + "'");
                        }
                        else
                        {
                            File.Copy(master, target, false); // overwrite:false —— 绝不覆盖任何现有文件
                            recreated++;
                            Log("automation FIXEDGE recreated " + target + " (from " + master + ")");
                            // 母本没带独立 profile 参数时，对副本执行与扫描循环同款的修正。
                            object sc3 = null;
                            try
                            {
                                sc3 = shellType.InvokeMember("CreateShortcut", mf, null, shell, new object[] { target });
                                object tv3 = shellType.InvokeMember("TargetPath", gp, null, sc3, null);
                                string t3 = tv3 == null ? "" : tv3.ToString();
                                object av3 = shellType.InvokeMember("Arguments", gp, null, sc3, null);
                                string a3 = av3 == null ? "" : av3.ToString();
                                if (!string.IsNullOrEmpty(t3) &&
                                    t3.EndsWith("msedge.exe", StringComparison.OrdinalIgnoreCase) &&
                                    a3.IndexOf("--user-data-dir=", StringComparison.OrdinalIgnoreCase) < 0)
                                {
                                    shellType.InvokeMember("Arguments", sp, null, sc3, new object[] { args });
                                    shellType.InvokeMember("Save", mf, null, sc3, null);
                                    Log("automation FIXEDGE recreate patched " + target + " newArgs='" + args + "'");
                                }
                            }
                            catch (Exception pe)
                            {
                                Log("automation FIXEDGE recreate patch failed " + target + " " + pe.GetType().Name + " " + pe.Message);
                            }
                            finally { try { if (sc3 != null && Marshal.IsComObject(sc3)) Marshal.ReleaseComObject(sc3); } catch { } }
                        }
                    }
                }
            }
        }
        catch (Exception re2) { Log("automation FIXEDGE recreate failed " + re2.GetType().Name + " " + re2.Message); }

        try { if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); } catch { }
        Log("automation FIXEDGE done scanned=" + scanned + " patched=" + patched + " skipped=" + skipped
            + " failed=" + failed + " recreated=" + recreated + " profile=" + profile);
    }

    /// <summary>f60：把一个候选快捷方式目录加入扫描列表（不存在/配置缺失则忽略）。</summary>
    static void AddIfDir(System.Collections.Generic.List<string> list, string dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try { if (Directory.Exists(dir)) list.Add(dir); } catch { }
    }

    /// <summary>
    /// f63：该扫描目录是否为 Start Menu\Programs（重建母本候选的来源目录）。
    /// 只认扫描列表里登记过的那两个固定路径，绝不把桌面/任务栏命中当母本。
    /// </summary>
    static bool IsEdgeMasterDir(string dir, string roamingSM, string commonSM)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        if (roamingSM.Length > 0 && string.Equals(dir, roamingSM, StringComparison.OrdinalIgnoreCase)) return true;
        if (commonSM.Length > 0 && string.Equals(dir, commonSM, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// f62 删除兜底：FIXEDGE patch 某份 Edge .lnk 被拒（权限类异常）时，
    /// 用用户保留的 Delete 权限把它删掉，使「桌面合并视图」里只剩用户桌面
    /// 那份已修好的独立 profile 副本（点图标即正常，见 f60）。
    /// 守卫条件（全部满足才删，任一不满足只记日志保守跳过）：
    ///   a) 已成功读到 TargetPath 且以 msedge.exe 结尾（与扫描白名单一致；
    ///      若 CreateShortcut 本身就抛异常则 target 为空，绝不删）；
    ///   b) 用户桌面存在同名 .lnk 副本；
    ///   c) 该副本的 Arguments 已含 --user-data-dir=（用同一 WScript.Shell COM
    ///      反射读取；读取失败视为不满足，跳过删除）。
    /// 删除本身失败（连 Delete 都被拒/文件被锁）也只记日志，不影响后续扫描。
    /// </summary>
    static void TryDeleteDeniedEdgeLnk(Type shellType, object shell,
        System.Reflection.BindingFlags mf, System.Reflection.BindingFlags gp,
        string lnk, string target)
    {
        try
        {
            // 条件 a：白名单核对（target 为空 = CreateShortcut 阶段就失败，没读到目标，保守不删）。
            if (string.IsNullOrEmpty(target) ||
                !target.EndsWith("msedge.exe", StringComparison.OrdinalIgnoreCase))
            {
                Log("automation FIXEDGE removed skipped not-msedge target='" + target + "' (" + lnk + ")");
                return;
            }
            // 条件 b/c：用户桌面同名副本必须存在且已带独立 profile 参数。
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(desk))
            {
                Log("automation FIXEDGE removed skipped no-user-desktop (" + lnk + ")");
                return;
            }
            string copy = Path.Combine(desk, Path.GetFileName(lnk));
            if (!File.Exists(copy))
            {
                Log("automation FIXEDGE removed skipped no user-desktop copy '" + copy + "' (" + lnk + ")");
                return;
            }
            string copyArgs = "";
            object sc2 = null;
            try
            {
                sc2 = shellType.InvokeMember("CreateShortcut", mf, null, shell, new object[] { copy });
                object av = shellType.InvokeMember("Arguments", gp, null, sc2, null);
                copyArgs = av == null ? "" : av.ToString();
            }
            catch (Exception re)
            {
                Log("automation FIXEDGE removed skipped read-copy failed '" + copy + "' " + re.GetType().Name + " " + re.Message);
                return;
            }
            finally { try { if (sc2 != null && Marshal.IsComObject(sc2)) Marshal.ReleaseComObject(sc2); } catch { } }
            if (copyArgs.IndexOf("--user-data-dir=", StringComparison.OrdinalIgnoreCase) < 0)
            {
                Log("automation FIXEDGE removed skipped user-desktop copy without --user-data-dir ('" + copy + "')");
                return;
            }
            File.Delete(lnk);
            Log("automation FIXEDGE removed " + lnk + " (patch denied, deleted; user-desktop copy with EdgeVD args remains)");
        }
        catch (Exception de)
        {
            Log("automation FIXEDGE delete failed " + lnk + " " + de.GetType().Name + " " + de.Message);
        }
    }

    // ==================================================================
    // f61/公共桌面图标兜底：子会话内「默认 profile Edge」启动拦截。
    //
    // 背景（f60 真机铁证）：C:\Users\Public\Desktop\Microsoft Edge.lnk 的 ACL 对
    // INTERACTIVE 只有 ReadAndExecute，WScript.Shell 无法 Save，FIXEDGE 只能修好
    // 用户桌面等 4 份；用户点公共桌面那份仍带 --source-shortcut-location=desktop
    // （无 --user-data-dir），默认 profile 撞主会话 Edge 的 User Data\lockfile →
    // 跨会话 ProcessSingleton 找不到消息窗口 → 静默退出。不能提权/改 ACL/写 Public
    // （硬约束），改 .lnk 这条路已证实走不通。
    //
    // f62 修订（真机日志 21:26:41 铁证）：上述 WMI 事件订阅需要管理员权限，普通
    // 权限子会话 start 即抛 ManagementException 拒绝访问——守卫在无提权环境形同
    // 虚设（降级正确，代码保留）。真正的兜底改为 FIXEDGE 的删除 fallback：patch
    // 被拒时删掉该 .lnk（用户有 Delete 权限），见 TryDeleteDeniedEdgeLnk。
    //
    // 方案：WMI Win32_ProcessStartTrace **事件订阅**（不是轮询！CPU 几乎为零），只在
    //   (a) 进程名 msedge、(b) SessionId == 本子会话、
    //   (c) 命令行含 --source-shortcut-location= 且不含 --user-data-dir
    // 三条同时成立时，结束该进程并复用 f59 DoOpenEdge() 以 EdgeVD profile 重启。
    // 严格白名单 = f59 EDGE、f60 已修好的 4 份 .lnk、Edge 启动加速后台实例、
    // Chromium 子进程、URL 唤起、主会话 Edge 统统放行，一个字节都不碰。
    // 任何一步失败只写 guestkey.log，绝不抛到事件线程或管道处理器。
    // ==================================================================

    /// <summary>
    /// 是否命中「快捷方式启动的默认 profile Edge」。取不到命令行一律放行，绝不盲杀。
    /// </summary>
    static bool EdgeGuardShouldIntercept(string cmdline)
    {
        if (string.IsNullOrEmpty(cmdline)) return false;
        string s = cmdline.ToLowerInvariant();
        if (s.IndexOf("--user-data-dir", StringComparison.Ordinal) >= 0) return false; // f59/f60 已隔离
        return s.IndexOf("--source-shortcut-location=", StringComparison.Ordinal) >= 0; // 只认快捷方式启动
    }

    /// <summary>
    /// 拦截命中后的重启：3 秒冷却，杜绝「重启→新 Edge 启动事件→再拦截」的自激循环。
    /// 复用 f59 的 DoOpenEdge()，不重复实现 profile 解析与启动逻辑。
    /// </summary>
    static void EdgeGuardRelaunch(uint pid)
    {
        DateTime now = DateTime.Now;
        if ((now - edgeGuardLastLaunch).TotalMilliseconds < 3000.0)
        {
            Log("automation EDGEGUARD relaunch skipped cooldown pid=" + pid);
            return;
        }
        edgeGuardLastLaunch = now;
        Log("automation EDGEGUARD relaunch pid=" + pid + " via f59 DoOpenEdge");
        DoOpenEdge();
    }

    /// <summary>
    /// Win32_ProcessStartTrace 事件回调：严格过滤 + 结束越界进程 + 复用 f59 重启。
    /// </summary>
    static void OnEdgeProcessStart(object sender, System.Management.EventArrivedEventArgs e)
    {
        try
        {
            // 名字过滤放在托管代码里做，不依赖 WQL 的 WHERE/OR 语法（不同 WMI 版本
            // 的 ProcessName 带/不带 .exe，两种写法都认）；事件驱动，开销可忽略。
            object nameObj = e.NewEvent.Properties["ProcessName"].Value;
            if (nameObj == null) return;
            string pname = nameObj.ToString();
            if (!string.Equals(pname, "msedge", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pname, "msedge.exe", StringComparison.OrdinalIgnoreCase)) return;

            object pidObj = e.NewEvent.Properties["ProcessID"].Value;
            object sidObj = e.NewEvent.Properties["SessionID"].Value;
            if (pidObj == null) return;
            uint pid = Convert.ToUInt32(pidObj);
            uint sid = sidObj == null ? 0u : Convert.ToUInt32(sidObj);
            if (pid == 0) return;
            if (sid != (uint)Process.GetCurrentProcess().SessionId) return; // 主会话绝不碰

            // 命令行只能通过 WMI Win32_Process 取；单次按 PID 精确查询，开销可忽略。
            string cmdline = "";
            try
            {
                string q = "SELECT CommandLine FROM Win32_Process WHERE ProcessID = " + pid;
                using (var search = new System.Management.ManagementObjectSearcher(q))
                using (var coll = search.Get())
                {
                    foreach (System.Management.ManagementObject mo in coll)
                    {
                        try { object cv = mo["CommandLine"]; if (cv != null) cmdline = cv.ToString(); }
                        finally { try { mo.Dispose(); } catch { } }
                        break;
                    }
                }
            }
            catch (Exception qe)
            {
                Log("automation EDGEGUARD cmdline failed pid=" + pid + " " + qe.GetType().Name);
                return; // 拿不到命令行 → 放行，绝不盲杀
            }

            if (!EdgeGuardShouldIntercept(cmdline)) return; // 白名单放行（f59/f60/子进程/后台/URL）

            Log("automation EDGEGUARD hit pid=" + pid + " sid=" + sid + " cmdline='" + cmdline + "'");
            try
            {
                Process rogue = Process.GetProcessById((int)pid);
                if (!rogue.HasExited) rogue.Kill();
                Log("automation EDGEGUARD killed pid=" + pid);
            }
            catch (Exception ke) { Log("automation EDGEGUARD kill skipped pid=" + pid + " " + ke.GetType().Name); }
            EdgeGuardRelaunch(pid);
        }
        catch (Exception ex) { Log("automation EDGEGUARD event failed " + ex.GetType().Name + " " + ex.Message); }
    }

    /// <summary>
    /// 启动 WMI 事件订阅；本机无 WMI / 权限不足时只记日志，f59/f60 既有路径完全不受影响。
    /// </summary>
    static void StartEdgeGuard()
    {
        try
        {
            // 不做 WQL 过滤：ProcessName 在事件回调里用托管代码判断（带/不带 .exe 都认），
            // 避免不同 WMI 提供程序对 WHERE/OR 支持的差异。事件本身仍然只在进程启动时投递。
            string wql = "SELECT * FROM Win32_ProcessStartTrace";
            var watcher = new System.Management.ManagementEventWatcher(wql);
            watcher.EventArrived += new System.Management.EventArrivedEventHandler(OnEdgeProcessStart);
            watcher.Start();
            edgeGuardWatcher = watcher; // 必须持有引用，否则可能被 GC 回收而停掉事件
            Log("automation EDGEGUARD started sid=" + Process.GetCurrentProcess().SessionId);
        }
        catch (Exception e)
        {
            edgeGuardWatcher = null;
            // f62 文案：Win32_ProcessStartTrace 事件订阅需要管理员，普通权限子会话
            // 必然 ManagementException 拒绝访问（f61 真机日志）；代码保留，将来有
            // 提权环境仍可用，这里只把失败原因标注清楚便于判读。
            Log("automation EDGEGUARD start failed " + e.GetType().Name + " " + e.Message + " (requires admin; skipped)");
        }
    }

    // ==================================================================
    // f64/开始菜单固定图标兜底：子会话内非管理员也能跑的「默认 profile Edge」
    // 启动拦截（轮询版）。
    //
    // 背景（2026-12-16 另一台 2.5K/150% 机器录屏 00:46:38 逐帧取证）：用户从
    // Win11 开始菜单「已固定」里点 Microsoft Edge 图标，开始菜单收起后没有任何
    // 窗口、也没有报错 —— 静默退出。原因与 f57 §29.4 相同：主会话 Edge 占着默认
    // profile 的 User Data\lockfile，子会话同一用户再起默认 profile → ProcessSingleton
    // 找不到消息窗口直接退。Start 固定项走 AppUserModelID / AppsFolder 启动，不读
    // Start Menu\Programs\*.lnk 的 Arguments，FIXEDGE 对 .lnk 的参数修补覆盖不到；
    // 而 f61 的 WMI 事件守卫需要管理员（f62 已证实普通权限子会话必失败）。
    //
    // 方案：后台线程每 600ms 用 Process.GetProcessesByName("msedge") 发现本子会话
    // 新出现的 msedge 进程 → 按 PID 查 WMI Win32_Process.CommandLine（同用户同会话
    // 普通权限即可读）→ 命中「浏览器主进程 + 没有 --user-data-dir」就结束它并复用
    // f59 DoOpenEdge() 以 EdgeVD 独立 profile 重新拉起（3 秒冷却防自激）。
    // 严格白名单：
    //   - 非本会话进程（主桌面的 Edge）绝不碰；
    //   - 命令行含 --user-data-dir（f59 EDGE / 已修补 .lnk / 已重定向的进程）放行；
    //   - 含 --type= 的 Chromium 子进程放行；
    //   - 含 --no-startup-window / --headless 的后台预热/无头实例放行；
    //   - 拿不到命令行一律放行（绝不盲杀）。
    // 任何异常只记日志，绝不影响管道命令与既有自动化。
    // ==================================================================

    static void StartEdgeLaunchGuardPoll()
    {
        try
        {
            var t = new Thread(EdgeLaunchGuardLoop);
            t.IsBackground = true;
            t.Name = "edge-launch-guard";
            t.Start();
            Log("automation EDGEGUARD-POLL started sid=" + Process.GetCurrentProcess().SessionId);
        }
        catch (Exception e)
        {
            Log("automation EDGEGUARD-POLL start failed " + e.GetType().Name + " " + e.Message);
        }
    }

    /// <summary>f64：轮询守卫的命中判定 —— 只拦「默认 profile 的 Edge 浏览器主进程」。</summary>
    static bool EdgeGuardPollShouldIntercept(string cmdline)
    {
        if (string.IsNullOrEmpty(cmdline)) return false;
        string s = cmdline.ToLowerInvariant();
        if (s.IndexOf("--user-data-dir", StringComparison.Ordinal) >= 0) return false;
        if (s.IndexOf("--type=", StringComparison.Ordinal) >= 0) return false;
        if (s.IndexOf("--no-startup-window", StringComparison.Ordinal) >= 0) return false;
        if (s.IndexOf("--headless", StringComparison.Ordinal) >= 0) return false;
        return true;
    }

    /// <summary>f64：按 PID 取命令行（WMI 普通权限可读；失败返回空串 = 放行）。</summary>
    static string EdgeGuardGetCommandLine(int pid)
    {
        try
        {
            string q = "SELECT CommandLine FROM Win32_Process WHERE ProcessID = " + pid;
            using (var search = new System.Management.ManagementObjectSearcher(q))
            using (var coll = search.Get())
            {
                foreach (System.Management.ManagementObject mo in coll)
                {
                    try
                    {
                        object cv = mo["CommandLine"];
                        return cv == null ? "" : cv.ToString();
                    }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
        }
        catch { }
        return "";
    }

    static void EdgeLaunchGuardLoop()
    {
        var seen = new System.Collections.Generic.HashSet<int>();
        int mySid = Process.GetCurrentProcess().SessionId;
        while (true)
        {
            try
            {
                Thread.Sleep(600);
                Process[] ps = Process.GetProcessesByName("msedge");
                foreach (Process p in ps)
                {
                    int pid = -1, sid = -1;
                    try { pid = p.Id; sid = p.SessionId; } catch { }
                    try { p.Dispose(); } catch { }
                    if (pid <= 0) continue;
                    if (!seen.Add(pid)) continue;
                    if (sid != mySid) continue; // 主会话 Edge 绝不碰

                    string cmdline = EdgeGuardGetCommandLine(pid);
                    if (!EdgeGuardPollShouldIntercept(cmdline)) continue;

                    Log("automation EDGEGUARD-POLL hit pid=" + pid + " sid=" + sid + " cmdline='" + cmdline + "'");
                    try
                    {
                        Process rogue = Process.GetProcessById(pid);
                        if (!rogue.HasExited) rogue.Kill();
                        Log("automation EDGEGUARD-POLL killed pid=" + pid);
                    }
                    catch (Exception ke) { Log("automation EDGEGUARD-POLL kill skipped pid=" + pid + " " + ke.GetType().Name); }
                    EdgeGuardRelaunch((uint)pid);
                }
            }
            catch (Exception ex) { Log("automation EDGEGUARD-POLL loop " + ex.GetType().Name + " " + ex.Message); }
        }
    }

    // ==================================================================
    // f66（用户 bug：录屏里虚拟桌面正中间常驻一个 Windows 报错框，从小屏第一帧就存在）：
    //   标题 C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe
    //   正文「Windows 无法访问指定设备、路径或文件。你可能没有适当的权限访问该项目。」
    //   来源：Win11 的 CrossDeviceResume（跨设备接续）登录启动项在子会话里拉起失败，由 shell
    //   弹的系统错误对话框 —— 不是本插件弹的，不影响虚拟桌面功能，但压在子会话桌面正中间
    //   又没人会去点「确定」，看着像插件坏了。这里由 guestkey 在**本会话桌面**内自动关掉它：
    //   只认 (对话框 #32770) + (标题含 SystemApps / Client.CBS / CrossDeviceResume) +
    //   (正文含「无法访问指定设备…」或英文同义句) 三条同时满足的窗口，绝不碰用户自己的窗口。
    //   轮询 500ms 常驻（跨设备启动项可能在登录后几秒才弹），任何异常只记日志。
    // f67（150% 机器新截图）：CrossDeviceResume 之后又冒出同类的「pdfaccountsvr.exe - Application Error：
    //   应用程序无法正常启动(0xc0000142)。请单击“确定”关闭应用程序。」—— 也是开机启动项在子会话里
    //   初始化失败（0xc0000142 = DLL 初始化失败，子会话里很常见）弹的 Windows 错误框。把规则从
    //   「只认 SystemApps」推广为「系统级启动错误框」：
    //   规则 A（f66 保留）：标题含 Client.CBS / CrossDeviceResume / \Windows\SystemApps\ +
    //                      正文含「无法访问指定设备」/英文同义句。
    //   规则 B（f67 新增）：标题含「Application Error」或「应用程序错误」或「应用程序无法正常启动」，
    //                      且正文含「应用程序无法正常启动」/「The application was unable to start correctly」/
    //                      「0xc0000142 / 0xc000007b / 0xc0000135 / 0xc0000022」。
    //   仍然只认系统对话框类 #32770 的可见顶层窗口，绝不碰用户自己的程序窗口。
    // ==================================================================
    static string DetectStartupErrorDialog(IntPtr h)
    {
        try
        {
            if (!IsWindowVisible(h)) return null;
            var cls = new System.Text.StringBuilder(64);
            if (GetClassName(h, cls, cls.Capacity) == 0) return null;
            if (cls.ToString() != "#32770") return null;    // 只认系统对话框类
            var tb = new System.Text.StringBuilder(512);
            if (GetWindowText(h, tb, tb.Capacity) == 0) return null;
            string title = tb.ToString();
            // 收集对话框里全部子控件文本（正文 Static）
            var all = new System.Text.StringBuilder();
            EnumChildWindows(h, (c, lp) =>
            {
                var sb = new System.Text.StringBuilder(512);
                if (GetWindowText(c, sb, sb.Capacity) > 0) { all.Append(' ').Append(sb.ToString()); }
                return true;
            }, IntPtr.Zero);
            string body = all.ToString();

            // 规则 A（f70 放宽）：标题是 \Windows\SystemApps\ 下的 exe 路径 / 含 Client.CBS /
            // CrossDeviceResume 的 #32770 对话框 —— 这些都是 Win11 系统应用在子会话里启动失败的
            // 报错框（正文可能是「无法访问指定设备」，也可能是别的启动错误），直接关，不看正文。
            bool sysTitle = title.IndexOf("MicrosoftWindows.Client.CBS", StringComparison.OrdinalIgnoreCase) >= 0
                         || title.IndexOf("CrossDeviceResume", StringComparison.OrdinalIgnoreCase) >= 0
                         || title.IndexOf("\\Windows\\SystemApps\\", StringComparison.OrdinalIgnoreCase) >= 0;
            if (sysTitle) return "systemapps-error-dialog:" + title;

            // 规则 B：开机启动 exe 在子会话里初始化失败的应用错误框（0xc0000142 等）
            bool appErrTitle = title.IndexOf("Application Error", StringComparison.OrdinalIgnoreCase) >= 0
                            || title.IndexOf("应用程序错误") >= 0
                            || title.IndexOf("应用程序无法正常启动") >= 0;
            bool appErrBody = body.IndexOf("应用程序无法正常启动") >= 0
                           || body.IndexOf("The application was unable to start correctly", StringComparison.OrdinalIgnoreCase) >= 0
                           || body.IndexOf("0xc0000142", StringComparison.OrdinalIgnoreCase) >= 0
                           || body.IndexOf("0xc000007b", StringComparison.OrdinalIgnoreCase) >= 0
                           || body.IndexOf("0xc0000135", StringComparison.OrdinalIgnoreCase) >= 0
                           || body.IndexOf("0xc0000022", StringComparison.OrdinalIgnoreCase) >= 0;
            if (appErrBody && (appErrTitle || title.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) >= 0))
                return "app-error:" + title;

            // 规则 C（f70 新增）：标题是某个 exe 的完整/部分路径（C:\...\xxx.exe），正文是
            // 「无法访问指定设备/路径或文件」「找不到」或 0xc000… 等启动失败文案 → 同类启动错误框。
            bool pathTitle = title.IndexOf(":\\", StringComparison.Ordinal) >= 0
                          && title.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) >= 0;
            bool accessBody = body.IndexOf("无法访问指定设备") >= 0 || body.IndexOf("无法访问指定的设备") >= 0
                           || body.IndexOf("Windows cannot access the specified device", StringComparison.OrdinalIgnoreCase) >= 0
                           || body.IndexOf("cannot access the specified device", StringComparison.OrdinalIgnoreCase) >= 0
                           || body.IndexOf("you may not have appropriate permissions", StringComparison.OrdinalIgnoreCase) >= 0
                           || body.IndexOf("0xc000", StringComparison.OrdinalIgnoreCase) >= 0;
            if (pathTitle && accessBody) return "exe-launch-error:" + title;
            return null;
        }
        catch { return null; }
    }

    static string GetWindowTitleText(IntPtr h)
    {
        try
        {
            var tb = new System.Text.StringBuilder(512);
            GetWindowText(h, tb, tb.Capacity);
            return tb.ToString();
        }
        catch { return ""; }
    }

    /// <summary>在对话框里找「确定 / OK / 关闭」按钮（WM_CLOSE 不生效时补点一下）。</summary>
    static IntPtr FindOkButton(IntPtr dlg)
    {
        IntPtr found = IntPtr.Zero;
        try
        {
            EnumChildWindows(dlg, (c, l) =>
            {
                try
                {
                    var cls = new System.Text.StringBuilder(64);
                    if (GetClassName(c, cls, cls.Capacity) == 0) return true;
                    if (cls.ToString() != "Button") return true;
                    string t = GetWindowTitleText(c).Trim();
                    if (t == "确定" || t.StartsWith("确定") || t == "OK" || t == "&OK"
                        || t == "关闭" || t == "Close" || t == "OK(O)" || t == "O确定")
                    {
                        found = c;
                        return false;
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return found;
    }

    /// <summary>f70：提前结束子会话里的 CrossDeviceResume（跨设备接续）进程，少弹一个是一个。</summary>
    static void KillCrossDeviceResumeOnce()
    {
        try
        {
            int mySid = Process.GetCurrentProcess().SessionId;
            foreach (var p in Process.GetProcessesByName("CrossDeviceResume"))
            {
                try
                {
                    if (p.SessionId == mySid)
                    {
                        Log("DIALOGGUARD pre-kill CrossDeviceResume pid=" + p.Id);
                        p.Kill();
                    }
                }
                catch (Exception e) { Log("DIALOGGUARD pre-kill skipped pid=" + safePid(p) + " " + e.GetType().Name); }
            }
        }
        catch (Exception e) { Log("DIALOGGUARD pre-kill failed " + e.GetType().Name); }
    }
    static string safePid(Process p) { try { return p.Id.ToString(); } catch { return "?"; } }

    // f70：关窗升级为三段式——先 WM_CLOSE；400ms 还在就找到「确定」按钮 BM_CLICK；
    // 1.5s 还在就结束弹框所属进程（只对已命中规则 A/B/C 的系统错误框，绝不动用户窗口）。
    static void DesktopDialogGuardLoop()
    {
        var seen = new Dictionary<IntPtr, int>();   // hwnd -> 首次发现 tick
        var clicked = new HashSet<IntPtr>();        // 已点过「确定」的 hwnd
        while (true)
        {
            try
            {
                Thread.Sleep(100);   // f74：300ms -> 100ms，弹框露脸时间压到 0.1s 内
                // f74：每 100ms 顺手清掉本会话的 CrossDeviceResume 进程（不等它弹框/失败；
                // 它会在登录期间被 sihost 再次拉起，进程存在就结束，配合关窗双保险）。
                try
                {
                    int mySidG = Process.GetCurrentProcess().SessionId;
                    foreach (var gp in Process.GetProcessesByName("CrossDeviceResume"))
                    {
                        try
                        {
                            if (gp.SessionId != mySidG) continue;
                            int gpid = gp.Id;
                            gp.Kill();
                            Log("DIALOGGUARD periodic pre-kill CrossDeviceResume pid=" + gpid);
                        }
                        catch { }
                        finally { try { gp.Dispose(); } catch { } }
                    }
                }
                catch { }
                var alive = new HashSet<IntPtr>();
                EnumWindows((h, l) =>
                {
                    try
                    {
                        string why = DetectStartupErrorDialog(h);
                        if (why == null) return true;
                        alive.Add(h);
                        int now = Environment.TickCount;
                        int first;
                        if (!seen.TryGetValue(h, out first))
                        {
                            seen[h] = now;
                            Log("DIALOGGUARD found (" + why + ") title='" + GetWindowTitleText(h) + "' -> WM_CLOSE");
                            PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);   // WM_CLOSE
                            return true;
                        }
                        int age = now - first;
                        if (age > 120 && !clicked.Contains(h))
                        {
                            clicked.Add(h);
                            IntPtr btn = FindOkButton(h);
                            if (btn != IntPtr.Zero)
                            {
                                Log("DIALOGGUARD still visible -> BM_CLICK ok button " + btn.ToString("X") + " title='" + GetWindowTitleText(h) + "'");
                                PostMessage(btn, 0x00F5, IntPtr.Zero, IntPtr.Zero);   // BM_CLICK
                            }
                        }
                        if (age > 600)
                        {
                            seen[h] = now + 30000;   // 退避，30s 后再试
                            uint pid;
                            GetWindowThreadProcessId(h, out pid);
                            uint me = (uint)Process.GetCurrentProcess().Id;
                            if (pid != 0 && pid != me)
                            {
                                try
                                {
                                    var p = Process.GetProcessById((int)pid);
                                    Log("DIALOGGUARD still visible -> kill pid=" + pid + " name=" + p.ProcessName);
                                    p.Kill();
                                }
                                catch (Exception ke) { Log("DIALOGGUARD kill skipped pid=" + pid + " " + ke.GetType().Name); }
                            }
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
                // 清掉已经不存在的窗口记录，防字典无限增长
                if (seen.Count > 0)
                {
                    var stale = new List<IntPtr>();
                    foreach (var k in seen.Keys) if (!alive.Contains(k)) stale.Add(k);
                    foreach (var k in stale) { seen.Remove(k); clicked.Remove(k); }
                }
            }
            catch (Exception ex) { Log("DIALOGGUARD loop " + ex.GetType().Name + " " + ex.Message); }
        }
    }

    static void StartDesktopDialogGuard(bool preKill = true)
    {
        try
        {
            if (preKill) KillCrossDeviceResumeOnce();
            var t = new Thread(DesktopDialogGuardLoop);
            t.IsBackground = true;
            t.Name = "desktop-dialog-guard";
            t.Start();
            Log("DIALOGGUARD started sid=" + Process.GetCurrentProcess().SessionId);
        }
        catch (Exception e) { Log("DIALOGGUARD start failed " + e.GetType().Name + " " + e.Message); }
    }

    // ==================================================================
    // f79：开机启动项守卫（杀毒软件抢跑进虚拟桌面 → 主桌面托盘消失）
    //   子会话用同一用户登录，Windows 会把 HKCU/HKLM Run、启动文件夹、计划任务等
    //   开机启动项再跑一遍；腾讯电脑管家这类单实例/托盘软件在子会话起来后会接管
    //   单实例，导致主桌面的托盘图标消失，只能手动重开。
    //   guestkey 经 UserInitMprLogonScript 启动，早于 Explorer 处理启动项。
    //   这里在登录后的前 18 秒内高频轮询：只杀「本会话里、非系统路径、与主会话
    //   重名且没有可见主窗口」的进程（典型=托盘/后台安全软件），以及启动项同名
    //   进程；不碰 Blender/Edge/控制台等有窗口或白名单程序。
    // ==================================================================
    static readonly HashSet<string> StartupShieldAllow = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "taskhostw", "taskhost", "ctfmon", "sihost", "shellexperiencehost",
        "startmenuexperiencehost", "searchhost", "searchapp", "searchui", "textinputhost",
        "runtimebroker", "applicationframehost", "dllhost", "spoolsv", "winlogon", "logonui",
        "userinit", "guestkey", "rdpclip", "fontdrvhost", "lsass", "csrss", "smss", "services",
        "wininit", "conhost", "lockapp", "widgets", "widgetservice", "backgroundtaskhost",
        "systemsettings", "smartscreen", "credentialuibroker", "searchprotocolhost", "searchfilterhost",
        "msmpeng", "nissrv", "securityhealthservice", "rundll32", "regsvr32",
        "python", "pythonw", "node", "nodejs", "cmd", "powershell", "pwsh", "git", "bash", "wsl",
        "wslhost", "java", "javaw", "msedge", "msedgewebview2", "chrome", "firefox", "blender",
        "chsime", "tabtip"
    };

    static void AddStartupCommandName(string raw, HashSet<string> names)
    {
        try
        {
            if (string.IsNullOrEmpty(raw)) return;
            string s = Environment.ExpandEnvironmentVariables(raw.Trim());
            if (s.Length == 0) return;
            string path = "";
            if (s[0] == '"')
            {
                int q = s.IndexOf('"', 1);
                if (q > 1) path = s.Substring(1, q - 1);
            }
            else
            {
                int idx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (idx > 0) path = s.Substring(0, idx + 4);
            }
            if (path.Length == 0) return;
            string n = Path.GetFileNameWithoutExtension(path.Trim());
            if (!string.IsNullOrEmpty(n)) names.Add(n);
        }
        catch { }
    }

    static void AddRunKeyNames(RegistryKey root, string subKey, HashSet<string> names)
    {
        try
        {
            using (var k = root.OpenSubKey(subKey, false))
            {
                if (k == null) return;
                foreach (string vn in k.GetValueNames())
                {
                    object v = k.GetValue(vn);
                    if (v == null) continue;
                    string s = v as string;
                    if (s == null) s = v.ToString();
                    AddStartupCommandName(s, names);
                }
            }
        }
        catch { }
    }

    static void AddStartupFolderNames(string folder, HashSet<string> names)
    {
        try
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            foreach (string f in Directory.GetFiles(folder))
            {
                try
                {
                    string n = Path.GetFileNameWithoutExtension(f);
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                }
                catch { }
            }
        }
        catch { }
    }

    static HashSet<string> CollectStartupShieldNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int mySid = Process.GetCurrentProcess().SessionId;
        // 主会话（以及其它非本会话）里正在运行的进程名：托盘/后台安全软件在列。
        Process[] all = null;
        try { all = Process.GetProcesses(); } catch { all = null; }
        if (all != null)
        {
            foreach (var p in all)
            {
                try
                {
                    if (p.SessionId == mySid || p.SessionId == 0) continue;
                    string n = p.ProcessName;
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        // 开机启动项（Run / RunOnce / 启动文件夹）的同名进程也纳入（即便主会话没在跑）。
        AddRunKeyNames(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", names);
        AddRunKeyNames(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", names);
        AddRunKeyNames(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", names);
        AddRunKeyNames(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", names);
        AddRunKeyNames(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", names);
        AddRunKeyNames(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", names);
        AddStartupFolderNames(Environment.GetFolderPath(Environment.SpecialFolder.Startup), names);
        AddStartupFolderNames(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), names);
        return names;
    }

    static void StartupShieldLoop()
    {
        int mySid = Process.GetCurrentProcess().SessionId;
        int myPid = Process.GetCurrentProcess().Id;
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!winDir.EndsWith("\\")) winDir += "\\";
        var names = CollectStartupShieldNames();
        var killed = new HashSet<int>();
        var failed = new HashSet<int>();
        int totalKilled = 0;
        int begin = Environment.TickCount;
        // f79：Run/Startup 启动项会被系统延迟到登录后 10~25s 才拉起（实测探针托盘在 guestkey
        // 启动约 7s 后才出现），18s 窗口可能漏掉拖得更晚的安全软件托盘；延到 32s，
        // 前 8s 保持 50ms 高频、之后降为 120ms，避免长时间高频扫描开销。
        const int WindowMs = 32000;
        while (Environment.TickCount - begin < WindowMs)
        {
            Process[] all = null;
            try { all = Process.GetProcesses(); } catch { all = null; }
            if (all != null)
            {
                foreach (var p in all)
                {
                    try
                    {
                        int pid, sid;
                        string name;
                        try { pid = p.Id; sid = p.SessionId; name = p.ProcessName; }
                        catch { continue; }
                        if (sid != mySid || pid == myPid) continue;
                        if (string.IsNullOrEmpty(name)) continue;
                        if (StartupShieldAllow.Contains(name)) continue;
                        if (!names.Contains(name)) continue;
                        if (killed.Contains(pid) || failed.Contains(pid)) continue;
                        string path = "";
                        try { path = p.MainModule.FileName; } catch { }
                        if (path.Length > 0 && path.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;
                        bool hasWindow = false;
                        try { hasWindow = p.MainWindowHandle != IntPtr.Zero; } catch { }
                        if (hasWindow) continue;   // 有可见主窗口的（Blender/记事本等）不杀
                        p.Kill();
                        killed.Add(pid);
                        totalKilled++;
                        Log("STARTUPGUARD killed name=" + name + " pid=" + pid + " session=" + sid + " path=" + path);
                    }
                    catch (Exception e)
                    {
                        int pid2 = 0;
                        try { pid2 = p.Id; } catch { }
                        if (pid2 != 0 && failed.Add(pid2))
                            Log("STARTUPGUARD kill failed pid=" + pid2 + " " + e.GetType().Name + " " + e.Message);
                    }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            int elapsed = Environment.TickCount - begin;
            Thread.Sleep(elapsed < 8000 ? 50 : 120);
        }
        Log("STARTUPGUARD finished killed=" + totalKilled + " candidates=" + names.Count + " sid=" + mySid);
    }

    static void StartStartupShield()
    {
        try
        {
            var t = new Thread(StartupShieldLoop);
            t.IsBackground = true;
            t.Name = "startup-shield";
            t.Start();
            Log("STARTUPGUARD started sid=" + Process.GetCurrentProcess().SessionId);
        }
        catch (Exception e) { Log("STARTUPGUARD start failed " + e.GetType().Name + " " + e.Message); }
    }

    /// <summary>
    /// 自动化命令分发入口。f41 起新增自动化命令、f43 KILLAPPS、f59 EDGE、
    /// f60 FIXEDGE 均走这里；PING 保持"无副作用"语义（仅记存活），
    /// 其余未知命令只记日志不注入。
    /// </summary>
    /// <param name="raw">管道收到的一整行（已由 ReadLine 去行尾）。</param>
    static void Automation(string raw)
    {
        string cmd = raw ?? string.Empty;
        if (cmd.Length > 0 && cmd[0] == '\uFEFF') cmd = cmd.Substring(1); // 防上游误带 BOM 污染首行命令
        if (cmd.Trim().Length == 0) { Log("automation empty"); return; }

        int sp = cmd.IndexOf(' ');
        string head = (sp < 0 ? cmd : cmd.Substring(0, sp)).Trim().ToUpperInvariant();
        string rest = sp < 0 ? string.Empty : cmd.Substring(sp + 1);

        // TX 是唯一带自由文本的参数：整体取原文，绝不按空格切分
        if (head == "TX") { DoType(rest); return; }

        string[] p = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        int nx, ny, nx2, ny2, b, d, vk;
        switch (head)
        {
            case "M":
                if (p.Length >= 2 && TryInt(p[0], out nx) && TryInt(p[1], out ny))
                {
                    nx = ClampCoord(nx); ny = ClampCoord(ny);
                    DoMove(nx, ny);
                    Log("automation M nx=" + nx + " ny=" + ny);
                }
                else Log("automation BAD M: " + cmd);
                break;

            case "MC":
                if (p.Length >= 2 && TryInt(p[0], out nx) && TryInt(p[1], out ny))
                {
                    b = 0;
                    if (p.Length >= 3 && !TryInt(p[2], out b)) { Log("automation BAD MC button: " + cmd); break; }
                    nx = ClampCoord(nx); ny = ClampCoord(ny);
                    DoClick(nx, ny, b);
                    Log("automation MC nx=" + nx + " ny=" + ny + " b=" + b);
                }
                else Log("automation BAD MC: " + cmd);
                break;

            case "MD":
            case "MU":
                if (p.Length >= 2 && TryInt(p[0], out nx) && TryInt(p[1], out ny))
                {
                    b = 0;
                    if (p.Length >= 3 && !TryInt(p[2], out b)) { Log("automation BAD " + head + " button: " + cmd); break; }
                    nx = ClampCoord(nx); ny = ClampCoord(ny);
                    DoButton(nx, ny, b, head == "MD");
                    Log("automation " + head + " nx=" + nx + " ny=" + ny + " b=" + b);
                }
                else Log("automation BAD " + head + ": " + cmd);
                break;

            case "DRAG":
                if (p.Length >= 4 && TryInt(p[0], out nx) && TryInt(p[1], out ny)
                    && TryInt(p[2], out nx2) && TryInt(p[3], out ny2))
                {
                    b = 0; int steps = 22; int delay = 20;
                    if (p.Length >= 5 && !TryInt(p[4], out b)) { Log("automation BAD DRAG button: " + cmd); break; }
                    if (p.Length >= 6 && !TryInt(p[5], out steps)) steps = 22;
                    if (p.Length >= 7 && !TryInt(p[6], out delay)) delay = 20;
                    nx = ClampCoord(nx); ny = ClampCoord(ny);
                    nx2 = ClampCoord(nx2); ny2 = ClampCoord(ny2);
                    DoDrag(nx, ny, nx2, ny2, b, steps, delay);
                    Log("automation DRAG " + nx + "," + ny + " -> " + nx2 + "," + ny2 + " b=" + b + " steps=" + steps + " delay=" + delay);
                }
                else Log("automation BAD DRAG: " + cmd);
                break;

            case "W":
                if (p.Length >= 3 && TryInt(p[0], out nx) && TryInt(p[1], out ny) && TryInt(p[2], out d))
                {
                    nx = ClampCoord(nx); ny = ClampCoord(ny);
                    DoWheel(nx, ny, d);
                    Log("automation W nx=" + nx + " ny=" + ny + " d=" + d);
                }
                else Log("automation BAD W: " + cmd);
                break;

            case "KD":
            case "KU":
                if (p.Length >= 1 && TryInt(p[0], out vk))
                {
                    DoVirtualKey(vk, head == "KD");
                    Log("automation " + head + " vk=" + vk);
                }
                else Log("automation BAD " + head + ": " + cmd);
                break;

            case "KILLAPPS":
                // f43：退出路径专用。结束本会话用户应用后回一行 KILLAPPS_DONE N。
                DoKillApps();
                break;

            case "EDGE":
                // f59/问题C：在子会话内用独立个人资料启动 Edge —— 绕开主会话 Edge
                // 对默认 User Data\lockfile 的跨会话独占锁。无参数、无用户输入，
                // 路径一律由本进程环境推导，绝不拼外部文本进命令行。
                DoOpenEdge();
                break;

            case "FIXEDGE":
                // f60/点图标：宿主连线后自动发一次（幂等）。只改子会话里 msedge.exe
                // 的 .lnk 参数，让手动点图标走 EdgeVD 独立 profile；不改进程、不注入。
                DoFixEdgeShortcuts();
                break;

            case "PING":
                // 既有探活命令：零副作用（不注入任何输入），仅落一行存活日志方便排障
                Log("automation PING alive");
                break;

            default:
                Log("automation unknown cmd: " + cmd);
                break;
        }
    }

    static void Main(string[] args)
    {
        // f70：诊断/回归入口。只跑弹窗守卫（不碰键盘/守卫线程），供任意会话验证规则与关窗链路。
        if (args != null && args.Length > 0 && args[0] == "--guardtest")
        {
            Log("guestkey guardtest build " + BuildTag + " sid=" + Process.GetCurrentProcess().SessionId);
            StartDesktopDialogGuard(false);
            Thread.Sleep(Timeout.Infinite);
            return;
        }
        uint console = WTSGetActiveConsoleSessionId();
        uint me = (uint)Process.GetCurrentProcess().SessionId;
        if (me == console) { Log("skip console session " + me); return; }
        bool created;
        using (var mutex = new Mutex(true, "Local\\dsvd_guestkey", out created))
        {
            if (!created) { Log("already running session " + me); return; }
            // f74：拿到单实例锁后**第一件事**起弹窗守卫，把日志/标记/DPI 落盘放到后面，
            // 尽可能早几十毫秒进入 100ms 轮询。
            StartDesktopDialogGuard();
            // f79：紧接着起开机启动项守卫（早于 Explorer 处理 Run/启动文件夹），
            // 防止杀毒软件/托盘软件在子会话里再起一份抢走主桌面单实例。
            StartStartupShield();
            Log("start session " + me + " console " + console);
            WriteRuntimeMarker(me); // f71：先落运行标记，宿主据此识别「这间子会话跑的是哪版」
            WriteSessionDpi((int)me); // f72：把子里真实 DPI 写盘，供宿主核对图标网格是否 1:1
            // f59/问题C：EDGE 加入命令清单（版本戳 f59-edge，子会话需重登一次生效）。
            // f60/点图标：FIXEDGE 入清单（版本戳 f60-edge，同样需重登一次生效）。
            // f61/公共桌面兜底：版本戳 f61-edge；管道命令清单不变，额外起 WMI 事件守卫。
            // f62/残留兜底：版本戳 f62-edge；命令清单仍不变，FIXEDGE 加 patch 被拒删除兜底。
            // f63/图标重建兜底：版本戳 f63-edge；命令清单仍不变，FIXEDGE 扫描后加
            // 「用户桌面无 Edge .lnk 时从 Start Menu 母本重建」分支（需重登一次生效）。
            Log("guestkey build " + BuildTag + " cmds=WIN,WINUP,ALTDOWN,ALTUP,TABDOWN,TABUP,F4DOWN,F4UP,ALTTAB,M,MC,MD,MU,DRAG,W,TX,KD,KU,KILLAPPS,EDGE,FIXEDGE,PING");
            StartEdgeGuard(); // f61：失败只记日志，绝不影响管道命令与既有自动化
            StartEdgeLaunchGuardPoll(); // f64：非管理员可用的默认 profile Edge 轮询拦截（开始菜单固定项/任意启动路径）
            while (true)
            {
                try
                {
                    // f43：管道改双向，只为 KILLAPPS 回一行确认；原有 Out-only 客户端照常写入。
                    using (var server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None))
                    {
                        CommandPipe = server;
                        server.WaitForConnection();
                        using (var sr = new StreamReader(server))
                        {
                            string line;
                            // f41/P3-4：这里只剥行尾 \r，不再 Trim() 两端空白 —— TX 的文本
                            // 参数必须原样保留尾随空格（以前 Trim() 会把 "hello " 的尾空格吃掉）。
                            // ReadLine 已经去掉 \r\n；既有的 WIN/ALT/TAB/F4/PING 全是无空格的
                            // 纯 token，精确比较（cmd == "WIN"）语义完全不受影响。
                            while ((line = sr.ReadLine()) != null) Handle(line.TrimEnd('\r'));
                        }
                    }
                }
                catch (Exception e) { Log("pipe " + e.Message); Thread.Sleep(500); }
                finally { CommandPipe = null; }
            }
        }
    }
}
